using System;
using System.Net.Http;
using System.Text;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace TrollWrangler.Core;

/// <summary>
/// 同账号设置同步。
///
/// 解决的问题很具体：换一台电脑装 deepsleep，登录同一个账号，
/// 模型、供应商 Key、混合 Agent、主题语言这些不用重配一遍。
///
/// 规则只有三条，刻意做得很笨 —— 同步功能最怕「猜用户想要什么」，一猜就覆盖掉人家的配置：
///   1. 只有「登录账号」才同步（匿名设备令牌每台机器都不一样，同步没有意义）；
///   2. 登录后如果本机是全新安装（没填过任何 Key、没有混合 Agent），才自动拉云端；
///      本机已经有配置就不动它，顶多提示一句「云端有备份」；
///   3. 改完设置自动上传，但去抖 2.5 秒 —— 改个主题会连续触发好几次保存，
///      合并成一次 PUT，别把网关刷成一片无用请求。
///
/// 想强制覆盖任何一边，界面上有「从云端恢复」和「上传到云端」两个按钮。
/// </summary>
public sealed partial class Kernel
{
    /// <summary>自动上传是否已经排队（1 = 排着），用 Interlocked 操作。</summary>
    private int _syncPushQueued;

    /// <summary>正在把云端设置应用到本地：这期间的 settingsSave 不能再反推回去，否则会自己覆盖自己。</summary>
    private bool _syncApplying;

    /// <summary>
    /// 这次会话里用户输过的账号密码，只用来派生「同步密钥」。
    /// 它只活在内存里：不写配置、不上传、退出登录就丢。
    /// </summary>
    private string _syncPassword = "";

    // ---------------------------------------------------------------- 对外 ----

    /// <summary>手动「从云端恢复」：无条件用云端覆盖本机。</summary>
    private void SyncPull()
    {
        _ = Task.Run(async () =>
        {
            if (!SyncReady(true)) return;
            try
            {
                var (ok, msg) = await SyncPullAsync().ConfigureAwait(false);
                if (ok) Toast("已从云端恢复设置。", "info");
                else Toast("恢复失败：" + msg, "error");
            }
            catch (Exception ex) { Toast("恢复失败：" + ex.GetBaseException().Message, "error"); }
        });
    }

    /// <summary>手动「上传到云端」：无条件用本机覆盖云端。</summary>
    private void SyncPush()
    {
        _ = Task.Run(async () =>
        {
            if (!SyncReady(true)) return;
            try
            {
                var (ok, msg) = await SyncPushAsync().ConfigureAwait(false);
                if (ok) Toast("设置已上传到云端。", "info");
                else Toast("上传失败：" + msg, "error");
            }
            catch (Exception ex) { Toast("上传失败：" + ex.GetBaseException().Message, "error"); }
        });
    }

    // ---------------------------------------------------------------- 自动 ----

    /// <summary>登录成功后、以及启动时（已登录）各调一次。</summary>
    private void AutoSyncOnLogin()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                if (!_config.GatewayLoggedIn || _config.GatewayToken.Length == 0) return;
                var (ok, body) = await GatewayGetAsync("/account/settings").ConfigureAwait(false);
                if (!ok) return;

                using var doc = JsonDocument.Parse(body);
                var r = doc.RootElement;
                if (!r.TryGetProperty("exists", out var ex) || ex.ValueKind != JsonValueKind.True)
                {
                    // 云端还没东西：把本机这份传上去，算是第一次备份
                    if (!LooksFreshInstall()) await SyncPushAsync().ConfigureAwait(false);
                    return;
                }

                string at = r.TryGetProperty("updatedAt", out var u) ? u.GetString() ?? "" : "";

                // 本机已经有配置，就不擅自覆盖 —— 只在界面上告诉用户云端还有一份
                if (!LooksFreshInstall())
                {
                    SetSyncState(true, at, "云端有这个账号的设置，需要的话点「从云端恢复」");
                    return;
                }

                string json = r.TryGetProperty("settings", out var s) ? s.GetRawText() : "";
                var (applied, msg) = ApplyRemote(json, at);
                if (applied) Toast("已按账号恢复云端设置。", "info");
                else SetSyncState(false, "", msg);
            }
            catch { /* 同步失败不能影响登录本身 */ }
        });
    }

    /// <summary>设置保存后调用：去抖后自动上传。</summary>
    private void ScheduleSyncPush()
    {
        if (_syncApplying) return;
        if (!_config.GatewayLoggedIn || _config.GatewayToken.Length == 0) return;
        if (Interlocked.Exchange(ref _syncPushQueued, 1) == 1) return;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(2500).ConfigureAwait(false);
                await SyncPushAsync().ConfigureAwait(false);
            }
            catch { }
            finally { Interlocked.Exchange(ref _syncPushQueued, 0); }
        });
    }

    // ---------------------------------------------------------------- 实现 ----

    /// <summary>同步前置条件；interactive = 用户手动点的，失败要能看到提示。</summary>
    private bool SyncReady(bool interactive)
    {
        if (_config.GatewayLoggedIn && _config.GatewayToken.Length > 0) return true;
        if (interactive) Toast("设置同步要先用邮箱登录账号。", "warn");
        return false;
    }

    private async Task<(bool ok, string message)> SyncPullAsync()
    {
        var (ok, body) = await GatewayGetAsync("/account/settings").ConfigureAwait(false);
        if (!ok) return (false, ErrMsg(body, "取云端设置失败"));

        using var doc = JsonDocument.Parse(body);
        var r = doc.RootElement;
        if (!r.TryGetProperty("exists", out var ex) || ex.ValueKind != JsonValueKind.True)
            return (false, "云端还没有这个账号的设置");

        string at = r.TryGetProperty("updatedAt", out var u) ? u.GetString() ?? "" : "";
        string json = r.TryGetProperty("settings", out var s) ? s.GetRawText() : "";
        return ApplyRemote(json, at);
    }

    private async Task<(bool ok, string message)> SyncPushAsync()
    {
        if (!SyncReady(false)) return (false, "未登录");

        string payload = BuildSyncPayload();
        var (ok, body) = await GatewayPutAsync("/account/settings", payload).ConfigureAwait(false);
        if (!ok)
        {
            string msg = ErrMsg(body, "上传失败");
            SetSyncState(false, "", msg);
            return (false, msg);
        }

        string at = "";
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("updatedAt", out var u)) at = u.GetString() ?? "";
        }
        catch { }

        _config.SyncAt = at;
        _config.Save();
        SetSyncState(true, at, "已同步");
        return (true, at);
    }

    /// <summary>
    /// 拼出要上传的设置。
    ///
    /// 密钥这一段单独加密：用账号密码派生的密钥（PBKDF2 + 每次随密文上传的公开盐）做 AES-256-GCM。
    /// 服务器拿到的只有密文和盐 —— 它没有密码，也就解不开里面的 API Key。
    /// 没输过密码（验证码登录）时上传不了这一段，Key 就只在本地，界面会说明原因。
    /// </summary>
    private string BuildSyncPayload()
    {
        var node = JsonNode.Parse(_config.ToSyncJson()) as JsonObject ?? new JsonObject();
        if (_syncPassword.Length == 0) return node.ToJsonString();

        byte[] salt = EnsureSyncSalt();
        byte[] key = SecretBox.DeriveSyncKey(_syncPassword, salt);
        node["sealedKeys"] = SecretBox.SealWithKey(key, _config.ExtractSecretsJson());
        node["SyncSalt"] = Convert.ToBase64String(salt);
        return node.ToJsonString();
    }

    private byte[] EnsureSyncSalt()
    {
        if (_config.SyncSalt.Length > 0)
        {
            try
            {
                byte[] old = Convert.FromBase64String(_config.SyncSalt);
                if (old.Length >= 16) return old;
            }
            catch { }
        }
        byte[] salt = RandomNumberGenerator.GetBytes(16);
        _config.SyncSalt = Convert.ToBase64String(salt);
        _config.Save();
        return salt;
    }

    /// <summary>把云端那份加密 Key 解开并覆盖到配置上。解不开（没密码 / 密码不对）返回 false。</summary>
    private bool TryApplySealedKeys(JsonElement root, AppConfig cfg)
    {
        if (!root.TryGetProperty("sealedKeys", out var sk) || sk.ValueKind != JsonValueKind.String) return false;
        string saltB64 = root.TryGetProperty("SyncSalt", out var ss) && ss.ValueKind == JsonValueKind.String
            ? ss.GetString() ?? "" : "";
        if (_syncPassword.Length == 0 || saltB64.Length == 0) return false;

        try
        {
            byte[] salt = Convert.FromBase64String(saltB64);
            byte[] key = SecretBox.DeriveSyncKey(_syncPassword, salt);
            if (!SecretBox.TryOpenWithKey(key, sk.GetString() ?? "", out var secrets)) return false;

            var sec = AppConfig.LoadFromJson(secrets, _dataDir);
            sec.CarrySecretsTo(cfg);
            cfg.SyncSalt = saltB64;   // 以后推送用同一把盐，另一台才能解
            return true;
        }
        catch { return false; }
    }

    /// <summary>把云端 JSON 应用到本机配置。返回 (是否成功, 说明)。</summary>
    private (bool ok, string message) ApplyRemote(string json, string at)
    {
        if (json.Length == 0) return (false, "云端设置是空的");

        string token = _config.GatewayToken;
        string account = _config.GatewayAccount;

        var cfg = AppConfig.LoadFromJson(json, _dataDir);

        // 令牌和设备身份属于这台机器，云端那份里虽然已经剔掉了，这里再兜一次底
        cfg.GatewayToken = token;
        cfg.GatewayAccount = account;
        cfg.GatewayLoggedIn = true;
        cfg.SyncAt = at;

        // 云端那份里没有明文 Key（同步前就删干净了），所以密钥先以本机为准补回去，
        // 不然「从云端恢复」会把本机已经填好的 Key 清空。
        _config.CarrySecretsTo(cfg);

        // 云端还带了一段「用密码派生的密钥加密过」的 Key：能解开就用它的，
        // 新电脑第一次登录就是靠这一步把 Key 带过来的。
        bool keysFromCloud = false;
        try
        {
            using var sd = JsonDocument.Parse(json);
            keysFromCloud = TryApplySealedKeys(sd.RootElement, cfg);
        }
        catch { }

        cfg.Save();

        // 替换期间要挡住自动上传，否则应用完立刻把刚拉下来的东西又推回去（看着无害，其实会把
        // 另一台机器刚改的内容覆盖掉）
        _syncApplying = true;
        try
        {
            _config = cfg;
            // DeepSeekAccount 拿的是 _config 的**引用**，不是拷贝。换了实例却不通知它，
            // 账号那边下一次「刷新余额 / 登录 / 退登」就会把自己旧的整份配置 Save 回磁盘，
            // 把刚同步下来的设置悄悄冲掉（用户看到的是「同步了，过一会儿又变回老样子」）。
            _ds?.Rebind(_config);
            ApplyHybrid();
            EmitSettings();
            EmitHybrid();
        }
        finally { _syncApplying = false; }

        SetSyncState(true, at, keysFromCloud
            ? "云端设置与加密 Key 已恢复"
            : "云端设置已恢复（Key 没同步下来：那是用密码加密的，请用密码登录）");
        return (true, "ok");
    }

    /// <summary>本机是不是「刚装好、什么都没配」——只有这种状态才允许自动用云端覆盖。</summary>
    private bool LooksFreshInstall()
    {
        var c = _config;
        return string.IsNullOrWhiteSpace(c.ApiKey)
            && string.IsNullOrWhiteSpace(c.ImageApiKey)
            && string.IsNullOrWhiteSpace(c.VisionApiKey)
            && c.HybridAgents.Count == 0
            && c.ActiveHybrid.Trim().Length == 0;
    }

    private void SetSyncState(bool ok, string at, string message)
    {

        Emit(new { ev = "syncState", ok, at, message, account = _config.GatewayAccount });
    }

    /// <summary>PUT 原始 JSON：配置本身已经是 JSON 文本，不能再被序列化一次（会变成一个带引号的字符串）。</summary>
    private async Task<(bool ok, string body)> GatewayPutAsync(string path, string json)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Put, GatewayRoot + path)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
            req.Headers.TryAddWithoutValidation("User-Agent", HybridUa);
            if (_config.GatewayToken.Length > 0)
                req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + _config.GatewayToken);
            req.Headers.TryAddWithoutValidation("X-DeepSleep-Device", DeviceKey());
            using var resp = await HybridHttp.SendAsync(req).ConfigureAwait(false);
            return (resp.IsSuccessStatusCode, await resp.Content.ReadAsStringAsync().ConfigureAwait(false));
        }
        catch (Exception ex) { return (false, ex.GetBaseException().Message); }
    }
}
