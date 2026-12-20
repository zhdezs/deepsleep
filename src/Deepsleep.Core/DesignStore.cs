using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace TrollWrangler;

/// <summary>一份设计稿的某个版本。</summary>
public sealed class DesignRecord
{
    public string Id { get; set; } = "";
    public int Sid { get; set; }
    public string Name { get; set; } = "";
    /// <summary>同一份设计稿的稳定标识（由名字清洗而来），版本在它下面递增。</summary>
    public string Slug { get; set; } = "";
    public int Version { get; set; }
    public string HtmlPath { get; set; } = "";
    public string PngPath { get; set; } = "";
    public int Width { get; set; }
    public int Height { get; set; }
    /// <summary>这次改了什么（一句话）。</summary>
    public string Note { get; set; } = "";
    public string Created { get; set; } = "";
}

/// <summary>
/// 设计稿仓库：<c>data/designs/index.json</c> 记清单，HTML/PNG 按 <c>data/designs/&lt;sid&gt;/&lt;slug&gt;/vN.*</c> 落盘。
/// 同一份设计反复改时只递增版本，不覆盖旧版 —— 用户可以在面板里回看每一版。
/// </summary>
public static class DesignStore
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string RootOf(string dataDir) => Path.Combine(dataDir, "designs");
    private static string IndexOf(string dataDir) => Path.Combine(RootOf(dataDir), "index.json");

    public static List<DesignRecord> Load(string dataDir)
    {
        try
        {
            string p = IndexOf(dataDir);
            if (!File.Exists(p)) return new List<DesignRecord>();
            var list = JsonSerializer.Deserialize<List<DesignRecord>>(File.ReadAllText(p, Encoding.UTF8), JsonOpts);
            return list ?? new List<DesignRecord>();
        }
        catch { return new List<DesignRecord>(); }
    }

    public static void Save(string dataDir, List<DesignRecord> list)
    {
        try
        {
            Directory.CreateDirectory(RootOf(dataDir));
            File.WriteAllText(IndexOf(dataDir), JsonSerializer.Serialize(list, JsonOpts), new UTF8Encoding(false));
        }
        catch { /* 清单写不进去不该影响出稿本身 */ }
    }

    /// <summary>把名字变成能当目录名的 slug：去掉 Windows 非法字符，保留中英文数字。</summary>
    public static string SlugOf(string name)
    {
        var sb = new StringBuilder();
        foreach (char ch in (name ?? "").Trim())
        {
            if (char.IsLetterOrDigit(ch) || ch == '-' || ch == '_') sb.Append(ch);
            else if (char.IsWhiteSpace(ch)) sb.Append('-');
        }
        string s = sb.ToString().Trim('-', '_');
        if (s.Length == 0) s = "design";
        return s.Length > 40 ? s[..40] : s;
    }

    /// <summary>同一会话 + 同一 slug 的下一个版本号。</summary>
    public static int NextVersion(IEnumerable<DesignRecord> list, int sid, string slug) =>
        list.Where(r => r.Sid == sid && string.Equals(r.Slug, slug, StringComparison.OrdinalIgnoreCase))
            .Select(r => r.Version).DefaultIfEmpty(0).Max() + 1;

    /// <summary>某个会话的全部设计稿（新的在前）。</summary>
    public static List<DesignRecord> OfSession(string dataDir, int sid) =>
        Load(dataDir).Where(r => r.Sid == sid)
            .OrderByDescending(r => r.Created, StringComparer.Ordinal)
            .ToList();
}
