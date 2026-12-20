using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace TrollWrangler.Core;

/// <summary>
/// 视频工作流：列表 / 读取 / 保存 / 运行 / 导出成片。
/// 运行是异步的（视频接口一条要几十秒），命令立刻返回，进度靠 wfRun / wfNode 事件推。
/// </summary>
public sealed partial class Kernel
{
    private readonly Dictionary<string, List<string>> _wfOutputs = new(StringComparer.Ordinal);
    private readonly Dictionary<int, string> _wfActive = new();
    /// <summary>每个工作流里各「视频」节点生成到哪个文件：导出时按这个找片段，不再调视频接口。</summary>
    private readonly Dictionary<string, Dictionary<string, string>> _wfNodeOut = new(StringComparer.Ordinal);
    /// <summary>上次运行里被跳过的节点（没配视频 Key）：导出时不该因此拦住用户。</summary>
    private readonly Dictionary<string, HashSet<string>> _wfSkipped = new(StringComparer.Ordinal);
    private CancellationTokenSource? _wfCts;

    private void WfRecordNodeOut(string wid, string nodeId, string localPath)
    {
        if (!_wfNodeOut.TryGetValue(wid, out var map))
        {
            map = new Dictionary<string, string>(StringComparer.Ordinal);
            _wfNodeOut[wid] = map;
        }
        map[nodeId] = localPath;
    }

    /// <summary>AI 摆好节点后：把画布切到这份工作流并推给界面。</summary>
    private void OnAgentWorkflowBuilt(int sid, WorkflowDoc doc)
    {
        _wfActive[sid] = doc.Id;
        Emit(new { ev = "workflow", conv = sid, doc = WorkflowJson(doc) });
        Emit(new { ev = "toast", text = $"AI 已在画布上布置 {doc.Nodes.Count} 个节点" });
    }

    /// <summary>这个会话最近动过的工作流；没有就取落盘里最新的一份。</summary>
    private string ActiveWfId(int sid)
    {
        if (_wfActive.TryGetValue(sid, out var w) && !string.IsNullOrWhiteSpace(w)) return w;
        return WorkflowStore.Load(_dataDir, sid).FirstOrDefault()?.Id ?? "";
    }

    /// <summary>工具里的「运行 / 导出」：交给工作流自己的那套流程，不另写一遍。</summary>
    private string RunWfAction(int sid, string wid, string act)
    {
        if (act == "run")
        {
            RunWorkflow(sid, wid);
            return "已开始生成片段：进度会实时显示在画布节点上（视频一条通常几十秒到两分钟）。生成完再让用户点「导出成片」合成。";
        }
        if (act == "export")
        {
            ExportWorkflow(sid, wid);
            return "已提交导出：导出只做剪辑合成（素材 + 已生成的镜头），不会去调视频接口。缺镜头会提示先运行。";
        }
        return "不认识的操作：" + act;
    }

    private static readonly JsonSerializerOptions WfJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>工作流选图：和聊天里的粘贴上传走同一个目录，但要把本地路径回给画布。</summary>
    private void UploadWorkflowImage(string? name, string? data)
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
                    "video/mp4" => ".mp4",
                    "video/quicktime" => ".mov",
                    "video/webm" => ".webm",
                    "video/x-matroska" => ".mkv",
                    _ => ".png",
                };
                b64 = data[(comma + 1)..];
            }
            byte[] bytes = Convert.FromBase64String(b64);
            if (bytes.Length == 0) { Emit(new { ev = "toast", text = "素材是空的" }); return; }
            if (bytes.Length > 200 * 1024 * 1024) { Emit(new { ev = "toast", text = "素材超过 200MB，先压一下再放进来" }); return; }

            string dir = Path.Combine(_dataDir, "uploads");
            Directory.CreateDirectory(dir);
            string stem = string.IsNullOrWhiteSpace(name) ? "wf" : Path.GetFileNameWithoutExtension(name);
            foreach (char bad in Path.GetInvalidFileNameChars()) stem = stem.Replace(bad, '_');
            if (stem.Length > 40) stem = stem[..40];
            string file = Path.Combine(dir, $"{stem}-{DateTime.Now:HHmmss}-{Guid.NewGuid().ToString("N")[..4]}{ext}");
            File.WriteAllBytes(file, bytes);
            Emit(new { ev = "wfUpload", path = file, url = ImageUrl(file) });
        }
        catch (Exception ex)
        {
            Emit(new { ev = "toast", text = "图片上传失败：" + ex.Message });
        }
    }

    /// <summary>
    /// 素材节点直接绑本地文件（原生选文件对话框给的是路径）。
    /// 比走 base64 稳：几百 MB 的视频不该塞进 JSON 通道。
    /// </summary>
    private void SetWorkflowMedia(int sid, string wid, string nodeId, string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            { Emit(new { ev = "toast", text = "这个文件找不到：" + path }); return; }
            var doc = WorkflowStore.Get(_dataDir, sid, wid);
            if (doc == null) { Emit(new { ev = "toast", text = "工作流不存在，先保存一次" }); return; }
            var n = doc.Nodes.FirstOrDefault(x => x.Id == nodeId);
            if (n == null) { Emit(new { ev = "toast", text = "节点不存在，可能刚被删掉了" }); return; }
            n.Path = path;
            n.Url = "";
            if (n.Duration <= 0) n.Duration = WorkflowRunner.IsImageFile(path) ? 3 : 5;
            WorkflowStore.Save(_dataDir, doc);
            // 只回这一个节点：整份文档重推会让画布重新取景、丢掉选中状态
            Emit(new
            {
                ev = "wfMedia", conv = sid, wf = doc.Id, node = n.Id,
                path, url = ImageUrl(path), duration = n.Duration,
            });
        }
        catch (Exception ex)
        {
            Emit(new { ev = "toast", text = "选素材失败：" + ex.Message });
        }
    }

    private void EmitWorkflowList(int sid)    {
        var items = WorkflowStore.Load(_dataDir, sid).Select(d => new
        {
            id = d.Id,
            name = d.Name,
            updated = d.Updated,
            nodes = d.Nodes.Count,
        }).ToList();
        Emit(new { ev = "workflows", conv = sid, items });
    }

    private void EmitWorkflow(int sid, string wid)
    {
        var doc = WorkflowStore.Get(_dataDir, sid, wid);
        if (doc == null) { Emit(new { ev = "toast", text = "工作流不存在（可能已被删掉）" }); return; }
        Emit(new { ev = "workflow", conv = sid, doc = WorkflowJson(doc) });
    }

    private object WorkflowJson(WorkflowDoc d) => new
    {
        id = d.Id,
        sid = d.Sid,
        name = d.Name,
        updated = d.Updated,
        nodes = d.Nodes.Select(n => new
        {
            id = n.Id, type = n.Type, x = n.X, y = n.Y, text = n.Text,
            path = n.Path,
            // AI 只给本地路径时，这里补一个界面能访问的 URL，素材节点才能在画布上显示
            url = string.IsNullOrWhiteSpace(n.Url) && !string.IsNullOrWhiteSpace(n.Path) ? ImageUrl(n.Path) : n.Url,
            prompt = n.Prompt, code = n.Code, cmd = n.Cmd, ratio = n.Ratio, duration = n.Duration, model = n.Model,
        }).ToList(),
        edges = d.Edges.Select(e => new { from = e.From, to = e.To, port = e.Port }).ToList(),
    };

    private void SaveWorkflow(int sid, JsonElement a)
    {
        try
        {
            if (!a.TryGetProperty("doc", out var el) || el.ValueKind != JsonValueKind.Object)
            { Emit(new { ev = "toast", text = "保存失败：没有收到工作流内容" }); return; }
            var doc = JsonSerializer.Deserialize<WorkflowDoc>(el.GetRawText(), WfJson);
            if (doc == null) { Emit(new { ev = "toast", text = "保存失败：工作流内容解析不了" }); return; }
            doc.Sid = sid;
            if (string.IsNullOrWhiteSpace(doc.Name)) doc.Name = "未命名工作流";
            WorkflowStore.Save(_dataDir, doc);
            _wfActive[sid] = doc.Id;
            Emit(new { ev = "wfSaved", conv = sid, doc = WorkflowJson(doc) });
            EmitWorkflowList(sid);
        }
        catch (Exception ex)
        {
            Emit(new { ev = "toast", text = "保存失败：" + ex.Message });
        }
    }

    private void DeleteWorkflow(int sid, string wid)
    {
        WorkflowStore.Delete(_dataDir, sid, wid);
        _wfOutputs.Remove(wid);
        _wfNodeOut.Remove(wid);
        _wfSkipped.Remove(wid);
        EmitWorkflowList(sid);
    }

    private void StopWorkflow()
    {
        try { _wfCts?.Cancel(); } catch { }
        _wfCts = null;
        Emit(new { ev = "wfRun", state = "stop", text = "已停止" });
    }

    private void RunWorkflow(int sid, string wid, string? only = null)
    {
        var doc = WorkflowStore.Get(_dataDir, sid, wid);
        if (doc == null) { Emit(new { ev = "toast", text = "工作流不存在，先保存一次" }); return; }
        if (_wfCts != null) { Emit(new { ev = "toast", text = "已经有一个工作流在跑，等它结束或先停止" }); return; }

        // 视频客户端按当前设置现建：用户可能刚换了 Key / 模型，不要用启动时那份
        var vc = BuildVideoClient();

        // 没配 Key，画布上还有视频节点没挂本地素材 —— 这时候点「生成片段」必然一条都出不来。
        // 提前把话说清楚，别让用户跑完一圈只看到满屏红字，还以为是自己哪里点错了。
        var barren = doc.Nodes
            .Where(n => n.Type == WfNodeType.Video
                        && string.IsNullOrWhiteSpace((n.Path ?? "").Trim())
                        && (string.IsNullOrWhiteSpace(only) || n.Id == only))
            .ToList();
        if (!vc.Configured && barren.Count > 0)
        {
            Emit(new
            {
                ev = "wfRun", wf = wid, conv = sid, state = "err",
                text = $"{barren.Count} 个视频节点还没有素材（{WfNodeNames(barren)}）：没配视频 API Key，生成不出来。" +
                       "选中节点后点右边「直接用本地视频 / 图片」；或到「设置 → 视频」填 Key；" +
                       "也可以把镜头换成「代码动画」，本地渲染不花额度。",
            });
            return;
        }

        _wfActive[sid] = wid;
        var cts = new CancellationTokenSource();
        _wfCts = cts;

        var runner = new WorkflowRunner
        {
            GenerateVideo = async (prompt, first, ratio, dur, model, ct) =>
            {
                string oldModel = vc.Model;
                if (!string.IsNullOrWhiteSpace(model)) vc.Model = model.Trim();
                try
                {
                    string? p = await vc.GenerateAsync(prompt, ratio, ct, first, dur).ConfigureAwait(false);
                    return (p, p == null ? vc.LastError : null);
                }
                finally { vc.Model = oldModel; }
            },
            // 图片素材 → 本地片段：不需要视频 API，有 ffmpeg 就能做
            RenderImageSegment = (img, dur, ct) => Task.Run(() => RenderImageClip(img, dur), ct),
            // 代码动画 → 本地片段：不碰视频接口，脚本 / 命令 / HTML 场景都在本地出片
            RenderCodeNode = (node, text, ct) => Task.Run(() => RenderCodeNode(node, text), ct),
            Report = e =>
            {
                if (_wfCts != cts) return;      // 已经被停止/替换，别再往界面推
                e["wf"] = wid;
                e["conv"] = sid;
                // 先记下这个节点生成到哪了（导出只认这里记下的片段，不会再去调视频接口）
                if (e.TryGetValue("state", out var st) && st as string == "ok"
                    && e.TryGetValue("node", out var nid) && nid is string nodeId
                    && e.TryGetValue("video", out var raw) && raw is string local && local.Length > 0)
                    WfRecordNodeOut(wid, nodeId, local);
                if (e.TryGetValue("state", out var st2) && st2 as string == "skip"
                    && e.TryGetValue("node", out var nid2) && nid2 is string skippedId)
                {
                    if (!_wfSkipped.TryGetValue(wid, out var set))
                    {
                        set = new HashSet<string>(StringComparer.Ordinal);
                        _wfSkipped[wid] = set;
                    }
                    set.Add(skippedId);
                }
                // 产物是本地路径，界面读不到磁盘 —— 换成 data.local 的 URL 再推
                if (e.TryGetValue("video", out var v) && v is string vp && vp.Length > 0)
                    e["video"] = ImageUrl(vp);
                if (e.TryGetValue("image", out var im) && im is string ip && ip.Length > 0)
                    e["image"] = ImageUrl(ip);
                Emit(e);
            },
        };

        _ = Task.Run(async () =>
        {
            Emit(new { ev = "wfRun", wf = wid, conv = sid, state = "start", text = "开始运行" });
            try
            {
                if (!string.IsNullOrWhiteSpace(only))
                {
                    var (one, err) = await runner.RunNodeAsync(doc, only, cts.Token).ConfigureAwait(false);
                    if (cts.IsCancellationRequested)
                    {
                        Emit(new { ev = "wfRun", wf = wid, conv = sid, state = "stop", text = "已停止" });
                        return;
                    }
                    if (one == null)
                    {
                        Emit(new { ev = "wfRun", wf = wid, conv = sid, state = "err", text = string.IsNullOrWhiteSpace(err) ? "这个节点跑失败了" : err });
                        return;
                    }
                    // 单节点重跑只更新那一个节点，不动整份成片列表
                    Emit(new
                    {
                        ev = "wfRun", wf = wid, conv = sid, state = "done", only,
                        text = "已重跑这个节点",
                        videos = one.Paths.Where(p => p.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)).Select(ImageUrl).Where(u => u != null).ToList(),
                    });
                    return;
                }
                var res = await runner.RunAsync(doc, cts.Token).ConfigureAwait(false);
                if (cts.IsCancellationRequested)
                {
                    Emit(new { ev = "wfRun", wf = wid, conv = sid, state = "stop", text = "已停止" });
                    return;
                }
                if (!res.Ok)
                {
                    Emit(new { ev = "wfRun", wf = wid, conv = sid, state = "err", text = res.Error });
                    return;
                }
                _wfOutputs[wid] = res.Videos;
                Emit(new
                {
                    ev = "wfRun", wf = wid, conv = sid, state = "done",
                    text = "完成 · " + res.Videos.Count + " 个片段" +
                           (res.Skipped.Count > 0 ? "（跳过 " + res.Skipped.Count + " 个需要视频 Key 的镜头）" : ""),
                    videos = res.Videos.Select(ImageUrl).Where(u => u != null).ToList(),
                });
            }
            catch (OperationCanceledException)
            {
                Emit(new { ev = "wfRun", wf = wid, conv = sid, state = "stop", text = "已停止" });
            }
            catch (Exception ex)
            {
                Emit(new { ev = "wfRun", wf = wid, conv = sid, state = "err", text = ex.Message });
            }
            finally
            {
                if (_wfCts == cts) _wfCts = null;
                vc.Dispose();
            }
        });
    }

    /// <summary>
    /// 图片素材 → 一段停留 N 秒的 mp4（本地 ffmpeg，不需要视频 API）。
    /// 失败返回 null，调用方退回原图（导出时还会再转一次，不会丢素材）。
    /// </summary>
    private string? RenderImageClip(string image, int seconds)
    {
        try
        {
            string dir = Path.Combine(_dataDir, "videos", "wfseg");
            Directory.CreateDirectory(dir);
            string outPath = Path.Combine(dir, "img_" + Guid.NewGuid().ToString("N")[..8] + ".mp4");
            int d = Math.Clamp(seconds, 1, 60);
            var args = new List<string>
            {
                "-y", "-hide_banner", "-loglevel", "error",
                "-loop", "1", "-t", d.ToString(), "-i", image,
                "-vf", "scale=1280:720:force_original_aspect_ratio=decrease," +
                       "pad=1280:720:(ow-iw)/2:(oh-ih)/2,setsar=1,fps=30",
                "-c:v", "libx264", "-preset", "veryfast", "-crf", "20",
                "-pix_fmt", "yuv420p", "-an", outPath,
            };
            if (!RunFfmpeg(FfmpegExe(), args, out _)) return null;
            return File.Exists(outPath) ? outPath : null;
        }
        catch { return null; }
    }

    /// <summary>节点名：有标题就用标题，没有就编成「视频 2」。别在报错里列一串重复的「视频、视频、视频」。</summary>
    private static string WfNodeNames(IReadOnlyList<WfNode> nodes)
    {
        var parts = new List<string>();
        for (int i = 0; i < nodes.Count && i < 6; i++)
        {
            var n = nodes[i];
            string t = (n.Text ?? "").Trim();
            if (t.Length > 0) { parts.Add(t); continue; }
            string kind = n.Type switch
            {
                WfNodeType.Video => "视频",
                WfNodeType.Clip => "素材",
                WfNodeType.Code => "代码动画",
                WfNodeType.Image => "图片",
                _ => "节点",
            };
            parts.Add(kind + (i + 1));
        }
        if (nodes.Count > 6) parts.Add("等 " + nodes.Count + " 个");
        return string.Join("、", parts);
    }

    private VideoGenClient BuildVideoClient()
    {
        var c = _config;
        return new VideoGenClient
        {
            Url = string.IsNullOrWhiteSpace(c.VideoApiUrl)
                ? "https://open.bigmodel.cn/api/paas/v4/videos/generations" : c.VideoApiUrl.Trim(),
            ApiKey = !string.IsNullOrWhiteSpace(c.VideoApiKey) ? c.VideoApiKey.Trim() : "",
            PollUrlTemplate = c.VideoPollUrl ?? "",
            Model = string.IsNullOrWhiteSpace(c.VideoModel) ? "cogvideox-flash" : c.VideoModel,
            SaveDir = string.IsNullOrWhiteSpace(_dataDir) ? "" : Path.Combine(_dataDir, "videos"),
        };
    }

    /// <summary>
    /// 导出成片 = 只做剪辑合成，不调视频接口。
    /// 片段来源：素材节点 + 已经生成好的镜头（运行过一次才有）。
    /// 缺镜头就明确告诉用户去点「运行」，绝不在这里偷偷花额度。
    /// </summary>
    private void ExportWorkflow(int sid, string wid)
    {
        var doc = WorkflowStore.Get(_dataDir, sid, wid);
        if (doc == null) { Emit(new { ev = "toast", text = "工作流不存在" }); return; }

        var (clips, missing, lost) = CollectExportClips(doc, wid);
        if (lost.Count > 0)
        {
            Emit(new
            {
                ev = "wfExport", wf = wid, conv = sid, ok = false,
                text = "素材文件找不到：" + string.Join("、", lost) + "。重新选一下素材，或把它从画布上删掉",
            });
            return;
        }
        if (missing.Count > 0)
        {
            Emit(new
            {
                ev = "wfExport", wf = wid, conv = sid, ok = false,
                text = "还有 " + missing.Count + " 段没生成（" + string.Join("、", missing) +
                       "）：先点顶部「▶ 生成片段」把片段生成出来，导出只负责剪辑合成",
            });
            return;
        }
        if (clips.Count == 0)
        {
            Emit(new { ev = "wfExport", wf = wid, conv = sid, ok = false, text = "画布上没有可导出的片段：加「素材」/「代码动画」节点，或先点「▶ 生成片段」生成镜头" });
            return;
        }
        ExportVideos(sid, wid, clips);
    }

    /// <summary>
    /// 按连线顺序收集要导出的片段。
    /// 成片节点存在就只认它上游；没有成片节点就把素材 / 镜头按画布顺序全收。
    /// 返回（片段路径, 还没生成的镜头, 素材文件丢了的节点）。
    /// </summary>
    private (List<string> clips, List<string> missing, List<string> lost) CollectExportClips(WorkflowDoc doc, string wid)
    {
        var clips = new List<string>();
        var missing = new List<string>();
        var lost = new List<string>();
        _wfNodeOut.TryGetValue(wid, out var outs);
        _wfSkipped.TryGetValue(wid, out var skipped);

        void take(WfNode n)
        {
            if (n.Type == WfNodeType.Clip)
            {
                string p = (n.Path ?? "").Trim().Trim('"');
                if (p.Length > 0 && File.Exists(p)) { if (!clips.Contains(p)) clips.Add(p); }
                else lost.Add(WfTitleOf(doc, n));
            }
            else if (n.Type == WfNodeType.Video || n.Type == WfNodeType.Code)
            {
                // 视频节点直接挂了本地文件：本身就是一段素材，不要求先「生成片段」
                string lp = (n.Path ?? "").Trim().Trim('"');
                if (lp.Length > 0 && File.Exists(lp)
                    && (WorkflowRunner.IsVideoFile(lp) || WorkflowRunner.IsImageFile(lp)))
                {
                    if (!clips.Contains(lp)) clips.Add(lp);
                    return;
                }
                // 只看运行产物：视频接口 / 代码动画都只生成片段，导出不负责生成
                if (outs != null && outs.TryGetValue(n.Id, out var p) && File.Exists(p))
                {
                    if (!clips.Contains(p)) clips.Add(p);
                }
                else if (skipped == null || !skipped.Contains(n.Id))
                {
                    // 上次运行明确跳过的（没配 Key）不算「漏生成」，别拦着导出
                    missing.Add(WfTitleOf(doc, n));
                }
            }
        }

        var outputs = doc.Nodes.Where(n => n.Type == WfNodeType.Output).ToList();
        if (outputs.Count > 0)
        {
            foreach (var o in outputs)
                foreach (var e in doc.Edges.Where(x => x.To == o.Id))
                {
                    var up = doc.Nodes.FirstOrDefault(n => n.Id == e.From);
                    if (up != null) take(up);
                }
        }
        else
        {
            foreach (var n in doc.Nodes.Where(n => n.Type == WfNodeType.Video || n.Type == WfNodeType.Clip
                                                    || n.Type == WfNodeType.Code)
                                        .OrderBy(n => n.X).ThenBy(n => n.Y))
                take(n);
        }
        return (clips, missing, lost);
    }

    /// <summary>节点在界面上的叫法（「镜头 2」这种），报错时用户才对得上号。</summary>
    private static string WfTitleOf(WorkflowDoc doc, WfNode n)
    {
        int i = doc.Nodes.Where(x => x.Type == n.Type).ToList().FindIndex(x => x.Id == n.Id) + 1;
        string kind = n.Type == WfNodeType.Video ? "镜头"
            : n.Type == WfNodeType.Clip ? "素材"
            : n.Type == WfNodeType.Code ? "动画" : "节点";
        return kind + " " + Math.Max(1, i);
    }

    /// <summary>把已经渲染好的镜头复制 / 拼接导出到「视频/DeepSleep」。</summary>
    private void ExportVideos(int sid, string wid, List<string> vids)
    {
        var doc = WorkflowStore.Get(_dataDir, sid, wid);
        if (doc == null) { Emit(new { ev = "wfExport", wf = wid, conv = sid, ok = false, text = "工作流不存在" }); return; }
        vids = vids.Where(File.Exists).ToList();
        if (vids.Count == 0)
        {
            _wfOutputs.Remove(wid);
            Emit(new { ev = "wfExport", wf = wid, conv = sid, ok = false, text = "渲染产物找不到了，再点一次「导出成片」重新渲染" });
            return;
        }

        try
        {
            string dir = Path.Combine(DefaultVideoDir(), "DeepSleep");
            Directory.CreateDirectory(dir);
            string stem = (doc.Name ?? "成片").Trim();
            foreach (char bad in Path.GetInvalidFileNameChars()) stem = stem.Replace(bad, '-');
            if (stem.Length > 40) stem = stem[..40];
            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");

            var parts = vids.Select(p => (path: p, dur: DurOf(doc, p))).ToList();
            bool anyImage = parts.Any(x => WorkflowRunner.IsImageFile(x.path));
            string target = Path.Combine(dir, $"{stem}_{stamp}.mp4");
            var files = new List<string>();
            string note = "";

            if (vids.Count == 1 && !anyImage)
            {
                File.Copy(vids[0], target, true);
                files.Add(target);
            }
            else
            {
                string? merged = null; string why = "";
                bool ok = false;
                string ffmpeg = FfmpegExe();
                // 同源视频先走无损快速拼接；有图片或编码不一致，再逐段转码统一后合成
                if (!anyImage) ok = TryConcat(vids, target, ffmpeg, out merged, out why);
                if (!ok) ok = TryCompose(parts, target, ffmpeg, out merged, out why);

                if (ok)
                {
                    files.Add(merged!);
                    note = parts.Count + " 段素材已合成一条" + (anyImage ? "（图片按停留时长转成片段）" : "");
                }
                else if (anyImage)
                {
                    Emit(new { ev = "wfExport", wf = wid, conv = sid, ok = false, text = "合成失败：" + why + "。剪辑合成需要 ffmpeg：装一下「运行时包」（设置 → 运行时包），或把 ffmpeg.exe 放进 data/bin" });
                    return;
                }
                else
                {
                    for (int i = 0; i < vids.Count; i++)
                    {
                        string dst = Path.Combine(dir, $"{stem}_{stamp}_{i + 1:00}.mp4");
                        File.Copy(vids[i], dst, true);
                        files.Add(dst);
                    }
                    note = "ffmpeg 不可用（" + why + "），已按镜头编号分条导出；装上「运行时包」（设置 → 运行时包）就能合成一条";
                }
            }

            string skipNote = _wfSkipped.TryGetValue(wid, out var sk) && sk.Count > 0
                ? "（跳过 " + sk.Count + " 个需要视频 Key 的镜头）" : "";
            Emit(new
            {
                ev = "wfExport", wf = wid, conv = sid, ok = true,
                dir, files = files.Select(Path.GetFileName).ToList(), paths = files,
                text = (note.Length > 0 ? note : "已导出") + skipNote,
            });
        }
        catch (Exception ex)
        {
            Emit(new { ev = "wfExport", wf = wid, conv = sid, ok = false, text = "导出失败：" + ex.Message });
        }
    }

    /// <summary>图片素材在成片里停留多久：取节点时长，默认 3 秒。</summary>
    private static int DurOf(WorkflowDoc doc, string path)
    {
        var n = doc.Nodes.FirstOrDefault(x =>
            (x.Type == WfNodeType.Clip || x.Type == WfNodeType.Image || x.Type == WfNodeType.Video) &&
            string.Equals((x.Path ?? "").Trim().Trim('"'), path, StringComparison.OrdinalIgnoreCase));
        int d = n?.Duration ?? 0;
        return d is >= 1 and <= 60 ? d : 3;
    }

    /// <summary>
    /// 剪辑合成：逐段统一成 H.264 / 30fps / 同尺寸（图片按停留时长 loop 成片段），
    /// 再用 concat 无损拼一条。素材编码、分辨率、帧率不一样也能合。
    /// </summary>
    private static bool TryCompose(List<(string path, int dur)> parts, string output, string ffmpeg, out string? merged, out string why)
    {
        merged = null; why = "";
        string tmp = Path.Combine(Path.GetTempPath(), "ds_compose_" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            Directory.CreateDirectory(tmp);
            string ffprobe = Path.Combine(Path.GetDirectoryName(ffmpeg) ?? "", "ffprobe.exe");
            if (!File.Exists(ffprobe)) ffprobe = "ffprobe";
            var (w, h) = ProbeSize(ffprobe, parts[0].path);
            if (w <= 0 || h <= 0) { w = 1280; h = 720; }
            w = Math.Max(2, w - (w % 2));
            h = Math.Max(2, h - (h % 2));

            var segs = new List<string>();
            for (int i = 0; i < parts.Count; i++)
            {
                string seg = Path.Combine(tmp, $"seg{i:00}.mp4");
                var args = new List<string> { "-y" };
                if (WorkflowRunner.IsImageFile(parts[i].path))
                {
                    int d = Math.Clamp(parts[i].dur, 1, 60);
                    args.AddRange(new[] { "-loop", "1", "-t", d.ToString(), "-i", parts[i].path });
                }
                else
                {
                    args.AddRange(new[] { "-i", parts[i].path });
                }

                string vf = $"scale={w}:{h}:force_original_aspect_ratio=decrease," +
                            $"pad={w}:{h}:(ow-iw)/2:(oh-ih)/2,setsar=1,fps=30";
                args.AddRange(new[] { "-vf", vf, "-c:v", "libx264", "-preset", "veryfast",
                                      "-crf", "20", "-pix_fmt", "yuv420p", "-an", seg });
                if (!RunFfmpeg(ffmpeg, args, out string err))
                {
                    why = $"第 {i + 1} 段转码失败：{err}";
                    return false;
                }
                segs.Add(seg);
            }

            string list = Path.Combine(tmp, "list.txt");
            var sb = new StringBuilder();
            foreach (string s in segs) sb.AppendLine("file '" + s.Replace("'", "'\\''") + "'");
            File.WriteAllText(list, sb.ToString(), new UTF8Encoding(false));

            if (!RunFfmpeg(ffmpeg, new List<string> { "-y", "-f", "concat", "-safe", "0", "-i", list, "-c", "copy", output }, out string err2))
            {
                why = "拼接失败：" + err2;
                return false;
            }
            merged = output;
            return true;
        }
        catch (Exception ex) { why = ex.Message; return false; }
        finally { try { Directory.Delete(tmp, true); } catch { } }
    }

    /// <summary>
    /// 读第一个视频流的宽高；读不到返回 0,0（调用方用 1280×720 兜底）。
    /// 没有 ffprobe 时退回用 ffmpeg -i 的 stderr 里那行「1920x1080」——
    /// 运行时包只带 ffmpeg 也能按原分辨率合成，不会一律压成 720p。
    /// </summary>
    private static (int w, int h) ProbeSize(string ffprobe, string file)
    {
        var probe = ProbeByFfprobe(ffprobe, file);
        if (probe.w > 0 && probe.h > 0) return probe;
        // ffprobe 不存在（或不在同一目录）→ 拿 ffmpeg 当探测工具
        try
        {
            string ffmpeg = Path.Combine(Path.GetDirectoryName(ffprobe) ?? "", "ffmpeg.exe");
            if (!File.Exists(ffmpeg)) ffmpeg = "ffmpeg";
            var psi = new ProcessStartInfo(ffmpeg)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.ArgumentList.Add("-hide_banner");
            psi.ArgumentList.Add("-nostdin");
            psi.ArgumentList.Add("-i"); psi.ArgumentList.Add(file);
            using var p = Process.Start(psi);
            if (p == null) return (0, 0);
            // 两个流同时读，别让管道写满把进程卡住
            var outTask = p.StandardOutput.ReadToEndAsync();
            var errTask = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(15_000)) { try { p.Kill(true); } catch { } return (0, 0); }
            string err;
            try { err = errTask.Wait(1500) ? errTask.Result : ""; } catch { err = ""; }
            try { outTask.Wait(500); } catch { }
            // 找视频流那一行，取 WxH（音频行里的数字不会是 WxH 格式）
            foreach (string line in err.Split('\n'))
            {
                if (!line.Contains("Video:", StringComparison.OrdinalIgnoreCase)) continue;
                var m = System.Text.RegularExpressions.Regex.Match(line, @"[,\s](\d{2,5})x(\d{2,5})[,\s]");
                if (m.Success)
                    return (int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value));
            }
        }
        catch { }
        return (0, 0);
    }

    private static (int w, int h) ProbeByFfprobe(string ffprobe, string file)
    {
        try
        {
            var psi = new ProcessStartInfo(ffprobe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.ArgumentList.Add("-v"); psi.ArgumentList.Add("error");
            psi.ArgumentList.Add("-select_streams"); psi.ArgumentList.Add("v:0");
            psi.ArgumentList.Add("-show_entries"); psi.ArgumentList.Add("stream=width,height");
            psi.ArgumentList.Add("-of"); psi.ArgumentList.Add("csv=s=x:p=0");
            psi.ArgumentList.Add(file);

            using var p = Process.Start(psi);
            if (p == null) return (0, 0);
            var outTask = p.StandardOutput.ReadToEndAsync();
            var errTask = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(15_000)) { try { p.Kill(true); } catch { } return (0, 0); }
            string o;
            try { o = outTask.Wait(1500) ? outTask.Result.Trim() : ""; } catch { o = ""; }
            try { errTask.Wait(500); } catch { }
            var m = System.Text.RegularExpressions.Regex.Match(o, @"(\d+)x(\d+)");
            if (m.Success) return (int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value));
        }
        catch { }
        return (0, 0);
    }

    private static bool RunFfmpeg(string ffmpeg, List<string> args, out string err)
    {
        err = "";
        try
        {
            var psi = new ProcessStartInfo(ffmpeg)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (string a in args) psi.ArgumentList.Add(a);
            // -nostdin：不让 ffmpeg 等键盘输入（后台跑时它读不到 stdin 会挂住）
            psi.ArgumentList.Insert(0, "-nostdin");
            using var p = Process.Start(psi);
            if (p == null) { err = "启动失败"; return false; }
            // 两个流必须同时读：先读完 stdout 再读 stderr，ffmpeg 进度写满 stderr 管道就会卡死
            var outTask = p.StandardOutput.ReadToEndAsync();
            var errTask = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(300_000))
            {
                try { p.Kill(true); } catch { }
                err = "超时";
                return false;
            }
            try { outTask.Wait(2000); } catch { }
            string e;
            try { e = errTask.Wait(2000) ? errTask.Result : ""; } catch { e = ""; }
            if (p.ExitCode != 0) { err = e.Length > 300 ? e[^300..] : e; return false; }
            return true;
        }
        catch (System.ComponentModel.Win32Exception) { err = "没装 ffmpeg"; return false; }
        catch (Exception ex) { err = ex.Message; return false; }
    }

    private static string DefaultVideoDir()
    {
        try
        {
            string v = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
            if (!string.IsNullOrWhiteSpace(v) && Directory.Exists(v)) return v;
        }
        catch { }
        try
        {
            string d = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(d))
            {
                string v = Path.Combine(d, "Videos");
                if (Directory.Exists(v)) return v;
            }
        }
        catch { }
        return Path.Combine(Path.GetTempPath(), "deepsleep-exports");
    }

    /// <summary>有 ffmpeg 就无损拼接（-c copy，几秒完成）。没有就返回 false 和原因。</summary>
    private static bool TryConcat(List<string> inputs, string output, string ffmpeg, out string? merged, out string why)
    {
        merged = null;
        why = "";
        string listFile = Path.Combine(Path.GetTempPath(), "ds_concat_" + Guid.NewGuid().ToString("N")[..8] + ".txt");
        try
        {
            var sb = new StringBuilder();
            foreach (string f in inputs) sb.AppendLine("file '" + f.Replace("'", "'\\''") + "'");
            File.WriteAllText(listFile, sb.ToString(), new UTF8Encoding(false));

            var psi = new ProcessStartInfo(ffmpeg)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.ArgumentList.Add("-y");
            psi.ArgumentList.Add("-f"); psi.ArgumentList.Add("concat");
            psi.ArgumentList.Add("-safe"); psi.ArgumentList.Add("0");
            psi.ArgumentList.Add("-i"); psi.ArgumentList.Add(listFile);
            psi.ArgumentList.Add("-c"); psi.ArgumentList.Add("copy");
            psi.ArgumentList.Add(output);

            using var p = Process.Start(psi);
            if (p == null) { why = "启动失败"; return false; }
            p.StandardOutput.ReadToEnd();
            p.StandardError.ReadToEnd();
            if (!p.WaitForExit(120_000)) { try { p.Kill(true); } catch { } why = "拼接超时"; return false; }
            if (p.ExitCode != 0 || !File.Exists(output)) { why = "ffmpeg 返回 " + p.ExitCode; return false; }
            merged = output;
            return true;
        }
        catch (System.ComponentModel.Win32Exception) { why = "没装"; return false; }
        catch (Exception ex) { why = ex.Message; return false; }
        finally
        {
            try { if (File.Exists(listFile)) File.Delete(listFile); } catch { }
        }
    }
}
