using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TrollWrangler;

/// <summary>
/// 文件检查点：AI 每次要覆盖 / 新建文件之前，先把原样留一份快照，写坏了能原地退回。
///
/// 为什么要它：写入文件是整体覆盖，模型一旦看错上下文就会把用户几千行的代码抹成几十行，
/// 而且没有任何撤销手段 —— 这是 agent 用起来最吓人的一处。Claude Code 的 Checkpoints / Rewind
/// 解决的就是这件事；这里做同一件事，但落在磁盘上，进程重启也能退。
///
/// 存储：data/checkpoints/s&lt;会话&gt;/index.json + 每次快照一个文件。
/// 规则：
///   - 同一会话、同一路径、内容没变 → 不重复备份（省空间，列表也不会被刷屏）；
///   - 新建文件也记一条（Existed=false），回退 = 把这个新建的文件删掉；
///   - 单文件超过 32MB 不备份（拷一份几十兆的模型/素材没有意义），会明确告诉调用方；
///   - 每个会话最多留 120 条，超出按最早删。
/// </summary>
public sealed class CheckpointStore
{
    private const int MaxPerSession = 120;
    private const long MaxFileBytes = 32L * 1024 * 1024;

    private readonly string _root;
    private readonly object _lock = new();

    public CheckpointStore(string dataDir)
        => _root = Path.Combine(dataDir, "checkpoints");

    /// <summary>一条检查点记录。</summary>
    public sealed class Entry
    {
        public int Seq { get; set; }
        public string Path { get; set; } = "";
        public string Backup { get; set; } = "";
        public string Tool { get; set; } = "";
        public string Time { get; set; } = "";
        public long Bytes { get; set; }
        /// <summary>true = 快照时文件已存在（回退 = 还原内容）；false = 当时还没有（回退 = 删掉）。</summary>
        public bool Existed { get; set; }
        /// <summary>内容哈希，用来判断「同一个文件没改过就别重复备份」。</summary>
        public string Hash { get; set; } = "";
        /// <summary>是否已经被回退过（列表里标出来，避免反复退同一格）。</summary>
        public bool Reverted { get; set; }
    }

    /// <summary>快照结果：成功返回记录；文件太大 / 路径不合法返回 null，Out 参数给出原因。</summary>
    public Entry? Snapshot(int sid, string path, string tool, out string note)
    {
        note = "";
        try
        {
            string full = Normalize(path);
            if (full.Length == 0) { note = "路径不合法，没有留检查点。"; return null; }
            string dir = SessionDir(sid);
            Directory.CreateDirectory(dir);

            lock (_lock)
            {
                var index = ReadIndex(dir);
                bool exists = File.Exists(full);
                long len = exists ? new FileInfo(full).Length : 0;
                string hash = exists ? HashOf(full) : "";

                // 同一路径最近一条内容完全一样 → 不重复备份（连续写同一份内容很常见）
                var last = index.LastOrDefault(e => string.Equals(e.Path, full, StringComparison.OrdinalIgnoreCase));
                if (last != null && last.Existed == exists &&
                    string.Equals(last.Hash, hash, StringComparison.Ordinal))
                {
                    note = "";
                    return last;
                }
                if (exists && len > MaxFileBytes)
                {
                    note = $"文件 {len / 1024 / 1024}MB 超过 32MB，没有留检查点（大文件不做快照）。";
                    return null;
                }

                int seq = index.Count == 0 ? 1 : index.Max(e => e.Seq) + 1;
                string backup = "";
                if (exists)
                {
                    backup = seq + "_" + SafeName(System.IO.Path.GetFileName(full));
                    File.Copy(full, System.IO.Path.Combine(dir, backup), true);
                }
                var entry = new Entry
                {
                    Seq = seq,
                    Path = full,
                    Backup = backup,
                    Tool = tool ?? "",
                    Existed = exists,
                    Bytes = len,
                    Hash = hash,
                    Time = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                };
                index.Add(entry);
                Trim(dir, index);
                WriteIndex(dir, index);
                note = "";
                return entry;
            }
        }
        catch (Exception ex)
        {
            note = "留检查点失败：" + ex.Message;
            return null;
        }
    }

    /// <summary>某个会话的检查点（新的在后）。</summary>
    public List<Entry> List(int sid, int limit = 0)
    {
        try
        {
            var index = ReadIndex(SessionDir(sid));
            return limit > 0 && index.Count > limit
                ? index.GetRange(index.Count - limit, limit)
                : index;
        }
        catch { return new List<Entry>(); }
    }

    /// <summary>给模型看的清单文本。</summary>
    public string Describe(int sid, int limit = 15)
    {
        var list = List(sid, limit);
        if (list.Count == 0)
            return "这个会话还没有检查点。检查点会在「写入文件」覆盖/新建之前自动生成，也只能退回到有检查点的状态。";
        var sb = new StringBuilder();
        sb.AppendLine($"本会话最近的 {list.Count} 个检查点（序号越大越新）：");
        foreach (var e in list)
        {
            string flag = e.Reverted ? "（已回退过）" : "";
            sb.AppendLine($"  #{e.Seq} {e.Time} · {e.Tool} · {(e.Existed ? "覆盖前" : "新建前")} · " +
                          $"{e.Path}（{e.Bytes} 字节）{flag}");
        }
        sb.AppendLine();
        sb.Append("回退用：{\"操作\":\"回退\",\"序号\":N}；不复原内容只看清单就用默认的「列表」。");
        return sb.ToString();
    }

    /// <summary>回退到某一条检查点。seq ≤ 0 表示回退到最近一条。</summary>
    public string Restore(int sid, int seq)
    {
        try
        {
            string dir = SessionDir(sid);
            List<Entry> index;
            Entry? e;
            lock (_lock)
            {
                index = ReadIndex(dir);
                e = seq <= 0
                    ? index.LastOrDefault()
                    : index.FirstOrDefault(x => x.Seq == seq);
                if (e == null)
                    return seq <= 0
                        ? "这个会话还没有检查点，没有可回退的状态。"
                        : $"找不到第 {seq} 号检查点。先用「检查点」看一遍清单（序号从 1 开始）。";
            }

            // 回退本身也要能撤销：先把当前状态留一格，再改文件
            Snapshot(sid, e.Path, "回退前", out _);

            if (e.Existed)
            {
                string bak = System.IO.Path.Combine(dir, e.Backup);
                if (!File.Exists(bak))
                    return $"第 {e.Seq} 号检查点的备份文件丢了：{bak}（可能是被清理掉了，退不了这一格）。";
                string? parent = System.IO.Path.GetDirectoryName(e.Path);
                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                File.Copy(bak, e.Path, true);
                MarkReverted(dir, e.Seq);
                return $"已回退：{e.Path} 还原成 {e.Time} 的状态（{e.Bytes} 字节，那次改动来自「{e.Tool}」）。" +
                       "回退前的状态也已留了一格，退错了还能再退回来。";
            }

            if (File.Exists(e.Path))
            {
                File.Delete(e.Path);
                MarkReverted(dir, e.Seq);
                return $"已回退：删除 {e.Path}（它是在 {e.Time} 之后由「{e.Tool}」新建的）。";
            }
            return $"{e.Path} 本来就不存在，这一格不用退。";
        }
        catch (Exception ex)
        {
            return "回退失败：" + ex.Message;
        }
    }

    /// <summary>清掉某个会话的全部检查点（换任务、重开对话时用）。</summary>
    public string Clear(int sid)
    {
        try
        {
            string dir = SessionDir(sid);
            if (!Directory.Exists(dir)) return "这个会话本来就没有检查点。";
            int n = ReadIndex(dir).Count;
            Directory.Delete(dir, true);
            return $"已清掉这个会话的 {n} 个检查点。";
        }
        catch (Exception ex) { return "清理失败：" + ex.Message; }
    }

    // ---- 内部 ----

    private string SessionDir(int sid) => System.IO.Path.Combine(_root, "s" + sid);

    private static string Normalize(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        try { return System.IO.Path.GetFullPath(path); }
        catch { return ""; }
    }

    private static string HashOf(string full)
    {
        try
        {
            using var fs = File.OpenRead(full);
            using var sha = SHA256.Create();
            return Convert.ToHexString(sha.ComputeHash(fs));
        }
        catch { return ""; }
    }

    /// <summary>备份文件名不能带路径分隔符和怪字符，否则 Windows 上直接写失败。</summary>
    private static string SafeName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "file";
        var sb = new StringBuilder(name.Length);
        foreach (char c in name)
            sb.Append(c is '<' or '>' or ':' or '"' or '/' or '\\' or '|' or '?' or '*' ? '_' : c);
        string s = sb.ToString();
        return s.Length > 80 ? s[^80..] : s;
    }

    private static List<Entry> ReadIndex(string dir)
    {
        string p = System.IO.Path.Combine(dir, "index.json");
        if (!File.Exists(p)) return new List<Entry>();
        try
        {
            return JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(p, Encoding.UTF8))
                   ?? new List<Entry>();
        }
        catch { return new List<Entry>(); }
    }

    private static void WriteIndex(string dir, List<Entry> index)
    {
        string p = System.IO.Path.Combine(dir, "index.json");
        try { AtomicFile.WriteAllText(p, JsonSerializer.Serialize(index)); }
        catch { }
    }

    private static void MarkReverted(string dir, int seq)
    {
        var index = ReadIndex(dir);
        var e = index.FirstOrDefault(x => x.Seq == seq);
        if (e == null) return;
        e.Reverted = true;
        WriteIndex(dir, index);
    }

    /// <summary>超出上限就按最早的删，快照文件一起删 —— 否则 data 目录会慢慢涨到几个 G。</summary>
    private static void Trim(string dir, List<Entry> index)
    {
        while (index.Count > MaxPerSession)
        {
            var old = index[0];
            index.RemoveAt(0);
            try
            {
                if (!string.IsNullOrEmpty(old.Backup))
                {
                    string f = System.IO.Path.Combine(dir, old.Backup);
                    if (File.Exists(f)) File.Delete(f);
                }
            }
            catch { }
        }
    }
}
