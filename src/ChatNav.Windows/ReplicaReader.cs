using System;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using ChatNav.Core;
using UIAutomationClient;

namespace ChatNav.Windows;

public sealed partial class WindowsConversationPort
{
    // Only the temporary document may be moved. Never use ScrollPattern, wheel,
    // keyboard input or focus here: Chromium can redirect those to the reader.
    internal static DirectoryView ReadReplica(IntPtr owner, IntPtr copy, string title, Func<bool> current,
                                               Action<string>? trace = null)
    {
        if (copy == owner || owner == IntPtr.Zero || copy == IntPtr.Zero)
            throw new InvalidOperationException("Invalid secondary window");
        var port = new WindowsConversationPort(false, false, false, copy, false, true);
        var watch = Stopwatch.StartNew();
        ConversationIndex? index = null;
        int stalled = 0, stable = 0;
        double? last = null;
        while (watch.Elapsed < TimeSpan.FromMinutes(3))
        {
            Thread.Sleep(300);
            if (!current() || GetForegroundWindow() != owner) throw new OperationCanceledException();
            Frame frame;
            try { frame = port.Capture(); }
            catch (Exception e) when ((e is COMException or InvalidOperationException) && index == null &&
                                      watch.ElapsedMilliseconds < 8000) { continue; }
            if (port.documentTitle != title)
            {
                if (index == null && watch.ElapsedMilliseconds < 8000) continue;
                throw new OperationCanceledException();
            }
            trace?.Invoke($"pct={frame.ScrollPercent:F2} rows={port.Layout!.LoadedCount} start={frame.AtStart} end={frame.AtEnd}");
            if (frame.AtEnd) index ??= new ConversationIndex(frame.Session);
            if (index != null)
            {
                var result = index.Apply(frame);
                if (result != Merge.Applied) throw new InvalidOperationException($"Secondary merge {result}");
                if (frame.AtStart && index.Export().Complete)
                {
                    if (++stable >= 2 && current()) return index.Export();
                    continue;
                }
            }
            stable = 0;
            stalled = last == frame.ScrollPercent ? stalled + 1 : 0;
            last = frame.ScrollPercent;
            if (stalled >= 6) throw new InvalidOperationException("Secondary window stalled");
            var rect = port.region!.CachedBoundingRectangle;
            int direction = index == null ? 1 : -1;
            int edge = direction == 1 ? rect.bottom : rect.top;
            var targets = port.slots.Select(s => (Slot: s, Box: s.CachedBoundingRectangle))
                .Select(t => (t.Slot, Distance: direction * ((t.Box.top + t.Box.bottom) / 2 - edge)))
                .Where(t => t.Distance > 0).OrderByDescending(t => t.Distance);
            foreach (var target in targets.Skip(stalled / 2))
            {
                if (target.Slot.GetCurrentPattern(ScrollItemPattern) is not IUIAutomationScrollItemPattern item) continue;
                if (!current() || GetForegroundWindow() != owner) throw new OperationCanceledException();
                item.ScrollIntoView();
                break;
            }
        }
        throw new TimeoutException();
    }
}
