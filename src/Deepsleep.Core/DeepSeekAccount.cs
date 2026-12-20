using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace TrollWrangler;

/// <summary>
/// DeepSeek 账号登录（免 API Key，用账号额度）。
///
/// 协议是从 deepseek-harness 的账号服务搬过来的 —— 它注册的是浏览器 OAuth + PKCE：
///   1) POST platform.deepseek.com/auth-api/v0/dsh/auth_init  拿 authorize_url / authorize_id
///   2) 把用户丢到 authorize_url（platform.deepseek.com/dsh/authorize?...）登录并同意
///   3) 本机回环收 code，POST .../dsh/auth_exchange（带 code_verifier / device_id）换账号 token
///   4) 之后所有推理请求带 <c>x-dsh-auth-token</c> 打到 api.deepseek.com/anthropic/v1/messages
///
/// 为什么不走 API Key：DeepSeek 官方 API 没有免费档，但「账号」这一侧有登录后的额度
/// （harness 就是用这条链路给用户免费用的）。Key 只在账号页充值后才有意义，登录则直接
/// 复用账号余额 / 赠送额度，所以设置里把这条做成「登录一次」而不是「填一把 Key」。
///
/// token 不落明文：写进 AppConfig.DsAccountToken，由配置层统一 DPAPI 加密。
/// </summary>
public sealed class DeepSeekAccount
{
    private const string PlatformOrigin = "https://platform.deepseek.com";
    private const string InferenceOrigin = "https://api.deepseek.com";
    private const string AccountTokenHeader = "x-dsh-auth-token";

    private readonly string _dir;
    private AppConfig _config;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(30) };
    private readonly object _gate = new();
    private readonly Dictionary<string, object?> _profile = new();
    private readonly List<object> _wallets = new();
    private string _balanceNote = "";
    private string _error = "";
    private DateTime _checkedAt = DateTime.MinValue;

    public DeepSeekAccount(string dataDir, AppConfig config)
    {
        _dir = dataDir;
        _config = config;
    }

    /// <summary>
    /// 换一份配置对象（云同步「从云端恢复」会把整个 AppConfig 换成新实例）。
    ///
    /// 必须跟着换：这里持有的是引用，换了实例还指着老的，下一次 RefreshAsync / SignIn 保存时
    /// 就会把旧对象整份写回磁盘，把刚同步下来的设置冲掉。
    /// 内存里的余额 / 资料不重建 —— 那和配置对象无关，重建反而会让账号卡片瞬间变空。
    /// </summary>
    public void Rebind(AppConfig config)
    {
        if (config == null) return;
        lock (_gate) { _config = config; }
    }

    /// <summary>账号 token；空 = 未登录。给 ApiClient 取用（密钥为 <c>dsh:</c> 时）。</summary>
    public string Token => (_config.DsAccountToken ?? "").Trim();

    public bool SignedIn => Token.Length > 0;

    /// <summary>给界面的状态：不包含 token 本身。</summary>
    public object StateJson()
    {
        lock (_gate)
        {
            return new
            {
                signedIn = SignedIn,
                name = _config.DsAccountName ?? "",
                uid = _config.DsAccountId ?? "",
                avatar = _config.DsAccountAvatar ?? "",
                balance = _config.DsAccountBalance ?? "",
                bonus = _config.DsAccountBonus ?? "",
                wallets = _wallets.ToArray(),
                note = _balanceNote,
                error = _error,
                checkedAt = _checkedAt == DateTime.MinValue ? "" : _checkedAt.ToString("HH:mm:ss"),
                dir = Path.Combine(_dir, "dsaccount.json"),
                platform = PlatformOrigin,
                inference = InferenceOrigin + "/anthropic",
            };
        }
    }

    /// <summary>登录：开授权页 → 等回调 → 换 token → 立刻拉一次资料和余额。返回 token。</summary>
    public async Task<string> SignInAsync(int timeoutSeconds, Action<string> log, CancellationToken ct = default)
    {
        int port = FreePort();
        string redirect = $"http://127.0.0.1:{port}/oauth/callback";
        string verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        string challenge = Base64Url(SHA256.HashData(Encoding.UTF8.GetBytes(verifier)));
        string state = Base64Url(RandomNumberGenerator.GetBytes(32));

        // ---- 1) 初始化这次授权 ----
        var init = await PlatformPostAsync("auth_init", new Dictionary<string, object?>
        {
            ["code_challenge"] = challenge,
            ["code_challenge_method"] = "S256",
            ["state"] = state,
            ["redirect_uri"] = redirect,
            ["locale"] = "zh_CN",
            ["login_source"] = "desktop",
        }, null, ct).ConfigureAwait(false);

        string authorizeUrl = Str(init, "authorize_url");
        string authorizeId = Str(init, "authorize_id");
        int expiresIn = (int)Num(init, "expires_in", 600);
        if (authorizeUrl.Length == 0)
            throw new InvalidOperationException("DeepSeek 没有返回授权地址，请稍后重试。");
        // 只认平台自己的授权页：带我们去别处就等于把登录交给第三方
        if (!authorizeUrl.StartsWith(PlatformOrigin + "/dsh/authorize", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("平台返回的授权地址不在 deepseek.com 上，已中止。");

        log($"DeepSeek 授权页：{authorizeUrl}（{expiresIn}s 内有效）");

        // ---- 2) 收 code：回环监听 + 应用内拦截，谁先到算谁 ----
        OAuthCallback.Clear();
        using var listener = new Loopback(redirect);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        int budget = Math.Max(30, Math.Min(timeoutSeconds, expiresIn));
        cts.CancelAfter(TimeSpan.FromSeconds(budget));

        bool inApp = false;
        try { inApp = InternalBrowser.TryOpen(authorizeUrl, redirect); } catch { }
        if (!inApp)
        {
            try { Platform.OpenWithShell(authorizeUrl, false); } catch { }
        }

        OAuthCallback.CallbackPayload payload;
        try
        {
            payload = await FirstCallbackAsync(listener, TimeSpan.FromSeconds(budget), cts.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // CancelAfter 到点只取消了 cts（调用方传进来的 ct 没动）：这是「等太久」，不是「用户取消」。
            // 以前这里把 OperationCanceledException 原样抛出去，界面上就只显示「操作已取消」。
            throw new TimeoutException($"等 DeepSeek 授权超时（{budget} 秒），请重试。");
        }
        finally
        {
            // 不管同意、拒绝、超时还是出错，应用内的授权窗口都要收掉：
            // 以前只在成功路径释放，一次失败登录就会留下一个常驻的 Edge 进程占着端口。
            if (inApp) { try { InternalBrowser.Release(); } catch { } }
        }
        if (payload.Error.Length > 0)
            throw new InvalidOperationException("授权被拒绝：" + payload.Error + " " + payload.ErrorDescription);
        if (payload.Code.Length == 0)
            throw new InvalidOperationException("回调里没有授权码，请重试。");
        if (payload.State.Length > 0 && payload.State != state)
            throw new InvalidOperationException("回调校验不一致（state 对不上），已中止。请重试。");

        // ---- 3) 换 token ----
        var device = LoadDevice();
        var exchanged = await PlatformPostAsync("auth_exchange", new Dictionary<string, object?>
        {
            ["code"] = payload.Code,
            ["code_verifier"] = verifier,
            ["redirect_uri"] = redirect,
            ["device_id"] = device.Id,
            ["device_model"] = device.Model,
            ["os_version"] = device.Os,
        }, null, ct).ConfigureAwait(false);

        string token = Str(exchanged, "token");
        if (token.Length == 0) throw new InvalidOperationException("DeepSeek 没有返回账号 token。");

        lock (_gate)
        {
            _config.DsAccountToken = token;
            _error = "";
            // 换 token 的响应里带了 user，先拿它填名字，省一次请求
            if (exchanged.TryGetValue("user", out var user) && user is JsonElement ue && ue.ValueKind == JsonValueKind.Object)
                ApplyProfile(ue);
            _config.Save();
        }
        log("DeepSeek 账号已登录，正在读取余额…");
        await RefreshAsync(ct).ConfigureAwait(false);
        return token;
    }

    /// <summary>退出登录：先删本地（立刻生效），再尽力通知平台吊销。</summary>
    public async Task SignOutAsync(CancellationToken ct = default)
    {
        string token = Token;
        ClearLocal();
        if (token.Length == 0) return;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, PlatformOrigin + "/auth-api/v0/users/logout");
            req.Headers.TryAddWithoutValidation(AccountTokenHeader, token);
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        }
        catch { /* 远端失败不恢复本地登录态 */ }
    }

    private void ClearLocal()
    {
        lock (_gate)
        {
            _config.DsAccountToken = "";
            _config.DsAccountName = "";
            _config.DsAccountId = "";
            _config.DsAccountAvatar = "";
            _config.DsAccountBalance = "";
            _config.DsAccountBonus = "";
            _profile.Clear();
            _wallets.Clear();
            _balanceNote = "";
            _checkedAt = DateTime.MinValue;
            _config.Save();
        }
    }

    /// <summary>拉资料 + 余额。401/40003 = token 失效，直接清掉本地凭据。</summary>
    public async Task RefreshAsync(CancellationToken ct = default)
    {
        string token = Token;
        if (token.Length == 0) return;
        try
        {
            // 资料接口（/auth-api/v0/users/current）对脚本请求只回 202 + 空正文，
            // 不是 JSON。它只用来补头像之类的面子信息，缺了不起眼；余额全在
            // /api/v0/users/get_user_summary 里。所以它失败绝不能拖累余额
            // —— 之前就是一抛异常把后面的余额请求整个跳过，界面显示「余额读取失败」。
            Dictionary<string, object?>? current = null;
            try { current = await PlatformGetAsync("/auth-api/v0/users/current", token, ct).ConfigureAwait(false); }
            catch (UnauthorizedAccessException) { throw; }
            catch { }

            var summary = await PlatformGetAsync("/api/v0/users/get_user_summary", token, ct).ConfigureAwait(false);
            lock (_gate)
            {
                if (current != null) ApplyProfile(current);
                ApplyWallets(summary);
                _error = "";
                _checkedAt = DateTime.Now;
                _config.Save();
            }
        }
        catch (UnauthorizedAccessException)
        {
            ClearLocal();
            lock (_gate) { _error = "登录已失效，请重新登录。"; }
        }
        catch (Exception ex)
        {
            lock (_gate) { _error = "余额读取失败：" + ex.GetBaseException().Message; }
        }
    }

    /// <summary>账号可用的模型（GET api.deepseek.com/models）。失败返回空列表，调用方回退内置名。</summary>
    public async Task<List<string>> ModelsAsync(CancellationToken ct = default)
    {
        var list = new List<string>();
        string token = Token;
        if (token.Length == 0) return list;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, InferenceOrigin + "/models");
            ApplyAccountHeaders(req, token);
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return list;
            string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                return list;
            foreach (var m in data.EnumerateArray())
            {
                string id = m.ValueKind == JsonValueKind.Object && m.TryGetProperty("id", out var iv)
                    ? iv.GetString() ?? "" : "";
                if (id.Length > 0) list.Add(id);
            }
        }
        catch { }
        return list;
    }

    // ---- 请求 -----------------------------------------------------------------

    /// <summary>
    /// 直连用的 HttpClient（不走系统代理）。
    /// 本机开着代理时，代理偶尔对 platform.deepseek.com 的 CONNECT 回 502，
    /// 用户就会看到「余额读取失败：proxy tunnel … status code 502」这种莫名其妙的错。
    /// 这类错误重试一次直连基本都能过，所以只在这一种情况下才降级。
    /// </summary>
    private static readonly HttpClient Direct = CreateDirect();

    private static HttpClient CreateDirect()
    {
        var handler = new SocketsHttpHandler { UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(10) };
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
    }

    /// <summary>异常链里出现代理 / 隧道字样，就认为是代理抽风（不是接口本身拒绝）。</summary>
    private static bool IsProxyTrouble(Exception ex)
    {
        for (Exception? e = ex; e != null; e = e.InnerException)
        {
            string m = e.Message;
            if (m.Contains("proxy", StringComparison.OrdinalIgnoreCase) ||
                m.Contains("tunnel", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>先按系统代理发；只有代理隧道失败时才用直连重发一次。</summary>
    private async Task<HttpResponseMessage> SendPlatformAsync(Func<HttpRequestMessage> build, CancellationToken ct)
    {
        try
        {
            var req = build();
            try { return await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false); }
            finally { req.Dispose(); }
        }
        catch (Exception ex) when (IsProxyTrouble(ex))
        {
            var req = build();
            try { return await Direct.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false); }
            finally { req.Dispose(); }
        }
    }

    private async Task<Dictionary<string, object?>> PlatformPostAsync(string method,
        Dictionary<string, object?> body, string? token, CancellationToken ct)
    {
        string json = JsonSerializer.Serialize(body);
        using var resp = await SendPlatformAsync(() =>
        {
            var req = new HttpRequestMessage(HttpMethod.Post, PlatformOrigin + "/auth-api/v0/dsh/" + method)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
            ApplyClientHeaders(req);
            ApplyBrowserHeaders(req, PlatformOrigin + "/");
            if (token is { Length: > 0 }) req.Headers.TryAddWithoutValidation(AccountTokenHeader, token);
            return req;
        }, ct).ConfigureAwait(false);
        return await ReadEnvelopeAsync(resp, method, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 浏览器上下文头。平台的 WAF 只认「像浏览器发出来的」请求：
    /// 缺 origin/referer/UA 时 /auth-api/… 直接回 Cloudflare 的 HTML 挑战页（HTTP 403，
    /// 正文不是 JSON），表现成「余额读取失败：返回的不是 JSON」。
    /// </summary>
    private static void ApplyBrowserHeaders(HttpRequestMessage req, string referer)
    {
        req.Headers.TryAddWithoutValidation("accept", "application/json, text/plain, */*");
        req.Headers.TryAddWithoutValidation("accept-language", "zh-CN,zh;q=0.9,en;q=0.8");
        req.Headers.TryAddWithoutValidation("origin", PlatformOrigin);
        req.Headers.TryAddWithoutValidation("referer", referer);
        req.Headers.TryAddWithoutValidation("user-agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) " +
            "Chrome/131.0.0.0 Safari/537.36 deepsleep/1.0");
    }

    private async Task<Dictionary<string, object?>> PlatformGetAsync(string path, string token, CancellationToken ct)
    {
        using var resp = await SendPlatformAsync(() =>
        {
            var req = new HttpRequestMessage(HttpMethod.Get, PlatformOrigin + path);
            ApplyClientHeaders(req);
            // 余额 / 资料页的 referer 用真实页面地址，别让 WAF 觉得是脚本在直连
            ApplyBrowserHeaders(req, PlatformOrigin + (path.Contains("user_summary") ? "/usage" : "/"));
            req.Headers.TryAddWithoutValidation(AccountTokenHeader, token);
            return req;
        }, ct).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.Unauthorized) throw new UnauthorizedAccessException(path);
        return await ReadEnvelopeAsync(resp, path, ct).ConfigureAwait(false);
    }

    /// <summary>平台统一的信封：{code:0,data:{biz_code:0,biz_data:{…}}}。code 40003 也算登录失效。</summary>
    private static async Task<Dictionary<string, object?>> ReadEnvelopeAsync(HttpResponseMessage resp,
        string what, CancellationToken ct)
    {
        string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (body.Length > 65536) body = body[..65536];
        JsonDocument doc;
        try { doc = JsonDocument.Parse(body); }
        catch { throw new InvalidOperationException($"{what} 返回的不是 JSON（HTTP {(int)resp.StatusCode}）"); }

        using (doc)
        {
            var root = doc.RootElement;
            int code = (int)NumEl(root, "code", -1);
            if (code == 40003) throw new UnauthorizedAccessException(what);
            if (!resp.IsSuccessStatusCode && code != 0)
                throw new InvalidOperationException($"{what} 失败：HTTP {(int)resp.StatusCode} {Clip(body, 180)}");
            if (code != 0)
                throw new InvalidOperationException($"{what} 失败：code {code} {Clip(StrEl(root, "msg"), 120)}");

            var result = new Dictionary<string, object?>();
            if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
            {
                int bizCode = (int)NumEl(data, "biz_code", 0);
                if (bizCode != 0)
                    throw new InvalidOperationException($"{what} 业务失败：{bizCode} {Clip(StrEl(data, "biz_msg"), 120)}");
                if (data.TryGetProperty("biz_data", out var biz) && biz.ValueKind == JsonValueKind.Object)
                {
                    foreach (var p in biz.EnumerateObject())
                        result[p.Name] = p.Value.Clone();
                }
            }
            return result;
        }
    }

    private static void ApplyClientHeaders(HttpRequestMessage req)
    {
        // harness 的桌面端就是这么报身份的：平台按这五个头区分 web / 桌面，缺了也不至于 401，
        // 但补上更接近官方客户端，少一层「异常调用」的风险。
        req.Headers.TryAddWithoutValidation("x-client-platform", "desktop-win");
        req.Headers.TryAddWithoutValidation("x-client-version", "0.2.0");
        req.Headers.TryAddWithoutValidation("x-client-locale", "zh_CN");
        req.Headers.TryAddWithoutValidation("x-client-timezone-offset", "28800");
        req.Headers.TryAddWithoutValidation("x-client-bundle-id", "");
    }

    /// <summary>推理请求的账号鉴权头（ApiClient 用）。</summary>
    public static void ApplyAccountHeaders(HttpRequestMessage req, string token)
    {
        req.Headers.TryAddWithoutValidation(AccountTokenHeader, token);
        req.Headers.TryAddWithoutValidation("x-client-platform", "desktop-win");
        req.Headers.TryAddWithoutValidation("x-client-version", "0.2.0");
    }

    // ---- 解析 -----------------------------------------------------------------

    /// <summary>把 biz_data 字典转成 JsonElement 再走同一套解析（字典的值本身就是 JsonElement）。</summary>
    private static JsonElement ToElement(Dictionary<string, object?> data)
        => JsonSerializer.SerializeToElement(data);

    private void ApplyProfile(Dictionary<string, object?> user)
        => ApplyProfile(ToElement(user));

    private void ApplyWallets(Dictionary<string, object?> summary)
        => ApplyWallets(ToElement(summary));

    private void ApplyProfile(JsonElement user)
    {
        string uid = StrEl(user, "id");
        if (uid.Length == 0)
        {
            // 有的接口把资料放在 id_profile 下
            if (user.TryGetProperty("id_profile", out var ip) && ip.ValueKind == JsonValueKind.Object)
                uid = StrEl(ip, "id");
        }
        string name = StrEl(user, "name");
        if (name.Length == 0) name = StrEl(user, "display_name");
        string email = StrEl(user, "email");
        string phone = StrEl(user, "phone");
        string avatar = "";

        if (user.TryGetProperty("id_profile", out var profile) && profile.ValueKind == JsonValueKind.Object)
        {
            if (name.Length == 0) name = StrEl(profile, "name");
            if (email.Length == 0) email = StrEl(profile, "email");
            if (phone.Length == 0) phone = StrEl(profile, "phone");
            avatar = StrEl(profile, "picture");
        }
        if (avatar.Length == 0) avatar = StrEl(user, "avatar_url");

        if (uid.Length > 0) _config.DsAccountId = uid;
        if (avatar.Length > 0) _config.DsAccountAvatar = avatar;
        string label = name.Length > 0 ? name : (email.Length > 0 ? email : (phone.Length > 0 ? Mask(phone) : ""));
        if (label.Length > 0) _config.DsAccountName = label;
    }

    private void ApplyWallets(JsonElement summary)
    {
        decimal normal = 0, bonus = 0;
        string currency = "CNY";
        bool any = false;
        _wallets.Clear();

        void Take(string key, bool isBonus)
        {
            if (!summary.TryGetProperty(key, out var arr) || arr.ValueKind != JsonValueKind.Array) return;
            foreach (var w in arr.EnumerateArray())
            {
                if (w.ValueKind != JsonValueKind.Object) continue;
                string cur = StrEl(w, "currency");
                if (cur.Length == 0) cur = StrEl(w, "currency_code");
                string bal = StrEl(w, "balance");
                if (bal.Length == 0) bal = StrEl(w, "amount");
                if (bal.Length == 0) continue;
                if (!decimal.TryParse(bal, System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out decimal amount)) amount = 0;
                if (cur.Length > 0) currency = cur;
                if (isBonus) bonus += amount; else normal += amount;
                any = true;
                _wallets.Add(new { currency = cur, balance = bal, bonus = isBonus });
            }
        }

        Take("normal_wallets", false);
        Take("bonus_wallets", true);

        if (!any)
        {
            _balanceNote = "平台没有返回钱包字段（可能未开通充值，或接口结构变了）。";
            return;
        }
        _config.DsAccountBalance = $"{currency} {normal:0.##}";
        _config.DsAccountBonus = bonus > 0 ? $"{currency} {bonus:0.##}" : "";
        _balanceNote = bonus > 0
            ? "「余额」是充值金额，「赠送」是活动 / 免费额度 —— 赠送部分按平台规则优先抵扣。"
            : "余额按平台钱包显示，单位与官网一致。";
    }

    private static string Mask(string phone)
        => phone.Length >= 7 ? phone[..3] + "****" + phone[^2..] : phone;

    private static string Str(Dictionary<string, object?> d, string key)
        => d.TryGetValue(key, out var v) && v is JsonElement e && e.ValueKind == JsonValueKind.String
            ? e.GetString() ?? "" : "";

    private static double Num(Dictionary<string, object?> d, string key, double fallback)
        => d.TryGetValue(key, out var v) && v is JsonElement e && e.ValueKind == JsonValueKind.Number
            ? e.GetDouble() : fallback;

    private static string StrEl(JsonElement el, string key)
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(key, out var v) &&
           v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static double NumEl(JsonElement el, string key, double fallback)
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(key, out var v) &&
           v.ValueKind == JsonValueKind.Number ? v.GetDouble() : fallback;

    private static string Clip(string s, int max)
        => s.Length <= max ? s : s[..max] + "…";

    // ---- 本地状态：设备标识（auth_exchange 要它登记登录设备）------------------

    private sealed record Device(string Id, string Model, string Os);

    private Device LoadDevice()
    {
        string path = Path.Combine(_dir, "dsaccount.json");
        try
        {
            if (File.Exists(path))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                var root = doc.RootElement;
                string id = StrEl(root, "deviceId");
                if (id.Length > 0)
                    return new Device(id, DeviceModel(), OsVersion());
            }
        }
        catch { }
        var fresh = new Device(Guid.NewGuid().ToString(), DeviceModel(), OsVersion());
        try
        {
            Directory.CreateDirectory(_dir);
            File.WriteAllText(path, JsonSerializer.Serialize(new
            {
                deviceId = fresh.Id,
                deviceModel = fresh.Model,
                os = fresh.Os,
                createdAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            }, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        }
        catch { }
        return fresh;
    }

    private static string DeviceModel() => $"Windows-{Environment.OSVersion.Version.Major}-{Environment.MachineName}";
    private static string OsVersion() => Environment.OSVersion.VersionString;

    // ---- 回环接收 -------------------------------------------------------------

    private static async Task<OAuthCallback.CallbackPayload> FirstCallbackAsync(Loopback loop,
        TimeSpan timeout, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<OAuthCallback.CallbackPayload>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Task.Run(async () =>
        {
            try { tcs.TrySetResult(await loop.NextAsync(ct).ConfigureAwait(false)); } catch { }
        }, ct);
        _ = Task.Run(async () =>
        {
            try { tcs.TrySetResult(await OAuthCallback.NextAsync(timeout, ct).ConfigureAwait(false)); } catch { }
        }, ct);
        using (ct.Register(() => tcs.TrySetCanceled()))
        {
            // 这里不再自己判超时：ct 已经由调用方的 CancelAfter 控制，谁取消、为什么取消
            // 只有调用方分得清（它知道外层 token 有没有动）。统一抛 OperationCanceledException 上去。
            return await tcs.Task.ConfigureAwait(false);
        }
    }

    private sealed class Loopback : IDisposable
    {
        private readonly HttpListener _listener;

        /// <summary>回调路径（/oauth/callback）。HttpListener 只认到端口，路径要自己判。</summary>
        private readonly string _path;

        public Loopback(string redirect)
        {
            var uri = new Uri(redirect);
            _path = uri.AbsolutePath;
            _listener = new HttpListener();
            // HttpListener 的前缀必须以 / 结尾，直接塞 /oauth/callback 会抛
            // ArgumentException「Only Uri prefixes ending in '/' are allowed」——
            // 之前登录就是死在这一步（授权页打开了，本地监听起不来）。
            // 所以只注册到根，回调路径在 NextAsync 里比对。
            _listener.Prefixes.Add($"{uri.Scheme}://{uri.Host}:{uri.Port}/");
            _listener.Start();
        }

        public async Task<OAuthCallback.CallbackPayload> NextAsync(CancellationToken ct)
        {
            // 浏览器会顺手请求 /favicon.ico，那种请求不能当成回调（否则拿到一堆空 code）
            while (true)
            {
                var ctx = await _listener.GetContextAsync().WaitAsync(ct).ConfigureAwait(false);
                string path = ctx.Request.Url?.AbsolutePath ?? "";
                if (!string.Equals(path.TrimEnd('/'), _path.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        ctx.Response.StatusCode = 404;
                        ctx.Response.Close();
                    }
                    catch { }
                    continue;
                }
                var qs = ctx.Request.QueryString;
                var payload = new OAuthCallback.CallbackPayload
                {
                    Code = qs["code"] ?? "",
                    State = qs["state"] ?? "",
                    Error = qs["error"] ?? "",
                    ErrorDescription = qs["error_description"] ?? "",
                };
                byte[] buf = Encoding.UTF8.GetBytes(OAuthCallback.SuccessHtml);
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "text/html; charset=utf-8";
                try
                {
                    ctx.Response.ContentLength64 = buf.Length;
                    await ctx.Response.OutputStream.WriteAsync(buf, ct).ConfigureAwait(false);
                }
                catch { }
                finally { try { ctx.Response.Close(); } catch { } }
                return payload;
            }
        }

        public void Dispose()
        {
            try { _listener.Stop(); } catch { }
            try { _listener.Close(); } catch { }
        }
    }

    private static int FreePort()
    {
        var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private static string Base64Url(byte[] raw)
        => Convert.ToBase64String(raw).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
