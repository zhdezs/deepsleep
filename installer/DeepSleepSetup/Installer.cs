using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace DeepSleepSetup;

/// <summary>
/// 落盘部分：解包 → 快捷方式 → 卸载登记 → 文件关联。
/// 逻辑与以前内嵌式安装器完全一致（用户数据保护、杀进程、data\config.json 备份），
/// 只是载荷来源从"程序内嵌资源"换成"刚下载的 zip 文件"。
/// </summary>
internal static class Installer
{
    public const string AppName = "deepsleep";
    public const string AppDisplay = "deepsleep AI 助手";
    public const string Publisher = "deepsleep";
    public const string ExeName = "deepsleep.exe";

    public static string UninstallKey =>
        @"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + AppName;

    /// <summary>默认装到 %LOCALAPPDATA%\Programs\deepsleep（不需要管理员权限）。</summary>
    public static string DefaultDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                     "Programs", AppName);

    /// <summary>已安装版本（读卸载项）；没装过返回空串。</summary>
    public static string InstalledVersion
    {
        get
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(UninstallKey))
                    return key?.GetValue("DisplayVersion") as string ?? "";
            }
            catch { return ""; }
        }
    }

    public static string InstalledDir
    {
        get
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(UninstallKey))
                    return key?.GetValue("InstallLocation") as string ?? "";
            }
            catch { return ""; }
        }
    }

    /// <summary>解压进度：0-100 + 当前在解哪个文件。</summary>
    public sealed class ExtractProgress
    {
        public double Percent;
        public string File = "";
    }

    /// <summary>
    /// 安装主体。<paramref name="zipPath"/> 是刚下载（或 --pkg 指定）的整包。
    /// </summary>
    public static void Install(string target, string zipPath, string displayVersion,
                               bool desktopShortcut, bool registerUninstall,
                               IProgress<ExtractProgress>? progress)
    {
        progress?.Report(new ExtractProgress { Percent = 0, File = "正在结束正在运行的程序…" });
        KillRunningApp(target);

        Extract(zipPath, target, progress);

        progress?.Report(new ExtractProgress { Percent = 96, File = "正在创建快捷方式…" });
        CreateShortcuts(target, desktopShortcut);

        progress?.Report(new ExtractProgress { Percent = 98, File = "正在登记卸载信息…" });
        if (registerUninstall) RegisterUninstallEntry(target, displayVersion);

        // 装完就把 .dslt / .dslp 绑到本程序：双击扩展包直接安装，不用等第一次启动
        RegisterFileAssociations(target);
        progress?.Report(new ExtractProgress { Percent = 100, File = "安装完成" });
    }

    /// <summary>
    /// 只修周边登记，不碰程序文件：开始菜单/桌面快捷方式、.dslt/.dslp 关联。
    /// 用途：快捷方式被别的东西改指到别处、安装目录整体搬过位置、杀软清掉了开始菜单项。
    /// 成功返回 null，失败返回给用户看的原因。
    /// </summary>
    public static string? Repair(string target, bool desktopShortcut)
    {
        string exe = Path.Combine(target, ExeName);
        if (!File.Exists(exe)) return "该目录里没有 " + ExeName + "：" + target;
        CreateShortcuts(target, desktopShortcut);
        RegisterFileAssociations(target);
        return null;
    }

    /// <summary>
    /// 安装前先把正在跑的 deepsleep 结束掉：exe/dll 还被占用时解压会失败，
    /// 留下半新半旧的安装目录（以前升级卡住就是这个）。
    /// </summary>
    private static void KillRunningApp(string target)
    {
        string exe = Path.Combine(target, ExeName);
        foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(ExeName)))
        {
            try
            {
                bool mine = true;
                try
                {
                    string? path = p.MainModule?.FileName;
                    if (path != null) mine = string.Equals(path, exe, StringComparison.OrdinalIgnoreCase);
                }
                catch { }
                if (!mine) continue;
                p.Kill();
                p.WaitForExit(4000);
            }
            catch { }
        }
        Thread.Sleep(400);      // 给文件句柄一点释放时间
    }

    private static void Extract(string zipPath, string target, IProgress<ExtractProgress>? progress)
    {
        using (var zip = ZipFile.OpenRead(zipPath))
        {
            var entries = zip.Entries.Where(en => !string.IsNullOrEmpty(en.Name)).ToList();
            if (entries.Count == 0) throw new InvalidOperationException("程序包为空。");

            Directory.CreateDirectory(target);
            BackupUserConfig(target);          // 覆盖安装前先备份 data\config.json → config.json.bak

            int done = 0;
            foreach (var entry in entries)
            {
                string rel = entry.FullName.Replace('/', Path.DirectorySeparatorChar);
                string dest = Path.Combine(target, rel);

                // 用户数据保护：data 目录下已存在的文件（配置、对话、记忆、模型）不覆盖
                bool isUserData = rel.StartsWith("data" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
                if (isUserData && File.Exists(dest))
                {
                    done++;
                    continue;
                }

                string? dir = Path.GetDirectoryName(dest);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                entry.ExtractToFile(dest, overwrite: true);

                done++;
                if (progress != null && (done % 5 == 0 || done == entries.Count))
                    progress.Report(new ExtractProgress
                    {
                        Percent = done * 95.0 / entries.Count,
                        File = "正在解压：" + rel,
                    });
            }
        }
    }

    /// <summary>覆盖安装前把 data\config.json 备份成 data\config.json.bak。</summary>
    private static void BackupUserConfig(string target)
    {
        try
        {
            string src = Path.Combine(target, "data", "config.json");
            if (File.Exists(src)) File.Copy(src, src + ".bak", true);
        }
        catch { /* 备份失败不影响安装 */ }
    }

    private static void CreateShortcuts(string target, bool desktopShortcut)
    {
        string exe = Path.Combine(target, ExeName);
        string startMenu = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), AppDisplay + ".lnk");
        CreateShortcut(startMenu, exe, target);
        if (desktopShortcut)
        {
            string desktop = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), AppDisplay + ".lnk");
            CreateShortcut(desktop, exe, target);
        }
    }

    /// <summary>诊断输出（静默安装 / --repair 时由宿主挂上，写成日志）。默认不输出。</summary>
    internal static Action<string>? Log;

    /// <summary>用 WScript.Shell（COM 晚绑定）创建 .lnk，避免额外依赖。</summary>
    private static void CreateShortcut(string linkPath, string target, string workDir)
    {
        var shellType = Type.GetTypeFromProgID("WScript.Shell");
        if (shellType == null) { Log?.Invoke("创建快捷方式失败：机器上没有 WScript.Shell"); return; }
        object? shell = null;
        try
        {
            shell = Activator.CreateInstance(shellType);
            if (shell == null) { Log?.Invoke("创建快捷方式失败：WScript.Shell 实例化返回 null"); return; }
            object? sc = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { linkPath });
            if (sc == null) { Log?.Invoke("创建快捷方式失败：CreateShortcut 返回 null"); return; }
            var scType = sc.GetType();
            scType.InvokeMember("TargetPath", BindingFlags.SetProperty, null, sc, new object[] { target });
            scType.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, sc, new object[] { workDir });
            scType.InvokeMember("IconLocation", BindingFlags.SetProperty, null, sc, new object[] { target });
            scType.InvokeMember("Description", BindingFlags.SetProperty, null, sc, new object[] { AppDisplay });
            scType.InvokeMember("Save", BindingFlags.InvokeMethod, null, sc, null);
            Log?.Invoke("快捷方式已写入：" + linkPath + " → " + target);
        }
        catch (Exception ex)
        {
            // 快捷方式失败不影响安装主体，但必须留痕，否则「装完点了没反应」查不出来
            Log?.Invoke("创建快捷方式失败 " + linkPath + "：" + ex.GetType().Name + " · " + ex.Message);
        }
        finally
        {
            if (shell != null) System.Runtime.InteropServices.Marshal.ReleaseComObject(shell);
        }
    }

    /// <summary>把 .dslt（自定义工具包）/ .dslp（皮肤包）默认关联到 deepsleep.exe。</summary>
    private static void RegisterFileAssociations(string target)
    {
        try
        {
            string exe = Path.Combine(target, ExeName);
            if (!File.Exists(exe)) return;
            var map = new (string Ext, string Cls, string Desc)[]
            {
                (".dslt", "deepsleep.tool", "deepsleep 自定义工具"),
                (".dslp", "deepsleep.skin", "deepsleep 皮肤"),
            };
            foreach (var m in map)
            {
                using (var extKey = Registry.CurrentUser.CreateSubKey(@"Software\Classes\" + m.Ext))
                    extKey?.SetValue("", m.Cls);
                using (var clsKey = Registry.CurrentUser.CreateSubKey(@"Software\Classes\" + m.Cls))
                    clsKey?.SetValue("", m.Desc);
                using (var cmdKey = Registry.CurrentUser.CreateSubKey(@"Software\Classes\" + m.Cls + @"\shell\open\command"))
                    cmdKey?.SetValue("", "\"" + exe + "\" --install-ext \"%1\"");
                using (var iconKey = Registry.CurrentUser.CreateSubKey(@"Software\Classes\" + m.Cls + @"\DefaultIcon"))
                    iconKey?.SetValue("", "\"" + exe + "\",0");
            }
            try { SHChangeNotify(0x08000000, 0x0000, IntPtr.Zero, IntPtr.Zero); } catch { }
        }
        catch
        {
            // 关联失败不影响安装，程序启动时还会再试一次
        }
    }

    [System.Runtime.InteropServices.DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int eventId, uint flags, IntPtr item1, IntPtr item2);

    private static void RegisterUninstallEntry(string target, string displayVersion)
    {
        try
        {
            using (var key = Registry.CurrentUser.CreateSubKey(UninstallKey))
            {
                if (key == null) return;
                string exe = Path.Combine(target, ExeName);
                string uninstScript = Path.Combine(target, "uninstall.ps1");
                string uninstallString = "powershell.exe -ExecutionPolicy Bypass -NoProfile -File \"" + uninstScript + "\"";

                key.SetValue("DisplayName", AppDisplay);
                key.SetValue("DisplayVersion", displayVersion);
                key.SetValue("Publisher", Publisher);
                key.SetValue("InstallLocation", target);
                key.SetValue("DisplayIcon", exe);
                key.SetValue("UninstallString", uninstallString);
                key.SetValue("QuietUninstallString", uninstallString + " -Silent");
                key.SetValue("NoModify", 1, RegistryValueKind.DWord);
                key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                try
                {
                    long size = new DirectoryInfo(target).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);
                    key.SetValue("EstimatedSize", (int)(size / 1024), RegistryValueKind.DWord);
                }
                catch { }
            }
        }
        catch
        {
            // 注册表写入失败不影响安装
        }
    }
}
