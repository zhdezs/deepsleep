using System;
using System.IO;
using System.Reflection;

namespace TrollWrangler;

/// <summary>
/// 启动时校正自己的开始菜单快捷方式。
///
/// 为什么放在程序里、而不是只靠安装器：快捷方式失效的典型原因是安装目录被整体搬走、
/// 或者被别的程序（包括在临时目录里跑的测试构建）改指到不存在的路径。
/// 这时候用户往往还能从桌面图标或直接双击 exe 进来 —— 而程序启动这一刻用的正是
/// 当前用户的完整令牌，顺手改回来最省事，用户什么都不用做。
///
/// 严格限死在正式安装目录下运行才动手：否则在源码目录/临时目录里跑调试版，
/// 会把这个人的正式快捷方式指向测试产物，反而制造问题。
/// </summary>
internal static class ShortcutRepair
{
    private const string LnkName = "deepsleep AI 助手.lnk";

    public static void TryEnsure()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            string? exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) return;

            string dir = Path.GetDirectoryName(exe) ?? "";
            string official = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Programs", "deepsleep");
            if (!SamePath(dir, official)) return;

            string lnk = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Programs), LnkName);

            string? current = ReadTarget(lnk);
            if (current != null && SamePath(current, exe)) return;   // 已经是对的，不碰
            Write(lnk, exe, dir);
        }
        catch
        {
            // 修不了就算了：快捷方式坏着也不影响程序本身启动，不能因此拦住用户
        }
    }

    /// <summary>读现有 .lnk 的目标；读不出来（文件损坏/被系统保护）返回 null。</summary>
    private static string? ReadTarget(string lnkPath)
    {
        try
        {
            if (!File.Exists(lnkPath)) return null;
            object? shell = NewShell();
            if (shell == null) return null;
            try
            {
                object? sc = OpenShortcut(shell, lnkPath);
                if (sc == null) return null;
                return sc.GetType().InvokeMember("TargetPath", BindingFlags.GetProperty, null, sc, null) as string;
            }
            finally { Release(shell); }
        }
        catch { return null; }
    }

    private static void Write(string lnkPath, string exe, string workDir)
    {
        object? shell = NewShell();
        if (shell == null) return;
        try
        {
            object? sc = OpenShortcut(shell, lnkPath);
            if (sc == null) return;
            var t = sc.GetType();
            t.InvokeMember("TargetPath", BindingFlags.SetProperty, null, sc, new object[] { exe });
            t.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, sc, new object[] { workDir });
            t.InvokeMember("IconLocation", BindingFlags.SetProperty, null, sc, new object[] { exe + ",0" });
            t.InvokeMember("Description", BindingFlags.SetProperty, null, sc, new object[] { "deepsleep AI 助手" });
            t.InvokeMember("Save", BindingFlags.InvokeMethod, null, sc, null);
        }
        finally { Release(shell); }
    }

    private static object? NewShell()
    {
        var t = Type.GetTypeFromProgID("WScript.Shell");
        return t == null ? null : Activator.CreateInstance(t);
    }

    private static object? OpenShortcut(object shell, string lnkPath) =>
        shell.GetType().InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell,
                                     new object[] { lnkPath });

    private static void Release(object com)
    {
        try { System.Runtime.InteropServices.Marshal.ReleaseComObject(com); } catch { }
    }

    private static bool SamePath(string a, string b)
    {
        try
        {
            return string.Equals(
                Path.GetFullPath(a).TrimEnd('\\'), Path.GetFullPath(b).TrimEnd('\\'),
                StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }
}
