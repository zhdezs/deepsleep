using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace TrollWrangler;

/// <summary>页面里摆好的一张素材：位置和大小都是 0~1 的相对值，换画布尺寸也不会跑位。</summary>
public sealed class PptPlacement
{
    /// <summary>对应的素材节点 Id。</summary>
    public string Asset { get; set; } = "";
    public double X { get; set; }
    public double Y { get; set; }
    public double W { get; set; } = 0.4;
    public double H { get; set; } = 0.4;
}

/// <summary>理解成画布上的一个块：素材（图片）或页面（一页幻灯片）。</summary>
public sealed class PptNode
{
    public string Id { get; set; } = "";
    /// <summary>asset / page</summary>
    public string Type { get; set; } = "asset";
    public double X { get; set; }
    public double Y { get; set; }
    /// <summary>素材节点的本地文件。</summary>
    public string Path { get; set; } = "";
    /// <summary>预览用 URL（内核把本地文件映射成 /media 链接，前端自己填）。</summary>
    public string Url { get; set; } = "";
    /// <summary>素材名 / 页面标题。</summary>
    public string Name { get; set; } = "";
    /// <summary>页面节点的底色（#rrggbb）。</summary>
    public string Bg { get; set; } = "#ffffff";
    /// <summary>页面节点里摆好的素材。</summary>
    public List<PptPlacement> Items { get; set; } = new();
}

public sealed class PptEdge
{
    public string From { get; set; } = "";
    public string To { get; set; } = "";
}

public sealed class PptDoc
{
    public string Id { get; set; } = "";
    public int Sid { get; set; }
    public string Name { get; set; } = "未命名演示";
    public string Updated { get; set; } = "";
    /// <summary>页面画布的基准尺寸（16:9）。导出时按这个比例渲染。</summary>
    public double W { get; set; } = 1280;
    public double H { get; set; } = 720;
    public List<PptNode> Nodes { get; set; } = new();
    public List<PptEdge> Edges { get; set; } = new();
}

public static class PptNodeType
{
    public const string Asset = "asset";
    public const string Page = "page";
}

/// <summary>
/// PPT 画布仓库：<c>data/ppt/&lt;sid&gt;/&lt;id&gt;.json</c>，导出产物放 <c>data/ppt/&lt;sid&gt;/exports/</c>。
/// 和视频工作流一样，整份 JSON 由前端传上来直接落盘，后端只理解「页面顺序」和「页里摆了谁」。
/// </summary>
public static class PptStore
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string RootOf(string dataDir) => Path.Combine(dataDir, "ppt");
    public static string DirOf(string dataDir, int sid) => Path.Combine(RootOf(dataDir), sid.ToString());
    private static string FileOf(string dataDir, int sid, string id) => Path.Combine(DirOf(dataDir, sid), id + ".json");

    public static List<PptDoc> Load(string dataDir, int sid)
    {
        var list = new List<PptDoc>();
        try
        {
            string dir = DirOf(dataDir, sid);
            if (!Directory.Exists(dir)) return list;
            foreach (var f in Directory.GetFiles(dir, "*.json"))
            {
                try
                {
                    var doc = JsonSerializer.Deserialize<PptDoc>(File.ReadAllText(f, Encoding.UTF8), JsonOpts);
                    if (doc != null && !string.IsNullOrWhiteSpace(doc.Id)) list.Add(doc);
                }
                catch { }
            }
            list = list.OrderByDescending(d => d.Updated, StringComparer.Ordinal).ToList();
        }
        catch { }
        return list;
    }

    public static PptDoc? Get(string dataDir, int sid, string id)
    {
        try
        {
            string p = FileOf(dataDir, sid, id);
            if (!File.Exists(p)) return null;
            return JsonSerializer.Deserialize<PptDoc>(File.ReadAllText(p, Encoding.UTF8), JsonOpts);
        }
        catch { return null; }
    }

    public static void Save(string dataDir, PptDoc doc)
    {
        string dir = DirOf(dataDir, doc.Sid);
        Directory.CreateDirectory(dir);
        doc.Updated = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
        AtomicFile.WriteAllText(FileOf(dataDir, doc.Sid, doc.Id), JsonSerializer.Serialize(doc, JsonOpts));
    }

    public static void Delete(string dataDir, int sid, string id)
    {
        try
        {
            string p = FileOf(dataDir, sid, id);
            if (File.Exists(p)) File.Delete(p);
        }
        catch { }
    }

    /// <summary>新建一份空演示：默认给一页，省得用户还要先点「加页面」。</summary>
    public static PptDoc Create(int sid, string? name)
    {
        var doc = new PptDoc
        {
            Id = "p" + Guid.NewGuid().ToString("N")[..8],
            Sid = sid,
            Name = string.IsNullOrWhiteSpace(name) ? "未命名演示" : name!.Trim(),
        };
        doc.Nodes.Add(new PptNode
        {
            Id = "pg" + Guid.NewGuid().ToString("N")[..6],
            Type = PptNodeType.Page,
            Name = "第 1 页",
            X = 360,
            Y = 120,
        });
        return doc;
    }

    /// <summary>
    /// 页面顺序：页面节点之间按连线串成一条链。
    /// 找不到唯一「链头」（有多个起点、或有环）时，退回按画布 X 从左到右排，保证导出永远有结果。
    /// </summary>
    public static List<PptNode> OrderedPages(PptDoc doc)
    {
        var pages = doc.Nodes.Where(n => n.Type == PptNodeType.Page).ToList();
        if (pages.Count <= 1) return pages;

        var ids = pages.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
        var edges = doc.Edges.Where(e => ids.Contains(e.From) && ids.Contains(e.To) && e.From != e.To).ToList();
        var next = new Dictionary<string, string>(StringComparer.Ordinal);
        var indeg = pages.ToDictionary(p => p.Id, _ => 0, StringComparer.Ordinal);
        foreach (var e in edges)
        {
            // 一个节点只认第一条出边（画布上多连的线忽略，顺序不该有歧义）
            if (next.ContainsKey(e.From)) continue;
            next[e.From] = e.To;
            indeg[e.To] = indeg.TryGetValue(e.To, out var v) ? v + 1 : 1;
        }

        var heads = pages.Where(p => !indeg.TryGetValue(p.Id, out var d) || d == 0)
                         .OrderBy(p => p.X).ThenBy(p => p.Y).ToList();
        var ordered = new List<PptNode>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var h in heads)
        {
            var cur = h;
            while (cur != null && seen.Add(cur.Id))
            {
                ordered.Add(cur);
                cur = next.TryGetValue(cur.Id, out var nid)
                    ? pages.FirstOrDefault(p => p.Id == nid)
                    : null;
            }
            if (ordered.Count == pages.Count) break;
        }
        // 环、或有多条孤立链没走全：剩下的按位置补在后面
        foreach (var p in pages.OrderBy(p => p.X).ThenBy(p => p.Y))
            if (seen.Add(p.Id)) ordered.Add(p);
        return ordered;
    }
}
