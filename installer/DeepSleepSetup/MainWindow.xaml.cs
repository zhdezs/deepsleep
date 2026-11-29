using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace DeepSleepSetup;

public partial class MainWindow : Window
{
    private ReleaseInfo? _info;
    private CancellationTokenSource? _cts;

    /// <summary>--from：跳过探测直接用这个地址。</summary>
    private string? _forcedUrl;

    /// <summary>--pkg：直接用本地 zip，完全不联网。</summary>
    private string? _localPkg;

    /// <summary>--sha256：配合 --from / --pkg 时强制校验。</summary>
    private string? _forcedSha;

    /// <summary>--version：配合 --from / --pkg 时显示的版本号。</summary>
    private string? _forcedVersion;

    private bool _busy;

    public MainWindow()
    {
        InitializeComponent();

        // 装过的就用原位置覆盖升级，别让用户又装出第二个
        string installed = Installer.InstalledDir;
        PathBox.Text = string.IsNullOrWhiteSpace(installed) ? Installer.DefaultDir : installed;

        Loaded += async (_, __) => await RefreshReleaseAsync().ConfigureAwait(true);
    }

    // ---- 界面事件 ----

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        string start = Directory.Exists(PathBox.Text) ? PathBox.Text : Installer.DefaultDir;
        string? picked = FolderPicker.Pick(new System.Windows.Interop.WindowInteropHelper(this).Handle, start, "选择安装位置");
        if (!string.IsNullOrEmpty(picked)) PathBox.Text = picked;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (_busy)
        {
            // 安装中「退出」= 取消：先掐掉下载，再关窗
            try { _cts?.Cancel(); } catch { }
            return;
        }
        Close();
    }

    private async void Install_Click(object sender, RoutedEventArgs e)
    {
        string target = PathBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(target))
        {
            MessageBox.Show(this, "请先选择安装位置。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        try { target = Path.GetFullPath(target); }
        catch
        {
            MessageBox.Show(this, "安装位置不是合法路径。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        SetBusy(true);
        _cts = new CancellationTokenSource();
        try
        {
            await InstallFromUiAsync(target, _cts.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "已取消";
            SpeedText.Text = "";
            Bar.Value = 0;
            SetBusy(false);
            return;
        }
        catch (Exception ex)
        {
            Bar.Value = 0;
            StatusText.Text = "安装失败";
            SpeedText.Text = "";
            SetBusy(false);
            MessageBox.Show(this, "安装失败：" + Environment.NewLine + Environment.NewLine + ex.Message,
                            "安装失败", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        SetBusy(false);
        MessageBox.Show(this,
            "安装完成！" + Environment.NewLine + Environment.NewLine +
            "程序位置：" + target + Environment.NewLine +
            "用户数据：" + Path.Combine(target, "data") + Environment.NewLine + Environment.NewLine +
            "首次使用请在设置里填写自己的 API Key，或启用本地 Ollama 模型。",
            "安装完成", MessageBoxButton.OK, MessageBoxImage.Information);

        if (LaunchChk.IsChecked == true)
            StartApp(target);
        Close();
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        InstallBtn.IsEnabled = !busy;
        BrowseBtn.IsEnabled = !busy;
        PathBox.IsEnabled = !busy;
        DesktopChk.IsEnabled = !busy;
        LaunchChk.IsEnabled = !busy;
        CancelBtn.Content = busy ? "取消" : "退出";
    }

    // ---- 查询最新版 ----

    private async Task RefreshReleaseAsync()
    {
        if (_localPkg != null)
        {
            PkgInfo.Text = "使用本地安装包：" + Path.GetFileName(_localPkg);
            PkgHint.Text = "不会联网。";
            return;
        }

        try
        {
            _info = await ReleaseFeed.ResolveAsync(_forcedUrl, CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            PkgInfo.Text = "查询发布信息失败：" + ex.Message;
            return;
        }

        if (_info == null)
        {
            PkgInfo.Text = "查不到发布信息（网络不通或被挡）。";
            PkgHint.Text = "可以手动指定安装包：deepsleep-Setup.exe --from <整包地址>，或 --pkg <本地 zip>。";
            return;
        }

        string size = _info.Size > 0 ? " · " + HumanSize(_info.Size) : "";
        string src = _info.Urls.Count > 0 ? " · 优先从 " + Downloader.HostOf(_info.Urls[0]) + " 下载" : "";
        PkgInfo.Text = "最新版本 " + _info.Version + size + src;

        string installed = Installer.InstalledVersion;
        PkgHint.Text = string.IsNullOrWhiteSpace(installed)
            ? "安装包按需下载，装完会按官方 SHA256 校验；下载失败自动换源，支持断点续传。"
            : "检测到已安装 " + installed + "，本次会覆盖升级，data 里的配置与记录保留。";
    }

    // ---- 主流程 ----

    private async Task InstallFromUiAsync(string target, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();

        if (_info == null)
        {
            Bar.Value = 1;
            StatusText.Text = "正在查询最新版本…";
            _info = await ReleaseFeed.ResolveAsync(_forcedUrl, ct).ConfigureAwait(true);
            if (_info == null)
                throw new InvalidOperationException(
                    "查不到发布信息：网络不通，或者仓库接口被挡住了。" + Environment.NewLine +
                    "可以手动指定安装包：deepsleep-Setup.exe --from <整包地址>。");
        }

        if (!string.IsNullOrWhiteSpace(_forcedVersion)) _info.Version = _forcedVersion!;
        if (!string.IsNullOrWhiteSpace(_forcedSha)) _info.Sha256 = _forcedSha!.ToLowerInvariant();

        // 1) 取包：本地已有就不下
        string zip;
        if (_localPkg != null)
        {
            if (!File.Exists(_localPkg)) throw new FileNotFoundException("找不到本地安装包：" + _localPkg);
            zip = _localPkg!;
            Bar.Value = 80;
            StatusText.Text = "使用本地安装包…";
        }
        else
        {
            var dlProgress = new Progress<DownloadProgress>(p =>
            {
                Bar.Value = Math.Min(80.0, 1 + p.Percent * 0.79);
                StatusText.Text = "正在下载 " + p.Source + "（" + p.SourceIndex + "/" + p.SourceCount + "）" +
                                  (p.Attempt > 1 ? " 第" + p.Attempt + "次" : "") +
                                  "  " + HumanSize(p.Done) + " / " + HumanSize(p.Total);
                SpeedText.Text = p.Kbps > 0
                    ? FormatKbps(p.Kbps) + " · 剩余 " + Eta(p.Total - p.Done, p.Kbps)
                    : "";
            });

            zip = await Downloader.DownloadAsync(_info, dlProgress, null, ct).ConfigureAwait(true);
            Bar.Value = 82;
            StatusText.Text = "下载完成，校验通过";
            SpeedText.Text = "用时 " + FormatSpan(sw.Elapsed);
        }

        // 2) 解压安装
        var exProgress = new Progress<Installer.ExtractProgress>(p =>
        {
            Bar.Value = 82 + Math.Min(16.0, p.Percent * 0.16);
            StatusText.Text = p.File;
        });

        string target2 = target;
        string ver = _info.Version;
        await Task.Run(() => Installer.Install(target2, zip, ver,
                                               DesktopChk.IsChecked == true, true, exProgress), ct)
                  .ConfigureAwait(true);

        Bar.Value = 100;
        StatusText.Text = "安装完成";
        SpeedText.Text = "";
    }

    // ---- 静默安装（OTA / 脚本用）----

    /// <summary>
    /// 命令行：--silent [--dir 目录] [--no-desktop] [--no-launch] [--no-registry]
    ///         [--pkg 本地zip] [--from 地址] [--sha256 摘要] [--version 版本]
    /// 返回进程退出码：0 成功，非 0 失败（细节写 %TEMP%\deepsleep-update\setup.log）。
    /// </summary>
    public int RunSilent(string? dir, bool desktop, bool launch, bool registry,
                         string? localPkg, string? forcedUrl, string? sha256, string? version)
    {
        _localPkg = string.IsNullOrWhiteSpace(localPkg) ? null : Path.GetFullPath(localPkg!);
        _forcedUrl = string.IsNullOrWhiteSpace(forcedUrl) ? null : forcedUrl!.Trim();
        _forcedSha = sha256;
        _forcedVersion = version;

        string target = string.IsNullOrWhiteSpace(dir) ? Installer.DefaultDir : Path.GetFullPath(dir!);
        try
        {
            // 全程 ConfigureAwait(false)，不会被 UI 上下文卡死
            RunSilentAsync(target, desktop, registry).GetAwaiter().GetResult();
            if (launch) StartApp(target);
            return 0;
        }
        catch (Exception ex)
        {
            Log("静默安装失败：" + ex);
            return 1;
        }
    }

    private async Task RunSilentAsync(string target, bool desktop, bool registry)
    {
        var info = _localPkg == null
            ? await ReleaseFeed.ResolveAsync(_forcedUrl, CancellationToken.None).ConfigureAwait(false)
            : null;

        if (_localPkg == null && info == null)
            throw new InvalidOperationException("查不到发布信息，且没有指定本地安装包。");

        if (info != null)
        {
            if (!string.IsNullOrWhiteSpace(_forcedVersion)) info.Version = _forcedVersion!;
            if (!string.IsNullOrWhiteSpace(_forcedSha)) info.Sha256 = _forcedSha!.ToLowerInvariant();
            Log("准备安装 " + info.Version + "（源：" + (info.Urls.Count > 0 ? info.Urls[0] : "无") + "）");
        }

        string zip = _localPkg ?? await Downloader
            .DownloadAsync(info!, null, m => Log(m), CancellationToken.None)
            .ConfigureAwait(false);

        string ver = info?.Version ?? ReleaseFeed.BuiltVersion;
        Log("开始解压到 " + target);
        Installer.Install(target, zip, ver, desktop, registry, null);
        Log("安装完成：" + target);
    }

    private static void StartApp(string target)
    {
        try
        {
            Process.Start(new ProcessStartInfo(Path.Combine(target, Installer.ExeName))
            {
                WorkingDirectory = target,
                UseShellExecute = true,
            });
        }
        catch { }
    }

    /// <summary>静默模式的日志：出问题只看得到"升级失败"，看不到原因，所以必须留痕。</summary>
    private static void Log(string message)
    {
        try
        {
            string dir = Path.Combine(Path.GetTempPath(), "deepsleep-update");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "setup.log"),
                DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + message + Environment.NewLine);
        }
        catch { }
    }

    // ---- 格式化 ----

    internal static string HumanSize(long bytes)
    {
        if (bytes <= 0) return "未知大小";
        if (bytes >= 1048576L * 1024) return (bytes / 1048576.0 / 1024.0).ToString("0.00") + " GB";
        if (bytes >= 1048576L) return (bytes / 1048576.0).ToString("0.0") + " MB";
        if (bytes >= 1024L) return (bytes / 1024.0).ToString("0") + " KB";
        return bytes + " B";
    }

    private static string FormatKbps(double kbps)
    {
        if (kbps >= 1024) return (kbps / 1024.0).ToString("0.0") + " MB/s";
        return kbps.ToString("0") + " KB/s";
    }

    private static string Eta(long remainBytes, double kbps)
    {
        if (kbps <= 1 || remainBytes <= 0) return "—";
        double secs = remainBytes / 1024.0 / kbps;
        if (secs > 3600) return ">1 小时";
        return FormatSpan(TimeSpan.FromSeconds(secs));
    }

    private static string FormatSpan(TimeSpan t)
    {
        if (t.TotalSeconds < 60) return ((int)t.TotalSeconds) + " 秒";
        return ((int)t.TotalMinutes) + " 分 " + t.Seconds + " 秒";
    }
}
