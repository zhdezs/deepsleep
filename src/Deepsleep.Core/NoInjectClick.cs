// 无侵入点击：往目标窗口直接投递鼠标消息，不移动系统光标。
//
// 为什么必须这么做：SendInput 的按下事件永远发生在「系统光标当前位置」。
// 只要不移动真光标，SendInput 就会点在你（用户）鼠标停着的地方 —— 点错东西。
// 所以这里有两条路：
//   1. PostMessage(hwnd, WM_LBUTTONDOWN/UP) —— 不碰真光标，绝大多数 Win32/WPF/Electron 窗口都认；
//   2. 认不出的窗口（少数自绘控件 / 游戏），退化成「真光标快闪」：记住原位 → 瞬移 → 点 → 立刻复原。
//      这叫兜底不叫默认：用户只会看到光标闪了一下，不会被按住。
#if WINDOWS
using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace TrollWrangler;

/// <summary>后台点击：坐标是屏幕像素。成功返回 true，失败给出原因让上层决定是否兜底。</summary>
internal static class NoInjectClick
{
    private const int WM_MOUSEMOVE = 0x0200, WM_LBUTTONDOWN = 0x0201, WM_LBUTTONUP = 0x0202,
                      WM_LBUTTONDBLCLK = 0x0203, WM_RBUTTONDOWN = 0x0204, WM_RBUTTONUP = 0x0205,
                      WM_RBUTTONDBLCLK = 0x0206, WM_MBUTTONDOWN = 0x0207, WM_MBUTTONUP = 0x0208;
    private const int MK_LBUTTON = 0x0001, MK_RBUTTON = 0x0002, MK_MBUTTON = 0x0010;

    private const uint CWP_SKIPINVISIBLE = 0x0001, CWP_SKIPDISABLED = 0x0002, CWP_SKIPTRANSPARENT = 0x0004;

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int L, T, R, B; }

    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(POINT p);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr h, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr ChildWindowFromPointEx(IntPtr h, POINT p, uint flags);
    [DllImport("user32.dll")] private static extern bool ScreenToClient(IntPtr h, ref POINT p);
    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] private static extern bool PostMessageW(IntPtr h, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(IntPtr h);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);

    private const int GA_ROOT = 2;

    private static IntPtr Lp(int x, int y) => (IntPtr)((y << 16) | (x & 0xFFFF));

    /// <summary>把屏幕坐标换算成窗口客户区坐标，并找到最深的那个子窗口（点在内层控件上才有效）。</summary>
    private static IntPtr ResolveTarget(int sx, int sy, out POINT client)
    {
        client = new POINT { X = sx, Y = sy };
        IntPtr h = WindowFromPoint(client);
        if (h == IntPtr.Zero) return IntPtr.Zero;

        // 逐层往里钻：停在第一个不接受鼠标的子窗口上
        IntPtr deeper = h;
        for (int guard = 0; guard < 16; guard++)
        {
            var probe = new POINT { X = sx, Y = sy };
            ScreenToClient(deeper, ref probe);
            IntPtr child = ChildWindowFromPointEx(deeper, probe, CWP_SKIPINVISIBLE | CWP_SKIPDISABLED | CWP_SKIPTRANSPARENT);
            if (child == IntPtr.Zero || child == deeper) break;
            deeper = child;
        }

        var cp = new POINT { X = sx, Y = sy };
        ScreenToClient(deeper, ref cp);
        client = cp;
        return deeper;
    }

    /// <summary>后台点击（不动真光标）。返回 false 时调用方应改用真光标兜底。</summary>
    public static bool Click(int sx, int sy, string button, int times, out string why)
    {
        why = "";
        if (!IsWindowEnabled(ResolveTarget(sx, sy, out _)))
        {
            why = "目标控件被禁用";
            return false;
        }

        IntPtr h = ResolveTarget(sx, sy, out POINT client);
        if (h == IntPtr.Zero) { why = "这个坐标上没有窗口"; return false; }
        if (!GetClientRect(h, out RECT rc)) { why = "拿不到目标窗口尺寸"; return false; }
        // 落在客户区外（比如标题栏/边框）时后台消息无效，必须走真光标
        if (client.X < 0 || client.Y < 0 || client.X >= rc.R || client.Y >= rc.B)
        {
            why = "这个点在窗口边框上，后台消息不生效";
            return false;
        }

        // 让目标窗口先到前台：很多控件收到后台消息也会处理，但在前台行为最接近真实点击
        IntPtr root = GetAncestor(h, GA_ROOT);
        if (root != IntPtr.Zero && root != GetForegroundWindow()) SetForegroundWindow(root);
        Thread.Sleep(40);

        uint down, up, dbl, mk;
        switch ((button ?? "left").ToLowerInvariant())
        {
            case "right": down = WM_RBUTTONDOWN; up = WM_RBUTTONUP; dbl = WM_RBUTTONDBLCLK; mk = MK_RBUTTON; break;
            case "middle": down = WM_MBUTTONDOWN; up = WM_MBUTTONUP; dbl = WM_MBUTTONDOWN; mk = MK_MBUTTON; break;
            default: down = WM_LBUTTONDOWN; up = WM_LBUTTONUP; dbl = WM_LBUTTONDBLCLK; mk = MK_LBUTTON; break;
        }

        IntPtr lp = Lp(client.X, client.Y), mkI = (IntPtr)mk;
        // 先移一下：有些控件没有 hover 就不认按下
        PostMessageW(h, WM_MOUSEMOVE, IntPtr.Zero, lp);
        Thread.Sleep(15);

        for (int i = 0; i < Math.Max(1, times); i++)
        {
            if (times > 1 && i > 0) PostMessageW(h, dbl, mkI, lp);
            else PostMessageW(h, down, mkI, lp);
            Thread.Sleep(30);
            PostMessageW(h, up, IntPtr.Zero, lp);
            if (i + 1 < times) Thread.Sleep(70);
        }
        why = "";
        return true;
    }
}
#endif
