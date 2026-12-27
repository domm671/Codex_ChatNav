using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using ChatNav.Core;
using UIAutomationClient;

namespace ChatNav.Windows;

// Both Windows ChatGPT modes currently expose the same Chromium conversation region.
// All COM objects are created and accessed only by NavigationWorker's MTA thread.
public readonly record struct NavigationButton(int Left, int Top, int Right, int Bottom)
{
    public bool Contains(int x, int y) => x >= Left && x < Right && y >= Top && y < Bottom;
}
public sealed record NavigationStrip(int Left, int Top, int Right, int Bottom)
{
    public ImmutableArray<NavigationButton> Buttons { get; init; } = [];
    public ImmutableArray<int> Current { get; init; } = [];
}
public sealed record ConversationLayout(Guid Session, long Sequence, int Left, int Top, int Right, int Bottom,
                                        int TextLeft, int ActiveIndex, int LoadedCount,
                                        NavigationStrip? BuiltIn = null, double? ScrollPercent = null)
{
    public ImmutableArray<int> PromptTops { get; init; } = [];
}

public sealed class WindowsConversationPort : IConversationPort, IQuestionTimeline, IDirectoryObserver
{
    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr window);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out int processId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr window, StringBuilder name, int length);

    private static bool BelongsTo(IntPtr window, int process)
    {
        var name = new StringBuilder(128);
        return GetWindowThreadProcessId(window, out int pid) != 0 && pid == process &&
               GetClassName(window, name, name.Capacity) > 0 && name.ToString() == "Chrome_WidgetWin_1";
    }

    private const int RuntimeId = 30000, Bounds = 30001, Type = 30003, Name = 30005, ClassName = 30012,
                      ScrollAvailable = 30034, Role = 30101, AriaProperties = 30102, Heading = 30173, HeadingNone = 80050, Group = 50026,
                      Text = 50020, ScrollPattern = 10004, ScrollItemPattern = 10017;
    private readonly IUIAutomation automation = (IUIAutomation) new CUIAutomation8Class();
    private readonly IUIAutomationCacheRequest cache;
    private readonly IUIAutomationCacheRequest buttonCache;
    private readonly IntPtr hwnd;
    private int tiny;
    public ConversationLayout? Layout { get; private set; }
    private string? ordinaryTitle;
    private ImmutableArray<Question> lastSaved;
    private IUIAutomationElement? region;
    private Guid session;
    private long sequence;
    private List<IUIAutomationElement> slots = new();
    private readonly bool restoreForTest;
    private readonly bool trace;
    private readonly CodexHistory? history;
    private readonly ChatHistory? ordinaryHistory;
    private int? nativeCount;
    private IUIAutomationElementArray? timeline;
    private string? documentTitle;
    private (Frame Frame, double Percent)? restore;

    public WindowsConversationPort(bool activate = false, bool restoreForTest = false, bool trace = false,
                                   IntPtr targetWindow = default, bool localHistory = false, ChatHistory? ordinaryHistory = null)
    {
        this.ordinaryHistory = ordinaryHistory;
        this.trace = trace;
        if (localHistory)
            history = new CodexHistory(Environment.GetEnvironmentVariable("CODEX_HOME") ??
                                       System.IO.Path.Combine(Environment.GetFolderPath(
                                           Environment.SpecialFolder.UserProfile), ".codex"), trace ? Console.WriteLine : null);
        this.restoreForTest = restoreForTest;
        var windows = new List<IntPtr>();
        foreach (var process in Process.GetProcessesByName("ChatGPT"))
        {
            using (process)
            {
                if (targetWindow != IntPtr.Zero)
                {
                    if (BelongsTo(targetWindow, process.Id)) windows.Add(targetWindow);
                }
                else if (process.MainWindowHandle != IntPtr.Zero) windows.Add(process.MainWindowHandle);
            }
        }
        if (windows.Count != 1)
            throw new InvalidOperationException("Expected one ChatGPT window");
        hwnd = windows[0];
        if (activate && GetForegroundWindow() != hwnd && !IsIconic(hwnd))
        {
            SetForegroundWindow(hwnd);
            Thread.Sleep(250);
        }
        tiny = Math.Max(3, (int)Math.Ceiling(3 * GetDpiForWindow(hwnd) / 96.0));
        ((IUIAutomation2)automation).TransactionTimeout = 1800;
        cache = automation.CreateCacheRequest();
        cache.TreeScope = TreeScope.TreeScope_Subtree;
        cache.TreeFilter = automation.RawViewCondition;
        foreach (int id in new[] { RuntimeId, Bounds, Type, Name, ClassName, ScrollAvailable, Role, Heading })
            cache.AddProperty(id);
        buttonCache = automation.CreateCacheRequest();
        buttonCache.TreeScope = TreeScope.TreeScope_Element;
        buttonCache.AddProperty(Bounds);
        buttonCache.AddProperty(Name);
        buttonCache.AddProperty(AriaProperties);
    }

    private static PartKind? Speaker(string name) => name switch {
        "You said:" or "你说：" or "你说:" or "你说过：" => PartKind.User,
        "ChatGPT said:" or "ChatGPT 说：" or "ChatGPT 说:" or "ChatGPT说：" => PartKind.Assistant,
        _ => null
    };

    private static bool NonBody(string role,
                                string css) => role is "button" or "toolbar" or "navigation" or "textbox" or
                                                       "code" or "blockquote" or "menu" or "dialog" or
                                                       "document" ||
                                               css.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                                                   .Any(c => c is "code-block" or "tool-output" or "codeblock");

    // A collapsed prompt's text can extend far outside the painted bubble. Use the
    // sibling of its speaker marker for scrolling, while retaining text for identity.
    private sealed class CaptureState
    {
        public IUIAutomationElement? UserParent;
        public bool ReadingPrompt => UserParent != null;
        public readonly OrdinaryLayout Ordinary = new();
        public IUIAutomationElement? Container;

        public void Observe(IUIAutomationElement? turn, IUIAutomationElement? container)
        {
            if (turn == null || container == null ||
                !(turn.CachedClassName ?? "").Contains("relative flex flex-col gap-1.5", StringComparison.Ordinal))
                return;
            if (Container == null)
            {
                Container = container;
                var area = container.CachedBoundingRectangle;
                Ordinary.Container = new(area.top, area.bottom);
                var children = container.GetCachedChildren();
                if (children?.Length > 0 && children.GetElement(0) is {} first &&
                    first.CachedControlType == 50038 && (first.CachedClassName ?? "").Contains("justify-center"))
                {
                    var r = first.CachedBoundingRectangle;
                    Ordinary.StartSeparator = new(r.top, r.bottom);
                }
            }
            if (!ReferenceEquals(container, Container))
                Ordinary.Ambiguous = true;
            var rect = turn.CachedBoundingRectangle;
            Ordinary.Turns.Add(new(rect.top, rect.bottom));
        }
    }

    private void Collect(IUIAutomationElement element, List<IUIAutomationElement> elements,
                         ImmutableArray<Part>.Builder parts, CaptureState state, IUIAutomationElement? parent = null,
                         IUIAutomationElement? bubble = null, IUIAutomationElement? grandparent = null)
    {
        string role = element.CachedAriaRole ?? "";
        if (NonBody(role, element.CachedClassName ?? ""))
            return;
        var bounds = element.CachedBoundingRectangle;
        int width = bounds.right - bounds.left, height = bounds.bottom - bounds.top;
        int level = element.GetCachedPropertyValue(Heading) is int h ? h - HeadingNone : 0;
        var name = element.CachedName ?? "";
        if (level is >= 1 and <= 9)
        {
            if (width <= tiny && Speaker(name) is PartKind speaker)
            {
                state.UserParent = speaker == PartKind.User ? parent : null;
                if (speaker == PartKind.User)
                    state.Observe(parent, grandparent);
                var runtime = element.GetCachedPropertyValue(RuntimeId) as int[];
                parts.Add(new Part(speaker, -1, Instance: runtime?.Length > 0 ? string.Join(".", runtime) : null));
            }
            else if (width > tiny && height > tiny && !string.IsNullOrWhiteSpace(name))
            {
                parts.Add(new Part(PartKind.Heading, elements.Count, name, level));
                elements.Add(element);
            }
            return; // Exclude the heading's duplicate text child and the hidden speaker label.
        }
        if (element.CachedControlType == Text && role == "description" && width > tiny && height > 0 &&
            !string.IsNullOrWhiteSpace(name))
        {
            // Only prompt text and heading labels leave the reader.
            parts.Add(new Part(PartKind.Text, elements.Count, state.ReadingPrompt ? name : ""));
            var anchor = element;
            if (state.ReadingPrompt && bubble != null)
            {
                var box = bubble.CachedBoundingRectangle;
                if (bounds.top < box.top - tiny || bounds.bottom > box.bottom + tiny)
                    anchor = bubble;
            }
            elements.Add(anchor);
            return;
        }
        if (state.ReadingPrompt && ReferenceEquals(parent, state.UserParent) && element.CachedControlType == Group &&
            width > tiny && height > tiny)
            bubble = element;
        var children = element.GetCachedChildren();
        if (children != null)
            for (int i = 0; i < children.Length; i++)
                Collect(children.GetElement(i), elements, parts, state, element, bubble, parent);
    }

    private bool SameRegion(IUIAutomationElement next)
    {
        try
        {
            return region != null && automation.CompareElements(region, next) != 0;
        }
        catch (COMException)
        {
            return false;
        }
    }

    public Frame Capture()
    {
        ordinaryTitle = null;
        tiny = Math.Max(3, (int)Math.Ceiling(3 * GetDpiForWindow(hwnd) / 96.0));
        var host = automation.ElementFromHandle(hwnd);
        var condition = automation.CreateAndCondition(automation.CreatePropertyCondition(Type, Group),
                                                      automation.CreatePropertyCondition(Role, "region"));
        var regions = host.FindAllBuildCache(TreeScope.TreeScope_Descendants, condition, cache);
        IUIAutomationElement? match = null;
        OrdinaryLayout? ordinary = null;
        ImmutableArray<Part> content = default;
        for (int i = 0; i < regions.Length; i++)
        {
            var candidate = regions.GetElement(i);
            var rect = candidate.CachedBoundingRectangle;
            if (rect.bottom - rect.top < 100 || rect.right - rect.left < 100)
                continue;
            var local = new List<IUIAutomationElement>();
            var parts = ImmutableArray.CreateBuilder<Part>();
            var state = new CaptureState();
            Collect(candidate, local, parts, state);
            if (!parts.Any(p => p.Kind == PartKind.User))
                continue;
            if (match != null)
                throw new InvalidOperationException("Ambiguous conversation region");
            match = candidate;
            ordinary = state.Ordinary;
            content = parts.ToImmutable();
            slots = local;
        }
        if (match == null)
            throw new InvalidOperationException("Conversation not ready");
        var title = history == null && ordinaryHistory == null ? null : host.FindFirst(TreeScope.TreeScope_Descendants,
            automation.CreatePropertyCondition(Role, "document"))?.CurrentName;
        if (!SameRegion(match) || title != documentTitle)
        {
            session = Guid.NewGuid();
            lastSaved = default;
        }
        documentTitle = title;
        region = match;
        var scroll = match.GetCurrentPattern(ScrollPattern) as IUIAutomationScrollPattern;
        double? percent = scroll?.CurrentVerticalScrollPercent;
        if (trace)
            Console.WriteLine(
                $"frame={sequence+1} pct={percent:F2} view={scroll?.CurrentVerticalViewSize:F2} slots={slots.Count}");
        bool fits = scroll != null && scroll.CurrentVerticallyScrollable == 0;
        var frame = new Frame(session, ++sequence, fits || percent is >= 0 and < 0.01, fits || percent >= 99.99,
                              content, percent);
        Layout = Measure(host, match.CachedBoundingRectangle, frame);
        if (!string.IsNullOrWhiteSpace(title))
        {
            if (history != null)
                frame = history.Enrich(frame, title, nativeCount);
            if (!frame.HasLocalHistory && ordinary is { Ambiguous: false } && ordinary.Turns.Count == Layout.LoadedCount)
            {
                ordinaryTitle = title;
                if (ordinary.CoversAll(Layout.LoadedCount, nativeCount, GetDpiForWindow(hwnd) / 96.0))
                    frame = frame with { AtStart = true, AtEnd = true };
                else if (ordinaryHistory != null)
                    frame = ordinaryHistory.Enrich(frame, title, nativeCount);
            }
            if (trace)
                Console.WriteLine($"native={nativeCount} localHistory={frame.HasLocalHistory} loaded={Layout.LoadedCount} ordinary={ordinaryTitle != null}");
        }
        if (restoreForTest && sequence == 1 && percent is >= 0)
            restore = (frame, percent.Value);
        if (restore is {} saved && saved.Frame.Session == session)
            restore = (frame, saved.Percent);
        return frame;
    }

    // Only keep directories assembled across multiple user-loaded ranges.
    // A fully mounted chat can always be read directly from the current window.
    void IDirectoryObserver.Observe(Frame frame, DirectoryView view)
    {
        if (view.Questions == lastSaved)
            return;
        lastSaved = default;
        if (ordinaryTitle != null && ordinaryHistory != null && view.Complete && !view.HasLocalHistory &&
            Layout != null && view.Questions.Length > Layout.LoadedCount &&
            ordinaryHistory.TryRemember(view, frame, ordinaryTitle, nativeCount))
            lastSaved = view.Questions;
    }

    private ConversationLayout Measure(IUIAutomationElement host, tagRECT viewport, Frame frame)
    {
        int left = viewport.right, active = 0, count = 0;
        var promptTops = ImmutableArray.CreateBuilder<int>();
        bool prompt = false;
        int focusLine = viewport.top + (viewport.bottom - viewport.top) / 4;
        foreach (var part in frame.Parts)
        {
            if (part.Kind == PartKind.User)
            {
                count++;
                prompt = true;
                promptTops.Add(int.MinValue);
            }
            if (part.Kind == PartKind.Assistant)
                prompt = false;
            if (part.Slot < 0)
                continue;
            var r = slots[part.Slot].CachedBoundingRectangle;
            if (prompt && promptTops[count - 1] == int.MinValue)
                promptTops[count - 1] = r.top - viewport.top;
            if (r.top <= focusLine && count > 0)
                active = count - 1;
            if (!prompt && r.right > r.left && r.left >= viewport.left)
                left = Math.Min(left, r.left);
        }
        // The built-in timeline is a sibling of the conversation, not a message child.
        NavigationStrip? strip = null;
        nativeCount = null;
        timeline = null;
        var navs =
            host.FindAll(TreeScope.TreeScope_Descendants, automation.CreatePropertyCondition(Role, "navigation"));
        double dpi = GetDpiForWindow(hwnd) / 96.0;
        for (int i = 0; i < navs.Length; i++)
        {
            var nav = navs.GetElement(i);
            var rect = nav.CurrentBoundingRectangle;
            if (rect.left >= viewport.left && rect.left - viewport.left < 180 * dpi && rect.right > rect.left &&
                rect.right - rect.left < 90 * dpi && rect.bottom > viewport.top && rect.top < viewport.bottom &&
                rect.bottom - rect.top > 20 * dpi)
            {
                strip = new(rect.left, rect.top, rect.right, rect.bottom);
                if (history != null)
                {
                    var buttons = nav.FindAllBuildCache(TreeScope.TreeScope_Descendants,
                        automation.CreatePropertyCondition(Type, 50000), buttonCache);
                    if (buttons.Length > 0)
                    {
                        nativeCount = buttons.Length;
                        timeline = buttons;
                        strip = ReadButtons(buttons, rect, strip);
                    }
                }
                break;
            }
        }
        return new(frame.Session, frame.Sequence, viewport.left, viewport.top, viewport.right, viewport.bottom,
                   left == viewport.right ? viewport.left : left, active, count, strip, frame.ScrollPercent)
                   { PromptTops = promptTops.ToImmutable() };
    }

    private static bool NumberMatches(string? label, int ordinal)
    {
        var digits = System.Text.RegularExpressions.Regex.Matches(label ?? "", "[0-9]+");
        return digits.Count == 1 && int.TryParse(digits[0].Value, out int n) && n == ordinal;
    }

    private static NavigationStrip ReadButtons(IUIAutomationElementArray buttons, tagRECT strip, NavigationStrip nav)
    {
        var result = ImmutableArray.CreateBuilder<NavigationButton>(buttons.Length);
        var current = ImmutableArray.CreateBuilder<int>();
        for (int i = 0; i < result.Capacity; i++)
        {
            var button = buttons.GetElement(i);
            var r = button.CachedBoundingRectangle;
            if (!NumberMatches(button.CachedName, i + 1) || r.right <= r.left || r.bottom <= r.top ||
                r.left < strip.left - 1 || r.right > strip.right + 1 || r.top < strip.top - 1 ||
                r.bottom > strip.bottom + 1 || (i > 0 && r.top < result[i - 1].Bottom - 1))
                return nav;
            if (button.GetCachedPropertyValue(AriaProperties) is string properties &&
                properties.Split(';', StringSplitOptions.TrimEntries).Contains("current=true", StringComparer.OrdinalIgnoreCase))
                current.Add(i);
            result.Add(new(r.left, r.top, r.right, r.bottom));
        }
        return nav with { Buttons = result.MoveToImmutable(), Current = current.ToImmutable() };
    }

    public bool IsCurrent(Frame frame)
    {
        if (frame.Session != session || frame.Sequence != sequence || region == null || GetForegroundWindow() != hwnd ||
            IsIconic(hwnd))
            return false;
        try
        {
            return region.CurrentControlType == Group && region.CurrentAriaRole == "region";
        }
        catch (COMException)
        {
            return false;
        }
    }

    public Alignment Inspect(Frame frame, int slot)
    {
        if (!IsCurrent(frame) || slot < 0 || slot >= slots.Count)
            return Alignment.Missing;
        var element = slots[slot];
        var r = element.CurrentBoundingRectangle;
        var viewport = region!.CurrentBoundingRectangle;
        if (trace)
            Console.WriteLine(
                $"inspect slot={slot} bounds={r.left},{r.top},{r.right},{r.bottom} viewport={viewport.top}..{viewport.bottom}");
        if (r.top < viewport.top || r.top >= viewport.bottom || r.bottom <= r.top || r.right <= r.left)
            return Alignment.Hidden;
        int width = r.right - r.left;
        int inset = element.CachedControlType == Group ? 24 : 10;
        foreach (int offset in new[] { Math.Min(inset, width / 2), width / 2, width * 3 / 4 })
        {
            var point = new tagPOINT { x = r.left + offset, y = r.top + Math.Min(inset, (r.bottom - r.top) / 2) };
            if (point.y >= viewport.bottom || point.x < viewport.left || point.x >= viewport.right)
                continue;
            var hit = automation.ElementFromPoint(point);
            if (trace)
                Console.WriteLine($"point={point.x},{point.y} type={hit?.CurrentControlType}");
            for (int i = 0; i < 8 && hit != null; i++)
            {
                if (automation.CompareElements(hit, element) != 0)
                    return Alignment.Visible;
                hit = automation.RawViewWalker.GetParentElement(hit);
            }
        }
        return Alignment.Hidden;
    }

    public bool Move(Frame frame, ActionKind action, int slot)
    {
        if (!IsCurrent(frame))
            return false;
        if (action == ActionKind.Reveal)
        {
            var item = slots[slot].GetCurrentPattern(ScrollItemPattern) as IUIAutomationScrollItemPattern;
            if (item == null || !IsCurrent(frame))
                return false;
            item.ScrollIntoView();
            return true;
        }
        var scroll = region!.GetCurrentPattern(ScrollPattern) as IUIAutomationScrollPattern;
        if (scroll == null)
            return false;
        double v = scroll.CurrentVerticalViewSize, pct = scroll.CurrentVerticalScrollPercent;
        if (v is <= 0 or >= 100 || pct < 0)
            return false;
        double delta = (action == ActionKind.Earlier ? -85 : 85) * v / (100 - v);
        if (action == ActionKind.Center)
        {
            var r = region.CurrentBoundingRectangle;
            double height = r.bottom - r.top;
            if (height <= 0)
                return false;
            delta = ((slots[slot].CurrentBoundingRectangle.top - r.top) / height - 0.35) * 100 * v / (100 - v);
        }
        if (!IsCurrent(frame))
            return false;
        scroll.SetScrollPercent(-1, Math.Clamp(pct + delta, 0, 100));
        return true;
    }

    // Only invoked by an explicit jump, never by Capture or a background refresh.
    public bool SelectQuestion(Frame frame, int index)
    {
        if (!frame.HasLocalHistory || timeline == null || frame.IndexedCount != timeline.Length || !IsCurrent(frame) ||
            index < 0 || index >= timeline.Length)
            return false;
        var button = timeline.GetElement(index);
        if (!NumberMatches(button.CurrentName, index + 1) ||
            button.GetCurrentPattern(10000) is not IUIAutomationInvokePattern invoke || !IsCurrent(frame))
            return false;
        invoke.Invoke();
        return true;
    }

    public void Dispose()
    {
        if (restore is {} saved && IsCurrent(saved.Frame))
        {
            try
            {
                var pattern = (IUIAutomationScrollPattern)region!.GetCurrentPattern(ScrollPattern);
                for (int i = 0; i < 3 && IsCurrent(saved.Frame) &&
                                Math.Abs(pattern.CurrentVerticalScrollPercent - saved.Percent) > 0.05;
                     i++)
                {
                    pattern.SetScrollPercent(-1, saved.Percent);
                    Thread.Sleep(220);
                }
                Console.Error.WriteLine($"restore={saved.Percent:F2}->{pattern.CurrentVerticalScrollPercent:F2}");
            }
            catch (COMException)
            {
                Console.Error.WriteLine("restore unavailable");
            }
        }
        region = null;
        slots.Clear();
    }
}
