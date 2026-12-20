// 虚拟光标：一个和桌宠同一个形象的浮层，替代「瞬移真光标」来演示 AI 的鼠标动作。
//
// 为什么要它：原来「操作电脑」直接 SendInput 把系统光标瞬移过去，用户正在用的鼠标会被抢走，
// 手一抖还会点错地方。改成：屏幕上自己画一个鲸鱼光标滑过去，真光标一动不动。
//
// 三层保障不打扰用户：
//   1. WS_EX_TRANSPARENT —— 鼠标事件整个穿透，它挡不住任何点击；
//   2. WS_EX_NOACTIVATE  —— 不抢焦点，用户正在打字的窗口不会失焦；
//   3. 截图前 Hide()      —— 否则视觉模型会在画面里看见鲸鱼，把光标当成界面元素。
//
// 贴图沿用桌宠的 pet.raw（8 字节头 + 预乘 BGRA），所以长相对得上；找不到就退化成箭头。
#if WINDOWS
using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace TrollWrangler;

/// <summary>屏幕上的虚拟鼠标：和桌宠同形象、平滑移动、点击时缩一下，全程不碰真实光标。</summary>
public sealed class CursorGhost : IDisposable
{
    /// <summary>默认显示尺寸 = 桌宠贴图的 6%（538 → 约 32px），和系统鼠标指针一样大。</summary>
    public const double GhostScale = 0.06;

    private const int WS_POPUP = unchecked((int)0x80000000), WS_VISIBLE = 0x10000000;
    private const int WS_EX_LAYERED = 0x00080000, WS_EX_TOOLWINDOW = 0x00000080,
                      WS_EX_TOPMOST = 0x00000008, WS_EX_TRANSPARENT = 0x00000020,
                      WS_EX_NOACTIVATE = 0x08000000;
    private const int ULW_ALPHA = 0x02, AC_SRC_OVER = 0x00, AC_SRC_ALPHA = 0x01;
    private const int SWP_NOSIZE = 0x0001, SWP_NOZORDER = 0x0004, SWP_NOACTIVATE = 0x0010;
    private const int SW_HIDE = 0, SW_SHOWNOACTIVATE = 4;
    /// <summary>准星与目标标记的颜色（预乘后写进位图）：亮青，和桌宠的蓝区分得开。</summary>
    private const int InkR = 0x2E, InkG = 0xC8, InkB = 0xF0;

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct SIZE { public int cx, cy; }
    [StructLayout(LayoutKind.Sequential)] private struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }
    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public int biSize, biWidth, biHeight; public short biPlanes, biBitCount;
        public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant;
    }

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowExW(int ex, string cls, string title, int style,
        int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint f);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int i);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr h);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr h, IntPtr d);
    [DllImport("user32.dll")] private static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr dst, ref POINT pptDst,
        ref SIZE size, IntPtr src, ref POINT pptSrc, int key, ref BLENDFUNCTION blend, int flags);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr d);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr d, ref BITMAPINFOHEADER bmi, uint u, out IntPtr bits, IntPtr s, uint o);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr d, IntPtr o);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr o);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr d);

    /// <summary>一套「位图 + 内存 DC」，切换点击反馈时直接换这套贴图。</summary>
    private sealed class Sprite : IDisposable
    {
        public IntPtr MemDC, Bmp, OldBmp;
        public int W, H;
        public void Dispose()
        {
            if (MemDC != IntPtr.Zero && OldBmp != IntPtr.Zero) { try { SelectObject(MemDC, OldBmp); } catch { } }
            if (MemDC != IntPtr.Zero) { try { DeleteDC(MemDC); } catch { } MemDC = IntPtr.Zero; }
            if (Bmp != IntPtr.Zero) { try { DeleteObject(Bmp); } catch { } Bmp = IntPtr.Zero; }
        }
    }

    private readonly Sprite _normal, _pressed;
    private Sprite? _target;
    private IntPtr _hwnd = IntPtr.Zero, _targetHwnd = IntPtr.Zero;
    private readonly object _lock = new();
    private int _x, _y;                 // 当前窗口左上角（屏幕像素）
    private double _alpha = 255;        // 淡入淡出用
    private Sprite _current;
    private bool _visible;

    // 动画状态：一次滑动 = 起点 → 终点 + 时长，tick 里按缓动插值
    private double _fromX, _fromY, _toX, _toY;
    private long _animStart, _animDur;
    private bool _animating;
    private Timer? _tick;
    private long _pressUntil;           // 「按下」贴图维持到什么时候
    private long _idleHideAt;           // 停手这么久之后自动淡出

    /// <summary>创建虚拟光标。rawPath 为桌宠贴图；读不到就用内置箭头。</summary>
    public CursorGhost(string? rawPath, double scale = GhostScale)
    {
        int sw = Math.Max(1, GetSystemMetrics(0)), sh = Math.Max(1, GetSystemMetrics(1));

        byte[] px; int w, h;
        try
        {
            byte[] blob = File.ReadAllBytes(rawPath ?? "");
            int srcW = BitConverter.ToInt32(blob, 0);
            int srcH = BitConverter.ToInt32(blob, 4);
            w = Math.Max(8, (int)Math.Round(srcW * scale));
            h = Math.Max(8, (int)Math.Round(srcH * scale));
            px = Downscale(blob, srcW, srcH, w, h);
        }
        catch
        {
            w = h = 32;
            px = Arrow(w, h);            // 贴图缺失时的兜底：一个带白边的黑箭头
        }

        AddReticle(px, w, h);            // 套一圈准星：和桌宠区分开，截图里一眼认得出这是 AI 的鼠标

        _normal = MakeSprite(px, w, h);
        _pressed = MakeSprite(Scale(px, w, h, 0.86), (int)(w * 0.86), (int)(h * 0.86));
        _current = _normal;

        _x = sw / 2 - w / 2;
        _y = sh / 2 - h / 2;

        _hwnd = CreateWindowExW(
            WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE,
            "STATIC", "deepsleep 虚拟光标", WS_POPUP | WS_VISIBLE,
            _x, _y, w, h, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (_hwnd == IntPtr.Zero) throw new InvalidOperationException("创建虚拟光标窗口失败");

        // 故意不排除屏幕捕获：截图里要能看见这只鲸鱼，AI 才知道自己的鼠标停在哪。
        // （桌宠也是鲸鱼，所以下面给光标套了一圈准星，两者一眼分得开。）

        ShowWindow(_hwnd, SW_HIDE);      // 先不显示，等第一次真的要用才淡入
        _visible = false;
    }

    // ---- 对外接口 ----

    /// <summary>平滑滑到屏幕坐标（左上角口径为窗口中心对准该点）。nx/ny 是 0~1 相对主屏坐标。</summary>
    public void MoveSmooth(double nx, double ny, int minMs = 0)
    {
        lock (_lock)
        {
            int sw = Math.Max(1, GetSystemMetrics(0)), sh = Math.Max(1, GetSystemMetrics(1));
            int tx = (int)Math.Round(Math.Clamp(nx, 0, 1) * sw);
            int ty = (int)Math.Round(Math.Clamp(ny, 0, 1) * sh);

            // 热点对齐：真实鼠标的「点」落在箭头左上角，不是图标中心。
            // 所以窗口左上角 = 目标点，鲸鱼向右下延伸 —— 和系统指针的手感一致。
            double gx = tx, gy = ty;

            double dist = Math.Sqrt((tx - _x) * (tx - _x) + (ty - _y) * (ty - _y));
            // 时长按距离走：近的别拖沓，远的别闪过去
            int ms = minMs > 0 ? minMs : (int)Math.Clamp(160 + dist * 0.55, 180, 620);

            _fromX = _x; _fromY = _y; _toX = gx; _toY = gy;
            _animStart = Stopwatch.GetTimestamp();
            _animDur = Math.Max(1, ms);
            _animating = true;
            _idleHideAt = 0;

            if (!_visible) { _visible = true; _alpha = 0; ShowWindow(_hwnd, SW_SHOWNOACTIVATE); }
            EnsureTick();
            PaintCurrent();              // 立刻画一帧，避免第一帧还停在旧位置
        }
    }

    /// <summary>在目标点画一个准星环：这样截图里既有「我现在在哪」（鲸鱼），也有「我要去哪」（这个环）。</summary>
    public void ShowTarget(double nx, double ny)
    {
        lock (_lock)
        {
            EnsureTarget();
            if (_targetHwnd == IntPtr.Zero || _target == null) return;
            int sw = Math.Max(1, GetSystemMetrics(0)), sh = Math.Max(1, GetSystemMetrics(1));
            // 目标环是「标记」不是指针，仍然以目标点为中心画
            int tx = (int)Math.Round(Math.Clamp(nx, 0, 1) * sw) - _target.W / 2;
            int ty = (int)Math.Round(Math.Clamp(ny, 0, 1) * sh) - _target.H / 2;
            SetWindowPos(_targetHwnd, IntPtr.Zero, tx, ty, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
            var dst = new POINT { X = tx, Y = ty };
            var size = new SIZE { cx = _target.W, cy = _target.H };
            var src = new POINT { X = 0, Y = 0 };
            var blend = new BLENDFUNCTION { BlendOp = AC_SRC_OVER, AlphaFormat = AC_SRC_ALPHA, SourceConstantAlpha = 235 };
            IntPtr screen = GetDC(IntPtr.Zero);
            UpdateLayeredWindow(_targetHwnd, screen, ref dst, ref size, _target.MemDC, ref src, 0, ref blend, ULW_ALPHA);
            ReleaseDC(IntPtr.Zero, screen);
            ShowWindow(_targetHwnd, SW_SHOWNOACTIVATE);
        }
    }

    /// <summary>拿掉目标环（到位或失败之后都要调，别让它一直挂在屏幕上）。</summary>
    public void HideTarget()
    {
        lock (_lock)
        {
            if (_targetHwnd != IntPtr.Zero) ShowWindow(_targetHwnd, SW_HIDE);
        }
    }

    private void EnsureTarget()
    {
        if (_targetHwnd != IntPtr.Zero) return;
        const int size = 78;
        _target = MakeSprite(TargetRing(size), size, size);
        _targetHwnd = CreateWindowExW(
            WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE,
            "STATIC", "deepsleep 目标点", WS_POPUP,
            0, 0, size, size, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
    }

    /// <summary>目标标记的位图：一个环 + 四个方向刻度 + 中心小点。</summary>
    private static byte[] TargetRing(int size)
    {
        var px = new byte[size * size * 4];
        double c = (size - 1) / 2.0;
        double r = size * 0.40;
        double lw = Math.Max(2.0, size / 26.0);
        double tick = size * 0.14;
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                double dx = x - c, dy = y - c;
                double d = Math.Sqrt(dx * dx + dy * dy);
                double ring = Math.Abs(d - r);
                if (ring <= lw * 0.5) { Plot(px, size, size, x, y, 0.95, 255, 255, 255); continue; }
                if (ring <= lw) { Plot(px, size, size, x, y, 0.6, InkR, InkG, InkB); continue; }
                // 四个方向的刻度线：像取景框
                bool t = (Math.Abs(dx) <= lw * 0.55 && Math.Abs(dy) >= r * 0.62 && Math.Abs(dy) <= r + tick) ||
                         (Math.Abs(dy) <= lw * 0.55 && Math.Abs(dx) >= r * 0.62 && Math.Abs(dx) <= r + tick);
                if (t) { Plot(px, size, size, x, y, 0.9, InkR, InkG, InkB); continue; }
                if (d <= lw * 0.85) Plot(px, size, size, x, y, 0.85, 255, 255, 255);
            }
        }
        return px;
    }

    /// <summary>点击反馈：缩一下再弹回来（120ms），纯视觉，不影响点击本身。</summary>
    public void Pulse()
    {
        lock (_lock)
        {
            _current = _pressed;
            _pressUntil = Now() + 120;
            EnsureTick();
            PaintCurrent();
        }
    }

    /// <summary>等当前滑动结束（最多 timeoutMs）。MoveTo 之后要紧接着点击，必须等它落位。</summary>
    public void WaitIdle(int timeoutMs = 1200)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            lock (_lock) { if (!_animating) return; }
            Thread.Sleep(8);
        }
    }

    /// <summary>截图前必须调：否则鲸鱼会出现在画面里，被视觉模型当成界面元素。</summary>
    public void Hide()
    {
        lock (_lock)
        {
            if (_hwnd == IntPtr.Zero) return;
            ShowWindow(_hwnd, SW_HIDE);
            _visible = false;
            _animating = false;
        }
    }

    /// <summary>重新显示在最后一次的位置（截图后调）。</summary>
    public void Show()
    {
        lock (_lock)
        {
            if (_hwnd == IntPtr.Zero) return;
            ShowWindow(_hwnd, SW_SHOWNOACTIVATE);
            _visible = true;
            _alpha = 255;
            PaintCurrent();
        }
    }

    /// <summary>悄悄挪走（AI 收工后不再挡视线），带淡出。</summary>
    public void FadeOut()
    {
        lock (_lock) { _idleHideAt = Now() + 900; EnsureTick(); }
    }

    public bool Visible { get { lock (_lock) return _visible; } }

    // ---- 动画 ----

    private static long Now() => Stopwatch.GetTimestamp();
    private static double MsSince(long t0) => (Now() - t0) * 1000.0 / Stopwatch.Frequency;

    private static double Ease(double t)
    {
        // easeInOutCubic：起步慢、中段快、收尾稳稳停住，比线性更像「有人握着鼠标」
        t = Math.Clamp(t, 0, 1);
        return t < 0.5 ? 4 * t * t * t : 1 - Math.Pow(-2 * t + 2, 3) / 2;
    }

    private void EnsureTick()
    {
        if (_tick != null) return;
        _tick = new Timer(_ => Tick(), null, 12, 12);
    }

    private void Tick()
    {
        bool stop = false;
        lock (_lock)
        {
            if (_hwnd == IntPtr.Zero) { stop = true; }
            else if (_animating)
            {
                double t = MsSince(_animStart) / Math.Max(1, _animDur);
                double e = Ease(t);
                _x = (int)Math.Round(_fromX + (_toX - _fromX) * e);
                _y = (int)Math.Round(_fromY + (_toY - _fromY) * e);
                SetWindowPos(_hwnd, IntPtr.Zero, _x, _y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
                // 淡入：MoveSmooth 首次出现时把 alpha 归了 0，必须在这里重新画回不透明，
                // 否则窗口虽然 Show 了、画面却是全透明的 —— 鲸鱼在屏幕上根本看不见。
                if (_alpha < 255)
                {
                    _alpha = Math.Min(255, _alpha + 51);
                    PaintCurrent();
                }
                if (t >= 1)
                {
                    _animating = false;
                    // 动画很短时可能还没淡到 255，落位这一帧补满，保证停在屏幕上可见
                    if (_alpha < 255) { _alpha = 255; PaintCurrent(); }
                }
                stop = !_animating;
            }
            else if (_pressUntil > 0 && Now() >= _pressUntil)
            {
                _current = _normal;
                _pressUntil = 0;
                PaintCurrent();
                stop = false;
            }
            else if (_pressUntil > 0) stop = false;
            else if (_idleHideAt > 0)
            {
                // 淡出：8 帧把 alpha 从 255 降到 0，然后隐藏
                _alpha = Math.Max(0, _alpha - 36);
                PaintCurrent();
                if (_alpha <= 0)
                {
                    ShowWindow(_hwnd, SW_HIDE);
                    _visible = false;
                    _idleHideAt = 0;
                    _alpha = 255;
                }
                stop = !_visible;
            }
            else stop = true;
        }
        if (stop)
        {
            Timer? t;
            lock (_lock) { t = _tick; _tick = null; }
            try { t?.Dispose(); } catch { }
        }
    }

    private void PaintCurrent()
    {
        if (_hwnd == IntPtr.Zero || _current == null) return;
        int x = _x, y = _y;
        if (_current != _normal)
        {
            // 热点在左上角：缩小时左上角不能动，否则点下去位置会「跳」
            x = _x; y = _y;
        }
        var dst = new POINT { X = x, Y = y };
        var size = new SIZE { cx = _current.W, cy = _current.H };
        var src = new POINT { X = 0, Y = 0 };
        var blend = new BLENDFUNCTION
        {
            BlendOp = AC_SRC_OVER,
            AlphaFormat = AC_SRC_ALPHA,
            SourceConstantAlpha = (byte)Math.Clamp((int)_alpha, 0, 255),
        };
        IntPtr screen = GetDC(IntPtr.Zero);
        UpdateLayeredWindow(_hwnd, screen, ref dst, ref size, _current.MemDC, ref src, 0, ref blend, ULW_ALPHA);
        ReleaseDC(IntPtr.Zero, screen);
    }

    // ---- 位图 ----

    private static Sprite MakeSprite(byte[] px, int w, int h)
    {
        IntPtr screen = GetDC(IntPtr.Zero);
        var s = new Sprite { W = w, H = h };
        s.MemDC = CreateCompatibleDC(screen);
        var bmi = new BITMAPINFOHEADER
        {
            biSize = Marshal.SizeOf<BITMAPINFOHEADER>(), biWidth = w, biHeight = -h,
            biPlanes = 1, biBitCount = 32, biCompression = 0,
        };
        s.Bmp = CreateDIBSection(screen, ref bmi, 0, out IntPtr bits, IntPtr.Zero, 0);
        ReleaseDC(IntPtr.Zero, screen);
        if (s.Bmp == IntPtr.Zero || s.MemDC == IntPtr.Zero) throw new InvalidOperationException("虚拟光标位图创建失败");
        Marshal.Copy(px, 0, bits, Math.Min(px.Length, w * h * 4));
        s.OldBmp = SelectObject(s.MemDC, s.Bmp);
        return s;
    }

    /// <summary>预乘 BGRA 按面积平均缩放（和桌宠同一套逻辑，预乘数据平均不会出黑边）。</summary>
    private static byte[] Downscale(byte[] blob, int srcW, int srcH, int dstW, int dstH)
    {
        var dst = new byte[dstW * dstH * 4];
        if (srcW <= 0 || srcH <= 0) return dst;
        for (int y = 0; y < dstH; y++)
        {
            int sy0 = (int)((long)y * srcH / dstH);
            int sy1 = (int)((long)(y + 1) * srcH / dstH);
            if (sy1 <= sy0) sy1 = sy0 + 1;
            for (int x = 0; x < dstW; x++)
            {
                int sx0 = (int)((long)x * srcW / dstW);
                int sx1 = (int)((long)(x + 1) * srcW / dstW);
                if (sx1 <= sx0) sx1 = sx0 + 1;
                int b = 0, g = 0, r = 0, a = 0, n = 0;
                for (int sy = sy0; sy < sy1; sy++)
                {
                    int row = sy * srcW;
                    for (int sx = sx0; sx < sx1; sx++)
                    {
                        int o = (row + sx) * 4 + 8;      // 跳过 8 字节头
                        if (o + 3 >= blob.Length) continue;
                        b += blob[o]; g += blob[o + 1]; r += blob[o + 2]; a += blob[o + 3];
                        n++;
                    }
                }
                if (n == 0) n = 1;
                int d = (y * dstW + x) * 4;
                dst[d] = (byte)(b / n); dst[d + 1] = (byte)(g / n);
                dst[d + 2] = (byte)(r / n); dst[d + 3] = (byte)(a / n);
            }
        }
        return dst;
    }

    /// <summary>整体重采样（点击时缩一下用）。</summary>
    private static byte[] Scale(byte[] src, int sw, int sh, double k)
    {
        int dw = Math.Max(4, (int)Math.Round(sw * k)), dh = Math.Max(4, (int)Math.Round(sh * k));
        var dst = new byte[dw * dh * 4];
        for (int y = 0; y < dh; y++)
        {
            int sy = Math.Min(sh - 1, (int)(y / k));
            for (int x = 0; x < dw; x++)
            {
                int sx = Math.Min(sw - 1, (int)(x / k));
                int so = (sy * sw + sx) * 4, d = (y * dw + x) * 4;
                dst[d] = src[so]; dst[d + 1] = src[so + 1]; dst[d + 2] = src[so + 2]; dst[d + 3] = src[so + 3];
            }
        }
        return dst;
    }

    /// <summary>在光标位图上画一圈准星 + 中心十字：桌宠也是鲸鱼，没有这圈环分不清哪个是 AI 的鼠标。</summary>
    private static void AddReticle(byte[] px, int w, int h)
    {
        double cx = (w - 1) / 2.0, cy = (h - 1) / 2.0;
        double r = Math.Min(w, h) * 0.44;
        double lw = Math.Max(1.1, Math.Min(w, h) / 60.0);
        double cross = Math.Max(2.0, r * 0.22);
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                double dx = x - cx, dy = y - cy;
                double d = Math.Sqrt(dx * dx + dy * dy);
                double ring = Math.Abs(d - r);
                if (ring <= lw)
                {
                    // 环的内半圈描实、外半圈半透明，小尺寸下也看不出锯齿
                    Plot(px, w, h, x, y, ring <= lw * 0.5 ? 0.95 : 0.5, InkR, InkG, InkB);
                    continue;
                }
                if ((Math.Abs(dx) <= 0.9 && Math.Abs(dy) <= cross) ||
                    (Math.Abs(dy) <= 0.9 && Math.Abs(dx) <= cross))
                    Plot(px, w, h, x, y, 0.92, 255, 255, 255);
            }
        }
    }

    /// <summary>往预乘 BGRA 上覆盖一个点（源覆盖目标，alpha 混合）。</summary>
    private static void Plot(byte[] px, int w, int h, int x, int y, double a, int r, int g, int b)
    {
        if (x < 0 || y < 0 || x >= w || y >= h || a <= 0) return;
        a = Math.Clamp(a, 0, 1);
        int o = (y * w + x) * 4;
        double inv = 1 - a;
        px[o]     = (byte)Math.Clamp((int)Math.Round(b * a + px[o]     * inv), 0, 255);
        px[o + 1] = (byte)Math.Clamp((int)Math.Round(g * a + px[o + 1] * inv), 0, 255);
        px[o + 2] = (byte)Math.Clamp((int)Math.Round(r * a + px[o + 2] * inv), 0, 255);
        px[o + 3] = (byte)Math.Clamp((int)Math.Round(255 * a + px[o + 3] * inv), 0, 255);
    }

    /// <summary>贴图缺失时的兜底：一个白描边的黑箭头（预乘 BGRA）。</summary>
    private static byte[] Arrow(int w, int h)
    {
        var px = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                // 箭头形状：把 (x,y) 映射到 0~1 的三角区域
                double fx = x / (double)w, fy = y / (double)h;
                bool body = fy >= fx * 0.9 - 0.1 && fx <= 0.62 - fy * 0.45;
                bool edge = fy >= fx * 0.9 - 0.16 && fx <= 0.68 - fy * 0.45;
                int o = (y * w + x) * 4;
                if (body) { px[o] = 0; px[o + 1] = 0; px[o + 2] = 0; px[o + 3] = 255; }
                else if (edge) { px[o] = 255; px[o + 1] = 255; px[o + 2] = 255; px[o + 3] = 255; }
            }
        }
        return px;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            try { _tick?.Dispose(); } catch { }
            _tick = null;
            if (_hwnd != IntPtr.Zero) { try { DestroyWindow(_hwnd); } catch { } _hwnd = IntPtr.Zero; }
            if (_targetHwnd != IntPtr.Zero) { try { DestroyWindow(_targetHwnd); } catch { } _targetHwnd = IntPtr.Zero; }
        }
        _normal.Dispose();
        _pressed.Dispose();
        _target?.Dispose();
    }
}
#endif
