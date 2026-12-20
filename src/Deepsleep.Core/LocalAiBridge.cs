using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace TrollWrangler;

/// <summary>
/// 一台本机 AI 程序的配置：本质就是一条命令行，用 {prompt} 占位符标出"问题塞在哪"。
/// 豆包 CLI / Claude Code / Codex / Gemini CLI / 自己写的脚本，只要能从命令行读问题、
/// 从标准输出吐答案，就都能接进来当"背后的对话者"。
/// </summary>
public sealed class LocalAgentCfg
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>可执行程序（绝对路径，或已在 PATH 里的命令名）。</summary>
    public string Command { get; set; } = "";
    /// <summary>命令行参数，{prompt} 会被替换成完整问题；没写 {prompt} 时问题走标准输入。</summary>
    public string Args { get; set; } = "{prompt}";
    /// <summary>工作目录（空 = 当前目录）。某些 Agent 要在项目目录里跑。</summary>
    public string WorkDir { get; set; } = "";
    public int TimeoutSec { get; set; } = 180;
    /// <summary>true = 走系统 shell（cmd /c），支持管道和 .bat；false = 直接启动进程（更快更安全）。</summary>
    public bool UseShell { get; set; } = false;
    public bool Enabled { get; set; } = true;
    /// <summary>给用户看的备注/预设说明。</summary>
    public string Hint { get; set; } = "";
}

/// <summary>
/// 本机 AI 程序桥接：启动进程 → 把问题喂进去 → 收标准输出当回答。
/// 无状态、每次调用起一个进程，所以多个会话并行调用互不干扰。
/// </summary>
public static class LocalAiBridge
{
    public static readonly (string Name, string Command, string Args, string Hint)[] Presets =
    {
        ("豆包 CLI", "doubao", "chat --prompt \"{prompt}\"", "火山引擎豆包命令行工具；按你本机实际子命令调整"),
        ("Claude Code", "claude", "-p \"{prompt}\"", "Anthropic Claude Code 的一次性问答模式"),
        ("Codex CLI", "codex", "exec --skip-git-repo-check \"{prompt}\"", "OpenAI Codex CLI 的一次性执行模式"),
        ("Gemini CLI", "gemini", "-p \"{prompt}\"", "Google Gemini CLI 的一次性问答模式"),
        ("自定义脚本", "", "\"{prompt}\"", "任何从命令行读问题、从标准输出打印答案的程序"),
    };

    /// <summary>把参数串按空格切开，照顾双引号里的空格；{prompt} 用引号包住时整体当一个参数。</summary>
    private static List<string> SplitArgs(string s)
    {
        var result = new List<string>();
        var cur = new StringBuilder();
        bool quote = false;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c == '"') { quote = !quote; continue; }
            if (char.IsWhiteSpace(c) && !quote)
            {
                if (cur.Length > 0) { result.Add(cur.ToString()); cur.Clear(); }
            }
            else cur.Append(c);
        }
        if (cur.Length > 0) result.Add(cur.ToString());
        return result;
    }

    /// <summary>问一次。返回 (成功?, 回答文本, 错误说明)。</summary>
    public static async Task<(bool ok, string reply, string err)> AskAsync(
        LocalAgentCfg cfg, string prompt, CancellationToken ct)
    {
        if (cfg == null || string.IsNullOrWhiteSpace(cfg.Command))
            return (false, "", "没配可执行程序路径。去设置 → 本机 AI 里填 exe 路径或命令名。");
        if (string.IsNullOrWhiteSpace(prompt)) return (false, "", "问题是空的。");

        try
        {
            var psi = new ProcessStartInfo();
            string cmd = Environment.ExpandEnvironmentVariables(cfg.Command.Trim());
            string work = string.IsNullOrWhiteSpace(cfg.WorkDir) ? Directory.GetCurrentDirectory()
                                                                 : Environment.ExpandEnvironmentVariables(cfg.WorkDir);
            if (!Directory.Exists(work)) work = Directory.GetCurrentDirectory();
            psi.WorkingDirectory = work;
            psi.UseShellExecute = false;
            psi.RedirectStandardInput = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.CreateNoWindow = true;
            psi.StandardOutputEncoding = Encoding.UTF8;
            psi.StandardErrorEncoding = Encoding.UTF8;

            bool hasPlaceholder = (cfg.Args ?? "").Contains("{prompt}", StringComparison.Ordinal);
            string argsTemplate = (cfg.Args ?? "").Replace("{prompt}", "").Trim();

            if (cfg.UseShell)
            {
                // Windows 用 cmd /c，类 Unix 用 /bin/sh -c，整条当字符串传（支持管道）
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                {
                    psi.FileName = "cmd.exe";
                    string full = hasPlaceholder
                        ? (cfg.Args ?? "").Replace("{prompt}", QuoteForCmd(prompt))
                        : (cfg.Args ?? "");
                    psi.ArgumentList.Add("/d"); psi.ArgumentList.Add("/c"); psi.ArgumentList.Add(full);
                }
                else
                {
                    psi.FileName = "/bin/sh";
                    string full = hasPlaceholder
                        ? (cfg.Args ?? "").Replace("{prompt}", QuoteForSh(prompt))
                        : (cfg.Args ?? "");
                    psi.ArgumentList.Add("-c"); psi.ArgumentList.Add(full);
                }
            }
            else
            {
                psi.FileName = cmd;
                // 直接按原始 Args 分词，再把恰好等于 {prompt} 的那一个 token 换成真问题。
                // 这样问题始终是一个完整参数（含空格也不拆），位置就是占位符所在处。
                foreach (var raw in SplitArgs(cfg.Args ?? ""))
                    psi.ArgumentList.Add(raw == "{prompt}" ? prompt : raw);
                if (hasPlaceholder && !(cfg.Args ?? "").Split(' ').Any(t => t.Trim('"') == "{prompt}"))
                    psi.ArgumentList.Add(prompt); // 占位符粘在别的 token 里，兜底追加
            }

            using var proc = new Process { StartInfo = psi };
            if (!proc.Start()) return (false, "", "进程启动失败：" + cmd);

            // 没有占位符时把问题写进标准输入（某些脚本从 stdin 读）；写完立刻关闭，让 read() 拿到 EOF
            if (!hasPlaceholder)
            {
                try { proc.StandardInput.Write(prompt); proc.StandardInput.Flush(); proc.StandardInput.Close(); }
                catch { /* 程序可能不读 stdin，忽略 */ }
            }
            else
            {
                try { proc.StandardInput.Close(); } catch { }
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(cfg.TimeoutSec <= 0 ? 180 : cfg.TimeoutSec, 5, 1800)));

            var outTask = proc.StandardOutput.ReadToEndAsync();
            var errTask = proc.StandardError.ReadToEndAsync();
            try
            {
                await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                bool byUser = ct.IsCancellationRequested;
                return (false, "", byUser ? "已取消" : $"超过 {cfg.TimeoutSec} 秒没回答，已结束进程。");
            }

            string stdout = await outTask.ConfigureAwait(false);
            string stderr = await errTask.ConfigureAwait(false);
            string answer = (stdout ?? "").Trim();
            if (answer.Length == 0)
                return (false, "", "程序没输出内容" + (string.IsNullOrWhiteSpace(stderr) ? "" : "；stderr：" + Trunc(stderr, 240)));
            return (true, Trunc(answer, 12000), "");
        }
        catch (Exception ex)
        {
            return (false, "", "调用本机 AI 失败：" + ex.Message);
        }
    }

    /// <summary>连通性测试：问一句最短的话，看程序能不能答。</summary>
    public static Task<(bool ok, string reply, string err)> TestAsync(LocalAgentCfg cfg, CancellationToken ct)
        => AskAsync(cfg, "只回复两个字：收到", ct);

    private static string Trunc(string s, int max) => s.Length <= max ? s : s[..max] + "\n…（已截断）";

    private static string QuoteForCmd(string s) => "\"" + s.Replace("\"", "\\\"") + "\"";
    private static string QuoteForSh(string s) => "'" + s.Replace("'", "'\\''") + "'";
}

/// <summary>从本机 Agent 软件配置里扫出来的一套 API 凭据。</summary>
public sealed class AgentApiConfig
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string BaseUrl { get; set; } = "";
    public string ApiKey { get; set; } = "";
    public string Model { get; set; } = "";
    /// <summary>openai / anthropic / gemini / responses</summary>
    public string Format { get; set; } = "openai";
    public string Source { get; set; } = "";
    public string Hint { get; set; } = "";
}

/// <summary>
/// 扫描本机装的 Agent 软件（Claude Code / Codex / Gemini CLI）的 API 配置，
/// 提取地址+密钥+模型，供设置页一键导入到 deepsleep。
/// </summary>
public static class LocalAgentImporter
{
    public static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    public static List<AgentApiConfig> Scan()
    {
        var list = new List<AgentApiConfig>();
        try { ScanClaude(list); } catch { }
        try { ScanCodex(list); } catch { }
        try { ScanGemini(list); } catch { }
        return list;
    }

    private static void ScanClaude(List<AgentApiConfig> list)
    {
        string path = Path.Combine(Home, ".claude", "settings.json");
        if (!File.Exists(path)) return;
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var root = doc.RootElement;
        if (!root.TryGetProperty("env", out var env) || env.ValueKind != JsonValueKind.Object) return;
        string? url = Str(env, "ANTHROPIC_BASE_URL") ?? Str(env, "ANTHROPIC_API_URL");
        string? key = Str(env, "ANTHROPIC_AUTH_TOKEN") ?? Str(env, "ANTHROPIC_API_KEY");
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(key)) return;
        list.Add(new AgentApiConfig
        {
            Id = "claude-code", Name = "Claude Code", BaseUrl = url!, ApiKey = key!,
            Model = "claude-sonnet-4-5", Format = "anthropic", Source = path,
            Hint = "Anthropic 协议模型；导入后可在模型下拉里换成你实际用的型号",
        });
    }

    private static void ScanCodex(List<AgentApiConfig> list)
    {
        string path = Path.Combine(Home, ".codex", "config.toml");
        if (!File.Exists(path)) return;
        string text = File.ReadAllText(path);
        string? url = TomlValue(text, "base_url");
        string? key = TomlValue(text, "experimental_bearer_token") ?? TomlEnvValue(text, "OPENAI_API_KEY");
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(key)) return;
        string format = TomlValue(text, "wire_api") == "responses" ? "responses" : "openai";
        list.Add(new AgentApiConfig
        {
            Id = "codex", Name = "Codex CLI", BaseUrl = url!, ApiKey = key!,
            Model = "gpt-5", Format = format, Source = path,
            Hint = format == "responses" ? "OpenAI Responses 协议；若网关只认 chat/completions，导入后把协议改成 openai" : "",
        });
    }

    private static void ScanGemini(List<AgentApiConfig> list)
    {
        string path = Path.Combine(Home, ".gemini", ".env");
        if (!File.Exists(path)) return;
        var kv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in File.ReadAllLines(path))
        {
            string line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("#")) continue;
            int i = line.IndexOf('=');
            if (i <= 0) continue;
            kv[line[..i].Trim()] = line[(i + 1)..].Trim().Trim('"', '\'');
        }
        kv.TryGetValue("GEMINI_API_KEY", out string? key);
        kv.TryGetValue("GOOGLE_GEMINI_BASE_URL", out string? url);
        if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(url)) return;
        list.Add(new AgentApiConfig
        {
            Id = "gemini-cli", Name = "Gemini CLI", BaseUrl = url!, ApiKey = key!,
            Model = "gemini-2.5-flash", Format = "gemini", Source = path,
            Hint = "Gemini 协议；地址来自 GOOGLE_GEMINI_BASE_URL",
        });
    }

    private static string? Str(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string? TomlValue(string text, string key)
    {
        foreach (var raw in text.Split('\n'))
        {
            string line = raw.Trim();
            if (line.StartsWith("#") || line.StartsWith("[")) continue;
            int i = line.IndexOf('=');
            if (i < 0) continue;
            if (line[..i].Trim().Equals(key, StringComparison.Ordinal))
                return line[(i + 1)..].Trim().Trim('"', '\'');
        }
        return null;
    }

    private static string? TomlEnvValue(string text, string key)
    {
        foreach (var raw in text.Split('\n'))
        {
            string line = raw.Trim();
            int i = line.IndexOf('=');
            if (i < 0) continue;
            string k = line[..i].Trim();
            string v = line[(i + 1)..].Trim().Trim('"', '\'');
            if (k.Equals(key, StringComparison.OrdinalIgnoreCase) ||
                k.EndsWith("env_key", StringComparison.OrdinalIgnoreCase) && v.Equals(key, StringComparison.OrdinalIgnoreCase))
                return null; // 真 key 在环境变量里，这里不猜
        }
        return null;
    }
}
