using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading.Tasks;

namespace TrollWrangler.Core;

/// <summary>
/// PPT 画布：素材节点 / 页面节点 / 页面之间的连线，导出成 .pptx。
/// 页面本身用 HTML 拼（1280×720），借本机浏览器渲染成整页 PNG，再塞进 <see cref="PptxWriter"/>。
/// </summary>
public sealed partial class Kernel
{
    private static readonly JsonSerializerOptions PptJsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>导出用的取消源：一次只允许一份导出在跑，换文件就取消上一份。</summary>
    private System.Threading.CancellationTokenSource _exportCt = new();

    private Dictionary<string, object?> PptJson(PptDoc d) => new()
    {
        ["id"] = d.Id,
        ["sid"] = d.Sid,
        ["name"] = d.Name,
        ["updated"] = d.Updated,
        ["w"] = d.W,
        ["h"] = d.H,
        ["nodes"] = d.Nodes.Select(n => new Dictionary<string, object?>
        {
            ["id"] = n.Id,
            ["type"] = n.Type,
            ["x"] = n.X,
            ["y"] = n.Y,
            ["name"] = n.Name,
            ["bg"] = n.Bg,
            ["path"] = n.Path,
            ["url"] = string.IsNullOrWhiteSpace(n.Url)
                ? ImageUrl(n.Path) : n.Url,
            ["items"] = n.Items.Select(i => new Dictionary<string, object?>
            {
                ["asset"] = i.Asset,
                ["x"] = i.X,
                ["y"] = i.Y,
                ["w"] = i.W,
                ["h"] = i.H,
            }).ToList(),
        }).ToList(),
        ["edges"] = d.Edges.Select(e => new { from = e.From, to = e.To }).ToList(),
    };

    private void EmitPptList(int sid)
    {
        var list = PptStore.Load(_dataDir, sid).Select(d => new
        {
            id = d.Id,
            name = d.Name,
            updated = d.Updated,
            pages = d.Nodes.Count(n => n.Type == PptNodeType.Page),
        }).ToList();
        Emit(new { ev = "pptList", sid, list });
    }

    private void EmitPpt(int sid, string id)
    {
        var doc = PptStore.Get(_dataDir, sid, id);
        if (doc == null)
        {
            Emit(new { ev = "toast", text = "这份 PPT 不见了，可能已被删除" });
            return;
        }
        Emit(new { ev = "ppt", sid, doc = PptJson(doc) });
    }

    /// <summary>新建：不直接落盘，交给界面拿到空文档先摆节点，保存时才写。</summary>
    private void NewPpt(int sid)
    {
        var doc = PptStore.Create(sid, null);
        Emit(new { ev = "ppt", sid, doc = PptJson(doc) });
        Emit(new { ev = "toast", text = "新建了一份演示：先加素材，再把素材拖进页面" });
    }

    private void SavePpt(int sid, JsonElement a)
    {
        try
        {
            if (!a.TryGetProperty("doc", out var d) || d.ValueKind != JsonValueKind.Object)
            {
                Emit(new { ev = "toast", text = "没收到画布内容" });
                return;
            }
            var doc = JsonSerializer.Deserialize<PptDoc>(d.GetRawText(), PptJsonOpts);
            if (doc == null || string.IsNullOrWhiteSpace(doc.Id))
            {
                Emit(new { ev = "toast", text = "画布内容不完整，没保存" });
                return;
            }
            doc.Sid = sid;
            if (string.IsNullOrWhiteSpace(doc.Name)) doc.Name = "未命名演示";
            PptStore.Save(_dataDir, doc);
            Emit(new { ev = "pptSaved", sid, id = doc.Id, updated = doc.Updated, name = doc.Name });
        }
        catch (Exception ex)
        {
            Emit(new { ev = "toast", text = "保存失败：" + ex.Message });
        }
    }

    private void DeletePpt(int sid, string id)
    {
        PptStore.Delete(_dataDir, sid, id);
        EmitPptList(sid);
        Emit(new { ev = "toast", text = "已删除这份演示" });
    }

    /// <summary>PPT 素材上传：和视频工作流同一个 uploads 目录，返回本地路径 + 可访问 URL。</summary>
    private void UploadPptImage(string? name, string? data)
    {
        if (string.IsNullOrWhiteSpace(data)) { Emit(new { ev = "toast", text = "没有收到图片数据" }); return; }
        try
        {
            string b64 = data;
            string ext = ".png";
            int comma = data.IndexOf(',');
            if (data.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && comma > 0)
            {
                string head = data[..comma];
                int semi = head.IndexOf(';');
                string mime = semi > 0 ? head[5..semi] : "";
                ext = mime.ToLowerInvariant() switch
                {
                    "image/jpeg" or "image/jpg" => ".jpg",
                    "image/webp" => ".webp",
                    "image/gif" => ".gif",
                    "image/bmp" => ".bmp",
                    _ => ".png",
                };
                b64 = data[(comma + 1)..];
            }
            byte[] bytes = Convert.FromBase64String(b64);
            if (bytes.Length == 0) { Emit(new { ev = "toast", text = "图片是空的" }); return; }
            if (bytes.Length > 60 * 1024 * 1024) { Emit(new { ev = "toast", text = "图片超过 60MB，先压一下" }); return; }

            string dir = Path.Combine(_dataDir, "uploads");
            Directory.CreateDirectory(dir);
            string stem = string.IsNullOrWhiteSpace(name) ? "ppt" : Path.GetFileNameWithoutExtension(name);
            foreach (char bad in Path.GetInvalidFileNameChars()) stem = stem.Replace(bad, '_');
            if (stem.Length > 40) stem = stem[..40];
            string file = Path.Combine(dir, $"{stem}-{DateTime.Now:HHmmss}-{Guid.NewGuid().ToString("N")[..4]}{ext}");
            File.WriteAllBytes(file, bytes);
            Emit(new { ev = "pptUpload", path = file, url = ImageUrl(file) });
        }
        catch (Exception ex)
        {
            Emit(new { ev = "toast", text = "图片上传失败：" + ex.Message });
        }
    }

    // ---------------- 导出 ----------------

    private void ExportPpt(int sid, string id)
    {
        var doc = PptStore.Get(_dataDir, sid, id);
        if (doc == null)
        {
            Emit(new { ev = "pptExport", sid, id, ok = false, text = "这份 PPT 不见了，先保存一次" });
            return;
        }

        var pages = PptStore.OrderedPages(doc);
        if (pages.Count == 0)
        {
            Emit(new { ev = "pptExport", sid, id, ok = false, text = "画布上还没有页面节点：先加一个页面再导出" });
            return;
        }

        var assets = doc.Nodes.Where(n => n.Type == PptNodeType.Asset)
                              .ToDictionary(n => n.Id, n => n, StringComparer.Ordinal);
        int placed = pages.Sum(p => p.Items.Count);
        if (placed == 0)
        {
            Emit(new { ev = "pptExport", sid, id, ok = false, text = "页面还是空的：把素材拖进页面节点再导出" });
            return;
        }

        Emit(new { ev = "pptExport", sid, id, ok = true, stage = "start", pages = pages.Count });
        _ = Task.Run(async () =>
        {
            try
            {
                string dir = Path.Combine(PptStore.DirOf(_dataDir, sid), "exports");
                Directory.CreateDirectory(dir);
                string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
                string baseName = SanitizeFileName(string.IsNullOrWhiteSpace(doc.Name) ? "演示" : doc.Name);
                string work = Path.Combine(dir, baseName + "-" + stamp);
                Directory.CreateDirectory(work);

                string? logo = FindBrandLogo();
                var pngs = new List<string>();
                int missing = 0;
                for (int i = 0; i < pages.Count; i++)
                {
                    var page = pages[i];
                    var html = BuildPageHtml(doc, page, i == pages.Count - 1, assets, logo, ref missing);
                    string png = Path.Combine(work, $"page-{i + 1:00}.png");
                    var r = await PageRenderer.ShotAsync("", html, png,
                        (int)Math.Round(doc.W), (int)Math.Round(doc.H),
                        null, _exportCt.Token).ConfigureAwait(false);
                    if (!string.IsNullOrEmpty(r.Error))
                    {
                        Emit(new { ev = "pptExport", sid, id, ok = false, text = "第 " + (i + 1) + " 页渲染失败：" + r.Error });
                        return;
                    }
                    pngs.Add(png);
                    Emit(new { ev = "pptExport", sid, id, ok = true, stage = "render", done = i + 1, pages = pages.Count });
                }

                string outPath = Path.Combine(work, baseName + ".pptx");
                PptxWriter.Write(outPath, pngs, doc.W, doc.H);
                Emit(new
                {
                    ev = "pptExport", sid, id, ok = true, stage = "done",
                    path = outPath, dir = work, pages = pages.Count,
                    slides = pngs.Count, missing,
                    text = $"已导出 {pngs.Count} 页" + (missing > 0 ? $"（{missing} 张素材文件没找到，已跳过）" : ""),
                });
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Emit(new { ev = "pptExport", sid, id, ok = false, text = "导出失败：" + ex.Message });
            }
        });
    }

    private static string SanitizeFileName(string name)
    {
        foreach (char bad in Path.GetInvalidFileNameChars()) name = name.Replace(bad, '_');
        name = name.Trim().TrimEnd('.');
        if (name.Length == 0) name = "演示";
        if (name.Length > 40) name = name[..40];
        return name;
    }

    /// <summary>品牌 logo：安装目录下的 ui/deepsleep.png，找不到就只写文字。</summary>
    private static string? FindBrandLogo()
    {
        var cands = new List<string>
        {
            Path.Combine(AppContext.BaseDirectory, "ui", "deepsleep.png"),
            Path.Combine(AppContext.BaseDirectory, "ui", "logos", "deepsleep.png"),
            Path.Combine(AppContext.BaseDirectory, "assets", "deepsleep.png"),
        };
        foreach (var c in cands)
            try { if (File.Exists(c) && new FileInfo(c).Length is > 0 and < 4 * 1024 * 1024) return c; } catch { }
        return null;
    }

    private static string DataUri(string path)
    {
        var bytes = File.ReadAllBytes(path);
        string mime = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            ".gif" => "image/gif",
            ".bmp" => "image/bmp",
            _ => "image/png",
        };
        return "data:" + mime + ";base64," + Convert.ToBase64String(bytes);
    }

    /// <summary>
    /// 一页的 HTML：底色 + 每张素材按相对坐标摆放，图片右下角烙「deepsleepai生成」；
    /// 最后一页右下角再补一行「由 DeepSleep AI 生成」+ logo。
    /// </summary>
    private string BuildPageHtml(PptDoc doc, PptNode page, bool isLast,
                                 Dictionary<string, PptNode> assets, string? logo, ref int missing)
    {
        double W = doc.W <= 0 ? 1280 : doc.W;
        double H = doc.H <= 0 ? 720 : doc.H;
        var sb = new StringBuilder();
        sb.Append("<!doctype html><html><head><meta charset=\"utf-8\"><style>");
        sb.Append("*{margin:0;padding:0;box-sizing:border-box}html,body{width:").Append(W).Append("px;height:").Append(H)
          .Append("px;overflow:hidden;background:").Append(EscapeCssColor(page.Bg)).Append(";font-family:'Microsoft YaHei','PingFang SC',sans-serif}");
        sb.Append(".page{position:relative;width:100%;height:100%;overflow:hidden}");
        sb.Append(".ph{position:absolute;overflow:hidden}");
        sb.Append(".ph img{width:100%;height:100%;object-fit:cover;display:block}");
        sb.Append(".wm{position:absolute;right:8px;bottom:6px;font-size:13px;line-height:1;letter-spacing:.02em;")
          .Append("color:rgba(255,255,255,.92);text-shadow:0 1px 2px rgba(0,0,0,.55);pointer-events:none}");
        sb.Append(".foot{position:absolute;right:28px;bottom:22px;display:flex;align-items:center;gap:8px;")
          .Append("color:rgba(0,0,0,.55);font-size:15px}");
        sb.Append(".foot img{height:20px;display:block}");
        sb.Append("</style></head><body><div class=\"page\">");

        foreach (var it in page.Items)
        {
            if (!assets.TryGetValue(it.Asset, out var a)) continue;
            string p = (a.Path ?? "").Trim().Trim('"');
            if (p.Length == 0 || !File.Exists(p)) { missing++; continue; }
            double x = Math.Round(it.X * W, 1), y = Math.Round(it.Y * H, 1);
            double w = Math.Round(it.W * W, 1), h = Math.Round(it.H * H, 1);
            if (w < 8 || h < 8) continue;
            sb.Append("<div class=\"ph\" style=\"left:").Append(x).Append("px;top:").Append(y)
              .Append("px;width:").Append(w).Append("px;height:").Append(h).Append("px\">");
            sb.Append("<img src=\"").Append(DataUri(p)).Append("\">");
            sb.Append("<span class=\"wm\">deepsleepai生成</span></div>");
        }

        if (isLast)
        {
            sb.Append("<div class=\"foot\">");
            if (!string.IsNullOrWhiteSpace(logo))
            {
                try { sb.Append("<img src=\"").Append(DataUri(logo!)).Append("\">"); } catch { }
            }
            sb.Append("<span>由 DeepSleep AI 生成</span></div>");
        }

        sb.Append("</div></body></html>");
        return sb.ToString();
    }

    private static string EscapeCssColor(string? c)
    {
        if (string.IsNullOrWhiteSpace(c)) return "#ffffff";
        c = c.Trim();
        // 只放行 #rgb / #rrggbb / rgb()/rgba() 这类纯色值，别让任意字符串进样式
        if (c.Length is 4 or 7 && c[0] == '#' &&
            c.Skip(1).All(ch => Uri.IsHexDigit(ch))) return c;
        if (c.StartsWith("rgba(", StringComparison.Ordinal) || c.StartsWith("rgb(", StringComparison.Ordinal))
        {
            if (c.All(ch => char.IsLetterOrDigit(ch) || ch is '(' or ')' or ',' or '.' or ' ' or '%')) return c;
        }
        return "#ffffff";
    }

    private void StopPptExport()
    {
        try { _exportCt.Cancel(); } catch { }
        _exportCt = new System.Threading.CancellationTokenSource();
        Emit(new { ev = "pptExport", ok = false, stage = "cancel", text = "已停止导出" });
    }
}
