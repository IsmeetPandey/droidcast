using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace DroidCast.App.Video;

/// <summary>
/// Hosts a native Win32 child HWND for zero-copy DXGI FlipDiscard swapchain presentation
/// and forwards <c>WM_SIZE</c> resize notifications to the video pipeline.
/// </summary>
public sealed class VideoHwndHost : HwndHost
{
    private const int WsChild = 0x40000000;
    private const int WsVisible = 0x10000000;
    private const int WsClipSiblings = 0x04000000;
    private const int WsClipChildren = 0x02000000;
    private const int WmSize = 0x0005;
    private const int WmSetCursor = 0x0020;
    private const int WmMouseMove = 0x0200;
    private const int WmLButtonDown = 0x0201;
    private const int WmRButtonDown = 0x0204;
    private const int IdcArrow = 32512;

    private nint _hwnd;
    private long _lastMouseActivityTick = Environment.TickCount64;
    private bool _cursorHidden;

    /// <summary>
    /// Raised whenever the hosted Win32 child window receives a non-zero <c>WM_SIZE</c> event.
    /// </summary>
    public event Action<int, int>? Resized;

    /// <summary>
    /// Raised whenever the user left-clicks the hosted Win32 video surface.
    /// </summary>
    public event Action? Clicked;

    public long LastMouseActivityTick => Volatile.Read(ref _lastMouseActivityTick);

    public void SetCursorHidden(bool hidden)
    {
        if (_cursorHidden == hidden)
        {
            return;
        }

        _cursorHidden = hidden;
        if (_hwnd != nint.Zero && IsCursorInsideHost())
        {
            SetCursor(hidden ? nint.Zero : LoadCursorW(nint.Zero, IdcArrow));
        }
    }

    public void NotifyMouseActivity()
    {
        Volatile.Write(ref _lastMouseActivityTick, Environment.TickCount64);
        SetCursorHidden(false);
    }

    private bool IsCursorInsideHost()
    {
        if (_hwnd == nint.Zero || !GetCursorPos(out POINT pt) || !GetWindowRect(_hwnd, out RECT rect))
        {
            return false;
        }

        return pt.X >= rect.Left && pt.X < rect.Right && pt.Y >= rect.Top && pt.Y < rect.Bottom;
    }

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        int width = Math.Max(1, (int)Math.Ceiling(ActualWidth));
        int height = Math.Max(1, (int)Math.Ceiling(ActualHeight));

        _hwnd = CreateWindowExW(
            0,
            "static",
            string.Empty,
            WsChild | WsVisible | WsClipSiblings | WsClipChildren,
            0,
            0,
            width,
            height,
            hwndParent.Handle,
            nint.Zero,
            nint.Zero,
            nint.Zero);

        if (_hwnd == nint.Zero)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to create native video host HWND.");
        }

        return new HandleRef(this, _hwnd);
    }

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        if (hwnd.Handle != nint.Zero)
        {
            DestroyWindow(hwnd.Handle);
        }

        _hwnd = nint.Zero;
    }

    protected override nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == WmSize)
        {
            long packed = lParam.ToInt64();
            int width = (int)(packed & 0xFFFF);
            int height = (int)((packed >> 16) & 0xFFFF);

            if (width > 0 && height > 0)
            {
                Resized?.Invoke(width, height);
            }
        }
        else if (msg == WmMouseMove || msg == WmRButtonDown)
        {
            NotifyMouseActivity();
        }
        else if (msg == WmLButtonDown)
        {
            NotifyMouseActivity();
            Clicked?.Invoke();
        }
        else if (msg == WmSetCursor && _cursorHidden)
        {
            SetCursor(nint.Zero);
            handled = true;
            return new nint(1);
        }

        return base.WndProc(hwnd, msg, wParam, lParam, ref handled);
    }

    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowExW(
        int dwExStyle,
        string lpClassName,
        string lpWindowName,
        int dwStyle,
        int x,
        int y,
        int nWidth,
        int nHeight,
        nint hWndParent,
        nint hMenu,
        nint hInstance,
        nint lpParam);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(nint hwnd);

    [DllImport("user32.dll")]
    private static extern nint SetCursor(nint hCursor);

    [DllImport("user32.dll", EntryPoint = "LoadCursorW")]
    private static extern nint LoadCursorW(nint hInstance, int lpCursorName);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint hWnd, out RECT lpRect);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }
}
