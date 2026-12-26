using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using ChatNav.Core;
using UIAutomationClient;

namespace ChatNav.Windows;

internal sealed class ReplicaWindow
{
    // Owned by the sole resident worker. Do not start a chain of copies when
    // the previous window changed title or activation prevented safe cleanup.
    private IntPtr previous;
    private int previousPid;
    internal bool HasOpenCopy => previous != IntPtr.Zero && IsWindowVisible(previous) &&
                                 BelongsTo(previous, previousPid);
    delegate bool WindowCallback(IntPtr hwnd, IntPtr data);
    [StructLayout(LayoutKind.Sequential)] struct LastInput { internal uint Size, Tick; }
    [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LastInput input);
    internal static bool InputIdle()
    {
        var input = new LastInput { Size = (uint)Marshal.SizeOf<LastInput>() };
        return GetLastInputInfo(ref input) && unchecked((uint)Environment.TickCount - input.Tick) >= 900;
    }
    [StructLayout(LayoutKind.Sequential)] struct Rect { internal int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] static extern bool EnumWindows(WindowCallback callback, IntPtr data);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr w);
    [DllImport("user32.dll")] static extern bool IsZoomed(IntPtr w);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr w, int mode);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr w, out Rect rect);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr w, IntPtr after, int x, int y, int cx, int cy, uint flags);
    delegate bool MonitorCallback(IntPtr monitor, IntPtr dc, ref Rect bounds, IntPtr data);
    [DllImport("user32.dll")] static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, MonitorCallback cb, IntPtr data);
    [DllImport("user32.dll")] static extern uint GetDpiForWindow(IntPtr w);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr w);
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr w, uint message, IntPtr wp, IntPtr lp);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr w, out int pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr w, StringBuilder name, int length);
    internal static bool BelongsTo(IntPtr w, int process)
    {
        var name = new StringBuilder(128);
        return GetWindowThreadProcessId(w, out var pid) != 0 && pid == process &&
               GetClassName(w, name, name.Capacity) > 0 && name.ToString() == "Chrome_WidgetWin_1";
    }

    static HashSet<IntPtr> Windows(int pid)
    {
        var found = new HashSet<IntPtr>();
        if (!EnumWindows((w, _) =>
            {
                if (BelongsTo(w, pid)) found.Add(w);
                return true;
            }, IntPtr.Zero)) throw new InvalidOperationException();
        return found;
    }

    const TreeScope Descendants = TreeScope.TreeScope_Descendants;
    static IUIAutomationElement? Document(IUIAutomation u, IntPtr w) =>
        u.ElementFromHandle(w).FindFirst(Descendants, u.CreatePropertyCondition(30101, "document"));

    static void Open(IUIAutomation u, IntPtr owner, string title, Func<bool> active)
    {
        var doc = Document(u, owner);
        if (doc?.CurrentName != title || !GetWindowRect(owner, out var bounds))
            throw new OperationCanceledException();
        var buttons = doc.FindAll(Descendants, u.CreateAndCondition(u.CreatePropertyCondition(30003, 50000),
                                                                    u.CreatePropertyCondition(30005, title)));
        IUIAutomationExpandCollapsePattern? menu = null;
        for (int i = 0; i < buttons.Length; i++)
        {
            var button = buttons.GetElement(i);
            var r = button.CurrentBoundingRectangle;
            if (r.top < bounds.Top || r.top > bounds.Top + 100 * GetDpiForWindow(owner) / 96.0 || r.right <= r.left ||
                button.GetCurrentPattern(10005) is not IUIAutomationExpandCollapsePattern expandable) continue;
            if (menu != null) throw new InvalidOperationException();
            menu = expandable;
        }
        if (menu == null || (int)menu.CurrentExpandCollapseState != 0 || !active() || !InputIdle())
            throw new InvalidOperationException();
        bool invoked = false;
        try
        {
            menu.Expand();
            for (int i = 0; i < 10 && active(); i++)
            {
                Thread.Sleep(55);
                var items = doc.FindAll(Descendants, u.CreatePropertyCondition(30003, 50011));
                IUIAutomationInvokePattern? action = null;
                for (int j = 0; j < items.Length; j++)
                {
                    var item = items.GetElement(j);
                    if (item.CurrentName is not ("Open in new window" or "在新窗口中打开" or "在新窗口打开")) continue;
                    if (action != null) throw new InvalidOperationException();
                    action = (IUIAutomationInvokePattern)item.GetCurrentPattern(10000);
                }
                if (action == null) continue;
                if (!active() || doc.CurrentName != title) throw new OperationCanceledException();
                action.Invoke();
                invoked = true;
                return;
            }
            throw new InvalidOperationException();
        }
        finally
        {
            if (!invoked && active() && doc.CurrentName == title) menu.Collapse();
        }
    }

    static Rect ParkingArea()
    {
        Rect edge = default;
        if (!EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr _, IntPtr _, ref Rect r, IntPtr _) =>
        {
            if (r.Right > edge.Right) edge = r;
            return true;
        }, IntPtr.Zero) || edge.Right == 0) throw new InvalidOperationException();
        return new Rect { Left = edge.Right - 16, Top = edge.Top + 70, Right = edge.Right, Bottom = edge.Bottom };
    }

    internal DirectoryView Read(HistoryRequest request, Func<bool> valid, Action<string> report, Action opened)
    {
        var u = (IUIAutomation)new CUIAutomation8Class();
        ((IUIAutomation2)u).AutoSetFocus = 0;
        ((IUIAutomation2)u).TransactionTimeout = 1800;
        var owner = request.Owner;
        GetWindowThreadProcessId(owner, out int pid);
        bool Active() => valid() && GetForegroundWindow() == owner && BelongsTo(owner, pid);
        if (!Active()) throw new OperationCanceledException();
        using var process = Process.GetProcessById(pid);
        if (process.ProcessName != "ChatGPT") throw new InvalidOperationException();
        var park = ParkingArea();
        var before = Windows(pid);
        if (!before.Contains(owner)) throw new InvalidOperationException();
        report("正在打开副窗口");
        Open(u, owner, request.Title, Active);
        IntPtr copy;
        var timer = Stopwatch.StartNew();
        while (true)
        {
            var added = Windows(pid).Except(before).Where(IsWindowVisible).ToArray();
            if (added.Length == 1) { copy = added[0]; break; }
            if (added.Length > 1 || timer.ElapsedMilliseconds > 3500) throw new InvalidOperationException();
            Thread.Sleep(15);
        }
        bool SameWindow() => copy != owner && !before.Contains(copy) && !process.HasExited &&
                             BelongsTo(copy, pid) && IsWindowVisible(copy);
        if (!SameWindow()) throw new OperationCanceledException();
        previous = copy;
        previousPid = pid;
        bool confirmed = false;
        Rect original = default;
        bool Parked() => GetWindowRect(copy, out var r) && Math.Abs(r.Left - park.Left) <= 2 && r.Top == park.Top;
        try
        {
            if (GetForegroundWindow() == copy) SetForegroundWindow(owner);
            if (IsZoomed(copy)) ShowWindow(copy, 4);
            if (!GetWindowRect(copy, out original)) throw new InvalidOperationException();
            if (!SetWindowPos(copy, IntPtr.Zero, park.Left, park.Top, 1270, 1190, 0x10))
                throw new InvalidOperationException();
            report("正在核对副窗口");
            // Electron can activate the new HWND after it first becomes visible.
            // Hand focus back only if it is on that exact HWND, never from another app.
            for (int i = 0; i < 35 && SameWindow(); i++)
            {
                Thread.Sleep(15);
                var fg = GetForegroundWindow();
                if (fg == copy && BelongsTo(owner, pid)) SetForegroundWindow(owner);
                else if (fg != owner) break;
            }
            opened();
            for (int i = 0; i < 120 && SameWindow(); i++)
            {
                Thread.Sleep(100);
                if (!Parked() || GetForegroundWindow() == copy) throw new OperationCanceledException();
                // The asynchronous activation of the new window may have placed it
                // behind the maximized owner. A fully occluded renderer stops loading.
                if (i is 0 or 7 or 24 or 48 or 80 && GetForegroundWindow() == owner)
                    SetWindowPos(copy, IntPtr.Zero, park.Left + i % 3, park.Top, 1270, 1190, 0x10);
                try { confirmed = Document(u, copy)?.CurrentName == request.Title; }
                catch (COMException) { continue; }
                if (confirmed) break;
            }
            if (!confirmed || !Active() || Document(u, owner)?.CurrentName != request.Title)
                throw new OperationCanceledException();
            report("正在读取目录");
            var result = WindowsConversationPort.ReadReplica(owner, copy, request.Title,
                () => SameWindow() && Parked() && Active() && Document(u, owner)?.CurrentName == request.Title);
            if (!Active() || Document(u, owner)?.CurrentName != request.Title) throw new OperationCanceledException();
            return result;
        }
        finally
        {
            if (SameWindow())
            {
                bool untouched = Parked();
                if (untouched && original.Right > original.Left)
                    SetWindowPos(copy, (IntPtr)1, original.Left, original.Top, original.Right - original.Left,
                                 original.Bottom - original.Top, 0x10);
                if (untouched && confirmed && GetForegroundWindow() != copy && Document(u, copy)?.CurrentName == request.Title)
                    PostMessage(copy, 0x10, IntPtr.Zero, IntPtr.Zero);
            }
        }
    }
}
