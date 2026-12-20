using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace TrollWrangler;

/// <summary>豆包网关配置：把本机豆包 CLI 包成 OpenAI 兼容的本地 HTTP 端点。</summary>
public sealed class DoubaoGatewayCfg
{
    public bool Enabled { get; set; } = false;
    /// <summary>本地监听端口。默认 8788，改成 127.0.0.1:8788/v1 即可当 OpenAI 端点用。</summary>
    public int Port { get; set; } = 8788;
    /// <summary>默认模型（doubao model list 里的 ID；空 = 让 CLI 用 Auto）。</summary>
    public string Model { get; set; } = "";
    /// <summary>单次问答超时（秒）。</summary>
    public int TimeoutSec { get; set; } = 180;
}

/// <summary>
/// 豆包网关：进程内 HttpListener，对外提供 OpenAI 兼容的 /v1/models 与 /v1/chat/completions，
/// 内部把请求转给本机豆包 CLI（官方 @bytedance/doubao-cli 的原生 doubao.exe）。
/// 这样 DeepSleep 自己（及任何 OpenAI 客户端）把 API 地址填成 http://127.0.0.1:8788/v1 就能借豆包登录态对话。
///
/// 只做stdio问答转发，不读豆包桌面端的登录凭据——CLI 自带独立登录（doubao login，扫一次码）。
/// </summary>
public sealed class DoubaoGateway
{
    private HttpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private readonly object _gate = new();

    private List<string> _models = new();
    private static string NativeExe
    {
        get
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return Path.Combine(local, "doubao_cli", "app", "current",
                RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "doubao.exe" : "doubao");
        }
    }

    public bool Running => _listener?.IsListening == true;
    public string Url => $"http://127.0.0.1:{Port}/v1";
    public int Port { get; private set; } = 8788;
    public string Model { get; set; } = "";
    public int TimeoutSec { get; set; } = 180;
    public IReadOnlyList<string> Models => _models;
    public string LastError { get; private set; } = "";

    public static bool Installed => File.Exists(NativeExe);

    /// <summary>查 CLI 登录状态：返回 (已登录?, 原始输出)。</summary>
    public static async Task<(bool loggedIn, string raw)> AuthStatusAsync(CancellationToken ct)
    {
        if (!Installed) return (false, "未安装豆包 CLI");
        string raw = await RunAsync(new[] { "auth", "status", "--verify" }, null, null, ct, 30).ConfigureAwait(false);
        bool ok = !string.IsNullOrWhiteSpace(raw) &&
                  !raw.Contains("login_required", StringComparison.OrdinalIgnoreCase) &&
                  !raw.Contains("未登录", StringComparison.Ordinal) &&
                  !raw.Contains("not logged", StringComparison.OrdinalIgnoreCase);
        return (ok, raw.Trim());
    }

    /// <summary>启动本地网关监听。端口占用会返回错误。</summary>
    public bool Start(int port, string model, int timeoutSec, out string err)
    {
        lock (_gate)
        {
            err = "";
            if (Running) return true;
            if (!Installed) { err = "没找到豆包 CLI，请先安装 @bytedance/doubao-cli"; return false; }

            Port = port <= 0 ? 8788 : port;
            Model = model ?? "";
            TimeoutSec = timeoutSec <= 0 ? 180 : Math.Clamp(timeoutSec, 10, 900);

            try
            {
                _cts = new CancellationTokenSource();
                _listener = new HttpListener();
                _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
                _listener.Start();
                _loop = Task.Run(() => LoopAsync(_cts.Token));
                // 后台拉一次模型列表
                _ = Task.Run(async () => { try { _models = await FetchModelsAsync(CancellationToken.None).ConfigureAwait(false); } catch { } });
                return true;
            }
            catch (Exception ex) { err = ex.Message; LastError = err; return false; }
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            try { _cts?.Cancel(); } catch { }
            try { _listener?.Stop(); } catch { }
            try { _listener?.Close(); } catch { }
            _listener = null; _loop = null; _cts = null;
        }
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        var listener = _listener;
        if (listener == null) return;
        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try { ctx = await listener.GetContextAsync().ConfigureAwait(false); }
            catch { break; }
            _ = Task.Run(() => HandleAsync(ctx, ct));
        }
    }

    private async Task HandleAsync(HttpListenerContext ctx, CancellationToken ct)
    {
        try
        {
            string path = ctx.Request.Url?.AbsolutePath ?? "";
            if (path.EndsWith("/models", StringComparison.OrdinalIgnoreCase) ||
                path.EndsWith("/v1/models", StringComparison.OrdinalIgnoreCase))
            {
                if (_models.Count == 0)
                    _models = await FetchModelsAsync(ct).ConfigureAwait(false);
                await WriteJsonAsync(ctx, ModelsJson()).ConfigureAwait(false);
                return;
            }
            if (path.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            {
                await HandleChatAsync(ctx, ct).ConfigureAwait(false);
                return;
            }
            await WriteJsonAsync(ctx, new JsonObject
            {
                ["error"] = new JsonObject { ["message"] = "not found", ["type"] = "invalid_request_error" },
            }, 404).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            try
            {
                await WriteJsonAsync(ctx, new JsonObject
                {
                    ["error"] = new JsonObject { ["message"] = ex.Message, ["type"] = "server_error" },
                }, 500).ConfigureAwait(false);
            }
            catch { }
        }
    }

    private async Task HandleChatAsync(HttpListenerContext ctx, CancellationToken ct)
    {
        string body;
        using (var reader = new StreamReader(ctx.Request.InputStream, ctx.Request.ContentEncoding))
            body = await reader.ReadToEndAsync().ConfigureAwait(false);

        JsonObject req;
        try { req = JsonNode.Parse(body)?.AsObject() ?? new JsonObject(); }
        catch { req = new JsonObject(); }

        bool stream = req["stream"]?.GetValue<bool>() == true;
        string prompt = MessagesToPrompt(req["messages"] as JsonArray);
        string model = req["model"]?.GetValue<string>() ?? Model;
        if (string.IsNullOrWhiteSpace(prompt))
            prompt = req["prompt"]?.GetValue<string>() ?? "";

        // 单次问答：-p - 从 stdin 读完整提示词；--output-format json 拿结构化输出。
        var args = new List<string> { "-p", "-" };
        if (!string.IsNullOrWhiteSpace(model)) { args.Add("--model"); args.Add(model); }
        args.Add("--output-format"); args.Add("json");

        var outCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        outCts.CancelAfter(TimeSpan.FromSeconds(TimeoutSec));
        string raw;
        try { raw = await RunAsync(args, prompt, null, outCts.Token, TimeoutSec).ConfigureAwait(false); }
        catch (Exception ex) { raw = ""; LastError = ex.Message; }

        string answer = ExtractAnswer(raw);
        string id = "chatcmpl-" + Guid.NewGuid().ToString("N")[..12];
        long created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string useModel = string.IsNullOrWhiteSpace(model) ? "doubao" : model;

        if (stream)
        {
            await WriteSseAsync(ctx, id, created, useModel, answer).ConfigureAwait(false);
        }
        else
        {
            var resp = new JsonObject
            {
                ["id"] = id,
                ["object"] = "chat.completion",
                ["created"] = created,
                ["model"] = useModel,
                ["choices"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["index"] = 0,
                        ["message"] = new JsonObject { ["role"] = "assistant", ["content"] = answer },
                        ["finish_reason"] = "stop",
                    }
                },
                ["usage"] = new JsonObject
                {
                    ["prompt_tokens"] = 0, ["completion_tokens"] = 0, ["total_tokens"] = 0,
                },
            };
            await WriteJsonAsync(ctx, resp).ConfigureAwait(false);
        }
    }

    private static string MessagesToPrompt(JsonArray? messages)
    {
        if (messages == null || messages.Count == 0) return "";
        var sb = new StringBuilder();
        foreach (var node in messages)
        {
            if (node is not JsonObject o) continue;
            string role = o["role"]?.GetValue<string>() ?? "user";
            string content = o["content"]?.GetValue<string>() ?? "";
            if (string.IsNullOrWhiteSpace(content)) continue;
            sb.Append(role switch
            {
                "system" => "[系统指令] ",
                "assistant" => "[此前回答] ",
                _ => "",
            }).Append(content).Append('\n');
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>从 CLI 输出里抠出回答文本。兼容 JSON 与纯文本。</summary>
    private static string ExtractAnswer(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string t = raw.Trim();
        try
        {
            var node = JsonNode.Parse(t);
            if (node is JsonObject o)
            {
                foreach (string k in new[] { "response", "output", "text", "answer", "content", "message", "result" })
                    if (o[k] is JsonValue v && v.TryGetValue<string>(out string? s) && !string.IsNullOrEmpty(s))
                        return StripAnsi(s!);
                // stream-json 多行：取每条的 text 拼起来
                if (o["type"]?.GetValue<string>() == "result" && o["result"] is JsonValue rv &&
                    rv.TryGetValue<string>(out string? rs) && !string.IsNullOrEmpty(rs)) return StripAnsi(rs!);
            }
            else if (node is JsonArray arr)
            {
                var sb = new StringBuilder();
                foreach (var it in arr)
                {
                    if (it is JsonObject io)
                    {
                        string? s = io["text"]?.GetValue<string>() ?? io["content"]?.GetValue<string>();
                        if (!string.IsNullOrEmpty(s)) sb.Append(s);
                    }
                }
                if (sb.Length > 0) return StripAnsi(sb.ToString());
            }
        }
        catch { /* 不是 JSON，当纯文本 */ }
        // stream-json：逐行解析，拼 delta
        if (t.Contains('\n') && t.TrimStart().StartsWith("{"))
        {
            var sb = new StringBuilder();
            foreach (var line in t.Split('\n'))
            {
                try
                {
                    var lo = JsonNode.Parse(line) as JsonObject;
                    string? s = lo?["text"]?.GetValue<string>() ?? lo?["delta"]?.GetValue<string>();
                    if (!string.IsNullOrEmpty(s)) sb.Append(s);
                }
                catch { }
            }
            if (sb.Length > 0) return StripAnsi(sb.ToString());
        }
        return StripAnsi(t);
    }

    private static string StripAnsi(string s)
    {
        if (string.IsNullOrEmpty(s) || s.IndexOf('\u001b') < 0) return s;
        return System.Text.RegularExpressions.Regex.Replace(s, "\u001b\\[[0-9;?]*[a-zA-Z]", "");
    }

    /// <summary>调 doubao model list，拿当前账号可用模型。</summary>
    public static async Task<List<string>> FetchModelsAsync(CancellationToken ct)
    {
        var result = new List<string>();
        if (!Installed) return result;
        string raw = await RunAsync(new[] { "model", "list", "--output-format", "json" }, null, null, ct, 60).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(raw)) return result;
        try
        {
            var node = JsonNode.Parse(raw);
            CollectModels(node, result);
        }
        catch
        {
            foreach (var line in raw.Split('\n'))
            {
                var s = line.Trim();
                if (s.Length == 0 || s.StartsWith("{")) continue;
                // "doubao-seed-...  Auto" 这种文本行，取第一个 token
                string id = s.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries)[0];
                if (id.Contains('-')) result.Add(id);
            }
        }
        return result.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static void CollectModels(JsonNode? node, List<string> outList)
    {
        if (node is JsonObject o)
        {
            foreach (var kv in o)
            {
                if (kv.Key.Equals("id", StringComparison.OrdinalIgnoreCase) ||
                    kv.Key.Equals("model", StringComparison.OrdinalIgnoreCase) ||
                    kv.Key.Equals("modelId", StringComparison.OrdinalIgnoreCase))
                {
                    if (kv.Value is JsonValue v && v.TryGetValue<string>(out string? s) && !string.IsNullOrWhiteSpace(s))
                        outList.Add(s!.Trim());
                }
                CollectModels(kv.Value, outList);
            }
        }
        else if (node is JsonArray a)
        {
            foreach (var it in a) CollectModels(it, outList);
        }
    }

    private JsonObject ModelsJson()
    {
        var data = new JsonArray();
        foreach (string m in _models)
            data.Add(new JsonObject
            {
                ["id"] = m, ["object"] = "model", ["created"] = 0, ["owned_by"] = "doubao",
            });
        return new JsonObject { ["object"] = "list", ["data"] = data };
    }

    /// <summary>启动原生 doubao.exe，喂 stdin，收 stdout。返回合并输出。</summary>
    private static async Task<string> RunAsync(IEnumerable<string> args, string? stdin, string? workDir,
        CancellationToken ct, int timeoutSec)
    {
        if (!Installed) throw new FileNotFoundException("豆包 CLI 未安装");
        var psi = new ProcessStartInfo
        {
            FileName = NativeExe,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = string.IsNullOrWhiteSpace(workDir) ? Directory.GetCurrentDirectory() : workDir,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var proc = new Process { StartInfo = psi };
        if (!proc.Start()) throw new InvalidOperationException("豆包 CLI 进程启动失败");

        if (stdin != null)
        {
            try { await proc.StandardInput.WriteAsync(stdin).ConfigureAwait(false); }
            catch { }
        }
        try { proc.StandardInput.Close(); } catch { }

        var outTask = proc.StandardOutput.ReadToEndAsync();
        var errTask = proc.StandardError.ReadToEndAsync();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(timeoutSec, 5, 900)));
        try { await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException($"豆包 CLI 超过 {timeoutSec} 秒没回应");
        }
        string so = await outTask.ConfigureAwait(false);
        string se = await errTask.ConfigureAwait(false);
        string merged = (so ?? "").Trim();
        if (merged.Length == 0) merged = (se ?? "").Trim();
        return merged;
    }

    private static async Task WriteJsonAsync(HttpListenerContext ctx, JsonObject obj, int status = 200)
    {
        byte[] buf = Encoding.UTF8.GetBytes(obj.ToJsonString());
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        ctx.Response.ContentLength64 = buf.Length;
        await ctx.Response.OutputStream.WriteAsync(buf).ConfigureAwait(false);
        ctx.Response.Close();
    }

    private static async Task WriteSseAsync(HttpListenerContext ctx, string id, long created,
        string model, string answer)
    {
        ctx.Response.StatusCode = 200;
        ctx.Response.ContentType = "text/event-stream; charset=utf-8";
        ctx.Response.Headers["Cache-Control"] = "no-cache";
        try
        {
            // 按小块吐，模拟流式；每个 data 行都是合法的 OpenAI chunk
            int pos = 0, step = Math.Max(16, answer.Length / 32);
            while (pos < answer.Length)
            {
                int len = Math.Min(step, answer.Length - pos);
                string piece = answer.Substring(pos, len);
                pos += len;
                var chunk = new JsonObject
                {
                    ["id"] = id, ["object"] = "chat.completion.chunk", ["created"] = created, ["model"] = model,
                    ["choices"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["index"] = 0, ["delta"] = new JsonObject { ["content"] = piece },
                            ["finish_reason"] = null,
                        }
                    },
                };
                byte[] b = Encoding.UTF8.GetBytes("data: " + chunk.ToJsonString() + "\n\n");
                await ctx.Response.OutputStream.WriteAsync(b).ConfigureAwait(false);
                await ctx.Response.OutputStream.FlushAsync().ConfigureAwait(false);
            }
            var done = new JsonObject
            {
                ["id"] = id, ["object"] = "chat.completion.chunk", ["created"] = created, ["model"] = model,
                ["choices"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["index"] = 0, ["delta"] = new JsonObject(), ["finish_reason"] = "stop",
                    }
                },
            };
            byte[] db = Encoding.UTF8.GetBytes("data: " + done.ToJsonString() + "\n\ndata: [DONE]\n\n");
            await ctx.Response.OutputStream.WriteAsync(db).ConfigureAwait(false);
            await ctx.Response.OutputStream.FlushAsync().ConfigureAwait(false);
        }
        catch { }
        try { ctx.Response.Close(); } catch { }
    }
}
