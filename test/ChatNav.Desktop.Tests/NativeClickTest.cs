using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using ChatNav.Desktop;
using ChatNav.Core;
using ChatNav.Windows;
using UIAutomationClient;

// Opt-in test only. Check the actual button under the pointer before every click.
internal sealed class NativeClickTest : IDisposable
{
    [DllImport("user32.dll")] static extern bool GetCursorPos(out tagPOINT position);
    [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] static extern void mouse_event(uint flags, uint x, uint y, uint data, UIntPtr info);

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    public sealed class Handler : IUIAutomationEventHandler
    {
        public readonly ConcurrentQueue<int> Events = new();
        public void HandleAutomationEvent(IUIAutomationElement sender, int id)
        {
            try { Events.Enqueue(Ordinal(sender.CachedName)); }
            catch (Exception) { Events.Enqueue(-1); }
        }
    }
    static int Ordinal(string name)
    {
        var digits = Regex.Matches(name ?? "", "[0-9]+");
        return digits.Count == 1 && int.TryParse(digits[0].Value, out var n) ? n : -1;
    }

    readonly IntPtr host = Native.GetForegroundWindow();
    readonly IUIAutomation a = (IUIAutomation)new CUIAutomation8Class();
    readonly IUIAutomationElement nav;
    readonly Handler handler = new();
    readonly tagPOINT origin;
    tagPOINT target;
    readonly WindowsConversationPort port;
    readonly Guid session;
    readonly CodexHistory local = new(System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex"));
    public int Count { get; private set; }
    public void ScrollOnly()
    {
        var frame = port.Capture();
        if (!Safe() || frame.Session != session || !port.Move(frame, ActionKind.Earlier, -1))
            throw new InvalidOperationException("Cannot test passive scrolling");
        Thread.Sleep(450);
        var next = port.Capture();
        if (next.Session != session || !(next.ScrollPercent < frame.ScrollPercent))
            throw new InvalidOperationException("Scroll did not move");
        Console.WriteLine($"scroll only={frame.ScrollPercent:F2}->{next.ScrollPercent:F2}");
    }

    public bool ConfirmLanding(Question selected, int ordinal)
    {
        var frame = port.Capture();
        var map = new ConversationIndex(session);
        map.Apply(new ChatNav.Core.Frame(session, frame.Sequence, frame.AtStart, frame.AtEnd, frame.Parts));
        var view = map.Export();
        var layout = port.Layout!;
        int at = frame.AtEnd && ordinal == Count ? view.Questions.Length - 1 :
            Array.FindIndex(layout.PromptTops.ToArray(), y => y >= 0 && y <= 60);
        Console.WriteLine($"verify pct={frame.ScrollPercent:F2} tops=[{string.Join(",", layout.PromptTops)}] selected={selected.Number} chars={selected.Prompt.Length} lengths=[{string.Join(",",view.Questions.Select(q => q.Prompt.Length))}]");
        if (at < 0 || at >= view.Questions.Length)
            return false;
        string raw = view.Questions[at].Prompt;
        static string Flatten(string s) => string.Concat(s.Where(c => !char.IsWhiteSpace(c)));
        // A rendered decision includes its question above the answer stored as the prompt.
        return selected.Prompt.Length > 0 && Flatten(raw).Contains(Flatten(selected.Prompt), StringComparison.Ordinal);
    }

    public NativeClickTest()
    {
        if (!Native.IsChat(host) || !GetCursorPos(out origin))
            throw new InvalidOperationException("ChatGPT must be in front");
        target = origin;
        port = new WindowsConversationPort(targetWindow: host, restoreForTest: true, localHistory: true);
        var frame = port.Capture();
        session = frame.Session;
        var strip = port.Layout!.BuiltIn ?? throw new InvalidOperationException("No timeline");
        var navs = a.ElementFromHandle(host).FindAll(TreeScope.TreeScope_Descendants, a.CreatePropertyCondition(30101, "navigation"));
        nav = Enumerable.Range(0, navs.Length).Select(i => navs.GetElement(i)).Single(el =>
        {
            var r = el.CurrentBoundingRectangle;
            return r.left == strip.Left && r.right == strip.Right && r.top == strip.Top && r.bottom == strip.Bottom;
        });
        Count = Buttons().Length;
        if (Count < 4)
            throw new InvalidOperationException("Expected a long conversation");
        var cache = a.CreateCacheRequest();
        cache.AddProperty(30005);
        a.AddAutomationEventHandler(20009, nav, TreeScope.TreeScope_Subtree, cache, handler);
        Console.WriteLine($"timeline buttons={Count} initial={frame.ScrollPercent:F2}");
    }

    IUIAutomationElementArray Buttons() =>
        nav.FindAll(TreeScope.TreeScope_Descendants, a.CreatePropertyCondition(30003, 50000));

    bool Safe() => Native.GetForegroundWindow() == host && !Native.Down(1) && !Native.Down(2) && !Native.Down(27) &&
        GetCursorPos(out var p) && p.x == target.x && p.y == target.y;

    public void Click(int ordinal)
    {
        var frame = port.Capture();
        var buttons = Buttons();
        Count = buttons.Length;
        if (ordinal < 1 || ordinal > Count)
            throw new InvalidOperationException("Timeline changed");
        var b = buttons.GetElement(ordinal - 1);
        var r = b.CurrentBoundingRectangle;
        if (frame.Session != session || !port.IsCurrent(frame) || port.Layout?.BuiltIn?.Buttons.Length != Count ||
            Ordinal(b.CurrentName) != ordinal || r.right <= r.left || r.bottom <= r.top || !Safe())
            throw new InvalidOperationException("Stale target or user input");
        var point = new tagPOINT { x = (r.left + r.right) / 2, y = (r.top + r.bottom) / 2 };
        if (!SetCursorPos(point.x, point.y))
            throw new InvalidOperationException("Cursor unavailable");
        target = point;
        Thread.Sleep(240);
        var hit = a.ElementFromPoint(target);
        for (int k = 0; k < 6 && hit != null && a.CompareElements(hit, b) == 0; k++)
            hit = a.RawViewWalker.GetParentElement(hit);
        if (hit == null || a.CompareElements(hit, b) == 0 || !Safe() || !port.IsCurrent(frame))
            throw new InvalidOperationException("Hit test did not confirm the original navigation button");
        mouse_event(2, 0, 0, 0, UIntPtr.Zero);
        Thread.Sleep(36);
        mouse_event(4, 0, 0, 0, UIntPtr.Zero);
        Console.WriteLine($"mouse={ordinal} position={point.x},{point.y}");
    }

    public void Dispose()
    {
        try { a.RemoveAutomationEventHandler(20009, nav, handler); }
        catch (COMException) { }
        Console.WriteLine($"UIA invoked={handler.Events.Count} [{string.Join(",", handler.Events)}]");
        if (Safe())
        {
            SetCursorPos(origin.x, origin.y);
            port.Dispose();
        }
    }

    void Observe()
    {
        var frame = port.Capture();
        var title = a.ElementFromHandle(host).FindFirst(TreeScope.TreeScope_Descendants, a.CreatePropertyCondition(30101, "document")).CurrentName;
        frame = local.Enrich(frame, title, null);
        var index = new ConversationIndex(session);
        index.Apply(frame);
        var view = index.Export();
        Console.WriteLine($"pct={frame.ScrollPercent:F2} local={view.HasLocalHistory} rows={view.Questions.Length} first={view.WindowStart+1} tops=[{string.Join(",",port.Layout!.PromptTops)}] lengths=[{string.Join(",",view.Questions.Skip(view.WindowStart).Take(port.Layout.LoadedCount).Select(q=>q.Prompt.Length))}]");
    }

    public static void Probe()
    {
        using var test = new NativeClickTest();
        test.Observe();
        foreach (int ordinal in new[]{test.Count - 1, test.Count - 2, test.Count - 4, 9, 8, 7, 1, test.Count})
        {
            test.Click(ordinal);
            Thread.Sleep(700);
            test.Observe();
        }
    }
}
