using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace TrollWrangler;

/// <summary>工作流里的一个节点。型别见 <see cref="WfNodeType"/>。</summary>
public sealed class WfNode
{
    public string Id { get; set; } = "";
    /// <summary>text / image / video / clip / code / output</summary>
    public string Type { get; set; } = "text";
    public double X { get; set; }
    public double Y { get; set; }

    /// <summary>text 节点的正文；其它节点可放备注。</summary>
    public string Text { get; set; } = "";
    /// <summary>image / clip 节点：本地图片或视频路径（上传 / 设计稿 / 生成图都走这里）。</summary>
    public string Path { get; set; } = "";
    /// <summary>给界面显示用的可访问 URL（本地路径转出来的，前端自己填）。</summary>
    public string Url { get; set; } = "";
    /// <summary>video 节点：提示词（留空则取上游 text 节点）。</summary>
    public string Prompt { get; set; } = "";
    /// <summary>code 节点：Python 脚本正文（自己画帧，本地编码成片段，不调视频接口）。</summary>
    public string Code { get; set; } = "";
    /// <summary>
    /// code 节点的第二种用法：渲染命令（任意可执行命令 / 脚本）。
    /// 可用占位符 {out} {frames} {dir} {from} {dur} {fps} {w} {h} {total} {work}；上游文字走环境变量 DS_TEXT。
    /// </summary>
    public string Cmd { get; set; } = "";
    /// <summary>画幅比例：16:9 / 9:16 / 1:1，或 WxH 像素。</summary>
    public string Ratio { get; set; } = "16:9";
    /// <summary>期望时长（秒）。不支持的接口会忽略。</summary>
    public int Duration { get; set; } = 5;
    /// <summary>留空 = 用「设置 → 视频」里配的模型。</summary>
    public string Model { get; set; } = "";
}

/// <summary>一条连线。Port 目前用于区分首帧/尾帧这类输入口。</summary>
public sealed class WfEdge
{
    public string From { get; set; } = "";
    public string To { get; set; } = "";
    public string Port { get; set; } = "";
}

public sealed class WorkflowDoc
{
    public string Id { get; set; } = "";
    public int Sid { get; set; }
    public string Name { get; set; } = "未命名工作流";
    public string Updated { get; set; } = "";
    public List<WfNode> Nodes { get; set; } = new();
    public List<WfEdge> Edges { get; set; } = new();
}

public static class WfNodeType
{
    public const string Text = "text";
    public const string Image = "image";
    public const string Video = "video";
    /// <summary>剪辑素材：本地视频或图片，按连线顺序进成片。</summary>
    public const string Clip = "clip";
    /// <summary>代码动画：脚本自己画帧，本地 ffmpeg 编成片段 —— 不调视频接口，也不要 Key。</summary>
    public const string Code = "code";
    public const string Output = "output";
}

/// <summary>
/// 视频工作流仓库：<c>data/workflows/&lt;sid&gt;/&lt;id&gt;.json</c>，一份工作流一个文件。
/// 直接用前端传上来的整份 JSON 落盘 —— 节点位置、连线、参数都不需要后端理解。
/// </summary>
public static class WorkflowStore
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string RootOf(string dataDir) => Path.Combine(dataDir, "workflows");
    private static string DirOf(string dataDir, int sid) => Path.Combine(RootOf(dataDir), sid.ToString());

    private static string FileOf(string dataDir, int sid, string id)
        => Path.Combine(DirOf(dataDir, sid), Safe(id) + ".json");

    /// <summary>id 只留安全字符，避免前端传个 ../../ 把文件写到别处去。</summary>
    private static string Safe(string id)
    {
        var sb = new StringBuilder();
        foreach (char ch in (id ?? "").Trim())
            if (char.IsLetterOrDigit(ch) || ch == '-' || ch == '_') sb.Append(ch);
        return sb.Length == 0 ? "wf" : sb.ToString();
    }

    public static List<WorkflowDoc> Load(string dataDir, int sid)
    {
        var list = new List<WorkflowDoc>();
        try
        {
            string dir = DirOf(dataDir, sid);
            if (!Directory.Exists(dir)) return list;
            foreach (string f in Directory.GetFiles(dir, "*.json"))
            {
                try
                {
                    var doc = JsonSerializer.Deserialize<WorkflowDoc>(File.ReadAllText(f, Encoding.UTF8), JsonOpts);
                    if (doc == null) continue;
                    if (string.IsNullOrWhiteSpace(doc.Id)) doc.Id = Path.GetFileNameWithoutExtension(f);
                    doc.Sid = sid;
                    list.Add(doc);
                }
                catch { /* 单个坏文件不该让整张列表消失 */ }
            }
        }
        catch { }
        return list.OrderByDescending(d => d.Updated, StringComparer.Ordinal).ToList();
    }

    public static WorkflowDoc? Get(string dataDir, int sid, string id)
    {
        try
        {
            string f = FileOf(dataDir, sid, id);
            if (!File.Exists(f)) return null;
            var doc = JsonSerializer.Deserialize<WorkflowDoc>(File.ReadAllText(f, Encoding.UTF8), JsonOpts);
            if (doc != null) doc.Sid = sid;
            return doc;
        }
        catch { return null; }
    }

    public static WorkflowDoc Save(string dataDir, WorkflowDoc doc)
    {
        if (string.IsNullOrWhiteSpace(doc.Id)) doc.Id = "wf_" + Guid.NewGuid().ToString("N")[..10];
        doc.Updated = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
        Directory.CreateDirectory(DirOf(dataDir, doc.Sid));
        File.WriteAllText(FileOf(dataDir, doc.Sid, doc.Id),
            JsonSerializer.Serialize(doc, JsonOpts), new UTF8Encoding(false));
        return doc;
    }

    public static void Delete(string dataDir, int sid, string id)
    {
        try
        {
            string f = FileOf(dataDir, sid, id);
            if (File.Exists(f)) File.Delete(f);
        }
        catch { }
    }
}
