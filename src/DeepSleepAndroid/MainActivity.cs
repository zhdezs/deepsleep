using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.OS;
using Android.Views;
using Android.Views.InputMethods;
using Android.Webkit;
using Android.Widget;

namespace DeepSleep.Android;

/// <summary>
/// 整个 App 就一个页面：系统 WebView 指向本机内核。
/// 界面代码与 Windows / Linux 桌面版共用同一份 ui\，这里只负责窗口、返回键和文件选择。
/// </summary>
[Activity(Label = "deepsleep", MainLauncher = true, Exported = true,
    Theme = "@style/DsTheme",
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize |
                          ConfigChanges.SmallestScreenSize | ConfigChanges.UiMode |
                          ConfigChanges.KeyboardHidden | ConfigChanges.ScreenLayout)]
public class MainActivity : Activity
{
    private const int PickFileRequest = 1001;

    private WebView? _web;
    private FrameLayout? _host;
    private TextView? _splash;
    private IValueCallback? _fileCallback;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);

        // 内核尽早起（Application 里挂自定义子类在 .NET 10 上 JNI 注册不上去，改在这里）
        Bootstrap.Start(ApplicationContext!);

        // 手机（窄于 600dp）锁竖屏：这套界面在手机上横过来输入区会挤成一条
        try
        {
            var dm = Resources!.DisplayMetrics!;
            float sw = Math.Min(dm.WidthPixels, dm.HeightPixels) / dm.Density;
            if (sw < 600) RequestedOrientation = ScreenOrientation.Portrait;
        }
        catch { }

        Window?.SetSoftInputMode(SoftInput.AdjustResize);

        _host = new FrameLayout(this);
        _host.SetBackgroundColor(Color.ParseColor("#0f0f12"));

        _web = new WebView(this);
        var s = _web.Settings;
        s.JavaScriptEnabled = true;
        s.DomStorageEnabled = true;
        s.DatabaseEnabled = true;
        s.SetSupportZoom(false);
        s.BuiltInZoomControls = false;
        s.DisplayZoomControls = false;
        s.MediaPlaybackRequiresUserGesture = false;
        s.AllowFileAccess = false;
        s.AllowContentAccess = true;
        s.CacheMode = CacheModes.Default;
        s.SaveFormData = false;
        s.SetSupportMultipleWindows(false);
        s.UserAgentString = s.UserAgentString + " deepsleep-android/1.0";
        _web.SetBackgroundColor(Color.ParseColor("#0f0f12"));
        _web.SetWebViewClient(new DsClient(this));
        _web.SetWebChromeClient(new DsChrome(this));
        _web.VerticalScrollBarEnabled = false;
        // targetSdk 35+ 强制 edge-to-edge：底部手势条的高度要自己传给页面，否则输入框会贴在条上
        _web.SetOnApplyWindowInsetsListener(new InsetsListener(this));

        _host.AddView(_web, new FrameLayout.LayoutParams(-1, -1));

        _splash = new TextView(this);
        _splash.SetTextColor(Color.ParseColor("#8e8e93"));
        _splash.TextSize = 14f;
        _splash.Gravity = GravityFlags.Center;
        _splash.Text = "正在启动内核…";
        _host.AddView(_splash, new FrameLayout.LayoutParams(-1, -1));

        SetContentView(_host);
        _ = LoadWhenReadyAsync();
    }

    private async Task LoadWhenReadyAsync()
    {
        bool ok;
        try { ok = await Bootstrap.Ready; }
        catch { ok = false; }

        RunOnUiThread(() =>
        {
            if (!ok)
            {
                ShowSplash("启动失败\n\n" + Bootstrap.Error);
                return;
            }
            _web?.LoadUrl(Bootstrap.Url);
        });
    }

    internal void ShowSplash(string text) => RunOnUiThread(() =>
    {
        if (_splash == null) return;
        _splash!.Text = text;
        _splash.Visibility = ViewStates.Visible;
        _splash.BringToFront();
    });

    private int _safeBottom = -1;

    internal void SetSafeBottom(int px)
    {
        if (px == _safeBottom) return;
        _safeBottom = px;
        RunOnUiThread(() =>
        {
            try
            {
                _web?.EvaluateJavascript(
                    $"document.documentElement.style.setProperty('--safe-b','{px}px')", null);
            }
            catch { }
        });
    }

    private sealed class InsetsListener : Java.Lang.Object, View.IOnApplyWindowInsetsListener
    {
        private readonly MainActivity _act;
        public InsetsListener(MainActivity act) => _act = act;

        public WindowInsets? OnApplyWindowInsets(View? v, WindowInsets? insets)
        {
            try
            {
                int bottom = Build.VERSION.SdkInt >= BuildVersionCodes.R
                    ? insets?.GetInsets(WindowInsets.Type.SystemBars()).Bottom ?? 0
                    : insets?.SystemWindowInsetBottom ?? 0;
                _act.SetSafeBottom(bottom);
            }
            catch { }
            return insets;
        }
    }

    internal void HideSplash() => RunOnUiThread(() =>
    {
        if (_splash == null) return;
        _splash.Visibility = ViewStates.Gone;
    });

    public override void OnBackPressed()
    {
        // 先问页面：抽屉、设置、登录这些自己先关，页面说「没我事」才走系统返回
        try
        {
            _web?.EvaluateJavascript("(window.__dsBack&&window.__dsBack())?'1':'0'", new BackResult(this));
            return;
        }
        catch { DefaultBack(); }
    }

    internal void DefaultBack()
    {
        // 软键盘弹着时，返回键先收键盘（安卓默认行为，WebView 里经常不生效）
        try
        {
            var imm = GetSystemService(InputMethodService) as InputMethodManager;
            if (imm != null && _web != null && imm.HideSoftInputFromWindow(_web.WindowToken, 0)) return;
        }
        catch { }

        if (_web != null && _web.CanGoBack()) { _web.GoBack(); return; }
        base.OnBackPressed();
    }

    private sealed class BackResult : Java.Lang.Object, IValueCallback
    {
        private readonly MainActivity _act;
        public BackResult(MainActivity act) => _act = act;
        public void OnReceiveValue(Java.Lang.Object? value)
        {
            string s = value?.ToString() ?? "0";
            if (s.Contains('1')) return;
            _act.RunOnUiThread(_act.DefaultBack);
        }
    }

    // ---------------- 文件选择（界面里的「上传文件」） ----------------

    internal bool BeginFilePick(IValueCallback? cb, WebChromeClient.FileChooserParams? p)
    {
        try { _fileCallback?.OnReceiveValue(null); } catch { }
        _fileCallback = cb;
        try
        {
            var intent = p?.CreateIntent() ?? new Intent(Intent.ActionGetContent);
            intent.AddCategory(Intent.CategoryOpenable);
            StartActivityForResult(intent, PickFileRequest);
            return true;
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("deepsleep", "文件选择器起不来：" + ex.Message);
            _fileCallback = null;
            return false;
        }
    }

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        if (requestCode == PickFileRequest)
        {
            var cb = _fileCallback;
            _fileCallback = null;
            if (cb == null) return;

            // 前端一次只上传一个文件，取第一个就行（多选要额外拼 Java 数组，收益不大）
            Java.Lang.Object? value = null;
            if (resultCode == Result.Ok && data != null)
            {
                var uri = data.Data;
                if (uri == null && data.ClipData != null && data.ClipData.ItemCount > 0)
                    uri = data.ClipData.GetItemAt(0)?.Uri;
                value = uri;
            }
            try { cb.OnReceiveValue(value); } catch { }
            return;
        }
        base.OnActivityResult(requestCode, resultCode, data);
    }

    // ---------------- WebView 回调 ----------------

    private sealed class DsClient : WebViewClient
    {
        private readonly MainActivity _act;
        public DsClient(MainActivity act) => _act = act;

        public override bool ShouldOverrideUrlLoading(WebView? view, IWebResourceRequest? request)
        {
            string? url = request?.Url?.ToString();
            if (string.IsNullOrEmpty(url)) return false;

            // 本机内核的页面留在 WebView 里；外部链接（帮助文档、官网、OAuth）交给系统浏览器
            if (url.StartsWith("http://127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
                url.StartsWith("http://localhost", StringComparison.OrdinalIgnoreCase))
                return false;

            try
            {
                var intent = new Intent(Intent.ActionView, global::Android.Net.Uri.Parse(url));
                intent.AddFlags(ActivityFlags.NewTask);
                _act.StartActivity(intent);
            }
            catch (Exception ex) { global::Android.Util.Log.Warn("deepsleep", "外链打不开：" + ex.Message); }
            return true;
        }

        public override void OnPageFinished(WebView? view, string? url)
        {
            base.OnPageFinished(view, url);
            _act.HideSplash();
        }

        public override void OnReceivedError(WebView? view, IWebResourceRequest? request, WebResourceError? error)
        {
            base.OnReceivedError(view, request, error);
            if (request?.IsForMainFrame == true && error != null)
                _act.ShowSplash("页面加载失败：" + error.Description);
        }
    }

    private sealed class DsChrome : WebChromeClient
    {
        private readonly MainActivity _act;
        public DsChrome(MainActivity act) => _act = act;

        public override bool OnShowFileChooser(WebView? webView, IValueCallback? filePathCallback, WebChromeClient.FileChooserParams? fileChooserParams)
            => _act.BeginFilePick(filePathCallback, fileChooserParams);

        public override bool OnConsoleMessage(ConsoleMessage? consoleMessage)
        {
            if (consoleMessage != null)
            {
                string msg = consoleMessage.Message() ?? "";
                global::Android.Util.Log.Debug("deepsleep-web", $"{msg} @{consoleMessage.LineNumber()}");
            }
            return true;
        }

        public override bool OnJsAlert(WebView? view, string? url, string? message, JsResult? result)
        {
            new AlertDialog.Builder(_act).SetMessage(message).SetPositiveButton("好", (_, _) => result?.Confirm()).Show();
            return true;
        }

        public override bool OnJsConfirm(WebView? view, string? url, string? message, JsResult? result)
        {
            new AlertDialog.Builder(_act).SetMessage(message)
                .SetPositiveButton("好", (_, _) => result?.Confirm())
                .SetNegativeButton("取消", (_, _) => result?.Cancel())
                .Show();
            return true;
        }
    }
}
