using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace TrollWrangler;

/// <summary>
/// 本机 WorkBuddy 的发现与唤起。只存路径，不碰它的账号/会话/凭据。
/// WorkBuddy 是 Electron 程序，没有公开的一次性问答 CLI，所以这里做的是「关联/跳转」：
/// 检测到安装就打开客户端，没装就打开官网。
/// </summary>
public static class WorkBuddyLink
{
    public const string Site = "https://www.workbuddy.cn/";

    public sealed record Info(string Path, string Version)
    {
        public bool Installed => Path.Length > 0;
    }

    /// <summary>按官方安装目录 → 版本目录 → PATH 的顺序找，第一个存在的就是当前在用的。</summary>
    public static Info Detect()
    {
        var candidates = new List<string>();
        string local = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs", "WorkBuddy");
        string launcher = Path.Combine(local, "WorkBuddy.exe");
        AddCandidate(candidates, launcher);
        string newestFolder = "";
        try
        {
            foreach (var dir in Directory.GetDirectories(Path.Combine(local, "versions"))
                         .OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase))
                AddCandidate(candidates, Path.Combine(dir, "WorkBuddy-app.exe"));
            // launcher 的版本文件可能停在旧版；界面显示实际在用的版本目录名
            var dirs = Directory.GetDirectories(Path.Combine(local, "versions"));
            if (dirs.Length > 0) newestFolder = dirs.OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase).First() is string s
                ? new DirectoryInfo(s).Name : "";
        }
        catch { }

        string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        AddCandidate(candidates, Path.Combine(pf, "WorkBuddy", "WorkBuddy.exe"));
        AddCandidate(candidates, Path.Combine(pf, "WorkBuddy", "WorkBuddy-app.exe"));

        foreach (string exe in candidates)
        {
            if (!File.Exists(exe)) continue;
            string ver = "";
            try
            {
                var fvi = FileVersionInfo.GetVersionInfo(exe);
                ver = fvi.ProductVersion ?? fvi.FileVersion ?? "";
                if (ver.Length == 0 && exe.Contains("versions", StringComparison.OrdinalIgnoreCase))
                    ver = new DirectoryInfo(Path.GetDirectoryName(exe)!).Name;
            }
            catch { }
            if (ver.Length == 0 || (exe.Equals(launcher, StringComparison.OrdinalIgnoreCase) && newestFolder.Length > 0))
                ver = newestFolder;
            return new Info(exe, ver.Trim());
        }
        return new Info("", "");
    }

    private static void AddCandidate(List<string> list, string path)
    {
        if (!string.IsNullOrWhiteSpace(path) && !list.Contains(path, StringComparer.OrdinalIgnoreCase))
            list.Add(path);
    }

    /// <summary>已安装就启动客户端；未安装就开官网。返回给用户看的提示。</summary>
    public static string Open()
    {
        var info = Detect();
        string target = info.Installed ? info.Path : Site;
        try
        {
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
            return info.Installed
                ? "已打开本机 WorkBuddy（" + info.Path + "）。"
                : "本机没检测到 WorkBuddy，已打开官网，下载安装后再连。";
        }
        catch (Exception ex)
        {
            return "打开失败：" + ex.Message + "。你也可以手动访问 " + Site;
        }
    }
}
