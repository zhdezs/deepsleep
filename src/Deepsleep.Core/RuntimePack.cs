using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;

namespace TrollWrangler.Core;

/// <summary>运行时包里的一个组件（ffmpeg / blender …）。</summary>
public sealed class RuntimeComponent
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>探测到的版本号（探测不到就空）。</summary>
    public string Version { get; set; } = "";
    public string Path { get; set; } = "";
    public bool Ok => Path.Length > 0 && File.Exists(Path);
}

/// <summary>
/// 运行时包：安装包之外单独下载的一大坨外部程序（ffmpeg、Blender…）。
/// 安装包保持小体积，用户要用剪辑 / 建模时再装这个包。
///
/// 目录约定（按优先级找）：
///   1. 设置里指定的目录
///   2. &lt;data&gt;/runtime
///   3. 安装目录/runtime
/// 目录里最好带一个 runtime.json 清单，没有也能靠约定路径识别。
/// </summary>
public static class RuntimePack
{
    public const string ManifestName = "runtime.json";

    /// <summary>候选目录，按优先级排。</summary>
    public static List<string> Candidates(string dataDir, string? configured)
    {
        var list = new List<string>();
        void add(string? p)
        {
            if (string.IsNullOrWhiteSpace(p)) return;
            try
            {
                string full = Path.GetFullPath(p.Trim().Trim('"'));
                if (!list.Contains(full, StringComparer.OrdinalIgnoreCase)) list.Add(full);
            }
            catch { }
        }
        add(configured);
        if (!string.IsNullOrWhiteSpace(dataDir)) add(Path.Combine(dataDir, "runtime"));
        add(Path.Combine(AppContext.BaseDirectory, "runtime"));
        return list;
    }

    /// <summary>
    /// 挑一个真正装着东西的目录。
    /// 用户手动指定了目录就只认它 —— 指错了要明确报「没找到」，
    /// 不能悄悄退回到默认位置，否则用户永远不知道自己选错了。
    /// </summary>
    public static string Resolve(string dataDir, string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            string c;
            try { c = Path.GetFullPath(configured.Trim().Trim('"')); }
            catch { return ""; }
            return LooksLikePack(c) ? c : "";
        }
        foreach (string d in Candidates(dataDir, null))
            if (LooksLikePack(d)) return d;
        return "";
    }

    /// <summary>这个目录像不像一个运行时包（有清单 / 有 bin / 直接有 ffmpeg）。</summary>
    private static bool LooksLikePack(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return false;
        if (File.Exists(Path.Combine(dir, ManifestName))) return true;
        if (Directory.Exists(Path.Combine(dir, "bin"))) return true;
        return FindTool(dir, ToolRelPaths("ffmpeg")) != null;
    }

    /// <summary>各工具可能的相对路径（Windows 带 .exe，类 Unix 不带）。</summary>
    public static string[] ToolRelPaths(string id)
    {
        bool win = Platform.IsWindows;
        string exe(string n) => win ? n + ".exe" : n;
        return id.ToLowerInvariant() switch
        {
            "ffmpeg" => new[]
            {
                Path.Combine("bin", exe("ffmpeg")),
                Path.Combine("ffmpeg", exe("ffmpeg")),
                Path.Combine("bin", "ffmpeg", exe("ffmpeg")),
                exe("ffmpeg"),
            },
            "ffprobe" => new[]
            {
                Path.Combine("bin", exe("ffprobe")),
                Path.Combine("ffmpeg", exe("ffprobe")),
                Path.Combine("bin", "ffmpeg", exe("ffprobe")),
                exe("ffprobe"),
            },
            "blender" => new[]
            {
                Path.Combine("blender", exe("blender")),
                Path.Combine("bin", "blender", exe("blender")),
                Path.Combine("bin", exe("blender")),
                Path.Combine("Blender", exe("blender")),
                exe("blender"),
            },
            _ => new[] { Path.Combine("bin", exe(id)), exe(id) },
        };
    }

    /// <summary>在运行时目录里找一个工具；找不到返回 null。</summary>
    public static string? FindTool(string? dir, params string[] rels)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return null;
        foreach (string rel in rels)
        {
            string p = Path.Combine(dir, rel);
            if (File.Exists(p)) return p;
        }
        // Blender 的便携包常是 blender-4.3.0-windows-x64/blender.exe，扫一层子目录兜底
        try
        {
            string name = Path.GetFileName(rels.Length > 0 ? rels[0] : "");
            if (name.Length > 0)
                foreach (string sub in Directory.GetDirectories(dir))
                {
                    string p = Path.Combine(sub, name);
                    if (File.Exists(p)) return p;
                }
        }
        catch { }
        return null;
    }

    /// <summary>探测运行时包：目录、清单版本、组件列表。</summary>
    public static (string dir, string version, List<RuntimeComponent> comps) Probe(string dataDir, string? configured)
    {
        string dir = Resolve(dataDir, configured);
        string version = "";
        if (dir.Length > 0)
        {
            string mf = Path.Combine(dir, ManifestName);
            if (File.Exists(mf))
            {
                try
                {
                    using var d = System.Text.Json.JsonDocument.Parse(File.ReadAllText(mf));
                    if (d.RootElement.TryGetProperty("version", out var v)) version = v.ToString();
                }
                catch { }
            }
        }

        var comps = new List<RuntimeComponent>();
        foreach (var (id, name) in new[] { ("ffmpeg", "FFmpeg"), ("ffprobe", "FFprobe"), ("blender", "Blender") })
        {
            string? p = dir.Length > 0 ? FindTool(dir, ToolRelPaths(id)) : null;
            var c = new RuntimeComponent { Id = id, Name = name, Path = p ?? "" };
            if (c.Ok) c.Version = VersionOf(p!, id);
            comps.Add(c);
        }
        return (dir, version, comps);
    }

    private static readonly Dictionary<string, (string ver, long at)> _verCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>跑一次 --version 拿版本号。结果缓存 10 分钟，设置页反复刷新不重复起进程。</summary>
    private static string VersionOf(string exe, string id)
    {
        try
        {
            if (_verCache.TryGetValue(exe, out var hit) && DateTimeOffset.UtcNow.ToUnixTimeSeconds() - hit.at < 600)
                return hit.ver;
        }
        catch { }
        string ver = "";
        try
        {
            var psi = new ProcessStartInfo(exe, id == "blender" ? "--version" : "-version")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            using var p = Process.Start(psi);
            if (p != null)
            {
                var t = Platform.ReadProcessOutputAsync(p.StandardOutput);
                if (!p.WaitForExit(6000)) { try { p.Kill(true); } catch { } }
                string o = "";
                try { o = t.Wait(1500) ? t.Result : ""; } catch { }
                string first = (o ?? "").Split('\n').Select(x => x.Trim()).FirstOrDefault(x => x.Length > 0) ?? "";
                // ffmpeg 首行：ffmpeg version 7.1-full_build-www.gyan.dev Copyright…
                // blender 首行：Blender 4.3.0
                if (id == "ffmpeg" || id == "ffprobe")
                {
                    int i = first.IndexOf(" version ", StringComparison.OrdinalIgnoreCase);
                    if (i >= 0)
                    {
                        string rest = first[(i + 9)..].Trim();
                        ver = rest.Split(' ')[0];
                    }
                }
                if (ver.Length == 0) ver = first.Length > 80 ? first[..80] : first;
            }
        }
        catch { }
        try { _verCache[exe] = (ver, DateTimeOffset.UtcNow.ToUnixTimeSeconds()); } catch { }
        return ver;
    }

    /// <summary>写一份清单（构建脚本解压后没有清单时也能补上）。</summary>
    public static void WriteManifest(string dir, string version, IEnumerable<RuntimeComponent> comps)
    {
        try
        {
            Directory.CreateDirectory(dir);
            var obj = new
            {
                name = "deepsleep-runtime",
                version,
                built = DateTime.Now.ToString("yyyy-MM-dd"),
                components = comps.Where(c => c.Ok).Select(c => new { id = c.Id, version = c.Version }).ToList(),
            };
            File.WriteAllText(Path.Combine(dir, ManifestName),
                System.Text.Json.JsonSerializer.Serialize(obj, new System.Text.Json.JsonSerializerOptions
                {
                    WriteIndented = true,
                    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                }), new UTF8Encoding(false));
        }
        catch { }
    }
}
