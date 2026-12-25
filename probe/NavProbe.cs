using System;
using System.Linq;
using System.Diagnostics;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using UIAutomationClient;

class NavProbe
{
    [DllImport("user32.dll")]
    static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")]
    static extern uint GetDpiForWindow(IntPtr h);
    [DllImport("user32.dll")]
    static extern bool SetProcessDpiAwarenessContext(IntPtr v);
    [DllImport("user32.dll")]
    static extern bool IsIconic(IntPtr h);
    delegate bool EnumProc(IntPtr win, IntPtr l);
    [DllImport("user32.dll")]
    static extern bool EnumWindows(EnumProc cb, IntPtr l);
    [DllImport("user32.dll")]
    static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")]
    static extern uint GetWindowThreadProcessId(IntPtr h, out int pid);
    [DllImport("user32.dll")]
    static extern int GetClassName(IntPtr h, System.Text.StringBuilder b, int c);
    [DllImport("user32.dll")]
    static extern bool GetWindowRect(IntPtr h, out tagRECT rect);
    [DllImport("user32.dll")]
    static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")]
    static extern bool SetForegroundWindow(IntPtr h);
    static IUIAutomation u;
    static IntPtr hwnd;
    static List<Node> tree = new List<Node>();
    static int[] props = { 30001, 30003, 30005, 30011, 30012, 30022, 30024, 30034, 30035, 30040, 30101, 30109, 30173 };
    class Node
    {
        public IUIAutomationElement E;
        public int i, depth, h, kind;
        public tagRECT r;
        public string role, name, cls, id;
        public Node parent;
        public bool Has(int p)
        {
            return Equals(E.GetCachedPropertyValue(p), true);
        }
        public bool Inside(Node n)
        {
            for (Node z = this; z != null; z = z.parent)
                if (z == n)
                    return true;
            return false;
        }
        public string Mark()
        {
            // Public section labels from the controlled Codex test. No user text is logged.
            if (h > 0)
            {
                if (name == "三、四种技术方案")
                    return "K7";
                if (name == "一、技术选型")
                    return "K1";
                if (name == "二、软件架构")
                    return "K2";
                if (name == "三、实施计划")
                    return "K3";
                if (name == "四、主要技术风险")
                    return "K4";
                if (name.StartsWith("一、Codex 插件能否实现", StringComparison.Ordinal))
                    return "K5";
                if (name.StartsWith("下一步：技术方案设计", StringComparison.Ordinal))
                    return "K17";
            }
            return "";
        }
        public string Line()
        {
            return String.Format(
                "{0} p{1} d{2} {3} {4} h{5} {6}{7}{8}{9} ({10},{11},{12},{13}) n{14} c{15} id{16} {17}", i,
                parent == null ? -1 : parent.i, depth, kind - 50000, role, h, Has(30034) ? "S" : "-",
                Has(30035) ? "I" : "-", Has(30040) ? "T" : "-", Has(30109) ? "V" : "-", r.left, r.top, r.right,
                r.bottom, name.Length, cls.Length, id.Length, Mark());
        }
    }
    static void Walk(IUIAutomationElement e, Node p)
    {
        var n = new Node { E = e,
                           parent = p,
                           i = tree.Count,
                           depth = p == null ? 0 : p.depth + 1,
                           kind = e.CachedControlType,
                           r = e.CachedBoundingRectangle,
                           name = e.CachedName ?? "",
                           cls = e.CachedClassName ?? "",
                           id = e.CachedAutomationId ?? "",
                           role = (e.GetCachedPropertyValue(30101) as string) ?? "" };
        object hv = e.GetCachedPropertyValue(30173);
        if (hv is int && (int)hv > 80050)
            n.h = (int)hv - 80050;
        tree.Add(n);
        var a = e.GetCachedChildren();
        if (a != null)
            for (int i = 0; i < a.Length; i++)
                Walk(a.GetElement(i), n);
    }
    static void Scan()
    {
        var sw = Stopwatch.StartNew();
        tree.Clear();
        var c = u.CreateCacheRequest();
        c.TreeScope = TreeScope.TreeScope_Subtree;
        c.TreeFilter = u.RawViewCondition;
        foreach (int id in props)
            c.AddProperty(id);
        var e = u.ElementFromHandleBuildCache(hwnd, c);
        Walk(e, null);
        Console.WriteLine("nodes={0} ms={1} dpi={2} foreground={3} minimized={4} heading={5} scroll={6} " +
                          "scrollItem={7} text={8} virtual={9}",
                          tree.Count, sw.ElapsedMilliseconds, GetDpiForWindow(hwnd), hwnd == GetForegroundWindow(),
                          IsIconic(hwnd), tree.Count(n => n.h > 0), tree.Count(n => n.Has(30034)),
                          tree.Count(n => n.Has(30035)), tree.Count(n => n.Has(30040)), tree.Count(n => n.Has(30109)));
    }
    static bool User(Node n)
    {
        return n.name == "You said:" || n.name == "你说：" || n.name == "你说:";
    }
    static bool Agent(Node n)
    {
        return n.name == "ChatGPT said:" || n.name == "ChatGPT 说：" || n.name == "ChatGPT 说:";
    }
    static bool Boundary(Node n)
    {
        return n != null && n.h > 0 && n.r.right - n.r.left <= 3 && (User(n) || Agent(n));
    }
    static Node Container()
    {
        var groups = tree.Where(n => n.Has(30034) && n.r.bottom - n.r.top >= 150 && n.role == "region" &&
                                     tree.Any(t => Boundary(t) && t.Inside(n)))
                         .ToArray();
        return groups.Length == 1 ? groups[0] : null;
    }
    static List<Node> Local(Node area)
    {
        return tree.Where(x => x.Inside(area)).ToList();
    }
    static bool RealHeading(Node x)
    {
        return x.h > 0 && x.r.right - x.r.left > 3 && x.r.bottom - x.r.top > 3;
    }
    static IUIAutomationScrollPattern Scroll(Node n)
    {
        return (IUIAutomationScrollPattern)n.E.GetCurrentPattern(10004);
    }
    static void Summary(Node area)
    {
        if (area == null)
        {
            Console.WriteLine("no unique region; hidden markers={0}", tree.Count(Boundary));
            foreach (var n in tree.Where(x => x.h > 0 || x.Has(30034) && x.r.bottom - x.r.top >= 150).Take(40))
                Console.WriteLine(n.Line());
            return;
        }
        var loc = Local(area);
        var p = Scroll(area);
        Console.WriteLine("region={0} pct={1:F2} view={2:F2} users={3} replies={4} labels={5} otherTiny={6} " +
                          "duplicateHeadingGroups={7}",
                          area.Line(), p.CurrentVerticalScrollPercent, p.CurrentVerticalViewSize,
                          loc.Count(x => Boundary(x) && User(x)), loc.Count(x => Boundary(x) && Agent(x)),
                          loc.Count(RealHeading), loc.Count(x => x.h > 0 && !Boundary(x) && !RealHeading(x)),
                          loc.Where(RealHeading).GroupBy(x => x.name).Count(g => g.Count() > 1));
        Console.WriteLine(String.Join(
            " ", loc.Where(x => Boundary(x) || RealHeading(x))
                     .Select(x => (Boundary(x) ? (User(x) ? "U" : "A") : ("h" + x.h + x.Mark())) + "@" + x.r.top)));
    }
    static bool Same(IUIAutomationElement old)
    {
        if (GetForegroundWindow() != hwnd || IsIconic(hwnd))
            return false;
        var current = Container();
        if (current == null)
            return false;
        try
        {
            // A snapshot alone cannot prove that the original region still exists.
            if (old.CurrentControlType != 50026)
                return false;
            return u.CompareElements(old, current.E) != 0;
        }
        catch (COMException)
        {
            return false;
        }
    }
    static bool Hit(Node target, Node area)
    {
        var r = target.r;
        if (r.top < area.r.top || r.bottom > area.r.bottom || r.bottom <= r.top)
            return false;
        // A wrapped paragraph can have blank space on its final line.
        int w = r.right - r.left;
        foreach (int dx in new[] { Math.Min(6, w / 2), w / 2, w * 3 / 4 })
        {
            var point = new tagPOINT { x = r.left + dx, y = r.top + Math.Min(10, (r.bottom - r.top) / 2) };
            var hit = u.ElementFromPoint(point);
            for (int i = 0; i < 8 && hit != null; i++)
            {
                if (u.CompareElements(hit, target.E) != 0)
                    return true;
                hit = u.RawViewWalker.GetParentElement(hit);
            }
        }
        return false;
    }
    // Match all user-message fragments, then the local heading and occurrence.
    // A second matching turn is unsafe even if a global text match is unique.
    class Turn
    {
        public List<Node> prompt = new List<Node>(), labels = new List<Node>();
        public Node Target(int index)
        {
            return index < 0 ? prompt.FirstOrDefault() : labels.ElementAtOrDefault(index);
        }
        public bool Matches(Turn b)
        {
            return prompt.Count > 0 && prompt.Select(x => x.name).SequenceEqual(b.prompt.Select(x => x.name));
        }
    }
    static List<Turn> Turns(List<Node> nodes)
    {
        var result = new List<Turn>();
        Turn t = null;
        bool inAnswer = false;
        foreach (var n in nodes)
        {
            if (Boundary(n))
            {
                inAnswer = Agent(n);
                if (!inAnswer)
                {
                    t = new Turn();
                    result.Add(t);
                }
                continue;
            }
            if (t == null)
                continue;
            if (inAnswer)
            {
                if (RealHeading(n))
                    t.labels.Add(n);
            }
            else if (n.kind == 50020 && n.role == "description" && n.name.Length > 0 && !Boundary(n.parent) &&
                     n.r.right - n.r.left > 5)
                t.prompt.Add(n);
        }
        return result;
    }
    static Node Resolve(List<Turn> turns, Turn old, int index)
    {
        var candidates = turns.Where(t => t.Matches(old)).ToList();
        if (candidates.Count != 1)
            return null;
        Node node = candidates[0].Target(index), prior = old.Target(index);
        return node != null && prior != null && node.name == prior.name && node.h == prior.h ? node : null;
    }
    static bool Jump(Node area, Turn old, int index)
    {
        var n = Resolve(Turns(Local(Container())), old, index);
        if (n == null || !Same(area.E))
        {
            Console.WriteLine("unresolved before action");
            return false;
        }
        int before = n.r.top;
        var watch = Stopwatch.StartNew();
        if (!Hit(n, Container()))
        {
            var action = (IUIAutomationScrollItemPattern)n.E.GetCurrentPattern(10017);
            if (!Same(area.E))
                return false;
            action.ScrollIntoView();
            System.Threading.Thread.Sleep(420);
            Scan();
        }
        if (!Same(area.E))
            return false;
        var target = Resolve(Turns(Local(Container())), old, index);
        if (target == null)
        {
            Console.WriteLine("lost anchor");
            return false;
        }
        bool seen = Hit(target, Container());
        if (!seen)
        {
            var r = Container().r;
            var p = Scroll(area);
            double pct = p.CurrentVerticalScrollPercent, v = p.CurrentVerticalViewSize;
            double pixels = (r.bottom - r.top) * (100.0 / v - 1.0);
            if (pixels > 0 && Same(area.E))
            {
                double correction = (target.r.top - r.top - 0.35 * (r.bottom - r.top)) * 100.0 / pixels;
                Console.WriteLine("adjust y={0} delta={1:F2}%", target.r.top, correction);
                p.SetScrollPercent(-1, Math.Max(0, Math.Min(100, pct + correction)));
                System.Threading.Thread.Sleep(420);
                Scan();
                if (!Same(area.E))
                    return false;
                target = Resolve(Turns(Local(Container())), old, index);
                seen = target != null && Hit(target, Container());
            }
        }
        Console.WriteLine("check={0} key={1} startY={2} endY={3} hit={4} elapsedWithWaitMs={5} sameTextCount={6}",
                          index < 0 ? "prompt" : "heading", n.Mark(), before, target == null ? -1 : target.r.top, seen,
                          watch.ElapsedMilliseconds,
                          Local(Container()).Count(y => y.name == n.name && y.role == n.role));
        return seen;
    }
    static int Test(Node area, string mode)
    {
        if (area == null || !Same(area.E))
            return 3;
        var loc = Local(area);
        var p = Scroll(area);
        var original = p.CurrentVerticalScrollPercent;
        if (original < 0 || p.CurrentVerticalViewSize >= 100)
            return 4;
        bool codex = mode == "codex";
        if (codex && !loc.Any(x => x.Mark() == "K17" || x.Mark() == "K1"))
            return 5;
        var turns = Turns(loc);
        var selected =
            turns.FirstOrDefault(t => t.prompt.Count > 0 && t.labels.Count > 0 && turns.Count(a => a.Matches(t)) == 1);
        if (selected == null)
            return 6;
        int index = selected.labels.FindIndex(n => loc.Any(x => x != n && RealHeading(x) && x.name == n.name));
        if (index < 0 && selected.labels.Select(x => x.h).Distinct().Count() >= 3)
            index = selected.labels.FindIndex(x => x.h == 3);
        if (index < 0)
            index = selected.labels.Count - 1;
        bool ok = false;
        try
        {
            bool a = Jump(area, selected, -1);
            if (!Same(area.E))
                return 7;
            bool b = Jump(area, selected, index);
            if (original < 1 && Same(area.E))
                a = Jump(area, selected, -1);
            ok = a && b;
            if (!Same(area.E))
                return 8;
            Summary(Container());
            if (turns.Count > 1 && original > 95)
            {
                var prev = Turns(Local(Container()));
                var start = Stopwatch.StartNew();
                for (int j = 0; j < 6 && start.ElapsedMilliseconds < 5500; j++)
                {
                    if (!Same(area.E))
                        return 9;
                    p.SetScrollPercent(-1, 0);
                    System.Threading.Thread.Sleep(550);
                    Scan();
                    if (!Same(area.E))
                        return 9;
                    var next = Turns(Local(Container()));
                    int overlap = prev.Count(t => next.Any(a2 => a2.Matches(t)));
                    Console.WriteLine("history step={0} common={1} new={2} firstAnswerHeading={3}", j + 1, overlap,
                                      next.Count(t => !prev.Any(a2 => a2.Matches(t))),
                                      Local(Container()).Any(x => x.Mark() == "K5"));
                    Summary(Container());
                    if (p.CurrentVerticalScrollPercent <= 0.01 || next.Count == overlap)
                        break;
                    prev = next;
                }
                if (codex)
                {
                    var head = Turns(Local(Container())).FirstOrDefault(t => t.labels.Any(x => x.Mark() == "K5"));
                    if (head != null && head.labels.Any(x => x.Mark() == "K7"))
                    {
                        bool question = Jump(area, head, -1);
                        if (!Same(area.E))
                            return 9;
                        bool label = Jump(area, head, head.labels.FindIndex(x => x.Mark() == "K7"));
                        Console.WriteLine("first-turn prompt={0} heading={1}", question, label);
                    }
                }
            }
        }
        finally
        {
            if (Same(area.E))
            {
                for (int i = 0; i < 4 && Same(area.E); i++)
                {
                    p.SetScrollPercent(-1, original);
                    System.Threading.Thread.Sleep(520);
                    Scan();
                    if (!Same(area.E) || Math.Abs(p.CurrentVerticalScrollPercent - original) < 0.05)
                        break;
                }
                if (Same(area.E))
                    Console.WriteLine("restore={0:F2}->{1:F2}", original, p.CurrentVerticalScrollPercent);
            }
        }
        return ok ? 0 : 10;
    }
    // Compare overlapping snapshots; do not infer global turn numbers.
    static int History(Node area)
    {
        if (area == null || !Same(area.E))
            return 3;
        var pattern = Scroll(area);
        var home = pattern.CurrentVerticalScrollPercent;
        if (home < 99.95)
            return 4;
        var prev = Turns(Local(area));
        if (prev.Count == 0)
            return 6;
        var observed = new List<Turn>(prev);
        int gaps = 0;
        var sw = Stopwatch.StartNew();
        try
        {
            for (int step = 1; step <= 32 && sw.ElapsedMilliseconds < 21000; step++)
            {
                var view = pattern.CurrentVerticalViewSize;
                var percent = pattern.CurrentVerticalScrollPercent;
                if (percent < 0.01)
                    break;
                if (view <= 0 || view >= 100 || !Same(area.E))
                    return 7;
                double dest = Math.Max(0, percent - 85 * view / (100 - view));
                pattern.SetScrollPercent(-1, dest);
                System.Threading.Thread.Sleep(400);
                Scan();
                if (!Same(area.E))
                    return 8;
                var current = Turns(Local(Container()));
                int overlap = current.Count(t => prev.Any(other => other.Matches(t)));
                if (overlap == 0)
                    gaps++;
                foreach (var t in current)
                    if (!observed.Any(prior => prior.Matches(t)))
                        observed.Add(t);
                Console.WriteLine("step={0} pct={1:F2} users={2} overlap={3} distinctPrompts={4}", step,
                                  pattern.CurrentVerticalScrollPercent, current.Count, overlap, observed.Count);
                prev = current;
                if (gaps > 0)
                    break;
            }
            if (!Same(area.E))
                return 9;
            Console.WriteLine("sweep gaps={0} atTop={1} uniquePrompts={2} controlledFirstHeading={3}", gaps,
                              pattern.CurrentVerticalScrollPercent < 0.01, observed.Count,
                              Local(Container()).Any(n => n.Mark() == "K5"));
            return gaps == 0 && pattern.CurrentVerticalScrollPercent < 0.01 ? 0 : 13;
        }
        finally
        {
            for (int j = 0; j < 4 && Same(area.E); j++)
            {
                pattern.SetScrollPercent(-1, home);
                System.Threading.Thread.Sleep(550);
                Scan();
                if (!Same(area.E) || Math.Abs(pattern.CurrentVerticalScrollPercent - home) < 0.05)
                    break;
            }
            if (Same(area.E))
                Console.WriteLine("restore={0:F2}->{1:F2}", home, pattern.CurrentVerticalScrollPercent);
        }
    }
    // No browser or host UI required for this in-memory test.
    static int SelfTest()
    {
        Func<string, int, Node> node = (name, h) =>
            new Node { name = name, h = h, kind = 50020, role = h == 0 ? "description" : "heading",
                       r = new tagRECT { right = 80, bottom = 20 } };
        Func<string, Node> marker = name =>
        {
            var n = node(name, 4);
            n.r.right = 1;
            return n;
        };
        var example = new List<Node> { marker("You said:"),
                                       node("common", 0),
                                       node("A", 0),
                                       marker("ChatGPT said:"),
                                       node("Analysis", 2),
                                       node("Details", 3),
                                       node("Notes", 4),
                                       marker("You said:"),
                                       node("common", 0),
                                       node("B", 0),
                                       marker("ChatGPT said:"),
                                       node("Analysis", 2),
                                       node("**literal**", 0),
                                       node("# code", 0),
                                       node("Analysis", 2),
                                       marker("You said:"),
                                       node("C", 0),
                                       marker("ChatGPT said:"),
                                       node("plain", 0) };
        var turns = Turns(example);
        if (turns.Count != 3 || turns[2].labels.Count != 0 || turns[1].labels.Count != 2 || turns[0].labels.Count != 3)
            return 20;
        if (Resolve(turns, turns[1], 0) != example[11] || Resolve(turns, turns[1], 1) != example[14])
            return 21;
        if (Resolve(turns, turns[2], -1) != example[16])
            return 22;
        var retry = Turns(example);
        retry.Add(turns[1]);
        if (Resolve(retry, turns[1], 0) != null)
            return 23;
        Console.WriteLine("PASS simulated: 3 levels, literal code, no heading, repeated prompt prefix, duplicate " +
                          "headings across/within turns, ambiguous turn rejected");
        return 0;
    }
    static int Watch(Node area)
    {
        if (area == null || !Same(area.E))
            return 3;
        var prev = Turns(Local(area));
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 24000)
        {
            System.Threading.Thread.Sleep(550);
            Scan();
            var now = Container();
            if (now == null)
                continue;
            int common = Turns(Local(now)).Count(t => prev.Any(x => x.Matches(t)));
            var same = Same(area.E);
            if (common == 0 || !same)
            {
                Console.WriteLine("watch: priorRegionValid={0} overlappingPrompts={1} foreground={2} elapsedMs={3} " +
                                  "scrollIssued=False",
                                  same, common, GetForegroundWindow() == hwnd, sw.ElapsedMilliseconds);
                Summary(now);
                return !same && common == 0 ? 0 : 11;
            }
        }
        Console.WriteLine("watch: no change");
        return 12;
    }
    [MTAThread]
    static int Main(string[] args)
    {
        try
        {
            if (args.Length == 1 && args[0] == "selftest")
                return SelfTest();
            SetProcessDpiAwarenessContext(new IntPtr(-4));
            var wins = Process.GetProcessesByName("ChatGPT").Where(x => x.MainWindowHandle != IntPtr.Zero).ToList();
            if (wins.Count != 1)
            {
                Console.WriteLine("Expected one ChatGPT host, found " + wins.Count);
                return 2;
            }
            hwnd = wins[0].MainWindowHandle;
            if (args.Contains("--show"))
            {
                if (IsIconic(hwnd))
                    ShowWindow(hwnd, 9);
                if (GetForegroundWindow() != hwnd)
                    SetForegroundWindow(hwnd);
                System.Threading.Thread.Sleep(900);
                args = args.Where(a => a != "--show").ToArray();
            }
            EnumWindows(delegate(IntPtr w, IntPtr l) {
                int pid;
                GetWindowThreadProcessId(w, out pid);
                if (IsWindowVisible(w) && pid == wins[0].Id)
                {
                    tagRECT r;
                    GetWindowRect(w, out r);
                    var b = new System.Text.StringBuilder(200);
                    GetClassName(w, b, 200);
                    Console.WriteLine("host={0} fg={1} class={2} rect={3},{4},{5},{6} main={7}", pid == wins[0].Id,
                                      w == GetForegroundWindow(), b, r.left, r.top, r.right, r.bottom, w == hwnd);
                }
                return true;
            }, IntPtr.Zero);
            u = (IUIAutomation) new CUIAutomation8Class();
            ((IUIAutomation2)u).TransactionTimeout = 5000;
            var win = u.ElementFromHandle(hwnd);
            {
                // Request only the host document on first use.
                var doc = win.FindFirst(TreeScope.TreeScope_Descendants, u.CreatePropertyCondition(30003, 50030));
                if (doc != null)
                    Console.WriteLine("framework={0} children={1}", doc.CurrentFrameworkId,
                                      doc.FindAll(TreeScope.TreeScope_Children, u.CreateTrueCondition()).Length);
            }
            Scan();
            for (int j = 0; j < 4 && tree.Count < 35; j++)
            {
                System.Threading.Thread.Sleep(700);
                Scan();
            }
            var area = Container();
            Summary(area);
            if (args.Length == 1 && args[0] == "history")
                return History(area);
            if (args.Length == 1 && args[0] == "watch")
                return Watch(area);
            if (args.Length == 1 && (args[0] == "codex" || args[0] == "ordinary" || args[0] == "exercise"))
                return Test(area, args[0]);
            return area != null ? 0 : 2;
        }
        catch (Exception e)
        {
            Console.WriteLine(e.GetType().Name + " 0x" + e.HResult.ToString("X8") + " " + e.StackTrace);
            return 1;
        }
    }
}