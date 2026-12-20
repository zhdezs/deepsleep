using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace TrollWrangler.Core;

/// <summary>
/// 混合 Agent 的内核命令：列表 / 保存 / 删除 / 选中 / 测通，以及官方网关的账号命令。
///
/// 设计上尽量「薄」：真正生效的转换在 <see cref="AppConfig.WithHybrid"/>，
/// 这里只负责把用户的选择落盘、把状态推给界面。
/// </summary>
public sealed partial class Kernel
{
    private static readonly HttpClient HybridHttp = new() { Timeout = TimeSpan.FromSeconds(90) };

    /// <summary>伪装成浏览器 UA：官方网关与上游都挂在 Cloudflare 后面，默认 .NET UA 会被 1010 拦。</summary>
    internal const string HybridUa =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36";

    // ---- 列表 -----------------------------------------------------------

    private void EmitHybrid()
    {
        Emit(new
        {
            ev = "hybrid",
            agents = HybridListJson(),
            active = _config.ActiveHybrid,
            account = _config.GatewayAccount,
            bound = _config.GatewayToken.Length > 0,
            // 领过匿名令牌也 bound=true，但那是「未登录设备」，界面要区分开
            loggedIn = _config.GatewayLoggedIn,
            // 这次会话里有密码，才能把 Key 加密后同步到云端（没密码就只留本机）
            keySync = _syncPassword.Length > 0,
        });
    }

    private List<object> HybridListJson()
    {
        var list = new List<object>();
        // 内置「默认」已下线（走官方网关要花钱），列表里只放用户自己配的那些。
        foreach (var h in _config.HybridAgents) list.Add(HybridJson(h));
        return list;
    }

    private object HybridJson(HybridAgent h)
    {
        // 内置「默认」不露模型名：用户不需要知道官方后台用哪家模型。
        bool mask = h.BuiltIn || HybridDefaults.IsDefaultId(h.Id);
        return new
        {
            id = h.Id,
            name = h.Name,
            apiUrl = h.ApiUrl,
            builtIn = h.BuiltIn,
            format = h.ApiFormat,
            extraBody = h.ExtraBody ?? "",
            // 绑了供应商：地址和 Key 都取自那家的档案，界面上就不必再让人填
            providerUrl = h.ProviderUrl ?? "",
            providerLabel = ProviderLabel(h.ProviderUrl),
            // Key 一律不往界面送明文：设置页只需要知道「有没有」和尾号
            hasKey = h.ApiKey.Length > 0,
            keyTail = h.ApiKey.Length > 4 ? h.ApiKey[^4..] : (h.ApiKey.Length > 0 ? "••••" : ""),
            chatModel = mask ? "" : h.ChatModel,
            visionModel = mask ? "" : h.VisionModel,
            imageModel = mask ? "" : h.ImageModel,
            videoModel = mask ? "" : h.VideoModel,
            audioModel = mask ? "" : h.AudioModel,
            ttsModel = mask ? "" : h.TtsModel,
            videoUnderstandModel = mask ? "" : h.VideoUnderstandModel,
            // Router 就是主模型（chatModel），不再单列；Worker 是独立第二路，内置「默认」也不露模型名
            workerModel = mask ? "" : h.WorkerModel,
            hidden = mask,
            slots = h.SlotCount,
            advCount = h.AdvCount,
            adv = AdvJson(h),
            configured = h.Configured,
            updated = h.Updated,
            active = string.Equals(h.Id, _config.ActiveHybrid, StringComparison.OrdinalIgnoreCase),
        };
    }

    /// <summary>供应商档案的显示名：优先标签，其次域名。</summary>
    private string ProviderLabel(string? url)
    {
        url = (url ?? "").Trim();
        if (url.Length == 0) return "";
        if (_config.ApiProfiles.TryGetValue(url, out var p) && p != null && !string.IsNullOrWhiteSpace(p.Label))
            return p.Label;
        try { return new Uri(url).Host; } catch { return url; }
    }

    // ---- 增删改 ---------------------------------------------------------

    /// <summary>六个槽位各自的「高级选项」。Key 同样只送「有没有 + 尾号」。</summary>
    private static object AdvJson(HybridAgent h) => new Dictionary<string, object>
    {
        ["chatModel"] = SlotAdvJson(h.ChatAdv),
        ["visionModel"] = SlotAdvJson(h.VisionAdv),
        ["imageModel"] = SlotAdvJson(h.ImageAdv),
        ["videoModel"] = SlotAdvJson(h.VideoAdv),
        ["audioModel"] = SlotAdvJson(h.AudioAdv),
        ["ttsModel"] = SlotAdvJson(h.TtsAdv),
        ["videoUnderstandModel"] = SlotAdvJson(h.VideoUnderstandAdv),
        ["workerModel"] = SlotAdvJson(h.WorkerAdv),
    };

    private static object SlotAdvJson(HybridAgent.HybridSlotApi a)
    {
        string k = (a?.Key ?? "").Trim();
        return new
        {
            url = a?.Url ?? "",
            format = a?.Format ?? "",
            hasKey = k.Length > 0,
            keyTail = k.Length > 4 ? k[^4..] : (k.Length > 0 ? "••••" : ""),
        };
    }

    /// <summary>把槽位高级选项合并进来：地址 / 协议照提交的写，Key 留空 = 不改（跟 Agent 级 Key 一个规矩）。</summary>
    private static void MergeAdv(HybridAgent.HybridSlotApi? from, HybridAgent.HybridSlotApi to)
    {
        if (from == null) return;
        if (from.Clear) { to.Url = ""; to.Key = ""; to.Format = ""; return; }
        to.Url = (from.Url ?? "").Trim();
        to.Format = (from.Format ?? "").Trim();
        string k = (from.Key ?? "").Trim();
        if (k.Length > 0) to.Key = k;
    }

    private void HybridSave(JsonElement a)
    {
        if (!a.TryGetProperty("agent", out var el) || el.ValueKind != JsonValueKind.Object)
        {
            Toast("混合 Agent 保存失败：没有收到配置内容。", "error");
            return;
        }
        var input = AppConfig.ReadHybrid(el);
        if (input == null) { Toast("混合 Agent 保存失败：内容格式不对。", "error"); return; }
        if (input.Name.Trim().Length == 0) input.Name = "未命名混合 Agent";

        bool isNew = input.Id.Trim().Length == 0;
        var target = _config.HybridAgents.FirstOrDefault(h =>
            !isNew && string.Equals(h.Id, input.Id, StringComparison.OrdinalIgnoreCase));

        // Key 留空 = 不改（跟供应商档案一致的约定），否则编辑一次就要重抄一遍
        string key = string.IsNullOrWhiteSpace(input.ApiKey) ? (target?.ApiKey ?? "") : input.ApiKey.Trim();

        if (target == null)
        {
            target = input;
            target.Id = isNew ? Guid.NewGuid().ToString("N")[..12] : input.Id;
            target.BuiltIn = false;
            _config.HybridAgents.Add(target);
        }
        target.Name = input.Name.Trim();
        // 绑了供应商就只记供应商地址：地址和 Key 都从档案里现取，不存第二份（免得两边不一致）
        target.ProviderUrl = (input.ProviderUrl ?? "").Trim();
        target.ApiUrl = target.ProviderUrl.Length > 0 ? "" : input.ApiUrl.Trim();
        target.ApiKey = target.ProviderUrl.Length > 0 ? "" : key;
        target.ApiFormat = string.IsNullOrWhiteSpace(input.ApiFormat) ? "openai" : input.ApiFormat.Trim();
        target.ExtraBody = (input.ExtraBody ?? "").Trim();
        target.ChatModel = input.ChatModel.Trim();
        target.VisionModel = input.VisionModel.Trim();
        target.ImageModel = input.ImageModel.Trim();
        target.VideoModel = input.VideoModel.Trim();
        target.AudioModel = input.AudioModel.Trim();
        target.TtsModel = input.TtsModel.Trim();
        target.VideoUnderstandModel = input.VideoUnderstandModel.Trim();
        // Worker 单独指模型（SuperAgent）；Router 就是主模型，没有独立槽位
        target.WorkerModel = input.WorkerModel.Trim();

        // 槽位级「高级选项」：每个模型都能指向别家，地址 / Key 各自独立
        MergeAdv(input.ChatAdv, target.ChatAdv);
        MergeAdv(input.VisionAdv, target.VisionAdv);
        MergeAdv(input.ImageAdv, target.ImageAdv);
        MergeAdv(input.VideoAdv, target.VideoAdv);
        MergeAdv(input.AudioAdv, target.AudioAdv);
        MergeAdv(input.TtsAdv, target.TtsAdv);
        MergeAdv(input.VideoUnderstandAdv, target.VideoUnderstandAdv);
        MergeAdv(input.WorkerAdv, target.WorkerAdv);
        target.Updated = DateTime.Now.ToString("o");

        // 进了供应商列表：以后在「供应商」下拉里能直接看到这家，切走还能切回来
        // （绑了供应商的档案没有自己的地址，不进列表 —— 它本来就指向别人那一档）
        if (target.ProviderUrl.Length == 0)
            StoreProfile(target.ChatUrl, key, target.ChatModel, target.ApiFormat, "混合 · " + target.Name);

        // 刚建好就默认选中它 —— 用户点「保存」的意图就是「我要用它」
        if (isNew || string.IsNullOrWhiteSpace(_config.ActiveHybrid)) _config.ActiveHybrid = target.Id;

        _config.Save();
        ApplyHybrid();
        Toast(isNew ? $"已添加混合 Agent「{target.Name}」（{target.SlotCount}/7 个槽位）。"
                    : $"混合 Agent「{target.Name}」已更新（{target.SlotCount}/7 个槽位）。", "info");
        EmitHybrid();
        EmitSettings();
    }

    private void HybridDelete(string id)
    {
        if (HybridDefaults.IsDefaultId(id))
        {
            Toast("内置「默认」Agent 不能删除，只能不使用。", "warn");
            return;
        }
        var h = _config.HybridAgents.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));
        if (h == null) return;
        _config.HybridAgents.Remove(h);
        if (string.Equals(_config.ActiveHybrid, id, StringComparison.OrdinalIgnoreCase))
            _config.ActiveHybrid = _config.HybridAgents.FirstOrDefault()?.Id ?? "";
        _config.Save();
        ApplyHybrid();
        Toast($"已删除混合 Agent「{h.Name}」。", "info");
        EmitHybrid();
        EmitSettings();
    }

    private void HybridSelect(string id)
    {
        id = (id ?? "").Trim();
        if (id.Length > 0 && _config.HybridById(id) == null)
        {
            Toast("找不到这个混合 Agent（可能已被删除）。", "error");
            return;
        }
        // 内置「默认」还没绑定账号时也能选，但第一次请求会被网关要求登录
        _config.ActiveHybrid = id;
        _config.Save();
        ApplyHybrid();
        var h = _config.ActiveHybridAgent;
        // 选了内置「默认」但还没令牌：先去领一个匿名设备令牌，否则第一条请求就会被网关挡在门外
        if (h is { BuiltIn: true }) EnsureGatewayToken();
        if (h == null) Toast("已退出混合 Agent，回到单模型模式。", "info");
        else if (h.BuiltIn || HybridDefaults.IsDefaultId(h.Id))
            Toast("已切换到「默认」：无需配置，直接开始对话。", "info");
        else Toast($"已切换到混合 Agent「{h.Name}」：主模型 {h.ChatModel}，画图 {h.ImageModel}，听音/看视频 {h.AudioModel}。", "info");
        EmitHybrid();
        EmitSettings();
        EmitStatus(0);
        EmitStatus(2);
    }

    /// <summary>把当前选择重新灌进三个执行体（Engine / Router / Cluster）。</summary>
    private void ApplyHybrid()
    {
        _engine.ApplyConfig(EffectiveCfg);
        _agent.ApplyConfig(EffectiveCfg);
        _clusterAgent.ApplyConfig(EffectiveCfg);
        _agent.MultimodalMain = EffectiveCfg.MultimodalMain;
        _clusterAgent.MultimodalMain = EffectiveCfg.MultimodalMain;
        // 语音生成（TTS）是混合 Agent 的第 7 个槽位：换了档案就得重新灌，
        // 否则切过去之后还在用上一份档案的音色和接口。
        SyncVoice();
    }

    // ---- 测通 -----------------------------------------------------------

    private async Task HybridTestAsync(JsonElement a)
    {
        string id = AgentIdOf(a);
        if (id.Length == 0) id = _config.ActiveHybrid;
        var h = _config.HybridById(id);
        if (h == null) { Toast("先选一个混合 Agent 再测。", "warn"); return; }
        // 绑了供应商 → 换成那家的地址和 Key 再测，不然测的是「空地址」
        h = _config.ResolveHybrid(h);
        if (h == null) { Toast("找不到这个混合 Agent（可能刚被删掉），刷新一下再试。", "warn"); return; }
        if (h.ProviderUrl.Length > 0 && h.ApiKey.Length == 0)
        {
            Toast("这个档案绑定的供应商还没有 Key —— 去「模型」页把它填好再测。", "warn");
            return;
        }
        bool deep = GetBool(a, "deep");
        // 内置「默认」不露模型名：测试结果里只写「默认」
        bool mask = h.BuiltIn || HybridDefaults.IsDefaultId(h.Id);
        string Show(string m) => mask ? "默认" : m;

        var items = new List<object>();
        // 主模型 / 看图（同一个端点，一次 ping 就能判断地址、Key、协议三件事）
        // 槽位可能指向别家：测通也按各自的地址和 Key 来，不然「通了」是假的
        var main = await PingChatAsync(h.UrlOf(h.ChatAdv, HybridAgent.TailChatOf), h.KeyOf(h.ChatAdv), h.ChatModel).ConfigureAwait(false);
        items.Add(new { slot = "主模型", model = Show(h.ChatModel), ok = main.ok, ms = main.ms, note = main.note });

        if (!string.IsNullOrWhiteSpace(h.VisionModel) &&
            !string.Equals(h.VisionModel, h.ChatModel, StringComparison.OrdinalIgnoreCase))
        {
            var v = await PingChatAsync(h.UrlOf(h.VisionAdv, HybridAgent.TailChatOf), h.KeyOf(h.VisionAdv), h.VisionModel).ConfigureAwait(false);
            items.Add(new { slot = "图片识别", model = Show(h.VisionModel), ok = v.ok, ms = v.ms, note = v.note });
        }
        // Router 就是主模型，上面「主模型」那条已经测过；这里只测独立第二路 Worker
        if (!string.IsNullOrWhiteSpace(h.WorkerModel))
        {
            var wk = await PingChatAsync(h.UrlOf(h.WorkerAdv, HybridAgent.TailChatOf), h.KeyOf(h.WorkerAdv), h.WorkerModel).ConfigureAwait(false);
            items.Add(new { slot = "Worker", model = Show(h.WorkerModel), ok = wk.ok, ms = wk.ms, note = wk.note });
        }
        if (!string.IsNullOrWhiteSpace(h.AudioModel))
        {
            var au = await PingChatAsync(h.UrlOf(h.AudioAdv, HybridAgent.TailChatOf), h.KeyOf(h.AudioAdv), h.AudioModel).ConfigureAwait(false);
            items.Add(new { slot = "音频识别", model = Show(h.AudioModel), ok = au.ok, ms = au.ms, note = au.note });
        }
        if (deep && !string.IsNullOrWhiteSpace(h.ImageModel))
        {
            var im = await PingImageAsync(h.UrlOf(h.ImageAdv, HybridAgent.TailImageOf), h.KeyOf(h.ImageAdv), h.ImageModel).ConfigureAwait(false);
            items.Add(new { slot = "图片生成", model = Show(h.ImageModel), ok = im.ok, ms = im.ms, note = im.note });
        }

        Emit(new { ev = "hybridTest", id = h.Id, name = h.Name, items });
        int okCount = items.Count(x => (bool)x.GetType().GetProperty("ok")!.GetValue(x)!);
        Toast($"{h.Name}：{okCount}/{items.Count} 项通过。", okCount == items.Count ? "info" : "warn");
    }

    private static async Task<(bool ok, long ms, string note)> PingChatAsync(string url, string key, string model)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var body = JsonSerializer.Serialize(new
            {
                model,
                messages = new[] { new { role = "user", content = "ping" } },
                max_tokens = 8,
            });
            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
            req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + key);
            req.Headers.TryAddWithoutValidation("User-Agent", HybridUa);
            using var resp = await HybridHttp.SendAsync(req).ConfigureAwait(false);
            string text = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
            sw.Stop();
            if (resp.IsSuccessStatusCode) return (true, sw.ElapsedMilliseconds, "通");
            return (false, sw.ElapsedMilliseconds, $"HTTP {(int)resp.StatusCode}：{Short(text)}");
        }
        catch (Exception ex)
        {
            sw.Stop();
            return (false, sw.ElapsedMilliseconds, ex.GetBaseException().Message);
        }
    }

    private static async Task<(bool ok, long ms, string note)> PingImageAsync(string url, string key, string model)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var body = JsonSerializer.Serialize(new { model, prompt = "a red dot", n = 1, size = "1024x1024" });
            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
            req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + key);
            req.Headers.TryAddWithoutValidation("User-Agent", HybridUa);
            using var resp = await HybridHttp.SendAsync(req).ConfigureAwait(false);
            string text = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
            sw.Stop();
            if (resp.IsSuccessStatusCode)
            {
                bool hasImg = text.Contains("b64_json") || text.Contains("\"url\"");
                return (hasImg, sw.ElapsedMilliseconds, hasImg ? "通" : "返回里没有图片字段");
            }
            return (false, sw.ElapsedMilliseconds, $"HTTP {(int)resp.StatusCode}：{Short(text)}");
        }
        catch (Exception ex)
        {
            sw.Stop();
            return (false, sw.ElapsedMilliseconds, ex.GetBaseException().Message);
        }
    }

    private static string Short(string s)
    {
        s = (s ?? "").Replace('\n', ' ').Replace('\r', ' ').Trim();
        return s.Length <= 120 ? s : s[..120] + "…";
    }

    // ---- 官方网关账号（邮箱验证码）--------------------------------------

    /// <summary>网关根地址（不含 /v1 之后的接口尾巴）：/ai 前缀由 nginx 反代剥掉。</summary>
    private static string GatewayRoot => HybridDefaults.GatewayRootUrl;

    private void GatewaySendCode(string email)
    {
        email = (email ?? "").Trim();
        if (!email.Contains('@') || email.Length < 5) { Toast("邮箱格式不对。", "warn"); return; }
        _ = Task.Run(async () =>
        {
            try
            {
                var (ok, body) = await GatewayPostAsync("/auth/send-code", new { email }).ConfigureAwait(false);
                if (ok)
                {
                    using var doc = JsonDocument.Parse(body);
                    int ttl = doc.RootElement.TryGetProperty("ttl", out var t) && t.TryGetInt32(out int tv) ? tv : 600;
                    Emit(new { ev = "gatewayCode", email, sent = true, ttl });
                    Toast($"验证码已发到 {email}，{ttl / 60} 分钟内有效。", "info");
                }
                else
                {
                    string msg = ErrMsg(body, "发送失败");
                    Emit(new { ev = "gatewayCode", email, sent = false, message = msg });
                    Toast("验证码发送失败：" + msg, "error");
                }
            }
            catch (Exception ex) { Toast("验证码发送失败：" + ex.GetBaseException().Message, "error"); }
        });
    }

    private void GatewayVerify(string email, string code)
    {
        email = (email ?? "").Trim();
        code = (code ?? "").Trim();
        if (code.Length < 4) { Toast("请输入收到的验证码。", "warn"); return; }
        _ = Task.Run(async () =>
        {
            try
            {
                // 设备号跟匿名额度共用：同一台机器登录前后算同一个设备，避免「登录了额度反而重置」
                string device = DeviceKey();
                var (ok, body) = await GatewayPostAsync("/auth/verify", new { email, code, device }).ConfigureAwait(false);
                if (!ok) { Toast("登录失败：" + ErrMsg(body, "验证码不对或已过期"), "error"); return; }
                using var doc = JsonDocument.Parse(body);
                var r = doc.RootElement;
                string token = r.TryGetProperty("token", out var tk) ? tk.GetString() ?? "" : "";
                string account = r.TryGetProperty("account", out var ac) ? ac.GetString() ?? email : email;
                bool hasPwd = r.TryGetProperty("hasPassword", out var hp) && hp.ValueKind == JsonValueKind.True;
                if (token.Length == 0) { Toast("登录失败：服务器没返回令牌。", "error"); return; }
                _config.GatewayToken = token;
                _config.GatewayAccount = account;
                _config.GatewayLoggedIn = true;
                _config.Save();
                ApplyHybrid();
                Emit(new { ev = "gatewayAuth", loggedIn = true, account, hasPassword = hasPwd });
                EmitHybrid();
                EmitSettings();
                Toast($"已登录 {account}，额度按账号计算。", "info");
                // 登录成功就看看云端有没有这个账号的设置（全新安装才自动恢复，已配置的只提示）
                AutoSyncOnLogin();
            }
            catch (Exception ex) { Toast("登录失败：" + ex.GetBaseException().Message, "error"); }
        });
    }

    /// <summary>邮箱 + 密码登录（第一次用验证码，之后就可以免验证码）。</summary>
    private void GatewayPasswordLogin(string email, string password)
    {
        email = (email ?? "").Trim();
        password ??= "";
        if (email.Length == 0) { Toast("先填邮箱。", "warn"); return; }
        if (password.Length == 0) { Toast("先填密码。", "warn"); return; }

        _ = Task.Run(async () =>
        {
            try
            {
                var (ok, body) = await GatewayPostAsync("/auth/password", new { email, password }).ConfigureAwait(false);
                if (!ok) { Toast("登录失败：" + ErrMsg(body, "邮箱或密码不对"), "error"); return; }

                using var doc = JsonDocument.Parse(body);
                var r = doc.RootElement;
                string token = r.TryGetProperty("token", out var tk) ? tk.GetString() ?? "" : "";
                string account = r.TryGetProperty("account", out var ac) ? ac.GetString() ?? email : email;
                if (token.Length == 0) { Toast("登录失败：服务器没返回令牌。", "error"); return; }

                _config.GatewayToken = token;
                _config.GatewayAccount = account;
                _config.GatewayLoggedIn = true;
                _syncPassword = password;   // 只留在内存：派生同步密钥用，不写盘
                _config.Save();
                ApplyHybrid();
                Emit(new { ev = "gatewayAuth", loggedIn = true, account, hasPassword = true });
                EmitHybrid();
                EmitSettings();
                Toast($"已登录 {account}，额度按账号计算。", "info");
                AutoSyncOnLogin();
            }
            catch (Exception ex) { Toast("登录失败：" + ex.GetBaseException().Message, "error"); }
        });
    }

    /// <summary>设置或修改密码（要已登录）。已经有密码的必须带旧密码。</summary>
    private void GatewaySetPassword(string password, string oldPassword)
    {
        password ??= "";
        if (password.Length < 8) { Toast("密码至少 8 位。", "warn"); return; }

        _ = Task.Run(async () =>
        {
            try
            {
                var (ok, body) = await GatewayPostAsync("/account/password", new { password, oldPassword = oldPassword ?? "" }).ConfigureAwait(false);
                if (!ok) { Toast("设置密码失败：" + ErrMsg(body, "稍后再试"), "error"); return; }
                _syncPassword = password;
                Emit(new { ev = "gatewayPassword", ok = true, hasPassword = true });
                Toast("密码已设置。密钥会用这把密码派生的密钥加密后同步到云端。", "info");
                ScheduleSyncPush();   // 有密码了，立刻把加密的 Key 传一份上去
            }
            catch (Exception ex) { Toast("设置密码失败：" + ex.GetBaseException().Message, "error"); }
        });
    }

    private void GatewayLogout()
    {
        _config.GatewayToken = "";
        _config.GatewayAccount = "";
        _config.GatewayLoggedIn = false;
        _config.Save();
        ApplyHybrid();
        Emit(new { ev = "gatewayAuth", loggedIn = false, account = "" });
        EmitHybrid();
        EmitSettings();
        Toast("已退出登录，回到未登录额度（5 条会话 × 每会话 10 条）。", "info");
    }

    private void GatewayUsage()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                var (ok, body) = await GatewayGetAsync("/auth/me").ConfigureAwait(false);
                if (!ok) { Emit(new { ev = "gatewayUsage", ok = false, message = ErrMsg(body, "取额度失败") }); return; }
                using var doc = JsonDocument.Parse(body);
                Emit(new { ev = "gatewayUsage", ok = true, usage = doc.RootElement.Clone() });
            }
            catch (Exception ex) { Emit(new { ev = "gatewayUsage", ok = false, message = ex.GetBaseException().Message }); }
        });
    }

    private bool _gatewayTokenBusy;

    /// <summary>补领匿名令牌（幂等：已经有令牌 / 正在领就直接返回）。</summary>
    private void EnsureGatewayToken()
    {
        if (_config.GatewayToken.Length > 0 || _gatewayTokenBusy) return;
        _gatewayTokenBusy = true;
        _ = Task.Run(async () =>
        {
            try
            {
                await GatewayEnsureTokenAsync().ConfigureAwait(false);
                EmitHybrid();
            }
            finally { _gatewayTokenBusy = false; }
        });
    }

    /// <summary>未登录也要有身份：匿名设备令牌（额度 5 会话 × 10 条就挂在这个令牌上）。</summary>
    private async Task<string> GatewayEnsureTokenAsync()
    {
        if (_config.GatewayToken.Length > 0) return _config.GatewayToken;
        try
        {
            var (ok, body) = await GatewayPostAsync("/auth/device", new { device = DeviceKey() }).ConfigureAwait(false);
            if (!ok) return "";
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("token", out var tk)) return "";
            string token = tk.GetString() ?? "";
            if (token.Length == 0) return "";
            _config.GatewayToken = token;
            if (doc.RootElement.TryGetProperty("account", out var ac)) _config.GatewayAccount = ac.GetString() ?? "";
            _config.Save();
            return token;
        }
        catch { return ""; }
    }

    /// <summary>设备指纹：只在本机算，不上传可识别信息（机器名/用户名的哈希）。</summary>
    private static string DeviceKey()
    {
        try
        {
            string raw = Environment.MachineName + "|" + Environment.UserName + "|deepsleep";
            var bytes = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(raw));
            return Convert.ToHexString(bytes)[..24].ToLowerInvariant();
        }
        catch { return "unknown-device"; }
    }

    private async Task<(bool ok, string body)> GatewayPostAsync(string path, object payload)
    {
        try
        {
            string token = _config.GatewayToken;
            using var req = new HttpRequestMessage(HttpMethod.Post, GatewayRoot + path)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
            };
            req.Headers.TryAddWithoutValidation("User-Agent", HybridUa);
            if (token.Length > 0) req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
            using var resp = await HybridHttp.SendAsync(req).ConfigureAwait(false);
            string text = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
            return (resp.IsSuccessStatusCode, text);
        }
        catch (Exception ex) { return (false, ex.GetBaseException().Message); }
    }

    private async Task<(bool ok, string body)> GatewayGetAsync(string path)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, GatewayRoot + path);
            req.Headers.TryAddWithoutValidation("User-Agent", HybridUa);
            if (_config.GatewayToken.Length > 0)
                req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + _config.GatewayToken);
            using var resp = await HybridHttp.SendAsync(req).ConfigureAwait(false);
            string text = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
            return (resp.IsSuccessStatusCode, text);
        }
        catch (Exception ex) { return (false, ex.GetBaseException().Message); }
    }

    private static string ErrMsg(string body, string fallback)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String)
                return m.GetString() ?? fallback;
            if (doc.RootElement.TryGetProperty("error", out var e))
            {
                if (e.ValueKind == JsonValueKind.String) return e.GetString() ?? fallback;
                if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty("message", out var em))
                    return em.GetString() ?? fallback;
            }
        }
        catch { }
        return body.Length > 0 && body.Length < 160 ? body : fallback;
    }
}
