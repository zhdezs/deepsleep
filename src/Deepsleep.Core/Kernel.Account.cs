using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using TrollWrangler;

namespace TrollWrangler.Core;

/// <summary>
/// DeepSeek 官方账号（platform.deepseek.com）的那一页：登录 / 余额 / 切作主模型。
///
/// 和「官方网关账号」（Kernel.Hybrid 里那套邮箱登录）不是一个东西：
///   · 官方网关 = DeepSleep 自己的服务，登录换的是网关令牌，额度按 DeepSleep 账号算；
///   · 这里 = 用户自己的 DeepSeek 账号，授权后拿的是平台 token，推理直接吃官网余额 / 赠送额度。
/// 两者可以同时存在，互不覆盖。
/// </summary>
public sealed partial class Kernel
{
    /// <summary>把账号状态推给界面（设置页的卡片和顶栏都用它）。</summary>
    private void EmitDsAccount()
        => Emit(new { ev = "dsAccount", account = _ds?.StateJson() });

    /// <summary>登录：开浏览器授权 → 换 token → 刷资料和余额。</summary>
    private async Task DsLoginAsync()
    {
        if (_ds == null) return;
        Emit(new { ev = "dsLogin", phase = "waiting" });
        Toast("已打开 DeepSeek 授权页 —— 登录并点「同意」后会自动回来。", "info");
        try
        {
            await _ds.SignInAsync(300, DsLog).ConfigureAwait(false);
            // 主模型是空的 / 本来就用账号：登录完直接切过去，用户点一次就能聊。
            // 已经有别家的 Key 就不动，避免把人家正在用的供应商换掉。
            bool takeOver = _config.ApiKey.Trim().Length == 0 || ApiClient.IsDshKey(_config.ApiKey);
            if (takeOver) await ApplyDsMainAsync().ConfigureAwait(false);
            EmitDsAccount();
            EmitSettings();
            string who = _config.DsAccountName.Length > 0 ? _config.DsAccountName : "DeepSeek 账号";
            Toast(takeOver
                ? $"已登录 {who}，主模型改用账号额度。"
                : $"已登录 {who}（额度已同步，当前主模型没动）。", "info");
        }
        catch (Exception ex)
        {
            Emit(new { ev = "dsLogin", ok = false, error = ex.Message });
            Toast("DeepSeek 登录失败：" + Clip(ex.Message, 140), "error");
        }
    }

    private async Task DsLogoutAsync()
    {
        if (_ds == null) return;
        try
        {
            await _ds.SignOutAsync().ConfigureAwait(false);
            // 主模型正指着账号：退登后它必然 401，顺手退回「没配 Key」的提示态，
            // 让用户知道要换供应商，而不是对着一条「鉴权失败」猜。
            if (ApiClient.IsDshKey(_config.ApiKey)) _config.ApiKey = "";
            // 语音 / 识别是登录时一起指到账号上的（Key 是 dsh: 哨兵）。token 已经没了，
            // 留着这两个哨兵只会让每次朗读都报「DeepSeek 账号没有登录」—— 一并收回，
            // 界面就会回到「还没配语音，登录账号即可自动接上」的正常引导。
            if (ApiClient.IsDshKey(_config.TtsApiKey)) _config.TtsApiKey = "";
            if (ApiClient.IsDshKey(_config.AsrApiKey)) _config.AsrApiKey = "";
            _config.Save();
            ApplyAllConfigs();
            EmitDsAccount();
            EmitSettings();
            Toast("已退出 DeepSeek 账号。", "info");
        }
        catch (Exception ex) { Toast("退出失败：" + Clip(ex.Message, 120), "error"); }
    }

    /// <summary>把这个账号设成主模型（地址 / 协议 / 哨兵 Key / 模型名 一起改）。</summary>
    private async Task DsUseMainAsync()
    {
        if (_ds == null) return;
        if (!_ds.SignedIn) { Toast("先登录 DeepSeek 账号。", "warn"); return; }
        try
        {
            await ApplyDsMainAsync().ConfigureAwait(false);
            EmitDsAccount();
            EmitSettings();
            Toast($"主模型已切到 DeepSeek 账号额度（{_config.ApiModel}）。", "info");
        }
        catch (Exception ex) { Toast("切换失败：" + Clip(ex.Message, 120), "error"); }
    }

    private async Task ApplyDsMainAsync()
    {
        // 内置「默认」Agent 有它自己的供应商（网关）：留着它就等于把这里设的账号晾在一边，
        // 所以切账号时先退出它。用户自己配的混合 Agent 不动 —— 那是他明确选过的组合，
        // 只在界面上提示一句，让「用账号跑主模型」这件事的边界清楚。
        bool wasBuiltIn = HybridDefaults.IsDefaultId(_config.ActiveHybrid)
                          || _config.ActiveHybridAgent is { BuiltIn: true };
        var models = await _ds!.ModelsAsync().ConfigureAwait(false);
        string model = PickDsModel(models, _config.ApiModel);
        _config.ApiKey = ApiClient.DshKey;
        _config.ApiUrl = DeepSeekAccountMessagesUrl;
        _config.ApiFormat = "anthropic";
        if (model.Length > 0) _config.ApiModel = model;
        ApplyDsToolkit();
        if (wasBuiltIn) _config.ActiveHybrid = "";
        _config.Save();
        ApplyAllConfigs();
        EmitHybrid();
        if (!wasBuiltIn && _config.ActiveHybridAgent is { } other)
            Toast($"当前在用混合 Agent「{other.Name}」，它仍按自己的供应商跑；要直接吃账号额度，先退出混合 Agent。", "warn");
        InternalBrowser.Log?.Invoke($"DeepSeek 账号已设为主模型 · {model} · 可用模型 {(models.Count == 0 ? "（列表为空，用内置名）" : string.Join(",", models))}");
    }

    /// <summary>
    /// 登录账号之后，把「全家桶」里其余几条也指过去 —— 一次登录，五种能力都吃同一份额度：
    ///   语音识别 /tools/asr、语音生成 /tools/tts、搜索 /tools/search、抓取 /tools/fetch。
    ///
    /// 只有图片生成不是 DeepSeek 的：它没有文生图，继续用智谱 CogView（地址和模型都不动，
    /// 内置免费 Key 也就还能用）。特意不清 <c>ImageApiUrl</c> —— 用户自己填过的别家画图接口要保住。
    /// </summary>
    private void ApplyDsToolkit()
    {
        _config.AsrApiUrl = "https://api.deepseek.com/v1/tools/asr";
        _config.AsrApiKey = ApiClient.DshKey;
        _config.TtsApiUrl = "https://api.deepseek.com/v1/tools/tts";
        _config.TtsApiKey = ApiClient.DshKey;
        // 配过音色就别改（用户可能挑了 tide 男声）
        if (string.IsNullOrWhiteSpace(_config.TtsModel)) _config.TtsModel = "stella";

        // 图：DeepSeek 没有文生图，按用户的要求明确钉在 CogView。
        // 原来配的是别家（火山方舟 doubao / 别的兼容接口）就整个换过来：
        // 别家的 Key 拿去打智谱只会 401，所以一并清空，改由内置免费 Key 接手（地址是智谱才生效）。
        bool wasZhipu = (_config.ImageApiUrl ?? "").Contains("bigmodel.cn", StringComparison.OrdinalIgnoreCase);
        if (!wasZhipu)
        {
            if (!string.IsNullOrWhiteSpace(_config.ImageApiUrl))
            {
                _config.ImageApiKey = "";
                InternalBrowser.Log?.Invoke($"画图从 {(string.IsNullOrWhiteSpace(_config.ImageApiUrl) ? "未配置" : _config.ImageApiUrl)} 切到 CogView；原来的画图 Key 已清空，改用内置免费 Key。");
            }
            _config.ImageApiUrl = "https://open.bigmodel.cn/api/paas/v4/images/generations";
            _config.ImageModel = "cogview-3-flash";
        }
        else if (string.IsNullOrWhiteSpace(_config.ImageModel))
        {
            _config.ImageModel = "cogview-3-flash";
        }

        // 注意这里**不动** UseFreeKey：内置免费 Key 只在「目标是智谱、且自己没填 Key」时才生效
        // （FreeKey.Applies 会同时看地址），所以对话走 DeepSeek、画图走 CogView 两条互不干扰。
        // 之前把总开关关掉，画图会因为没有 Key 直接不可用 —— 那不是用户要的「图片仍归 CogView」。
    }

    /// <summary>登录流程的诊断日志：走 InternalBrowser 那一份（和 OAuth 一致），没挂日志就静默。</summary>
    private static void DsLog(string m)
    {
        try { InternalBrowser.Log?.Invoke(m); } catch { }
    }

    private const string DeepSeekAccountMessagesUrl = "https://api.deepseek.com/anthropic/v1/messages";

    /// <summary>改完主模型配置后统一灌给三个执行体（Engine / Router / Cluster）。</summary>
    private void ApplyAllConfigs()
    {
        _engine.ApplyConfig(EffectiveCfg);
        _agent.ApplyConfig(EffectiveCfg);
        _clusterAgent.ApplyConfig(EffectiveCfg);
        _agent.MultimodalMain = EffectiveCfg.MultimodalMain;
        _clusterAgent.MultimodalMain = EffectiveCfg.MultimodalMain;
        // 语音引擎跟着一起换（TTS 地址 / 静音 / 自动朗读都在这份配置里）
        SyncVoice();
    }

    /// <summary>
    /// 从账号可用模型里挑一个当默认。优先 flash（便宜、免费额度最经用），
    /// 其次保留用户原来的选择，最后才用列表第一个。
    /// </summary>
    private static string PickDsModel(List<string> models, string current)
    {
        if (models.Count == 0) return current.Trim().Length > 0 ? current : "deepseek-v4-flash";
        string exact = models.FirstOrDefault(m => m.Equals("deepseek-flash", StringComparison.OrdinalIgnoreCase))
                    ?? models.FirstOrDefault(m => m.Contains("flash", StringComparison.OrdinalIgnoreCase))
                    ?? "";
        if (exact.Length > 0) return exact;
        if (current.Trim().Length > 0 && models.Any(m => m.Equals(current.Trim(), StringComparison.OrdinalIgnoreCase)))
            return current.Trim();
        return models[0];
    }

    /// <summary>一键绑定入口（设置 → 平台 → DeepSeek 账号）走这里，和 oauthBind 共用一套提示。</summary>
    private async Task BindDeepSeekAsync(OAuthFlow.Provider provider)
    {
        Emit(new { ev = "oauthBind", phase = "waiting", provider = provider.Name });
        Toast("已打开 DeepSeek 授权页 —— 登录并点「同意」，回来会自动设好。", "info");
        try
        {
            await _ds!.SignInAsync(300, DsLog).ConfigureAwait(false);
            await ApplyDsMainAsync().ConfigureAwait(false);
            Emit(new
            {
                ev = "oauthBind",
                ok = true,
                provider = provider.Name,
                keyTail = "dsh",
                url = _config.ApiUrl,
                format = _config.ApiFormat,
                model = _config.ApiModel,
            });
            EmitDsAccount();
            EmitSettings();
            Toast($"已绑定 {provider.Name}：直接用账号额度，不用 Key。", "info");
        }
        catch (Exception ex)
        {
            Emit(new { ev = "oauthBind", ok = false, error = ex.Message });
            Toast("绑定失败：" + Clip(ex.Message, 120), "error");
        }
    }
}
