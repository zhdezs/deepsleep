using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace TrollWrangler;

/// <summary>
/// 流式朗读：正文一边流出来，一边按句送去合成，音频落在 <c>data/voice/&lt;会话&gt;/&lt;轮次&gt;/</c>。
///
/// 为什么不是「整段答完再合」：模型说 500 字要十几秒，等它说完才开始念，用户会觉得它反应很慢。
/// 按句切段之后，第一句一出现就开始合成，通常几百毫秒后就能开口，后面边念边合，念完刚好接上。
///
/// 静音（<see cref="Muted"/>）时整条链路直接不工作 —— 连请求都不发，不会有半分钱额度消耗。
/// </summary>
public sealed class VoiceStream : IDisposable
{
    /// <summary>一段合成好的音频。</summary>
    public sealed class Part
    {
        public int Seq { get; init; }
        public string Path { get; init; } = "";
        public string Text { get; init; } = "";
        public int Chars => Text.Length;
        public int Ms { get; init; }
        public string Error { get; init; } = "";
    }

    /// <summary>
    /// 一件待合成的事。<c>Gen</c> 是「第几代」：用户按停止 / 新一轮覆盖时会给这个会话 ++，
    /// 队列里留着的老代任务取出来发现代次不符就直接丢 —— 否则停止之后那几句还会继续念出来。
    /// </summary>
    private sealed record Job(int Sid, string Text, int Seq, string Dir, int Gen);

    private readonly Channel<Job> _queue = Channel.CreateUnbounded<Job>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });

    private readonly object _gate = new();
    private readonly Dictionary<int, StringBuilder> _buf = new();
    private readonly Dictionary<int, int> _seq = new();
    private readonly Dictionary<int, string> _dir = new();
    private readonly Dictionary<int, int> _chars = new();
    private readonly Dictionary<int, int> _gen = new();
    private readonly object _workerGate = new();

    /// <summary>一轮答话最多念多少字（防止长报告把额度烧穿）。超了就不再送，并在界面上标一句。</summary>
    public int MaxCharsPerTurn { get; set; } = 3000;

    public TtsClient? Tts { get; set; }
    /// <summary>静音：完全停掉合成（不发请求）。</summary>
    public bool Muted { get; set; }
    /// <summary>流式朗读总开关。</summary>
    public bool Auto { get; set; } = true;
    /// <summary>语音根目录（data/voice）。</summary>
    public string RootDir { get; set; } = "";

    public bool Ready => !Muted && Auto && Tts != null && Tts.Configured;

    /// <summary>一段合成好、可以播放了（内核据此推给界面并落进会话记录）。</summary>
    public event Action<int, Part>? PartReady;

    private CancellationTokenSource? _cts;
    private Task? _worker;

    public VoiceStream() { }

    public void Start()
    {
        // 以前只判 `_worker != null`：worker 一旦因为异常退出，这里就永远直接 return，
        // 队列越堆越多却再也不会有人消费 —— 表现是「语音突然彻底不出声，重启才好」。
        lock (_workerGate)
        {
            if (_worker is { IsCompleted: false }) return;
            try { _cts?.Dispose(); } catch { }
            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            _worker = Task.Run(() => LoopAsync(token));
        }
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var job in _queue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                // 停止 / 新的轮次已经把这一代作废：别再花钱合成，也别再播出来
                lock (_gate)
                {
                    if (_gen.TryGetValue(job.Sid, out int cur) && cur != job.Gen) continue;
                }
                if (Tts == null) continue;
                var sw = System.Diagnostics.Stopwatch.StartNew();
                string? path = await Tts.SpeakAsync(job.Text, null, ct, job.Dir).ConfigureAwait(false);
                sw.Stop();
                var part = new Part
                {
                    Seq = job.Seq,
                    Path = path ?? "",
                    Text = job.Text,
                    Ms = (int)sw.ElapsedMilliseconds,
                    Error = path == null ? Tts.LastError : "",
                };
                try { PartReady?.Invoke(job.Sid, part); } catch { }
            }
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    /// <summary>新的一轮答话：清掉上一次的缓冲、换一个轮次目录。</summary>
    public void BeginTurn(int sid, string turnId)
    {
        lock (_gate)
        {
            _buf[sid] = new StringBuilder();
            _seq[sid] = 0;
            _chars[sid] = 0;
            // 新一轮开始 = 上一轮作废：队列里还没合成的那几句不要再念
            _gen[sid] = (_gen.TryGetValue(sid, out int g) ? g : 0) + 1;
            string dir = "";
            if (!string.IsNullOrWhiteSpace(RootDir))
            {
                dir = Path.Combine(RootDir, sid.ToString(), Safe(turnId));
                try { Directory.CreateDirectory(dir); } catch { dir = ""; }
            }
            _dir[sid] = dir;
        }
    }

    /// <summary>
    /// 喂一段增量正文：里面出现句号/问号/换行就切出来送合成。
    ///
    /// 切之前先做两件事，不然会念出一堆不该念的东西：
    ///   1. 围栏代码块（```…```）整段丢掉 —— 它是按字收费的，念代码对听的人纯属噪音；
    ///   2. 链接 / 行内代码换成它们的正文 —— 否则「[链接](https://…)」会被念成网址字母。
    /// 未闭合的围栏只处理它前面的部分：正在收的代码块既不念，也不在里面断句。
    /// </summary>
    public void Feed(int sid, string delta)
    {
        if (!Ready || string.IsNullOrEmpty(delta)) return;
        lock (_gate)
        {
            // 静音期间 BeginTurn 会被跳过（Ready=false），取消静音后第一次 Feed 可能没有目录 ——
            // 那样音频会落到系统临时目录，data\voice 里既找不到、界面也点不到「重播」。
            if (!_buf.TryGetValue(sid, out var sb)) { sb = new StringBuilder(); _buf[sid] = sb; }
            if (!_dir.ContainsKey(sid)) _dir[sid] = NewTurnDir(sid);
            sb.Append(delta);

            string text = StripFences(sb.ToString());
            if (text.Length != sb.Length) { sb.Clear(); sb.Append(text); }

            while (true)
            {
                string cur = sb.ToString();
                // 还没闭合的围栏：只念它之前的部分
                int open = cur.IndexOf("```", StringComparison.Ordinal);
                string usable = open >= 0 ? cur[..open] : cur;
                int cut = FindCut(usable);
                if (cut <= 0) break;
                string seg = Inline(usable[..cut]).Trim();
                sb.Remove(0, cut);
                Enqueue(sid, seg);
            }
        }
    }

    /// <summary>去掉已经闭合的围栏代码块；未闭合的留着（调用方只念它前面的部分）。</summary>
    private static string StripFences(string s)
    {
        while (true)
        {
            int a = s.IndexOf("```", StringComparison.Ordinal);
            if (a < 0) return s;
            int b = s.IndexOf("```", a + 3, StringComparison.Ordinal);
            if (b < 0) return s;
            s = s.Remove(a, b + 3 - a);
        }
    }

    /// <summary>行内标记就地展开：链接留正文、行内代码留内容、URL 换成一个词。</summary>
    private static string Inline(string s)
    {
        s = Regex.Replace(s, @"!\[[^\]]*\]\([^)]*\)", " ");
        s = Regex.Replace(s, @"\[([^\]]*)\]\([^)]*\)", "$1");
        s = Regex.Replace(s, @"`([^`]*)`", "$1");
        s = Regex.Replace(s, @"https?://\S+", "链接");
        return s;
    }

    /// <summary>一轮结束：把剩下的半句也念掉。</summary>
    public void EndTurn(int sid)
    {
        if (!Ready) return;
        lock (_gate)
        {
            if (!_buf.TryGetValue(sid, out var sb)) return;
            // 和 Feed 一样先剪掉代码块：一轮如果停在没闭合的 ``` 里（或者整段就是代码），
            // 以前这里会把代码原样念出来 —— 既难听，还按字收费。
            string rest = StripFences(sb.ToString());
            int open = rest.IndexOf("```", StringComparison.Ordinal);
            if (open >= 0) rest = rest[..open];
            sb.Clear();
            Enqueue(sid, rest);
        }
    }

    /// <summary>打断（用户按了停止、或者新一轮覆盖）：排队里没合成的丢掉，缓冲清空。</summary>
    public void Cancel(int sid)
    {
        lock (_gate)
        {
            if (_buf.TryGetValue(sid, out var sb)) sb.Clear();
            _seq[sid] = 0;
            // 这两行是「说停就停」的关键：
            //   _gen++   —— 队列里上一代还没合成的句子，worker 取出来会直接丢弃；
            //   _chars=0 —— 重置本轮字数上限，否则上一轮念满 3000 字之后，
            //               新的一轮会一句都不念（看着像「语音坏了」）。
            _gen[sid] = (_gen.TryGetValue(sid, out int g) ? g : 0) + 1;
            _chars[sid] = 0;
        }
    }

    /// <summary>按当前时间给这个会话开一个轮次目录（拿不到就返回空，调用方落临时目录）。</summary>
    private string NewTurnDir(int sid)
    {
        if (string.IsNullOrWhiteSpace(RootDir)) return "";
        try
        {
            string dir = Path.Combine(RootDir, sid.ToString(), Safe(DateTime.Now.ToString("yyyyMMdd-HHmmss")));
            Directory.CreateDirectory(dir);
            return dir;
        }
        catch { return ""; }
    }

    private void Enqueue(int sid, string seg)
    {
        if (string.IsNullOrWhiteSpace(seg)) return;
        string clean = Clean(seg);
        if (clean.Length < 2) return;

        _chars.TryGetValue(sid, out int used);
        if (used >= MaxCharsPerTurn) return;                 // 这一轮念够了，剩下的不再花钱
        int room = MaxCharsPerTurn - used;
        if (clean.Length > room) clean = clean[..room];
        _chars[sid] = used + clean.Length;

        int seq = _seq.TryGetValue(sid, out int n) ? n : 0;
        _seq[sid] = seq + 1;
        int gen = _gen.TryGetValue(sid, out int gv) ? gv : 0;
        _dir.TryGetValue(sid, out string? dir);

        _queue.Writer.TryWrite(new Job(sid, clean, seq, dir ?? "", gen));
        Start();
    }

    /// <summary>
    /// 找第一个可以断开的位置：句末标点之后，或者长到一定程度就在逗号处断。
    /// 返回切点（不含）；0 = 还不到能断的时候。
    /// </summary>
    private static int FindCut(string s)
    {
        // 括号 / 方括号里的标点不算断句点：链接和行内代码被拆成两半，念出来就是乱码
        int depth = 0;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c is '[' or '(') depth++;
            else if (c is ']' or ')') depth = Math.Max(0, depth - 1);

            bool outside = depth == 0;
            if (outside && c is '。' or '！' or '？' or '；' or '!' or '?' or ';' or '\n')
                return i + 1;
            if (outside && c == '.' && (i + 1 >= s.Length || char.IsWhiteSpace(s[i + 1]))) return i + 1;
            if (outside && (c == '，' || c == ',') && i >= 80) return i + 1;
            if (i >= 160) return i;                           // 兜底：太长就硬断（宁可断在半句）
        }
        return 0;
    }

    /// <summary>
    /// 朗读前的清洗：代码块、表格、链接、强调符号都不该被念出来。
    /// 「`npm install`」念成「npm install」，代码块整段丢掉 —— 念代码对听的人是噪音，还照样按字收费。
    /// </summary>
    private static string Clean(string s)
    {
        s = Regex.Replace(s, @"```[\s\S]*?```", " ", RegexOptions.Compiled);
        s = Regex.Replace(s, @"`([^`]*)`", "$1");
        s = Regex.Replace(s, @"!\[[^\]]*\]\([^)]*\)", " ");
        s = Regex.Replace(s, @"\[([^\]]*)\]\([^)]*\)", "$1");
        s = Regex.Replace(s, @"https?://\S+", "链接");
        s = Regex.Replace(s, @"^\s*[|#>*\-\u2022]+\s*", "", RegexOptions.Multiline);
        s = Regex.Replace(s, @"[*_~]{1,3}", "");
        s = Regex.Replace(s, @"\s+", " ");
        return s.Trim();
    }

    private static string Safe(string s)
    {
        foreach (char c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
        return s.Length > 40 ? s[..40] : s;
    }

    public void Dispose()
    {
        lock (_workerGate)
        {
            try { _cts?.Cancel(); } catch { }
            try { _cts?.Dispose(); } catch { }
            _cts = null;
        }
        try { _queue.Writer.TryComplete(); } catch { }
    }
}
