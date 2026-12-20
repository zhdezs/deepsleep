using System.Net;
using System.Security.Cryptography;
using TrollWrangler;
using TrollWrangler.Core;
using TrollWrangler.CoreHost;

namespace DeepSleep.Android;

/// <summary>
/// 把内核拉起来：解包界面资源 → 初始化内核 → 起本机 HTTP 服务。
/// 只绑 127.0.0.1，手机外面连不进来；WebView 用同一个循环地址访问，
/// 所以界面走的是和桌面版完全一样的协议（core-bridge.js 把 SSE 转成 chrome.webview）。
/// </summary>
public static class Bootstrap
{
    private static readonly TaskCompletionSource<bool> ReadySource =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static Kernel? _kernel;

    public static Task<bool> Ready => ReadySource.Task;
    public static string Url { get; private set; } = "";
    public static string Error { get; private set; } = "";

    public static void Start(global::Android.Content.Context ctx) => _ = Task.Run(() => Run(ctx));

    private static void Run(global::Android.Content.Context ctx)
    {
        try
        {
            string files = ctx.FilesDir!.AbsolutePath;
            string root = Path.Combine(files, "root");
            string data = Path.Combine(files, "data");
            Directory.CreateDirectory(data);

            // 版本戳 = 程序集版本 + 资源包内容指纹：改了界面但没改版本号时也能重铺
            string ver = typeof(Kernel).Assembly.GetName().Version?.ToString() ?? "0";
            Unpack(ctx, root, Fingerprint(ctx, ver));

            string token = LoadOrCreateToken(data);

            // OTA 的最后一棒：内核（net10.0 类库）拿不到 Android API，把安装动作挂进来。
            // 下载的是完整 APK，这里开一个 PackageInstaller 会话交给系统弹窗安装。
            Updater.AndroidInstallHook = apk => ApkInstaller.Install(ctx, apk);

            var kernel = new Kernel();
            kernel.Init(data);
            _kernel = kernel;

            // Kernel.Init 里按 AppContext.BaseDirectory 找内置皮肤，安卓上那是 APK 内部路径，读不到；
            // 解包出来的这份才是真的。
            try { ExtensionStore.SeedBuiltins(data, Path.Combine(root, "assets", "skins")); } catch { }

            bool up = CoreServer.Start(new CoreServerOptions
            {
                Kernel = kernel,
                Port = 8756,
                Token = token,
                RootDir = root,
                DataDir = data,
                Bind = IPAddress.Loopback,
                Log = m => global::Android.Util.Log.Info("deepsleep", m),
            });
            if (!up) throw new InvalidOperationException("本机端口起不来（8756 起被占了？）");

            Url = $"http://127.0.0.1:{CoreServer.Port}/ui/index.html?t={Uri.EscapeDataString(token)}";
            global::Android.Util.Log.Info("deepsleep", "内核已就绪：" + Url);
            ReadySource.TrySetResult(true);
        }
        catch (Exception ex)
        {
            Error = ex.ToString();
            global::Android.Util.Log.Error("deepsleep", "内核启动失败：" + Error);
            ReadySource.TrySetResult(false);
        }
    }

    private static string Fingerprint(global::Android.Content.Context ctx, string ver)
    {
        try
        {
            using var s = ctx.Assets!.Open("dsbundle.zip");
            return ver + ":" + Convert.ToHexString(SHA256.HashData(s))[..16];
        }
        catch { return ver; }
    }

    // 把 APK 里那个 zip 铺到私有目录（ui / web / assets 三棵树）。
    // 版本号变了才重铺：平时启动省掉这一两 MB 的拷贝，老用户升级后也能拿到新界面。
    private static void Unpack(global::Android.Content.Context ctx, string root, string ver)
    {
        string stamp = Path.Combine(root, ".unpacked");
        try
        {
            if (File.Exists(stamp) && File.ReadAllText(stamp).Trim() == ver) return;
        }
        catch { }

        Directory.CreateDirectory(root);
        int n = 0;
        try
        {
            using var stream = ctx.Assets!.Open("dsbundle.zip");
            using var zip = new System.IO.Compression.ZipArchive(stream, System.IO.Compression.ZipArchiveMode.Read);
            foreach (var entry in zip.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name)) continue;   // 目录项
                string dest = Path.Combine(root, entry.FullName.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                using (var src = entry.Open())
                using (var dst = File.Create(dest))
                    src.CopyTo(dst);
                n++;
            }
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Error("deepsleep", "解包界面资源失败：" + ex);
            throw;
        }

        try { File.WriteAllText(stamp, ver); } catch { }
        global::Android.Util.Log.Info("deepsleep", $"界面资源已解包：{n} 个文件 → {root}");
    }

    private static string LoadOrCreateToken(string dataDir)
    {
        string path = Path.Combine(dataDir, ".webtoken");
        try
        {
            if (File.Exists(path))
            {
                string old = File.ReadAllText(path).Trim();
                if (old.Length >= 16) return old;
            }
        }
        catch { }

        string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(18)).ToLowerInvariant();
        try { File.WriteAllText(path, token); } catch { }
        return token;
    }

    /// <summary>退出前收摊（目前只在调试菜单里用得到）。</summary>
    public static void Stop()
    {
        try { CoreServer.Stop(); } catch { }
        try { _kernel?.Shutdown(); } catch { }
    }
}
