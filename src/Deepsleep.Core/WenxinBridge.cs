using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace TrollWrangler;

/// <summary>
/// 后台浏览器驱动百度文心助手（wenxin.baidu.com）：不用 API Key 也能问答，还带图片生成。
///
/// 实测结论（2026-12-12，都是真跑出来的）：
///   · 免登录能对话，匿名额度很小（3~5 次左右），之后出现「百度安全验证」滑块；
///   · headless 指纹会被直接判定拦死，必须有头窗口 —— 这里把窗口放到屏幕外，用户看不见；
///   · 发送必须点页面上的 <c>.ci-submit-button</c>，按 Enter 不会发出去（新版 UI 是 textarea + 箭头按钮）。
///
/// 因此正确用法是：第一次被验证拦住时把窗口挪到屏幕中间，让用户扫码登录一次；
/// 之后 cookie 持久化在 <c>data/freebrowser/profile</c>，就能稳定跑。
/// 清 cookie 不能重置额度（实测换全新 profile 一样被拦），只会让每次都要重新登录。
/// </summary>
public sealed class WenxinBridge : IDisposable
{
    // 页面约定（改版时需要跟着改这三处）
    private const string HomeUrl = "https://wenxin.baidu.com/";
    private const string SubmitSelector = ".ci-submit-button-ai-active, .ci-submit-button";
    private const string BanPattern = "百度安全验证|拖动左侧滑块|扫码验证|请完成下方验证";

    private Process? _proc;
    private ClientWebSocket? _ws;
    private CancellationTokenSource? _recvCts;
    private Task? _recvLoop;
    private int _msgId;
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly SemaphoreSlim _oneAtATime = new(1, 1);
    private bool _disposed;

    public string DataDir { get; set; } = "";
    /// <summary>诊断日志（写 data\agent.log 同一个文件，方便一起看）。</summary>
    public Action<string>? Log { get; set; }
    /// <summary>需要用户出手（过验证 / 登录）：外壳收到就把浏览器窗口挪出来。</summary>
    public Action<string>? NeedUser { get; set; }

    public bool Running => _ws?.State == WebSocketState.Open && _proc is { HasExited: false };

    private string ProfileDir => Path.Combine(DataDir, "freebrowser", "profile");

    private void LogLine(string s) => Log?.Invoke("[文心] " + s);

    // ── 浏览器与 CDP ────────────────────────────────────────────

    /// <summary>找一个 Chromium 内核浏览器：Edge 优先，其次 Chrome（都是 Chromium，CDP 协议一样）。</summary>
    public static string? FindBrowser()
    {
        var cands = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Google", "Chrome", "Application", "chrome.exe"),
        };
        return cands.FirstOrDefault(File.Exists);
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    public async Task<bool> EnsureStartedAsync(CancellationToken ct)
    {
        if (Running) return true;
        string? exe = FindBrowser();
        if (exe == null)
        {
            LogLine("没找到 Edge / Chrome，浏览器通道不可用");
            return false;
        }
        Directory.CreateDirectory(ProfileDir);

        int port = FreePort();
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = false,
        };
        // 注意：绝对不能加 --headless，百度会直接判定成机器并拦死（实测）。
        foreach (var a in new[]
        {
            "--disable-gpu", "--no-first-run", "--no-default-browser-check",
            "--remote-debugging-port=" + port,
            "--user-data-dir=" + ProfileDir,
            "--window-size=1200,900",
            "--window-position=-24000,-24000",   // 屏幕外：用户看不见，但仍然是有头模式
            "--lang=zh-CN",
            "--no-default-browser-check",
            "about:blank",
        }) psi.ArgumentList.Add(a);

        try { _proc = Process.Start(psi); }
        catch (Exception ex) { LogLine("启动浏览器失败：" + ex.Message); return false; }
        if (_proc == null) return false;

        // 等调试端口开张
        string? wsUrl = null;
        for (int i = 0; i < 80 && !ct.IsCancellationRequested; i++)
        {
            await Task.Delay(250, ct).ConfigureAwait(false);
            try
            {
                using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(2) };
                string json = await http.GetStringAsync($"http://127.0.0.1:{port}/json/list", ct).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                foreach (var t in doc.RootElement.EnumerateArray())
                {
                    if (t.TryGetProperty("type", out var ty) && ty.GetString() == "page" &&
                        t.TryGetProperty("webSocketDebuggerUrl", out var w))
                    {
                        wsUrl = w.GetString();
                        break;
                    }
                }
            }
            catch { }
            if (wsUrl != null) break;
        }
        if (wsUrl == null)
        {
            LogLine("浏览器起来了但调试端口没响应");
            try { _proc.Kill(true); } catch { }
            _proc = null;
            return false;
        }

        _ws = new ClientWebSocket();
        try
        {
            await _ws.ConnectAsync(new Uri(wsUrl), ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogLine("CDP 连接失败：" + ex.Message);
            return false;
        }

        _recvCts = new CancellationTokenSource();
        _recvLoop = Task.Run(() => ReceiveLoopAsync(_recvCts.Token));
        await SendAsync("Page.enable", null, ct).ConfigureAwait(false);
        await SendAsync("Runtime.enable", null, ct).ConfigureAwait(false);
        LogLine("浏览器通道已就绪（端口 " + port + "）");
        return true;
    }

    /// <summary>收消息：CDP 的响应按 id 分派给等待方，事件（无 id）直接丢掉。</summary>
    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        var buf = new byte[64 * 1024];
        var acc = new MemoryStream();
        try
        {
            while (!ct.IsCancellationRequested && _ws?.State == WebSocketState.Open)
            {
                acc.SetLength(0);
                WebSocketReceiveResult r;
                do
                {
                    r = await _ws.ReceiveAsync(new ArraySegment<byte>(buf), ct).ConfigureAwait(false);
                    if (r.MessageType == WebSocketMessageType.Close) return;
                    acc.Write(buf, 0, r.Count);
                } while (!r.EndOfMessage);

                JsonDocument doc;
                try { doc = JsonDocument.Parse(acc.ToArray()); } catch { continue; }
                using (doc)
                {
                    if (doc.RootElement.TryGetProperty("id", out var idEl) && idEl.TryGetInt32(out int id) &&
                        _pending.TryRemove(id, out var tcs))
                    {
                        if (doc.RootElement.TryGetProperty("error", out var err))
                            tcs.TrySetException(new Exception(err.GetRawText()));
                        else if (doc.RootElement.TryGetProperty("result", out var res))
                            tcs.TrySetResult(res.Clone());
                        else
                            tcs.TrySetResult(default);
                    }
                }
            }
        }
        catch { }
        finally
        {
            // 连接断了：把所有等待方都放掉，别让调用方永久挂着
            foreach (var kv in _pending.ToArray())
                if (_pending.TryRemove(kv.Key, out var t)) t.TrySetException(new Exception("浏览器连接已断开"));
        }
    }

    private async Task<JsonElement> SendAsync(string method, object? prms, CancellationToken ct)
    {
        var ws = _ws;
        if (ws == null || ws.State != WebSocketState.Open) throw new Exception("浏览器通道没启动");
        int id = Interlocked.Increment(ref _msgId);
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;

        var payload = new Dictionary<string, object> { ["id"] = id, ["method"] = method };
        if (prms != null) payload["params"] = prms;
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct).ConfigureAwait(false);

        using var reg = ct.Register(() => tcs.TrySetCanceled());
        return await tcs.Task.ConfigureAwait(false);
    }

    /// <summary>在页面里跑一段 JS，返回值按值取回。</summary>
    private async Task<string> EvalAsync(string js, CancellationToken ct)
    {
        var r = await SendAsync("Runtime.evaluate", new
        {
            expression = js,
            returnByValue = true,
            awaitPromise = true,
        }, ct).ConfigureAwait(false);
        if (r.TryGetProperty("exceptionDetails", out _)) return "";
        return r.TryGetProperty("result", out var res) && res.TryGetProperty("value", out var v)
            ? (v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : v.GetRawText())
            : "";
    }

    private async Task<bool> EvalBoolAsync(string js, CancellationToken ct)
        => (await EvalAsync(js, ct).ConfigureAwait(false)) == "true";

    // ── 提问 ────────────────────────────────────────────────────

    /// <summary>发一句问题，把流式增量推给 onDelta，返回完整回复。失败返回 null 并把原因写进 err。</summary>
    public async Task<string?> AskAsync(string prompt, Action<string>? onDelta, CancellationToken ct,
                                        Action<string>? onErr = null)
    {
        if (string.IsNullOrWhiteSpace(prompt)) { onErr?.Invoke("问题为空"); return null; }
        await _oneAtATime.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!await EnsureStartedAsync(ct).ConfigureAwait(false))
            {
                onErr?.Invoke("浏览器通道起不来（没装 Edge / Chrome，或被安全软件拦了）");
                return null;
            }
            return await AskInnerAsync(prompt, onDelta, ct, onErr).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            onErr?.Invoke("文心通道出错：" + ex.Message);
            return null;
        }
        finally { _oneAtATime.Release(); }
    }

    private async Task<string?> AskInnerAsync(string prompt, Action<string>? onDelta, CancellationToken ct,
                                              Action<string>? onErr)
    {
        // 每次重新加载页面：回到干净的单轮状态。
        // 试过点「新对话」，它会切回首页并出现两个输入框，文字会插进错的那个（实测只进去一个字符）。
        await SendAsync("Page.navigate", new { url = HomeUrl }, ct).ConfigureAwait(false);

        // 1. 等输入框并聚焦（页面加载要十几秒）
        string focus = "none";
        for (int i = 0; i < 50 && !ct.IsCancellationRequested; i++)
        {
            await Task.Delay(500, ct).ConfigureAwait(false);
            if (await PageHasBanAsync(ct).ConfigureAwait(false))
            {
                NeedUser?.Invoke("文心要求完成百度安全验证");
                onErr?.Invoke("被「百度安全验证」拦住：需要你过一下滑块（点界面上的「打开浏览器处理」）");
                return null;
            }
            focus = await EvalAsync(FocusJs, ct).ConfigureAwait(false);
            if (focus.StartsWith("focused", StringComparison.Ordinal)) break;
        }
        if (!focus.StartsWith("focused", StringComparison.Ordinal))
        {
            onErr?.Invoke("找不到输入框（第 " + focus + " 次）——页面可能改版或被拦");
            return null;
        }

        // 2. 输入并校验真的进去了（不校验就会发出一堆空消息）
        await SendAsync("Input.insertText", new { text = prompt }, ct).ConfigureAwait(false);
        await Task.Delay(350, ct).ConfigureAwait(false);
        string got = await EvalAsync(ReadEditorJs, ct).ConfigureAwait(false);
        if (got.Length < Math.Min(6, prompt.Length) || !got.Contains(prompt[..Math.Min(6, prompt.Length)], StringComparison.Ordinal))
        {
            onErr?.Invoke("文字没进输入框（读到「" + Trunc(got, 30) + "」）——页面可能改版");
            return null;
        }

        await DumpShotAsync("typed", ct).ConfigureAwait(false);

        // 3. 点发送按钮（Enter 不发出去，新版 UI 是 textarea + 箭头按钮）
        int beforeLen = (await EvalAsync("(document.body.innerText||'').length", ct).ConfigureAwait(false)).Length;
        // 注意：CSS 的 ".a, .b" 是「文档顺序第一个」，不是「优先 .a」——
        // 外层容器和内层按钮同时命中时会点到外壳（点了没反应）。这里用 || 显式表达优先级。
        const string PickBtn = "document.querySelector('.ci-submit-button-ai-active') || document.querySelector('.ci-submit-button')";
        string btnInfo = await EvalAsync(@"(() => {
  const b = " + PickBtn + @";
  if (!b) return 'none';
  const r = b.getBoundingClientRect();
  return String(b.className||'').slice(0,40) + '|dis=' + (b.disabled || b.getAttribute('aria-disabled')) +
         '|' + Math.round(r.width) + 'x' + Math.round(r.height) + '@' +
         Math.round(r.x + r.width/2) + ',' + Math.round(r.y + r.height/2);
})()", ct).ConfigureAwait(false);
        LogLine("发送按钮：" + btnInfo);

        string clicked = await EvalAsync("(() => { const b = " + PickBtn + "; if (!b) return 'no'; b.click(); return 'ok'; })()",
                                         ct).ConfigureAwait(false);
        await Task.Delay(900, ct).ConfigureAwait(false);

        // 点击到底有没有生效：输入框被清空 = 发出去了
        string afterClick = await EvalAsync(ReadEditorJs, ct).ConfigureAwait(false);
        if (afterClick.Trim().Length > 0)
        {
            // JS click 不管用（React 有时只认真实指针事件）→ 用 CDP 在按钮中心按一下
            LogLine("JS 点击没清空输入框，改用真实鼠标点击");
            string xy = await EvalAsync("(() => { const b = " + PickBtn + @"; if (!b) return '';
  const r = b.getBoundingClientRect(); return Math.round(r.x + r.width/2) + ',' + Math.round(r.y + r.height/2); })()",
                                       ct).ConfigureAwait(false);
            if (xy.Contains(','))
            {
                int comma = xy.IndexOf(',');
                double mx = double.Parse(xy[..comma]);
                double my = double.Parse(xy[(comma + 1)..]);
                await SendAsync("Input.dispatchMouseEvent", new { type = "mousePressed", x = mx, y = my, button = "left", clickCount = 1 }, ct).ConfigureAwait(false);
                await Task.Delay(60, ct).ConfigureAwait(false);
                await SendAsync("Input.dispatchMouseEvent", new { type = "mouseReleased", x = mx, y = my, button = "left", clickCount = 1 }, ct).ConfigureAwait(false);
                await Task.Delay(1200, ct).ConfigureAwait(false);
                afterClick = await EvalAsync(ReadEditorJs, ct).ConfigureAwait(false);
            }
        }
        LogLine("点击结果：" + clicked + " 输入框剩余 " + afterClick.Trim().Length + " 字 · 正文起点 " + beforeLen);
        await DumpShotAsync("clicked", ct).ConfigureAwait(false);
        if (clicked != "ok")
        {
            // 退路：有的版本按钮 class 会变，按位置找输入框右侧那个按钮
            await EvalAsync(@"(() => {
                const ed = document.activeElement;
                if (!ed) return 'no';
                const r = ed.getBoundingClientRect();
                const bs = [...document.querySelectorAll('button')].filter(b => {
                    const q = b.getBoundingClientRect();
                    return q.x > r.right - 80 && q.y > r.bottom - 80 && q.width < 80 && q.height < 80;
                });
                if (bs.length) { bs[bs.length - 1].click(); return 'fallback'; }
                return 'no';
            })()", ct).ConfigureAwait(false);
        }

        // 4. 轮询正文：流式增量推给 onDelta；连续 4 次长度不变视为结束
        string best = "";
        int stable = 0, lastLen = -1;
        for (int i = 0; i < 90 && !ct.IsCancellationRequested; i++)
        {
            await Task.Delay(700, ct).ConfigureAwait(false);
            if (await PageHasBanAsync(ct).ConfigureAwait(false))
            {
                NeedUser?.Invoke("文心要求完成百度安全验证");
                onErr?.Invoke("被「百度安全验证」拦住（这次可能已经用完匿名额度，需要登录一次）");
                return null;
            }
            string full = await EvalAsync("(document.body.innerText||'').replace(/\\s+/g,' ')", ct).ConfigureAwait(false);
            string reply = ExtractReply(full, prompt);
            if (reply.Length > best.Length)
            {
                string delta = reply.Length > best.Length ? reply[best.Length..] : "";
                best = reply;
                if (delta.Length > 0) onDelta?.Invoke(delta);
            }
            if (full.Length == lastLen) stable++; else stable = 0;
            lastLen = full.Length;
            // 正文出现过、且已经连续稳定 → 收工
            if (best.Length > 8 && stable >= 4) break;
            if (i > 20 && best.Length == 0 && stable >= 8) break;
        }

        if (best.Length == 0)
        {
            onErr?.Invoke("没等到回复（页面正文长度 " + lastLen + "，起点 " + beforeLen + "）");
            return null;
        }
        return best;
    }

    private async Task<bool> PageHasBanAsync(CancellationToken ct)
    {
        string t = await EvalAsync("(document.body ? document.body.innerText : '').slice(0,2000)", ct).ConfigureAwait(false);
        foreach (var p in BanPattern.Split('|'))
            if (t.Contains(p, StringComparison.Ordinal)) return true;
        return false;
    }

    /// <summary>调试用：把当前页面存成图，排查「看起来点了但没发出去」这类问题。</summary>
    private async Task DumpShotAsync(string tag, CancellationToken ct)
    {
        try
        {
            var r = await SendAsync("Page.captureScreenshot", new { format = "png" }, ct).ConfigureAwait(false);
            if (!r.TryGetProperty("data", out var d)) return;
            string dir = Path.Combine(DataDir, "freebrowser");
            Directory.CreateDirectory(dir);
            string p = Path.Combine(dir, "shot-" + tag + ".png");
            await File.WriteAllBytesAsync(p, Convert.FromBase64String(d.GetString() ?? ""), ct).ConfigureAwait(false);
            LogLine("截图：" + p);
        }
        catch { }
    }

    /// <summary>聚焦页面上真正可见的那个输入框；成功返回 "focused|TEXTAREA"。</summary>
    private const string FocusJs = @"(() => {
  const eds = [...document.querySelectorAll('textarea,[contenteditable=true]')]
    .filter(e => {
      const r = e.getBoundingClientRect();
      return e.offsetParent !== null && r.width > 120 && r.height > 10;
    });
  if (!eds.length) return 'none';
  const ed = eds[eds.length - 1];
  ed.scrollIntoView({ block: 'center' });
  ed.focus();
  try { ed.click(); } catch {}
  if (ed.tagName === 'TEXTAREA') { ed.value = ''; ed.dispatchEvent(new Event('input', { bubbles: true })); }
  return document.activeElement === ed ? 'focused|' + ed.tagName : 'not-focused|' + document.activeElement.tagName;
})()";

    private const string ReadEditorJs = @"(() => {
  const ed = document.activeElement;
  if (!ed) return '';
  return (ed.tagName === 'TEXTAREA' ? ed.value : ed.innerText) || '';
})()";

    /// <summary>
    /// 从整页文本里切出「这次提问之后的回答」。
    /// 文心的对话视图里，我们的问题会出现一次，后面依次是引用来源、回答正文、反馈条。
    /// 做法：定位问题最后一次出现的位置，切掉尾部的固定噪声（版权、推荐问题、反馈条）。
    /// </summary>
    internal static string ExtractReply(string full, string prompt)
    {
        if (string.IsNullOrEmpty(full)) return "";
        // 问题在正文里的样子可能被截断/归一化，用前 10 个字定位
        string head = prompt.Length > 10 ? prompt[..10] : prompt;
        head = head.Replace("\n", " ");
        int at = full.LastIndexOf(head, StringComparison.Ordinal);
        if (at < 0) return "";

        string rest = full[(at + Math.Min(prompt.Length, full.Length - at))..].Trim();
        if (rest.Length == 0) return "";

        // 尾部噪声：出现这些就截断
        foreach (var cut in new[]
        {
            "内容由AI生成", "官方我是文心助手", "你觉得上条回答易读吗",
            "京ICP证", "《用户协议》", "对话历史", "登录同步历史对话",
        })
        {
            int i = rest.IndexOf(cut, StringComparison.Ordinal);
            if (i > 0) { rest = rest[..i]; break; }
        }
        // 头部的引用来源列表：「1. ... 2. ... 」这种编号行，把前几条一起去掉会误伤正文，
        // 所以只在正文还没开始时切：从第一个非编号行起算。
        rest = rest.Trim();
        // 去掉结尾残留的推荐问题（形如「xxx 是什么」连续出现）交给调用方判断，这里只清理首尾空白
        return rest.Trim();
    }

    private static string Trunc(string s, int n) => s.Length <= n ? s : s[..n] + "…";

    // ── 用户介入 ────────────────────────────────────────────────

    /// <summary>把浏览器窗口挪到屏幕中间并激活，让用户扫码登录 / 过验证。</summary>
    public void RevealWindow()
    {
        try
        {
            if (_proc is not { HasExited: false }) return;
            IntPtr h = _proc.MainWindowHandle;
            // Chromium 的主窗口句柄有时拿不到，翻一遍子窗口
            if (h == IntPtr.Zero)
            {
                foreach (var p in Process.GetProcessesByName(_proc.ProcessName))
                {
                    if (p.MainWindowHandle != IntPtr.Zero) { h = p.MainWindowHandle; break; }
                }
            }
            if (h == IntPtr.Zero) return;
            ShowWindow(h, 9 /* SW_RESTORE */);
            SetWindowPos(h, IntPtr.Zero, 180, 100, 1200, 900, 0x0040 /*SWP_SHOWWINDOW*/);
            SetForegroundWindow(h);
            LogLine("已把浏览器窗口挪到屏幕中间，等用户处理");
        }
        catch (Exception ex) { LogLine("挪窗口失败：" + ex.Message); }
    }

    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr h);

    // ── 收尾 ────────────────────────────────────────────────────

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _recvCts?.Cancel(); } catch { }
        try { _ws?.Abort(); } catch { }
        try { _ws?.Dispose(); } catch { }
        _ws = null;
        try
        {
            if (_proc is { HasExited: false })
            {
                _proc.Kill(true);
                _proc.WaitForExit(3000);
            }
        }
        catch { }
        _proc = null;
        try { _proc?.Dispose(); } catch { }
    }
}
