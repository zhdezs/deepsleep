using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace TrollWrangler.Core;

using TrollWrangler;

public sealed partial class Kernel
{
    private CancellationTokenSource? _localAiTestCts;

    /// <summary>把配置里的本机 AI 列表推给两个 Agent（设置改动后调用）。</summary>
    private void SyncLocalAgents()
    {
        _agent.LocalAgents = _config.LocalAgents;
        _clusterAgent.LocalAgents = _config.LocalAgents;
    }

    private List<object> LocalAiJson() => _config.LocalAgents.Select((c, i) => (object)new
    {
        id = string.IsNullOrWhiteSpace(c.Id) ? "la" + i : c.Id,
        name = c.Name,
        command = c.Command,
        args = c.Args,
        workDir = c.WorkDir,
        timeoutSec = c.TimeoutSec,
        useShell = c.UseShell,
        enabled = c.Enabled,
        hint = c.Hint,
    }).ToList();

    private void EmitLocalAi() => Emit(new { ev = "localAi", list = LocalAiJson() });

    /// <summary>列出本机 AI 程序 + 预设 + 可扫描到的 Agent 软件配置摘要。</summary>
    private void LocalAiList()
    {
        EmitLocalAi();
        var presets = LocalAiBridge.Presets.Select(p => (object)new
        {
            name = p.Name, command = p.Command, args = p.Args, hint = p.Hint,
        }).ToList();
        Emit(new { ev = "localAiPresets", list = presets });
        EmitScannedAgents();
    }

    private void EmitScannedAgents()
    {
        var scanned = LocalAgentImporter.Scan().Select(c => (object)new
        {
            id = c.Id,
            name = c.Name,
            baseUrl = c.BaseUrl,
            model = c.Model,
            format = c.Format,
            source = c.Source,
            hint = c.Hint,
            hasKey = c.ApiKey.Length > 0,
            keyTail = c.ApiKey.Length > 4 ? c.ApiKey[^4..] : "",
        }).ToList();
        Emit(new { ev = "agentConfigScan", list = scanned });
    }

    private void LocalAiAdd(JsonElement a)
    {
        string name = (GetStr(a, "name") ?? "").Trim();
        string cmd = (GetStr(a, "command") ?? "").Trim();
        if (name.Length == 0 || cmd.Length == 0)
        {
            Toast("本机 AI 至少要填「名称」和「可执行程序」。", "error");
            return;
        }
        var cfg = new LocalAgentCfg
        {
            Id = "la" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Name = name,
            Command = cmd,
            Args = string.IsNullOrWhiteSpace(GetStr(a, "args")) ? "{prompt}" : GetStr(a, "args")!,
            WorkDir = GetStr(a, "workDir") ?? "",
            Hint = GetStr(a, "hint") ?? "",
            UseShell = GetBool(a, "useShell"),
            Enabled = true,
        };
        if (a.TryGetProperty("timeoutSec", out var ts) && ts.ValueKind == JsonValueKind.Number && ts.TryGetInt32(out int t))
            cfg.TimeoutSec = Math.Clamp(t, 5, 1800);
        _config.LocalAgents.Add(cfg);
        _config.Save();
        SyncLocalAgents();
        EmitLocalAi();
        Toast($"已添加本机 AI「{name}」。", "info");
    }

    private void LocalAiRemove(JsonElement a)
    {
        string id = GetStr(a, "aid") ?? "";
        var cfg = _config.LocalAgents.FirstOrDefault(c =>
            string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(c.Name, id, StringComparison.Ordinal));
        if (cfg == null) return;
        _config.LocalAgents.Remove(cfg);
        _config.Save();
        SyncLocalAgents();
        EmitLocalAi();
        Toast($"已移除「{cfg.Name}」。", "info");
    }

    private void LocalAiToggle(JsonElement a)
    {
        string id = GetStr(a, "aid") ?? "";
        bool on = GetBool(a, "enabled");
        var cfg = _config.LocalAgents.FirstOrDefault(c =>
            string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase));
        if (cfg == null) return;
        cfg.Enabled = on;
        _config.Save();
        SyncLocalAgents();
        EmitLocalAi();
    }

    private async Task LocalAiTestAsync(JsonElement a)
    {
        string id = GetStr(a, "aid") ?? "";
        var cfg = _config.LocalAgents.FirstOrDefault(c =>
            string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(c.Name, id, StringComparison.Ordinal));
        if (cfg == null) { Toast("没找到这个本机 AI。", "error"); return; }
        _localAiTestCts?.Cancel();
        _localAiTestCts = new CancellationTokenSource();
        Toast($"正在测试「{cfg.Name}」…", "info");
        var (ok, reply, err) = await LocalAiBridge.TestAsync(cfg, _localAiTestCts.Token).ConfigureAwait(false);
        Emit(new { ev = "localAiTest", id = cfg.Id, ok, reply = ok ? reply : "", error = err });
        Toast(ok ? $"「{cfg.Name}」可用：{Trim(reply)}" : $"「{cfg.Name}」测试失败：{err}", ok ? "info" : "error");
    }

    private static string Trim(string reply, string? err = null)
    {
        reply = (reply ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
        return reply.Length > 40 ? reply[..40] + "…" : reply;
    }

    /// <summary>把扫到的某个 Agent 软件 API 配置导入到 deepseek 的主模型槽。</summary>
    private void AgentConfigImport(JsonElement a)
    {
        string id = GetStr(a, "aid") ?? "";
        var found = LocalAgentImporter.Scan().FirstOrDefault(c => c.Id == id);
        if (found == null) { Toast("没扫到这个软件的配置（可能已卸载或路径变了）。", "error"); return; }

        _config.ApiUrl = found.BaseUrl;
        _config.ApiKey = found.ApiKey;
        _config.ApiModel = found.Model;
        _config.ApiFormat = found.Format;
        // 记一份档案，方便以后切回来
        _config.ApiProfiles[found.BaseUrl] = new AppConfig.ApiProfile
        {
            ApiKey = found.ApiKey,
            ApiModel = found.Model,
            ApiFormat = found.Format,
            Label = found.Name,
            Updated = DateTime.Now.ToString("yyyy-MM-dd HH:mm"),
        };
        _config.Save();
        _engine.ApplyConfig(EffectiveCfg);
        _agent.ApplyConfig(EffectiveCfg);
        _clusterAgent.ApplyConfig(EffectiveCfg);
        EmitSettings();
        Emit(new { ev = "toast", text = $"已导入「{found.Name}」的 API 配置（{found.Format} · {found.Model}）。", kind = "info" });
    }
}
