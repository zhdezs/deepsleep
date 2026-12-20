using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace TrollWrangler;

/// <summary>
/// 托盘图标：关掉主窗口不退出程序，缩到右下角托盘继续待命；双击托盘或点「打开」恢复窗口，
/// 点「退出」才真正结束进程。
///
/// 用纯 Win32（Shell_NotifyIcon）实现，不引 WinForms —— 外壳是 WinUI 3，
/// 混进 WinForms 会带一整套消息泵，体积和冲突都不划算。
/// 回调消息挂到主窗口的 HWND 上（子类化），不需要额外的隐藏窗口。
/// </summary>
public sealed class TrayIcon : IDisposable
{
    private const int WM_APP = 0x8000;
    private const int WM_TRAY = WM_APP + 0x21;

    private const int WM_CLOSE = 0x0010;
    private const int WM_LBUTTONDBLCLK = 0x0203;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_LBUTTONUP = 0x0202;

    private const int NIM_ADD = 0;
    private const int NIM_MODIFY = 1;
    private const int NIM_DELETE = 2;
    private const int NIF_MESSAGE = 0x01;
    private const int NIF_ICON = 0x02;
    private const int NIF_TIP = 0x04;
    private const int NIF_INFO = 0x10;

    private const int MF_STRING = 0x00;
    private const int MF_SEPARATOR = 0x800;
    private const int TPM_RIGHTBUTTON = 0x0002;
    private const int TPM_RETURNCMD = 0x0100;
    private const int TPM_NONOTIFY = 0x0080;

    private const int ID_OPEN = 1001;
    private const int ID_EXIT = 1002;

    private const int IMAGE_ICON = 1;
    private const int LR_LOADFROMFILE = 0x0010;
    private const int LR_DEFAULTSIZE = 0x0040;

    private const int SM_CXSMICON = 49;

    /// <summary>
    /// NOTIFYICONDATAW。
    /// 这里必须显式写 CharSet = Unicode：ByValTStr 的编码看的是**结构体自身**的 CharSet，
    /// 不是 DllImport 上的那个。不写就默认 ANSI 写进去、Shell_NotifyIconW 按 Unicode 读，
    /// 托盘提示会变成一串乱码（中文尤其明显）。
    /// </summary>
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public int cbSize;
        public IntPtr hWnd;
        public int uID;
        public int uFlags;
        public int uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public int dwState;
        public int dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public int uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public int dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    private delegate IntPtr SubclassProc(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam,
                                         IntPtr uIdSubclass, IntPtr dwRefData);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIcon(int message, ref NOTIFYICONDATA data);

    [DllImport("comctl32.dll")]
    private static extern bool SetWindowSubclass(IntPtr hWnd, SubclassProc proc, IntPtr id, IntPtr data);

    [DllImport("comctl32.dll")]
    private static extern bool RemoveWindowSubclass(IntPtr hWnd, SubclassProc proc, IntPtr id);

    [DllImport("comctl32.dll")]
    private static extern IntPtr DefSubclassProc(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadImage(IntPtr inst, string name, int type, int cx, int cy, int load);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadIcon(IntPtr inst, IntPtr name);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr icon);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenu(IntPtr menu, int flags, IntPtr id, string text);

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr menu);

    [DllImport("user32.dll")]
    private static extern int TrackPopupMenuEx(IntPtr menu, int flags, int x, int y, IntPtr hWnd, IntPtr tp);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr h, int cmd);

    private const int SW_HIDE = 0;

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT p);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr w, IntPtr l);

    private struct POINT { public int X, Y; }

    private NOTIFYICONDATA _data;
    private IntPtr _hwnd;
    private IntPtr _icon;
    private readonly SubclassProc _proc;      // 必须存字段：委托被 GC 回收就会崩
    private readonly Action _onOpen;
    private readonly Action _onExit;
    /// <summary>点关闭按钮时问一句：要缩到托盘吗？返回 true 就隐藏窗口、不退出。</summary>
    private readonly Func<bool>? _hideOnClose;
    private bool _disposed;
    private bool _ballooned;
    private bool _cbSizeSuspect;

    /// <summary>结构体尺寸不对（Ansi/Unicode 混了）时给出提示，方便外壳记日志。</summary>
    public string? SizeWarning => _cbSizeSuspect ? "托盘结构体尺寸异常（cbSize=" + _data.cbSize + "）" : null;

    /// <summary>
    /// 建托盘图标。hwnd 用主窗口的句柄；onOpen/onExit 由外壳提供（打开 = 显示并激活窗口）。
    /// hideOnClose：返回 true 表示这次关闭要缩到托盘而不是退出。
    /// </summary>
    public TrayIcon(IntPtr hwnd, Action onOpen, Action onExit, Func<bool>? hideOnClose = null)
    {
        _hwnd = hwnd;
        _onOpen = onOpen;
        _onExit = onExit;
        _hideOnClose = hideOnClose;
        _proc = WndProc;

        int cx = GetSystemMetrics(SM_CXSMICON);
        if (cx <= 0) cx = 16;

        string ico = Path.Combine(AppContext.BaseDirectory, "deepsleep.ico");
        if (File.Exists(ico))
            _icon = LoadImage(IntPtr.Zero, ico, IMAGE_ICON, cx, cx, LR_LOADFROMFILE);
        if (_icon == IntPtr.Zero)
            _icon = LoadImage(IntPtr.Zero, ico, IMAGE_ICON, 0, 0, LR_LOADFROMFILE | LR_DEFAULTSIZE);
        if (_icon == IntPtr.Zero)
            _icon = LoadIcon(IntPtr.Zero, (IntPtr)32512);   // IDI_APPLICATION 兜底

        _data = new NOTIFYICONDATA
        {
            cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
            hWnd = hwnd,
            uID = 1,
            uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
            uCallbackMessage = WM_TRAY,
            hIcon = _icon,
            szTip = "deepsleep · AI 助手（双击打开）",
        };

        SetWindowSubclass(hwnd, _proc, (IntPtr)7, IntPtr.Zero);
        if (!Shell_NotifyIcon(NIM_ADD, ref _data))
            throw new InvalidOperationException("托盘图标添加失败（cbSize=" + _data.cbSize + "）");
        // 正常应该是 976（x64 的 NOTIFYICONDATAW）。Ansi/Unicode 搞错时会只有一半，
        // 表现就是图标出来了但提示文字乱码或干脆不显示。
        if (_data.cbSize < 900) _cbSizeSuspect = true;
    }

    /// <summary>托盘还在不在（用来判断能不能「关窗口只缩托盘」）。</summary>
    public bool Ok => !_disposed;

    private IntPtr WndProc(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam, IntPtr id, IntPtr refData)
    {
        // 关窗拦截放在最底层做：WinUI 的 AppWindow.Closing 在有些路径下不触发
        // （实测 CloseMainWindow / 系统菜单关闭会直接销毁窗口），只有 WM_CLOSE 一定经过这里。
        if (msg == WM_CLOSE && _hideOnClose != null && _hideOnClose())
        {
            ShowWindow(hWnd, SW_HIDE);
            HintOnce();
            return IntPtr.Zero;   // 吞掉，窗口不销毁、进程继续跑
        }

        if (msg == WM_TRAY)
        {
            int ev = lParam.ToInt32() & 0xFFFF;
            switch (ev)
            {
                case WM_LBUTTONDBLCLK:
                case WM_LBUTTONUP:
                    // 单击 / 双击都打开窗口：更多人习惯单击，别让人猜
                    try { _onOpen(); } catch { }
                    return IntPtr.Zero;
                case WM_RBUTTONUP:
                    ShowMenu();
                    return IntPtr.Zero;
            }
        }
        return DefSubclassProc(hWnd, msg, wParam, lParam);
    }

    private void ShowMenu()
    {
        IntPtr menu = CreatePopupMenu();
        if (menu == IntPtr.Zero) return;
        try
        {
            AppendMenu(menu, MF_STRING, (IntPtr)ID_OPEN, "打开 deepsleep");
            AppendMenu(menu, MF_SEPARATOR, IntPtr.Zero, "");
            AppendMenu(menu, MF_STRING, (IntPtr)ID_EXIT, "退出");
            GetCursorPos(out POINT p);
            // 菜单必须能抢到前台，否则点外面收不掉（TrackPopupMenu 的经典坑）
            SetForegroundWindow(_hwnd);
            int cmd = TrackPopupMenuEx(menu, TPM_RIGHTBUTTON | TPM_RETURNCMD | TPM_NONOTIFY,
                                       p.X, p.Y, _hwnd, IntPtr.Zero);
            PostMessage(_hwnd, 0, IntPtr.Zero, IntPtr.Zero);   // 去掉菜单残影
            if (cmd == ID_OPEN) { try { _onOpen(); } catch { } }
            else if (cmd == ID_EXIT) { try { _onExit(); } catch { } }
        }
        finally { DestroyMenu(menu); }
    }

    /// <summary>第一次缩到托盘时提示一次（只提示一次，别反复打扰）。</summary>
    public void HintOnce()
    {
        if (_ballooned || _disposed) return;
        _ballooned = true;
        try
        {
            _data.uFlags = NIF_INFO;
            _data.szInfoTitle = "deepsleep 还在跑";
            _data.szInfo = "窗口已缩到托盘，双击图标可以打开，右键能退出。";
            _data.dwInfoFlags = 0x1;   // NIIF_INFO
            Shell_NotifyIcon(NIM_MODIFY, ref _data);
            _data.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP;
        }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { Shell_NotifyIcon(NIM_DELETE, ref _data); } catch { }
        try { RemoveWindowSubclass(_hwnd, _proc, (IntPtr)7); } catch { }
        if (_icon != IntPtr.Zero) { try { DestroyIcon(_icon); } catch { } _icon = IntPtr.Zero; }
    }
}
