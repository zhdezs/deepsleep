using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace TrollWrangler;

/// <summary>
/// 运行轨迹：把「模型看到的每一步」按时间追加成 JSONL，一天一个文件。
///
/// 对标 DeepSeek Harness 的 append-only session log / Trajectory 视图 —— 它记的是
/// 提示词、思考、工具调用与结果、子代理调度、每一次上下文注入；这里记的是同等关键的那几项：
/// 每次工具调用（名字、参数摘要、耗时、成败、结果大小）和每次模型调用（模型、token、耗时）。
///
/// 只写不读也值：用户问「刚才那步到底为什么失败」，或者要复现一个偶发 bug 时，聊天记录
/// 只有一个气泡，轨迹里才有耗时、真实退出码和先后顺序。
///
/// 落盘：data/traces/2026-12-10.jsonl；只保留最近 14 天，超期自动删。
/// </summary>
public sealed class TraceStore
{
    private const int KeepDays = 14;
    private readonly string _dir;
    private readonly object _lock = new();
    private DateTime _lastSweep = DateTime.MinValue;

    /// <summary>中文直出，不转成 \uXXXX —— 轨迹是给人看的，一屏 \u5199 就没法排查了。</summary>
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public TraceStore(string dataDir)
        => _dir = Path.Combine(dataDir, "traces");

    /// <summary>目录（设置页要显示「轨迹在哪」时用）。</summary>
    public string Dir => _dir;

    /// <summary>记一条。任何异常都吞掉：轨迹是旁路，绝不能因为它把主流程搞崩。</summary>
    public void Write(int sid, int turn, string kind, string name,
                      string arg = "", long ms = 0, bool ok = true,
                      int outChars = 0, string note = "")
    {
        try
        {
            lock (_lock)
            {
                Directory.CreateDirectory(_dir);
                SweepIfNeeded();
                var row = new
                {
                    t = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"),
                    sid,
                    turn,
                    kind,
                    name,
                    arg = Clip(arg, 300),
                    ms,
                    ok,
                    outChars,
                    note = Clip(note, 200),
                };
                string line = JsonSerializer.Serialize(row, JsonOpts) + "\n";
                File.AppendAllText(Path.Combine(_dir, DateTime.Now.ToString("yyyy-MM-dd") + ".jsonl"),
                                   line, new UTF8Encoding(false));
            }
        }
        catch { }
    }

    /// <summary>今天这个文件的路径（界面「打开轨迹」用）。</summary>
    public string TodayFile => Path.Combine(_dir, DateTime.Now.ToString("yyyy-MM-dd") + ".jsonl");

    /// <summary>已有轨迹的日期（文件名去掉 .jsonl），新的在前。</summary>
    public List<string> Dates()
    {
        var list = new List<string>();
        try
        {
            if (Directory.Exists(_dir))
                foreach (string f in Directory.GetFiles(_dir, "*.jsonl"))
                    list.Add(Path.GetFileNameWithoutExtension(f));
        }
        catch { }
        list.Sort(StringComparer.Ordinal);
        list.Reverse();
        return list;
    }

    /// <summary>读最近的一段轨迹（默认当天）。读的是磁盘上的真实记录，不是内存缓存 —— 排查问题时不能有「只是界面没刷新」这种歧义。</summary>
    public List<TraceRow> Read(string date, int sid, string kind, bool onlyFailed, int limit)
    {
        var rows = new List<TraceRow>();
        try
        {
            if (string.IsNullOrWhiteSpace(date)) date = DateTime.Now.ToString("yyyy-MM-dd");
            string file = Path.Combine(_dir, date + ".jsonl");
            if (!File.Exists(file)) return rows;
            limit = Math.Clamp(limit, 1, 2000);
            foreach (string line in File.ReadLines(file))
            {
                if (line.Length == 0) continue;
                TraceRow? row = Parse(line);
                if (row == null) continue;
                if (sid > 0 && row.Sid != sid) continue;
                if (kind.Length > 0 && !row.Kind.Equals(kind, StringComparison.OrdinalIgnoreCase)) continue;
                if (onlyFailed && row.Ok) continue;
                rows.Add(row);
                // 只留最近 limit 条：轨迹文件可能上万行，界面只要尾巴
                if (rows.Count > limit) rows.RemoveAt(0);
            }
        }
        catch { }
        rows.Reverse();   // 新的在最上面
        return rows;
    }

    private static TraceRow? Parse(string line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object) return null;
            return new TraceRow
            {
                T = Str(r, "t"),
                Sid = Int(r, "sid"),
                Turn = Int(r, "turn"),
                Kind = Str(r, "kind"),
                Name = Str(r, "name"),
                Arg = Str(r, "arg"),
                Ms = Int(r, "ms"),
                Ok = r.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True,
                OutChars = Int(r, "outChars"),
                Note = Str(r, "note"),
            };
        }
        catch { return null; }
    }

    private static string Str(JsonElement r, string name)
        => r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static int Int(JsonElement r, string name)
        => r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int i) ? i : 0;

    /// <summary>一条轨迹（字段名和 jsonl 里的短键对应，界面直接拿去渲染）。</summary>
    public sealed class TraceRow
    {
        public string T { get; set; } = "";
        public int Sid { get; set; }
        public int Turn { get; set; }
        public string Kind { get; set; } = "";
        public string Name { get; set; } = "";
        public string Arg { get; set; } = "";
        public int Ms { get; set; }
        public bool Ok { get; set; }
        public int OutChars { get; set; }
        public string Note { get; set; } = "";
    }

    private static string Clip(string? s, int max)
    {
        if (string.IsNullOrEmpty(s)) return "";
        s = s.Replace('\r', ' ').Replace('\n', ' ');
        return s.Length <= max ? s : s[..max] + "…";
    }

    /// <summary>一天最多扫一次旧文件，别每条都去枚举目录。</summary>
    private void SweepIfNeeded()
    {
        if ((DateTime.Now - _lastSweep).TotalHours < 6) return;
        _lastSweep = DateTime.Now;
        try
        {
            var cutoff = DateTime.Now.Date.AddDays(-KeepDays);
            foreach (string f in Directory.GetFiles(_dir, "*.jsonl"))
            {
                try { if (File.GetLastWriteTime(f) < cutoff) File.Delete(f); } catch { }
            }
        }
        catch { }
    }
}
