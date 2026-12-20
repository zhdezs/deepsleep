using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace TrollWrangler;

/// <summary>节点被跳过（比如没配视频 API Key）：不中断整条流水线，只把这一格标出来。</summary>
public sealed class WfSkipException : Exception
{
    public WfSkipException(string msg) : base(msg) { }
}

/// <summary>一个节点跑完的产物。</summary>
public sealed class WfNodeResult
{
    public string Kind { get; set; } = "";
    public string Text { get; set; } = "";
    /// <summary>视频节点：本地 mp4；图片 / 素材节点：本地图片或视频。</summary>
    public List<string> Paths { get; set; } = new();
}

public sealed class WfRunResult
{
    /// <summary>成片节点收到的视频，按连线顺序（多个镜头就是多条）。</summary>
    public List<string> Videos { get; set; } = new();
    /// <summary>被跳过的节点（多半是没配视频 Key 的镜头）。</summary>
    public List<string> Skipped { get; set; } = new();
    public string Error { get; set; } = "";
    public bool Ok => Error.Length == 0;
}

/// <summary>
/// 视频工作流执行器：按 DAG 递归求值，同一节点只跑一次（共享上游不会重复花钱）。
/// 逐节点推状态给界面，视频生成这种几十秒的步骤也能看见卡在哪一个。
/// 执行是串行的 —— 视频接口本身要排队，并发只会一起超时。
/// </summary>
public sealed class WorkflowRunner
{
    public static readonly string[] VideoExts = { ".mp4", ".mov", ".webm", ".mkv", ".avi", ".m4v" };
    public static readonly string[] ImageExts = { ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".gif", ".tif", ".tiff" };

    public static bool IsVideoFile(string? p) =>
        !string.IsNullOrWhiteSpace(p) && VideoExts.Any(e => p.EndsWith(e, StringComparison.OrdinalIgnoreCase));

    public static bool IsImageFile(string? p) =>
        !string.IsNullOrWhiteSpace(p) && ImageExts.Any(e => p.EndsWith(e, StringComparison.OrdinalIgnoreCase));

    /// <summary>生成视频：（提示词, 首帧路径, 比例, 时长秒, 模型, ct）→ （本地路径, 错误）。</summary>
    public Func<string, string?, string?, int, string, CancellationToken, Task<(string? path, string? err)>>? GenerateVideo { get; set; }

    /// <summary>
    /// 本地把图片做成一段视频（图片素材 → 停留 N 秒的片段）。
    /// 有了它，纯素材 / 图片的画布不配视频 API 也能「生成片段」。
    /// </summary>
    public Func<string, int, CancellationToken, Task<string?>>? RenderImageSegment { get; set; }

    /// <summary>
    /// 代码动画：跑脚本画帧 → 编成片段。和图片一样是本地渲染，不需要视频 API。
    /// （脚本, 时长秒, 画幅, 上游文字, ct）→（本地 mp4, 错误）。
    /// </summary>
    /// <summary>代码动画：（节点, 上游文字, ct）→（本地 mp4, 错误）。由宿主决定走 Python / 命令 / HTML 场景。</summary>
    public Func<WfNode, string, CancellationToken, Task<(string? path, string? err)>>? RenderCodeNode { get; set; }

    /// <summary>状态回调：一条事件字典（ev=wfNode）。</summary>
    public Action<Dictionary<string, object?>>? Report { get; set; }

    private WorkflowDoc _doc = new();
    private readonly Dictionary<string, WfNodeResult> _done = new(StringComparer.Ordinal);
    private readonly HashSet<string> _visiting = new(StringComparer.Ordinal);
    private readonly List<string> _skipped = new();

    public async Task<WfRunResult> RunAsync(WorkflowDoc doc, CancellationToken ct)
    {
        _doc = doc;
        _done.Clear();
        _visiting.Clear();
        lock (_skipped) _skipped.Clear();

        var res = new WfRunResult();
        if (doc.Nodes.Count == 0) { res.Error = "画布是空的：先从左边拖几个节点进来。"; return res; }

        var outputs = doc.Nodes.Where(n => n.Type == WfNodeType.Output).ToList();
        if (outputs.Count == 0)
        {
            // 没接成片节点时，把所有视频 / 素材 / 动画节点按画布顺序当输出，别逼用户非得连一个 Output
            foreach (var n in doc.Nodes.Where(n => n.Type == WfNodeType.Video || n.Type == WfNodeType.Clip
                                                    || n.Type == WfNodeType.Code)
                                        .OrderBy(n => n.X).ThenBy(n => n.Y))
            {
                try
                {
                    var r = await EvalAsync(n, ct).ConfigureAwait(false);
                    res.Videos.AddRange(r.Paths);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    res.Error = ex.Message;
                    return res;
                }
            }
            res.Skipped.AddRange(_skipped);
            if (res.Videos.Count == 0)
                res.Error = _skipped.Count > 0
                    ? "跳过了 " + _skipped.Count + " 个需要视频 API Key 的镜头。素材、图片、代码动画都不需要 Key；视频节点右边也可以直接选本地视频。"
                    : "没有可输出的内容：加一个「视频」「素材」或「代码动画」节点，或把它连到「成片」。";
            return res;
        }

        foreach (var o in outputs)
        {
            try
            {
                var r = await EvalAsync(o, ct).ConfigureAwait(false);
                res.Videos.AddRange(r.Paths.Where(p => !res.Videos.Contains(p)));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                res.Error = ex.Message;
                return res;
            }
        }
        res.Skipped.AddRange(_skipped);
        if (res.Videos.Count == 0)
            res.Error = _skipped.Count > 0
                ? "成片没有收到片段：跳过了 " + _skipped.Count + " 个需要视频 API Key 的镜头。素材、图片、代码动画都不需要 Key；视频节点右边也能直接选本地视频。"
                : "成片节点没有收到任何视频：把「视频」「素材」或「代码动画」连到它的输入口。";
        return res;
    }

    /// <summary>
    /// 只跑一个节点（它的上游会顺带算出来）：画布上「重跑这个节点」用。
    /// 不碰成片汇总，产物原样返回给界面。
    /// </summary>
    public async Task<(WfNodeResult? result, string error)> RunNodeAsync(WorkflowDoc doc, string nodeId, CancellationToken ct)
    {
        _doc = doc;
        _done.Clear();
        _visiting.Clear();
        var node = doc.Nodes.FirstOrDefault(n => n.Id == nodeId);
        if (node == null) return (null, "这个节点已经不在了");
        try
        {
            var r = await EvalAsync(node, ct).ConfigureAwait(false);
            return (r, "");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return (null, ex.Message); }
    }

    private async Task<WfNodeResult> EvalAsync(WfNode node, CancellationToken ct)
    {
        if (_done.TryGetValue(node.Id, out var cached)) return cached;
        if (!_visiting.Add(node.Id))
            throw new Exception("连线绕成了环：" + (string.IsNullOrWhiteSpace(node.Text) ? node.Id : node.Text));
        try
        {
            var sw = Stopwatch.StartNew();
            Notify(node, "run", "");
            WfNodeResult r;
            try
            {
                r = node.Type switch
                {
                    WfNodeType.Text => await EvalText(node, ct).ConfigureAwait(false),
                    WfNodeType.Image => EvalImage(node),
                    WfNodeType.Video => await EvalVideo(node, ct).ConfigureAwait(false),
                    WfNodeType.Clip => await EvalClip(node, ct).ConfigureAwait(false),
                    WfNodeType.Code => await EvalCode(node, ct).ConfigureAwait(false),
                    WfNodeType.Output => await EvalOutput(node, ct).ConfigureAwait(false),
                    _ => throw new Exception("不认识的节点类型：" + node.Type),
                };
            }
            catch (WfSkipException sx)
            {
                // 这一格跳过（例如没配视频 Key），上游/下游照常继续
                Notify(node, "skip", sx.Message, sw.ElapsedMilliseconds);
                lock (_skipped) _skipped.Add(string.IsNullOrWhiteSpace(node.Text) ? node.Id : node.Text);
                _done[node.Id] = new WfNodeResult { Kind = node.Type, Text = sx.Message };
                return _done[node.Id];
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Notify(node, "err", ex.Message, sw.ElapsedMilliseconds);
                throw;
            }
            Notify(node, "ok", r.Text, sw.ElapsedMilliseconds, r.Paths);
            _done[node.Id] = r;
            return r;
        }
        finally { _visiting.Remove(node.Id); }
    }

    private async Task<WfNodeResult> EvalText(WfNode node, CancellationToken ct)
    {
        string text = node.Text ?? "";
        if (string.IsNullOrWhiteSpace(text))
        {
            // 空文本节点当「汇总」用：把上游文本串起来
            var ups = await UpstreamAsync(node, ct).ConfigureAwait(false);
            text = string.Join("\n", ups.Where(u => u.Kind == WfNodeType.Text && u.Text.Length > 0).Select(u => u.Text));
        }
        if (string.IsNullOrWhiteSpace(text)) throw new Exception("提示词是空的");
        return new WfNodeResult { Kind = WfNodeType.Text, Text = text.Trim() };
    }

    private WfNodeResult EvalImage(WfNode node)
    {
        string p = (node.Path ?? "").Trim().Trim('"');
        if (p.Length == 0) throw new Exception("还没选图片");
        if (!System.IO.File.Exists(p)) throw new Exception("图片不存在：" + p);
        return new WfNodeResult { Kind = WfNodeType.Image, Text = System.IO.Path.GetFileName(p), Paths = new List<string> { p } };
    }

    /// <summary>素材节点：视频原样交给成片；图片用本地 ffmpeg 做成停留 N 秒的片段（不需要视频 API）。</summary>
    private async Task<WfNodeResult> EvalClip(WfNode node, CancellationToken ct)
    {
        string p = (node.Path ?? "").Trim().Trim('"');
        if (p.Length == 0) throw new Exception("还没选素材：点右边「选择视频 / 图片」；也可以改用「视频」节点直接挂本地视频");
        if (!System.IO.File.Exists(p)) throw new Exception("素材不存在：" + p);
        if (!IsVideoFile(p) && !IsImageFile(p))
            throw new Exception("只支持视频或图片素材：" + System.IO.Path.GetFileName(p));

        if (IsImageFile(p) && RenderImageSegment != null)
        {
            int d = node.Duration is >= 1 and <= 60 ? node.Duration : 3;
            string? seg = await RenderImageSegment(p, d, ct).ConfigureAwait(false);
            if (seg != null)
                return new WfNodeResult { Kind = WfNodeType.Clip, Text = System.IO.Path.GetFileName(p) + " → " + d + "s", Paths = new List<string> { seg } };
        }
        return new WfNodeResult { Kind = WfNodeType.Clip, Text = System.IO.Path.GetFileName(p), Paths = new List<string> { p } };
    }

    /// <summary>
    /// 代码动画节点：脚本自己画帧，本地 ffmpeg 编成片段。
    /// 和图片素材一样是纯本地渲染 —— 不调视频接口、不要 Key，导出时只当一段素材。
    /// </summary>
    private async Task<WfNodeResult> EvalCode(WfNode node, CancellationToken ct)
    {
        string code = (node.Code ?? "").Trim();
        string cmd = (node.Cmd ?? "").Trim();
        string entry = (node.Path ?? "").Trim().Trim('"');
        bool html = IsHtmlFile(entry);
        if (code.Length == 0 && cmd.Length == 0 && !html)
            throw new Exception("代码动画是空的：写一段 Python 脚本、填一条渲染命令，或选一个 HTML 场景入口");
        if (RenderCodeNode == null) throw new Exception("当前环境不能渲染代码动画");

        // 上游脚本当参数交给动画（DS_TEXT）：文案和画面可以分开改
        string text = "";
        foreach (var u in await UpstreamAsync(node, ct).ConfigureAwait(false))
            if (u.Kind == WfNodeType.Text && u.Text.Length > 0)
                text = text.Length == 0 ? u.Text : text + "\n" + u.Text;

        int d = node.Duration is >= 1 and <= 60 ? node.Duration : 5;
        var (path, err) = await RenderCodeNode(node, text, ct).ConfigureAwait(false);
        if (path == null)
            throw new Exception(string.IsNullOrWhiteSpace(err) ? "代码动画渲染失败" : err);
        return new WfNodeResult
        {
            Kind = WfNodeType.Code,
            Text = System.IO.Path.GetFileName(path) + " · " + d + "s",
            Paths = new List<string> { path },
        };
    }

    /// <summary>HTML / HTM 场景入口（three.js 这类网页动画）。</summary>
    public static bool IsHtmlFile(string? path)
    {
        string p = (path ?? "").Trim().Trim('"');
        if (p.Length == 0) return false;
        return p.EndsWith(".html", StringComparison.OrdinalIgnoreCase)
               || p.EndsWith(".htm", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<WfNodeResult> EvalVideo(WfNode node, CancellationToken ct)
    {
        // 直接挂了本地视频 / 图片：就把它当这一段素材用 —— 不调接口、不要 Key。
        // 「把视频直接作为素材用于成片」走的就是这条，导出时按连线顺序参与合成。
        string local = (node.Path ?? "").Trim().Trim('"');
        if (local.Length > 0)
        {
            if (!System.IO.File.Exists(local)) throw new Exception("视频文件找不到：" + local);
            if (!IsVideoFile(local) && !IsImageFile(local))
                throw new Exception("只支持视频或图片：" + System.IO.Path.GetFileName(local));
            if (IsImageFile(local) && RenderImageSegment != null)
            {
                int d = node.Duration is >= 1 and <= 60 ? node.Duration : 3;
                string? seg = await RenderImageSegment(local, d, ct).ConfigureAwait(false);
                if (seg != null)
                    return new WfNodeResult
                    {
                        Kind = WfNodeType.Video,
                        Text = System.IO.Path.GetFileName(local) + " · " + d + "s（本地）",
                        Paths = new List<string> { seg },
                    };
            }
            return new WfNodeResult
            {
                Kind = WfNodeType.Video,
                Text = System.IO.Path.GetFileName(local) + "（本地素材）",
                Paths = new List<string> { local },
            };
        }

        if (GenerateVideo == null) throw new Exception("当前环境不能生成视频");
        var ups = await UpstreamAsync(node, ct).ConfigureAwait(false);

        string prompt = (node.Prompt ?? "").Trim();
        if (prompt.Length == 0)
            prompt = string.Join("\n", ups.Where(u => u.Kind == WfNodeType.Text && u.Text.Length > 0).Select(u => u.Text));
        if (prompt.Length == 0) throw new Exception("缺少提示词：连一个文本节点过来，或直接在右边填");

        string? first = ups.Where(u => u.Kind == WfNodeType.Image).SelectMany(u => u.Paths).FirstOrDefault();
        // 显式指定了首帧口就优先用那一条
        string? portFirst = _doc.Edges.Where(e => e.To == node.Id && e.Port == "first").Select(e => e.From).FirstOrDefault();
        if (portFirst != null && _done.TryGetValue(portFirst, out var pf) && pf.Paths.Count > 0)
            first = pf.Paths[0];

        var (path, err) = await GenerateVideo(prompt, first, node.Ratio, node.Duration, node.Model ?? "", ct)
            .ConfigureAwait(false);
        if (path == null)
        {
            string msg = string.IsNullOrWhiteSpace(err) ? "视频生成失败" : err;
            // 没配 Key 不该让整条流水线停下：素材 / 图片本来就能本地合成
            if (msg.Contains("视频 API Key", StringComparison.OrdinalIgnoreCase))
                throw new WfSkipException("需要视频 API Key（素材和图片不需要）");
            throw new Exception(msg);
        }
        return new WfNodeResult
        {
            Kind = WfNodeType.Video,
            Text = System.IO.Path.GetFileName(path),
            Paths = new List<string> { path },
        };
    }

    private async Task<WfNodeResult> EvalOutput(WfNode node, CancellationToken ct)
    {
        var ups = await UpstreamAsync(node, ct).ConfigureAwait(false);
        var vids = new List<string>();
        foreach (var u in ups)
            foreach (string p in u.Paths)
                if ((IsVideoFile(p) || IsImageFile(p)) && !vids.Contains(p)) vids.Add(p);
        if (vids.Count == 0)
        {
            // 分清「根本没连」和「连了但都没产出」，别让用户以为必须加素材
            var linkedNodes = _doc.Edges.Where(e => e.To == node.Id)
                .Select(e => _doc.Nodes.FirstOrDefault(x => x.Id == e.From))
                .OfType<WfNode>()
                .Where(x => x.Type == WfNodeType.Video || x.Type == WfNodeType.Clip || x.Type == WfNodeType.Code)
                .ToList();
            // 上游全是被「没配 Key」跳过的镜头：直接给结论，别列一串同名节点
            bool allSkipped = linkedNodes.Count > 0 && linkedNodes.All(x =>
                _skipped.Contains(string.IsNullOrWhiteSpace(x.Text) ? x.Id : x.Text.Trim()));
            if (allSkipped)
                throw new Exception(linkedNodes.Count + " 个镜头都没产出：没配视频 API Key。" +
                                    "到「设置 → 视频」填 Key，或在节点右边直接选本地视频 / 图片；" +
                                    "「代码动画」和「素材」节点不需要 Key。");
            var names = linkedNodes.Select((x, i) =>
            {
                string t = (x.Text ?? "").Trim();
                return t.Length > 0 ? t : WfTypeName(x.Type) + (i + 1);
            }).ToList();
            throw new Exception(names.Count > 0
                ? "成片还没收到片段：" + string.Join("、", names) +
                  " 都没产出。视频节点右边可以「直接用本地视频」，或点顶部「▶ 生成片段」"
                : "成片没接任何节点：把「视频」「素材」或「代码动画」连到它的「视频」口");
        }
        return new WfNodeResult
        {
            Kind = WfNodeType.Output,
            Text = vids.Count + " 段素材",
            Paths = vids,
        };
    }

    private static string WfTypeName(string type) => type switch
    {
        WfNodeType.Video => "视频",
        WfNodeType.Clip => "素材",
        WfNodeType.Code => "代码动画",
        WfNodeType.Image => "图片",
        _ => "节点",
    };

    /// <summary>取上游节点的结果（按连线插入顺序），没算过的先算。</summary>
    private async Task<List<WfNodeResult>> UpstreamAsync(WfNode node, CancellationToken ct)
    {
        var list = new List<WfNodeResult>();
        foreach (var e in _doc.Edges.Where(x => x.To == node.Id))
        {
            var up = _doc.Nodes.FirstOrDefault(n => n.Id == e.From);
            if (up == null) continue;
            list.Add(await EvalAsync(up, ct).ConfigureAwait(false));
        }
        return list;
    }

    private void Notify(WfNode node, string state, string text, long ms = 0, List<string>? paths = null)
    {
        Report?.Invoke(new Dictionary<string, object?>
        {
            ["ev"] = "wfNode",
            ["node"] = node.Id,
            ["state"] = state,
            ["text"] = text ?? "",
            ["ms"] = ms,
            ["video"] = paths?.FirstOrDefault(p => p.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)),
            ["image"] = paths?.FirstOrDefault(p => !p.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)),
        });
    }
}
