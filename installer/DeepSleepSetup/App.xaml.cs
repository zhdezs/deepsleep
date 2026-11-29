using System;
using System.Linq;
using System.Windows;

namespace DeepSleepSetup;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var args = e.Args;

        // --repair：只重建快捷方式与文件关联，不下载、不解压、不动程序文件。
        // 不弹窗、不等用户：它就是个命令行修复工具（快捷方式被指到别处时用得上）。
        if (Has(args, "--repair"))
        {
            Installer.Log = s =>
            {
                try
                {
                    string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "deepsleep-update");
                    System.IO.Directory.CreateDirectory(dir);
                    System.IO.File.AppendAllText(System.IO.Path.Combine(dir, "setup.log"),
                        DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  [repair] " + s + Environment.NewLine);
                }
                catch { }
            };
            string? dir = ValueOf(args, "--dir");
            string target = string.IsNullOrWhiteSpace(dir) ? Installer.DefaultDir : System.IO.Path.GetFullPath(dir!);
            string? err = Installer.Repair(target, !Has(args, "--no-desktop"));
            Installer.Log(err == null ? "修复完成：" + target : "修复失败：" + err);
            Shutdown(err == null ? 0 : 1);
            return;
        }

        // --check：只解析一次下载源，把结果写进文件后退出。用来验证「官方源通不通」，
        // 不下载、不解压、不碰任何快捷方式和注册表。
        if (Has(args, "--check"))
        {
            string outPath = ValueOf(args, "--out") ?? System.IO.Path.Combine(
                System.IO.Path.GetTempPath(), "deepsleep-update", "resolve.txt");
            var info = ReleaseFeed.ResolveAsync(null, System.Threading.CancellationToken.None)
                                  .GetAwaiter().GetResult();
            var sb = new System.Text.StringBuilder();
            if (info == null)
            {
                sb.AppendLine("FAILED 三个源都没解析出可用地址");
            }
            else
            {
                sb.AppendLine("OK " + info.DiscoveredFrom);
                sb.AppendLine("version=" + info.Version);
                sb.AppendLine("tag=" + info.Tag);
                sb.AppendLine("package=" + info.PackageName);
                sb.AppendLine("size=" + info.Size);
                sb.AppendLine("sha256=" + info.Sha256);
                for (int i = 0; i < info.Urls.Count; i++)
                    sb.AppendLine($"url[{i + 1}]={info.Urls[i]}");
            }
            try
            {
                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(outPath)!);
                System.IO.File.WriteAllText(outPath, sb.ToString());
            }
            catch { }
            Shutdown(info != null ? 0 : 1);
            return;
        }

        var win = new MainWindow();
        bool silent = Has(args, "--silent");
        if (silent)
        {
            string? dir = ValueOf(args, "--dir");
            bool desktop = !Has(args, "--no-desktop");
            bool launch = !Has(args, "--no-launch");
            bool registry = !Has(args, "--no-registry");

            // 离线 / 内网 / 调试用的三种指定方式，优先级：--pkg > --from > 自动探测
            int code = win.RunSilent(dir, desktop, launch, registry,
                                     ValueOf(args, "--pkg"),
                                     ValueOf(args, "--from"),
                                     ValueOf(args, "--sha256"),
                                     ValueOf(args, "--version"));
            Shutdown(code);
            return;
        }

        win.Show();
    }

    private static bool Has(string[] args, string name)
        => args.Any(a => a.Equals(name, StringComparison.OrdinalIgnoreCase));

    private static string? ValueOf(string[] args, string name)
    {
        for (int i = 0; i < args.Length - 1; i++)
            if (args[i].Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                string v = args[i + 1].Trim();
                return v.Length == 0 ? null : v;
            }
        return null;
    }
}
