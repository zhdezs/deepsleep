using System;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace TrollWrangler.Core;

public sealed partial class Kernel
{
    private static DoubaoGateway? _doubaoGw;
    private static DoubaoGateway Gateway => _doubaoGw ??= new DoubaoGateway();

    private object DoubaoGatewayJson()
    {
        (bool loggedIn, string raw) = AuthCache;
        return new
        {
            installed = DoubaoGateway.Installed,
            running = Gateway.Running,
            loggedIn,
            port = Gateway.Port,
            url = Gateway.Url,
            model = Gateway.Model,
            models = Gateway.Models.Take(80).ToArray(),
            modelCount = Gateway.Models.Count,
            status = raw,
            enabled = _config.DoubaoGateway.Enabled,
        };
    }

    // 登录状态查一次缓存住，避免每次设置刷新都 spawn 进程
    private static (bool loggedIn, string raw) AuthCache = (false, "");
    private static DateTime AuthCacheAt = DateTime.MinValue;

    private async Task RefreshDoubaoAuthAsync(bool force = false)
    {
        if (!force && (DateTime.Now - AuthCacheAt).TotalMinutes < 2 && AuthCache.raw.Length > 0) return;
        AuthCache = await DoubaoGateway.AuthStatusAsync(System.Threading.CancellationToken.None).ConfigureAwait(false);
        AuthCacheAt = DateTime.Now;
    }

    private void EmitDoubaoGateway()
    {
        Emit(new { ev = "doubaoGateway", data = DoubaoGatewayJson() });
    }

    /// <summary>启动时静默拉起网关（不弹 toast，失败不影响主流程）。</summary>
    private static void GatewayStartSilent(DoubaoGatewayCfg cfg)
    {
        try { Gateway.Start(cfg.Port, cfg.Model, cfg.TimeoutSec, out _); }
        catch { }
    }

    private async Task DoubaoGatewayStatusAsync()
    {
        await RefreshDoubaoAuthAsync().ConfigureAwait(false);
        EmitDoubaoGateway();
    }

    private async Task DoubaoGatewayStartAsync(JsonElement a)
    {
        int port = GetInt(a, "port", 8788);
        string model = GetStr(a, "model") ?? _config.DoubaoGateway.Model;
        int timeout = GetInt(a, "timeoutSec", 180);
        bool ok = Gateway.Start(port, model, timeout, out string err);
        if (ok)
        {
            _config.DoubaoGateway.Enabled = true;
            _config.DoubaoGateway.Port = port;
            _config.DoubaoGateway.Model = model ?? "";
            _config.DoubaoGateway.TimeoutSec = timeout;
            _config.Save();
            Toast($"豆包网关已启动：{Gateway.Url}", "info");
        }
        else Toast("豆包网关启动失败：" + err, "error");
        await Task.Delay(400).ConfigureAwait(false);
        await RefreshDoubaoAuthAsync().ConfigureAwait(false);
        EmitDoubaoGateway();
    }

    private void DoubaoGatewayStop()
    {
        Gateway.Stop();
        _config.DoubaoGateway.Enabled = false;
        _config.Save();
        Toast("豆包网关已停止。", "info");
        EmitDoubaoGateway();
    }

    private async Task DoubaoGatewayLoginAsync()
    {
        if (!DoubaoGateway.Installed) { Toast("豆包 CLI 没装，先装 @bytedance/doubao-cli", "error"); return; }
        Toast("正在生成豆包登录二维码，请看弹出的浏览器/终端…", "info");
        // doubao login --qr=png 会打印临时二维码路径；这里用默认 qr，走终端/浏览器展示
        await Task.Run(async () =>
        {
            try
            {
                // 用进程把 login 拉起来，输出通过 toast 提示用户去看窗口
                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = "/c doubao login && echo LOGIN_DONE",
                    UseShellExecute = false,
                    CreateNoWindow = false,
                };
                using var p = System.Diagnostics.Process.Start(psi);
                if (p != null) await p.WaitForExitAsync().ConfigureAwait(false);
                await RefreshDoubaoAuthAsync(true).ConfigureAwait(false);
                EmitDoubaoGateway();
                Toast("豆包登录流程已结束，请检查登录状态。", "info");
            }
            catch (Exception ex) { Toast("启动登录失败：" + ex.Message, "error"); }
        }).ConfigureAwait(false);
    }

    /// <summary>一键把主 API 指向本地豆包网关（填个占位 Key，协议 openai）。</summary>
    private void DoubaoGatewayUse(JsonElement a)
    {
        if (!Gateway.Running) { Toast("豆包网关还没启动，先点「启动网关」。", "error"); return; }
        string model = GetStr(a, "model") ?? "";
        _config.ApiUrl = Gateway.Url;
        _config.ApiKey = "local";
        _config.ApiFormat = "openai";
        if (!string.IsNullOrWhiteSpace(model)) _config.ApiModel = model.Trim();
        _config.ApiProfiles[Gateway.Url] = new AppConfig.ApiProfile
        {
            ApiKey = "local",
            ApiModel = _config.ApiModel,
            ApiFormat = "openai",
            Label = "豆包网关（本机 CLI）",
            Updated = DateTime.Now.ToString("yyyy-MM-dd HH:mm"),
        };
        _config.Save();
        _engine.ApplyConfig(EffectiveCfg);
        _agent.ApplyConfig(EffectiveCfg);
        _clusterAgent.ApplyConfig(EffectiveCfg);
        EmitSettings();
        Toast($"已把主 API 指向豆包网关：{Gateway.Url}", "info");
    }

    private async Task DoubaoGatewayModelsAsync()
    {
        if (!DoubaoGateway.Installed) { Toast("豆包 CLI 没装，先装 @bytedance/doubao-cli", "error"); return; }
        Toast("正在从豆包拉取模型列表…", "info");
        var models = await DoubaoGateway.FetchModelsAsync(System.Threading.CancellationToken.None).ConfigureAwait(false);
        Emit(new { ev = "doubaoGatewayModels", list = models.ToArray() });
        Toast(models.Count > 0 ? $"拉到 {models.Count} 个豆包模型。" : "没拉到模型，请先确认豆包 CLI 已登录（doubao login）。", "info");
        EmitDoubaoGateway();
    }
}
