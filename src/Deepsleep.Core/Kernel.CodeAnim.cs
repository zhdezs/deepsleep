using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using TrollWrangler;

namespace TrollWrangler.Core;

/// <summary>
/// 代码动画：用户 / AI 写一段 Python 画帧，本地 ffmpeg 编成 mp4。
/// 和「素材」一样是纯本地渲染 —— 不调视频接口、不要 Key，导出时只当一段片段参与合成。
/// 脚本约定：把 f0000.png / f0001.png … 写进 DS_FRAMES（内置 dsanim.py 已封装好），
/// 或者自己写出 mp4 到 DS_OUT。
/// </summary>
public sealed partial class Kernel
{
    private static string? _pyExe;
    private static bool _pyProbed;
    private static string? _nodeExe;
    private static bool _nodeProbed;

    /// <summary>渲染一段代码动画：（脚本, 秒, 画幅, 上游文字）→（本地 mp4, 错误）。</summary>
    private (string? path, string? err) RenderCodeClip(string code, int seconds, string ratio, string text)
    {
        string dir = Path.Combine(_dataDir, "anim",
            DateTime.Now.ToString("yyyyMMdd_HHmmss") + "_" + Guid.NewGuid().ToString("N")[..6]);
        try
        {
            Directory.CreateDirectory(dir);
            string frames = Path.Combine(dir, "frames");
            Directory.CreateDirectory(frames);

            // 内置绘图库：纯标准库，不要求用户装 Pillow
            string helper = Path.Combine(AppContext.BaseDirectory, "assets", "anim", "dsanim.py");
            if (!File.Exists(helper))
                return (null, "内置绘图库找不到（安装目录 assets/anim/dsanim.py 缺失），重装一下客户端");
            File.Copy(helper, Path.Combine(dir, "dsanim.py"), true);

            string script = Path.Combine(dir, "script.py");
            File.WriteAllText(script, code, new UTF8Encoding(false));

            string? py = FindPython();
            if (py == null)
                return (null, "代码动画需要 Python 3：装一个 Python 3（或把 python.exe 放进 data/bin），再点「生成片段」");

            var (w, h) = RatioSize(ratio);
            const int fps = 30;
            int total = Math.Max(1, seconds * fps);
            string outMp4 = Path.Combine(dir, "out.mp4");

            var psi = new ProcessStartInfo(py)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = dir,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            if (string.Equals(Path.GetFileNameWithoutExtension(py), "py", StringComparison.OrdinalIgnoreCase))
                psi.ArgumentList.Add("-3");
            psi.ArgumentList.Add(script);

            // 脚本只认环境变量，不用去猜参数怎么传
            psi.Environment["DS_FRAMES"] = frames;
            psi.Environment["DS_FPS"] = fps.ToString();
            psi.Environment["DS_DURATION"] = seconds.ToString();
            psi.Environment["DS_WIDTH"] = w.ToString();
            psi.Environment["DS_HEIGHT"] = h.ToString();
            psi.Environment["DS_TOTAL"] = total.ToString();
            psi.Environment["DS_OUT"] = outMp4;
            psi.Environment["DS_TEXT"] = text ?? "";
            psi.Environment["PYTHONIOENCODING"] = "utf-8";
            psi.Environment["PYTHONUTF8"] = "1";
            psi.Environment["PYTHONDONTWRITEBYTECODE"] = "1";

            string stdout = "", stderr = "";
            int exit = -1;
            using (var p = Process.Start(psi))
            {
                if (p == null) return (null, "Python 起不来：" + py);
                var outTask = p.StandardOutput.ReadToEndAsync();
                var errTask = p.StandardError.ReadToEndAsync();
                // 画帧本来就慢（几秒的动画要画上百帧），给足时间；超时当成死循环
                int limit = Math.Clamp(60 + seconds * 15, 90, 300);
                if (!p.WaitForExit(limit * 1000))
                {
                    try { p.Kill(true); } catch { }
                    return (null, "脚本跑了 " + limit + " 秒还没结束（超时）：检查一下是不是死循环，或帧数太多");
                }
                exit = p.ExitCode;
                try { stdout = outTask.Wait(3000) ? outTask.Result : ""; } catch { }
                try { stderr = errTask.Wait(3000) ? errTask.Result : ""; } catch { }
            }

            // 脚本自己写出了 mp4：直接采用
            if (File.Exists(outMp4) && new FileInfo(outMp4).Length > 0)
                return (outMp4, null);

            var pics = Directory.Exists(frames)
                ? Directory.GetFiles(frames, "f*.png").OrderBy(x => x, StringComparer.Ordinal).ToList()
                : new List<string>();
            if (pics.Count == 0)
            {
                string tail = Tail(stderr.Length > 0 ? stderr : stdout, 500);
                if (exit != 0)
                    return (null, "脚本报错（退出码 " + exit + "）：" + (tail.Length > 0 ? tail : "没有任何输出"));
                return (null, "脚本没画出帧：用 dsanim.run(draw) 或把 PNG 存进环境变量 DS_FRAMES" +
                              (tail.Length > 0 ? "（输出：" + tail + "）" : ""));
            }

            // 帧 → mp4
            if (!EncodeFrames(frames, outMp4, w, h, fps, out string encErr))
                return (null, encErr);
            if (!File.Exists(outMp4)) return (null, "编码没有产出文件，检查 ffmpeg 是否可用");

            // 帧很占地方（几秒就上百 MB），编完就清掉；脚本留着方便排查
            try { Directory.Delete(frames, true); } catch { }
            return (outMp4, null);
        }
        catch (Exception ex)
        {
            return (null, "代码动画失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 代码动画总入口：填了渲染命令就走命令；给了 HTML 入口就用无头浏览器出帧；
    /// 否则按 Python 画帧。三条路都是本地渲染，不调视频接口、不要 Key。
    /// </summary>
    private (string? path, string? err) RenderCodeNode(WfNode node, string text)
    {
        int seconds = node.Duration is >= 1 and <= 60 ? node.Duration : 5;
        string ratio = node.Ratio ?? "16:9";
        string cmd = (node.Cmd ?? "").Trim();
        string entry = (node.Path ?? "").Trim().Trim('"');

        if (cmd.Length > 0) return RenderCodeCommand(cmd, node, seconds, ratio, text);
        if (WorkflowRunner.IsHtmlFile(entry)) return RenderHtmlClip(entry, seconds, ratio, text);
        return RenderCodeClip(node.Code ?? "", seconds, ratio, text);
    }

    /// <summary>
    /// 「渲染命令」模式：任何能在命令行里跑出画面/视频的程序都能用。
    /// 命令里可用占位符，产物认 {out} 那个 mp4，或 {frames} 里连续的 f0000.png。
    /// </summary>
    private (string? path, string? err) RenderCodeCommand(string cmd, WfNode node, int seconds, string ratio, string text)
    {
        string dir = Path.Combine(_dataDir, "anim",
            DateTime.Now.ToString("yyyyMMdd_HHmmss") + "_" + Guid.NewGuid().ToString("N")[..6]);
        try
        {
            Directory.CreateDirectory(dir);
            string frames = Path.Combine(dir, "frames");
            Directory.CreateDirectory(frames);
            string outMp4 = Path.Combine(dir, "out.mp4");
            var (w, h) = RatioSize(ratio);
            const int fps = 30;
            int total = Math.Max(1, seconds * fps);
            string work = ResolveWorkDir(node, dir);

            string line = ExpandCommand(cmd, dir, frames, outMp4, work, seconds, fps, w, h, total);
            var psi = ShellStartInfo(line, work);
            psi.Environment["DS_FRAMES"] = frames;
            psi.Environment["DS_FPS"] = fps.ToString();
            psi.Environment["DS_DURATION"] = seconds.ToString();
            psi.Environment["DS_WIDTH"] = w.ToString();
            psi.Environment["DS_HEIGHT"] = h.ToString();
            psi.Environment["DS_TOTAL"] = total.ToString();
            psi.Environment["DS_OUT"] = outMp4;
            psi.Environment["DS_WORK"] = work;
            psi.Environment["DS_TEXT"] = text ?? "";
            psi.Environment["PYTHONIOENCODING"] = "utf-8";
            psi.Environment["PYTHONUTF8"] = "1";

            string stdout = "", stderr = "";
            int exit = -1;
            using (var p = Process.Start(psi))
            {
                if (p == null) return (null, "命令起不来：" + line);
                var outTask = p.StandardOutput.ReadToEndAsync();
                var errTask = p.StandardError.ReadToEndAsync();
                // 逐帧渲染本来就慢（无头浏览器 720p 约 100ms/帧），给足时间；超时当卡死
                int limit = Math.Clamp(120 + seconds * 30, 180, 900);
                if (!p.WaitForExit(limit * 1000))
                {
                    try { p.Kill(true); } catch { }
                    return (null, "渲染命令跑了 " + limit + " 秒还没结束（超时）：检查脚本是不是卡住了，或把帧数调小");
                }
                exit = p.ExitCode;
                try { stdout = outTask.Wait(3000) ? outTask.Result : ""; } catch { }
                try { stderr = errTask.Wait(3000) ? errTask.Result : ""; } catch { }
            }

            // 命令自己写出了 mp4：直接采用
            if (File.Exists(outMp4) && new FileInfo(outMp4).Length > 0)
                return (outMp4, null);

            var pics = Directory.Exists(frames)
                ? Directory.GetFiles(frames, "f*.png").OrderBy(x => x, StringComparer.Ordinal).ToList()
                : new List<string>();
            if (pics.Count == 0)
            {
                string tail = Tail(stderr.Length > 0 ? stderr : stdout, 600);
                string hint = exit != 0
                    ? "渲染命令报错（退出码 " + exit + "）："
                    : "渲染命令没产出画面：把帧写成 {frames} 里的 f0000.png，或直接写一个 mp4 到 {out}。";
                return (null, hint + (tail.Length > 0 ? "（输出：" + tail + "）" : ""));
            }

            if (!EncodeFrames(frames, outMp4, w, h, fps, out string encErr))
                return (null, encErr);
            if (!File.Exists(outMp4)) return (null, "编码没有产出文件，检查 ffmpeg 是否可用");
            try { Directory.Delete(frames, true); } catch { }
            return (outMp4, null);
        }
        catch (Exception ex)
        {
            return (null, "渲染命令失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 「HTML 场景」模式：three.js / Canvas 这类网页动画本来就没法直接编成视频。
    /// 用无头 Edge 逐帧定帧取 canvas，再交给 ffmpeg —— 全本地，不要 Key。
    /// 页面需要暴露定帧接口：window.dsSeek(t)/window.dsGrab()，或 pelicanDirector.seekTo/getCanvasDataURL。
    /// </summary>
    private (string? path, string? err) RenderHtmlClip(string entry, int seconds, string ratio, string text)
    {
        if (!File.Exists(entry)) return (null, "HTML 场景入口找不到：" + entry);
        string? nodeExe = FindNode();
        if (nodeExe == null)
            return (null, "渲染网页动画需要 Node.js：装一个 Node（或把 node.exe 放进 data/bin），再点「生成片段」");

        string helper = Path.Combine(AppContext.BaseDirectory, "assets", "render", "html2clip.js");
        if (!File.Exists(helper))
            return (null, "内置网页渲染器找不到（安装目录 assets/render/html2clip.js 缺失），重装一下客户端");

        string dir = Path.Combine(_dataDir, "anim",
            DateTime.Now.ToString("yyyyMMdd_HHmmss") + "_" + Guid.NewGuid().ToString("N")[..6]);
        try
        {
            Directory.CreateDirectory(dir);
            string frames = Path.Combine(dir, "frames");
            Directory.CreateDirectory(frames);
            string outMp4 = Path.Combine(dir, "out.mp4");
            var (w, h) = RatioSize(ratio);
            const int fps = 30;

            var psi = new ProcessStartInfo(nodeExe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = Path.GetDirectoryName(entry) ?? dir,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            psi.ArgumentList.Add(helper);
            psi.ArgumentList.Add("--file"); psi.ArgumentList.Add(entry);
            psi.ArgumentList.Add("--from"); psi.ArgumentList.Add("0");
            psi.ArgumentList.Add("--dur"); psi.ArgumentList.Add(seconds.ToString());
            psi.ArgumentList.Add("--fps"); psi.ArgumentList.Add(fps.ToString());
            psi.ArgumentList.Add("--w"); psi.ArgumentList.Add(w.ToString());
            psi.ArgumentList.Add("--h"); psi.ArgumentList.Add(h.ToString());
            psi.ArgumentList.Add("--outframes"); psi.ArgumentList.Add(frames);

            string stdout = "", stderr = "";
            int exit = -1;
            using (var p = Process.Start(psi))
            {
                if (p == null) return (null, "Node 起不来：" + nodeExe);
                var outTask = p.StandardOutput.ReadToEndAsync();
                var errTask = p.StandardError.ReadToEndAsync();
                int limit = Math.Clamp(180 + seconds * 40, 240, 900);
                if (!p.WaitForExit(limit * 1000))
                {
                    try { p.Kill(true); } catch { }
                    return (null, "网页动画渲染超时（" + limit + " 秒）：场景可能太重，或页面没有按时间定帧就一直在跑");
                }
                exit = p.ExitCode;
                try { stdout = outTask.Wait(3000) ? outTask.Result : ""; } catch { }
                try { stderr = errTask.Wait(3000) ? errTask.Result : ""; } catch { }
            }

            var pics = Directory.Exists(frames)
                ? Directory.GetFiles(frames, "f*.png").OrderBy(x => x, StringComparer.Ordinal).ToList()
                : new List<string>();
            if (pics.Count == 0)
            {
                string tail = Tail(stderr.Length > 0 ? stderr : stdout, 700);
                return (null, (exit != 0 ? "网页动画渲染失败（退出码 " + exit + "）：" : "网页没列出任何画面：") +
                              (tail.Length > 0 ? tail : "检查页面是否暴露了 seekTo / getCanvasDataURL"));
            }

            if (!EncodeFrames(frames, outMp4, w, h, fps, out string encErr))
                return (null, encErr);
            try { Directory.Delete(frames, true); } catch { }
            return (outMp4, null);
        }
        catch (Exception ex)
        {
            return (null, "网页动画失败：" + ex.Message);
        }
    }

    /// <summary>帧目录 → mp4：统一 H.264 / 30fps，尺寸按画幅补边。</summary>
    private bool EncodeFrames(string frames, string outMp4, int w, int h, int fps, out string err)
    {
        err = "";
        string ffmpeg = FfmpegExe();
        var args = new List<string>
        {
            "-y", "-hide_banner", "-loglevel", "error",
            "-start_number", "0", "-framerate", fps.ToString(),
            "-i", Path.Combine(frames, "f%04d.png"),
            "-vf", $"scale={w}:{h}:force_original_aspect_ratio=decrease," +
                   $"pad={w}:{h}:(ow-iw)/2:(oh-ih)/2,setsar=1,fps={fps}",
            "-c:v", "libx264", "-preset", "veryfast", "-crf", "20",
            "-pix_fmt", "yuv420p", "-an", outMp4,
        };
        if (!RunFfmpeg(ffmpeg, args, out string ferr))
        {
            string why = ferr.Contains("No such file", StringComparison.OrdinalIgnoreCase)
                ? "帧文件名要连续：f0000.png、f0001.png …"
                : (ferr.Length > 300 ? ferr[^300..] : ferr);
            err = "编码失败：" + why + "（需要 ffmpeg：设置 → 运行时包）";
            return false;
        }
        return true;
    }

    /// <summary>命令模式的占位符替换。路径原样替换，含空格的路径请在自己的命令里加引号。</summary>
    private static string ExpandCommand(string cmd, string dir, string frames, string outMp4,
                                        string work, int seconds, int fps, int w, int h, int total)
    {
        return cmd
            .Replace("{out}", outMp4, StringComparison.OrdinalIgnoreCase)
            .Replace("{frames}", frames, StringComparison.OrdinalIgnoreCase)
            .Replace("{dir}", dir, StringComparison.OrdinalIgnoreCase)
            .Replace("{work}", work, StringComparison.OrdinalIgnoreCase)
            .Replace("{from}", "0", StringComparison.OrdinalIgnoreCase)
            .Replace("{dur}", seconds.ToString(), StringComparison.OrdinalIgnoreCase)
            .Replace("{fps}", fps.ToString(), StringComparison.OrdinalIgnoreCase)
            .Replace("{total}", total.ToString(), StringComparison.OrdinalIgnoreCase)
            .Replace("{w}", w.ToString(), StringComparison.OrdinalIgnoreCase)
            .Replace("{h}", h.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>命令的工作目录：节点填的项目入口（文件取其目录），没填就用临时目录。</summary>
    private static string ResolveWorkDir(WfNode node, string fallback)
    {
        string entry = (node.Path ?? "").Trim().Trim('"');
        try
        {
            if (entry.Length == 0) return fallback;
            if (Directory.Exists(entry)) return entry;
            if (File.Exists(entry)) return Path.GetDirectoryName(entry) ?? fallback;
        }
        catch { }
        return fallback;
    }

    private static ProcessStartInfo ShellStartInfo(string line, string work)
    {
        ProcessStartInfo psi;
        if (Platform.IsWindows)
        {
            // 命令常以 "C:\xx\ffmpeg.exe" 开头。交给 cmd 会被它的引号规则来回折腾
            // （剥首尾引号、再转义），所以能直接启动就直启；有管道 / 重定向 / 内建命令时才走 cmd。
            var (exe, rest) = SplitExe(line);
            if (exe != null && (exe.Contains('\\') || exe.Contains('/')) && File.Exists(exe))
                psi = new ProcessStartInfo(exe) { Arguments = rest };
            else
                psi = new ProcessStartInfo("cmd.exe") { Arguments = "/d /s /c " + line };
        }
        else
        {
            psi = new ProcessStartInfo("/bin/sh") { ArgumentList = { "-c", line } };
        }
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.WorkingDirectory = work;
        psi.StandardOutputEncoding = Encoding.UTF8;
        psi.StandardErrorEncoding = Encoding.UTF8;
        return psi;
    }

    /// <summary>把命令行拆成「可执行文件 + 其余参数」，认 "带空格的路径" 这种开头。</summary>
    private static (string? exe, string rest) SplitExe(string line)
    {
        line = (line ?? "").Trim();
        if (line.Length == 0) return (null, "");
        if (line[0] == '"')
        {
            int end = line.IndexOf('"', 1);
            if (end > 1) return (line[1..end], line[(end + 1)..].Trim());
            return (null, line);
        }
        int sp = line.IndexOf(' ');
        if (sp < 0) return (line, "");
        string first = line[..sp];
        // 未加引号但本身含路径分隔符：允许 "C:\a b\ffmpeg.exe" 这种写法被拆错时退回 shell
        return (first, line[(sp + 1)..].Trim());
    }

    /// <summary>找 Node：运行时包 / data/bin → PATH → 常见安装路径。</summary>
    private string? FindNode()
    {
        if (_nodeProbed) return _nodeExe;
        _nodeProbed = true;

        var cands = new List<string>();
        string rt = RuntimeDir();
        if (rt.Length > 0)
            foreach (string rel in new[] { Path.Combine("bin", "node.exe"), Path.Combine("node", "node.exe") })
            {
                string full = Path.Combine(rt, rel);
                if (File.Exists(full)) cands.Add(full);
            }
        foreach (string rel in new[] { Path.Combine("bin", "node.exe") })
        {
            string full = Path.Combine(_dataDir, rel);
            if (File.Exists(full)) cands.Add(full);
        }
        cands.Add("node");
        if (Platform.IsWindows)
        {
            string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            cands.Add(Path.Combine(pf, "nodejs", "node.exe"));
            cands.Add(Path.Combine(pf.Replace("Program Files", "Program Files (x86)"), "nodejs", "node.exe"));
        }
        else
        {
            foreach (string full in new[] { "/usr/local/bin/node", "/opt/homebrew/bin/node", "/usr/bin/node" })
                if (File.Exists(full)) cands.Add(full);
        }

        foreach (string c in cands)
        {
            try
            {
                var psi = new ProcessStartInfo(c)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                psi.ArgumentList.Add("--version");
                using var p = Process.Start(psi);
                if (p == null) continue;
                var o = p.StandardOutput.ReadToEndAsync();
                if (!p.WaitForExit(4000)) { try { p.Kill(true); } catch { } continue; }
                if (p.ExitCode == 0) { _nodeExe = c; return c; }
            }
            catch { }
        }
        _nodeExe = null;
        return null;
    }

    /// <summary>画幅 → 像素。认 16:9 / 9:16 / 1:1 / 4:3 / 3:4，也认 1920x1080 这种。</summary>
    private static (int w, int h) RatioSize(string? ratio)
    {
        string r = (ratio ?? "").Trim().ToLowerInvariant();
        int xi = r.IndexOf('x');
        if (xi > 0 && int.TryParse(r[..xi], out int pw) && int.TryParse(r[(xi + 1)..], out int ph)
            && pw >= 16 && ph >= 16)
            return (pw - pw % 2, ph - ph % 2);
        return r switch
        {
            "9:16" => (720, 1280),
            "1:1" => (1024, 1024),
            "4:3" => (1024, 768),
            "3:4" => (768, 1024),
            _ => (1280, 720),
        };
    }

    private static string Tail(string s, int max)
    {
        s = (s ?? "").Trim();
        if (s.Length == 0) return "";
        return s.Length <= max ? s : "…" + s[^max..];
    }

    /// <summary>找 Python 3：运行时包 / data/bin → py 启动器 → python3 → python → 常见安装路径。</summary>
    private string? FindPython()
    {
        if (_pyProbed) return _pyExe;
        _pyProbed = true;

        var cands = new List<string>();
        string rt = RuntimeDir();
        if (rt.Length > 0)
        {
            foreach (string rel in new[] { Path.Combine("bin", "python.exe"), Path.Combine("python", "python.exe") })
            {
                string full = Path.Combine(rt, rel);
                if (File.Exists(full)) cands.Add(full);
            }
        }
        foreach (string rel in new[] { Path.Combine("bin", "python.exe"), Path.Combine("bin", "python3.exe") })
        {
            string full = Path.Combine(_dataDir, rel);
            if (File.Exists(full)) cands.Add(full);
        }
        if (Platform.IsWindows)
        {
            cands.Add("py");
            cands.Add("python");
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            foreach (string ver in new[] { "Python314", "Python313", "Python312", "Python311", "Python310" })
            {
                string full = Path.Combine(local, "Programs", "Python", ver, "python.exe");
                if (File.Exists(full)) cands.Add(full);
            }
        }
        else
        {
            cands.Add("python3");
            cands.Add("python");
            foreach (string full in new[]
                     {
                         "/usr/bin/python3", "/usr/local/bin/python3", "/opt/homebrew/bin/python3",
                     })
                if (File.Exists(full)) cands.Add(full);
        }

        foreach (string c in cands)
        {
            try
            {
                var psi = new ProcessStartInfo(c)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                bool isPy = string.Equals(Path.GetFileNameWithoutExtension(c), "py", StringComparison.OrdinalIgnoreCase);
                if (isPy) psi.ArgumentList.Add("-3");
                psi.ArgumentList.Add("--version");
                using var p = Process.Start(psi);
                if (p == null) continue;
                var o = p.StandardOutput.ReadToEndAsync();
                var e = p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit(4000)) { try { p.Kill(true); } catch { } continue; }
                string v = (o.Wait(1000) ? o.Result : "") + (e.Wait(1000) ? e.Result : "");
                if (v.Contains("Python 3")) { _pyExe = c; return c; }
            }
            catch { /* 下一个 */ }
        }
        _pyExe = null;
        return null;
    }
}
