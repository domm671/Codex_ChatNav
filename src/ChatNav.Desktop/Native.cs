using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Animation;

namespace ChatNav.Desktop;

internal static class Native
{
    [StructLayout(LayoutKind.Sequential)]
    internal record struct Rect(int Left, int Top, int Right, int Bottom)
    {
        public int Width => Right - Left;
        public int Height => Bottom - Top;
    }
    [DllImport("user32.dll")]
    internal static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")]
    internal static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")]
    internal static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
    [DllImport("user32.dll")]
    internal static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out int process);
    [DllImport("user32.dll")]
    internal static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height,
                                             uint flags);
    [DllImport("user32.dll")]
    internal static extern int GetWindowLongW(IntPtr hwnd, int index);
    [DllImport("user32.dll")]
    internal static extern int SetWindowLongW(IntPtr hwnd, int index, int value);
    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")]
    internal static extern bool DestroyIcon(IntPtr icon);

    internal static bool Down(int key) => (GetAsyncKeyState(key) & 0x8000) != 0;

    internal static bool IsChat(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || IsIconic(hwnd))
            return false;
        GetWindowThreadProcessId(hwnd, out var pid);
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.ProcessName.Equals("ChatGPT", StringComparison.OrdinalIgnoreCase) &&
                   process.MainWindowHandle == hwnd;
        }
        catch (Exception ex)
            when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    internal delegate void EventHandler(IntPtr hook, uint evt, IntPtr hwnd, int objectId, int child, uint tid,
                                        uint time);
    [DllImport("user32.dll")]
    internal static extern IntPtr SetWinEventHook(uint first, uint last, IntPtr module, EventHandler handler, uint pid,
                                                  uint tid, uint flags);
    [DllImport("user32.dll")]
    internal static extern bool UnhookWinEvent(IntPtr hook);

    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct Point(int X, int Y);
    [DllImport("user32.dll")]
    private static extern uint GetMessagePos();
    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint mode);
    internal static bool OverHost(IntPtr host, Point point) =>
        GetForegroundWindow() == host && GetAncestor(WindowFromPoint(point), 2) == host;

    internal static Point MessagePoint()
    {
        uint xy = GetMessagePos();
        return new(unchecked((short)xy), unchecked((short)(xy >> 16)));
    }

    // Passive mouse notifications. Never suppress the host's input.
    [StructLayout(LayoutKind.Sequential)]
    internal struct Device
    {
        public ushort Page, Usage;
        public uint Flags;
        public IntPtr Target;
    }
    [DllImport("user32.dll")]
    private static extern bool RegisterRawInputDevices(Device[] devices, uint count, uint size);
    [DllImport("user32.dll")]
    private static extern uint GetRawInputData(IntPtr input, uint command, [Out] byte[] buffer, ref uint size,
                                               uint header);
    internal static bool WatchMouse(IntPtr hwnd) => RegisterRawInputDevices(
        new[] { new Device { Page = 1, Usage = 2, Flags = hwnd == IntPtr.Zero ? 1u : 0x100u, Target = hwnd } }, 1,
        (uint)Marshal.SizeOf<Device>());

    [ThreadStatic] private static byte[]? mouseBuffer;
    internal static int MouseFlags(IntPtr input)
    {
        uint header = (uint)(8 + IntPtr.Size * 2);
        byte[] raw = mouseBuffer ??= new byte[64];
        uint length = (uint)raw.Length;
        uint copied = GetRawInputData(input, 0x10000003, raw, ref length, header);
        return copied != uint.MaxValue && copied >= header + 6 && BitConverter.ToUInt32(raw) == 0
                   ? BitConverter.ToUInt16(raw, (int)header + 4) : 0;
    }
}

internal sealed class FloatingWindow : Window
{
    public IntPtr Handle { get; private set; }
    public event Action? ManualWheel;
    public event Action<int, Native.Point>? MouseButtons;

    readonly bool fade;
    public FloatingWindow(string title, bool clickThrough = false, bool fadeIn = false)
    {
        fade = fadeIn;
        Title = title;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = System.Windows.Media.Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Width = 1;
        Height = 1;
        ShowActivated = false;
        Focusable = false;
        ShowInTaskbar = false;
        Topmost = true;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        var hwnd = new WindowInteropHelper(this).EnsureHandle();
        Handle = hwnd;
        const int extended = -20, noActivate = 0x08000000, toolWindow = 0x80;
        const int transparent = 0x20;
        Native.SetWindowLongW(hwnd, extended, Native.GetWindowLongW(hwnd, extended) | noActivate | toolWindow |
                                              (clickThrough ? transparent : 0));
        HwndSource.FromHwnd(hwnd)!.AddHook(Hook);
    }

    private IntPtr Hook(IntPtr window, int msg, IntPtr w, IntPtr l, ref bool handled)
    {
        if (msg == 0x21)
        {
            handled = true;
            return new IntPtr(3);
        } // WM_MOUSEACTIVATE: MA_NOACTIVATE
        if (msg == 0xff)
        {
            int flags = Native.MouseFlags(l);
            if ((flags & 0xC00) != 0)
                ManualWheel?.Invoke();
            if ((flags & 3) != 0)
                MouseButtons?.Invoke(flags, Native.MessagePoint());
        }
        return IntPtr.Zero;
    }

    public void Place(Native.Rect box)
    {
        if (box.Width <= 0 || box.Height <= 0)
        {
            Hide();
            return;
        }
        if (!IsVisible)
        {
            if (fade && SystemParameters.ClientAreaAnimation && Content is UIElement content)
                content.BeginAnimation(OpacityProperty, new DoubleAnimation(.35, 1, TimeSpan.FromMilliseconds(85))
                    { FillBehavior = FillBehavior.Stop, EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } });
            Show();
        }
        if (Native.GetWindowRect(Handle, out var current) && current == box)
            return;
        // SetWindowPos coordinates are physical pixels, including negative monitor origins.
        Native.SetWindowPos(Handle, new IntPtr(-1), box.Left, box.Top, box.Width, box.Height, 0x10 | 0x40);
    }
}
