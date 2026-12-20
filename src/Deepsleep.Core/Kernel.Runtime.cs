using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace TrollWrangler.Core;

/// <summary>
/// 运行时包（安装包之外单独下的 ffmpeg / Blender 那一坨）。
/// 这里只负责：报告状态、换目录、把路径交给需要它的模块。
/// </summary>
public sealed partial class Kernel
{
    /// <summary>当前生效的运行时目录（没装就是空串）。</summary>
    private string RuntimeDir() => RuntimePack.Resolve(_dataDir, _config.RuntimeDir);

    private object RuntimeJson()
    {
        var (dir, ver, comps) = RuntimePack.Probe(_dataDir, _config.RuntimeDir);
        return new
        {
            dir,
            version = ver,
            found = dir.Length > 0,
            configured = _config.RuntimeDir ?? "",
            // 给界面一句话结论：装了哪些
            summary = dir.Length == 0
                ? "没装运行时包（剪辑合成、Blender 建模需要它）"
                : comps.Where(c => c.Ok).Select(c => c.Name).DefaultIfEmpty("（空目录）").Aggregate((a, b) => a + " · " + b),
            components = comps.Select(c => new
            {
                id = c.Id, name = c.Name, version = c.Version, path = c.Path, ok = c.Ok,
            }).ToList(),
        };
    }

    private void EmitRuntime() => Emit(new { ev = "runtime", info = RuntimeJson() });

    /// <summary>
    /// 从 zip 安装运行时包：解到 data/runtime，识别到组件就立刻生效。
    /// 包里通常有一层顶层目录（deepsleep-runtime/…），这里会自己找 runtime.json 所在的那层。
    /// </summary>
    private void InstallRuntime(string zipPath)
    {
        try
        {
            string zip = (zipPath ?? "").Trim().Trim('"');
            if (!File.Exists(zip)) { Emit(new { ev = "toast", text = "找不到这个 zip：" + zip }); return; }
            if (!zip.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            { Emit(new { ev = "toast", text = "只支持 .zip 的运行时包" }); return; }

            string tmp = Path.Combine(Path.GetTempPath(), "ds_rt_" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(tmp);
            System.IO.Compression.ZipFile.ExtractToDirectory(zip, tmp, true);

            // 找到清单所在的那层（最多往下找两层）
            string root = tmp;
            if (!File.Exists(Path.Combine(root, RuntimePack.ManifestName)))
            {
                string? hit = null;
                foreach (string d in Directory.GetDirectories(tmp))
                {
                    if (File.Exists(Path.Combine(d, RuntimePack.ManifestName))) { hit = d; break; }
                    foreach (string d2 in Directory.GetDirectories(d))
                        if (File.Exists(Path.Combine(d2, RuntimePack.ManifestName))) { hit = d2; break; }
                    if (hit != null) break;
                }
                if (hit == null)
                {
                    // 没清单也行：只要有一层目录里有 bin 就认它
                    hit = Directory.GetDirectories(tmp)
                        .FirstOrDefault(d => Directory.Exists(Path.Combine(d, "bin")));
                }
                if (hit != null) root = hit;
            }

            string dest = string.IsNullOrWhiteSpace(_config.RuntimeDir)
                ? Path.Combine(_dataDir, "runtime")
                : _config.RuntimeDir;
            Directory.CreateDirectory(dest);
            CopyTree(root, dest);
            try { Directory.Delete(tmp, true); } catch { }

            var (dir, ver, comps) = RuntimePack.Probe(_dataDir, _config.RuntimeDir);
            int n = comps.Count(c => c.Ok);
            if (n == 0)
            {
                Emit(new { ev = "toast", text = "解压完了，但没识别到 ffmpeg / Blender，确认下包的结构" });
            }
            else
            {
                if (ver.Length == 0) RuntimePack.WriteManifest(dir, "1.0.0", comps);
                Emit(new { ev = "toast", text = "运行时包已装好：" + string.Join(" · ", comps.Where(c => c.Ok).Select(c => c.Name)) });
            }
            EmitRuntime();
            TryAutoConnectBlender();
        }
        catch (Exception ex)
        {
            Emit(new { ev = "toast", text = "安装运行时包失败：" + ex.Message });
        }
    }

    /// <summary>整棵目录拷过去（覆盖同名文件），不删目标里已有的东西。</summary>
    private static void CopyTree(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (string f in Directory.GetFiles(src))
            File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), true);
        foreach (string d in Directory.GetDirectories(src))
            CopyTree(d, Path.Combine(dst, Path.GetFileName(d)));
    }

    /// <summary>指定运行时目录（传空串 = 回到默认位置）。</summary>
    private void SetRuntimeDir(string path)
    {
        try
        {
            string p = (path ?? "").Trim().Trim('"');
            _config.RuntimeDir = p;
            _config.Save();
            var (dir, _, comps) = RuntimePack.Probe(_dataDir, _config.RuntimeDir);
            if (p.Length > 0 && dir.Length == 0)
                Emit(new { ev = "toast", text = "这个目录里没找到 ffmpeg / Blender，确认选的是包里那个 runtime 目录" });
            else if (comps.Any(c => c.Ok))
                Emit(new { ev = "toast", text = "运行时包已启用：" + string.Join(" · ", comps.Where(c => c.Ok).Select(c => c.Name + " " + c.Version)) });
            EmitRuntime();
            // Blender 探到了就顺手连上，省得用户再去连接器里点一次
            TryAutoConnectBlender();
        }
        catch (Exception ex) { Emit(new { ev = "toast", text = "设置运行时目录失败：" + ex.Message }); }
    }

    /// <summary>
    /// 运行时包里带 Blender 时自动连上（用户没手动连过才动）。
    /// 「装完运行时包 → AI 就有建模工具」，不用再走一遍连接器。
    /// </summary>
    private void TryAutoConnectBlender()
    {
        try
        {
            if (ConnectorStore.Token(_dataDir, "blender").Length > 0) return;   // 用户自己连过，别覆盖
            string? exe = BlenderHint();
            if (string.IsNullOrWhiteSpace(exe)) return;
            var probe = new TrollWrangler.BlenderConnector { Path = exe };
            // Task.Run 包一层：这个方法可能在 UI 线程上被调用，直接同步等 async 会死锁
            var (ok, _, ver) = Task.Run(() => probe.ValidateAsync()).GetAwaiter().GetResult();
            probe.Dispose();
            if (!ok) return;
            _config.BlenderPath = exe;
            _config.Save();
            ConnectorStore.Save(_dataDir, "blender", exe, ver);
            RefreshConnectors();
            EmitConnectors();
            Emit(new { ev = "toast", text = "已自动连接运行时包里的 " + ver });
        }
        catch { }
    }

    /// <summary>给别处用的 ffmpeg 路径：运行时包优先，其次环境变量、data/bin、安装目录、PATH。</summary>
    private string FfmpegExe()
    {
        string dir = RuntimeDir();
        if (dir.Length > 0)
        {
            string? p = RuntimePack.FindTool(dir, RuntimePack.ToolRelPaths("ffmpeg"));
            if (p != null) return p;
        }
        string? env = Environment.GetEnvironmentVariable("DEEPSLEEP_FFMPEG");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(env)) return env;
        foreach (string c in new[]
        {
            Path.Combine(_dataDir, "bin", "ffmpeg.exe"),
            Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe"),
            Path.Combine(AppContext.BaseDirectory, "tools", "ffmpeg.exe"),
        })
            if (File.Exists(c)) return c;
        return "ffmpeg";
    }

    /// <summary>Blender 连接器的探测提示：运行时包里的 blender 也算。</summary>
    private string BlenderHint()
    {
        string dir = RuntimeDir();
        if (dir.Length == 0) return "";
        return RuntimePack.FindTool(dir, RuntimePack.ToolRelPaths("blender")) ?? "";
    }
}
