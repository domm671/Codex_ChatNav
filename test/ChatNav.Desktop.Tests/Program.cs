using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ChatNav.Core;
using ChatNav.Windows;
using ChatNav.Desktop;

internal static class Checks
{
    static void Require(bool condition, string name)
    {
        if (!condition)
            throw new InvalidOperationException(name);
        Console.WriteLine("PASS " + name);
    }
    static IEnumerable<Button> Buttons(DependencyObject parent)
    {
        if (parent is Button button)
            yield return button;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            foreach (var b in Buttons(VisualTreeHelper.GetChild(parent, i)))
                yield return b;
    }
    static void Click(DependencyObject root, string id)
    {
        var button = Buttons(root).Single(b => AutomationProperties.GetAutomationId(b) == id);
        if (!button.IsEnabled)
            throw new Exception("disabled " + id);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    static void LayoutTests()
    {
        var single = new OrdinaryLayout { Container = new(0, 2200) };
        single.Turns.Add(new(64, 900));
        Require(!single.NeedsReplica(1, null, 1, false, true) &&
                !single.NeedsReplica(1, null, 1, false, false) &&
                !single.NeedsReplica(1, null, 1, true, false),
                "single streaming answer without a start separator never requests a copy for trailing space");
        single.Container = new(-5000, 900);
        Require(single.NeedsReplica(1, null, 1, false, true) &&
                !single.NeedsReplica(1, null, 1, true, false),
                "a single mounted tail can still load earlier turns when a large prefix is missing");
        Require(!single.NeedsReplica(1, 1, 1, false, true) &&
                single.NeedsReplica(1, 5, 1, false, true), "official turn count disambiguates a single mounted row");
        single.Container = new(-160, 900);
        Require(!single.NeedsReplica(1, null, 2, false, true), "header allowance scales with DPI");
        var areaCheck = new OrdinaryLayout { Container = new(-9000, 1000), StartSeparator = new(-9000, -8948) };
        areaCheck.Turns.AddRange([new(-8948,-2000),new(-1968,1000)]);
        Require(areaCheck.CoversAll(2, null, 1), "offscreen continuous ordinary conversation");
        Require(!areaCheck.CoversAll(2, 3, 1) && !areaCheck.CoversAll(1, null, 1), "reject count mismatch");
        areaCheck.Container = new(-13000, 1000);
        Require(areaCheck.Boundaries(2, 1) is (false, true), "secondary window at tail");
        Require(!areaCheck.CoversAll(2, null, 1), "reject virtualized prefix");
        areaCheck.Container = new(-9000, 1700);
        Require(areaCheck.Boundaries(2, 1) is (true, false), "secondary window at head");
        Require(areaCheck.NeedsReplica(2, null, 1, true, false), "large virtualized suffix still requests history");
        Require(!areaCheck.CoversAll(2, null, 1), "reject virtualized suffix");
        areaCheck.Container = new(-9000, 1000);
        areaCheck.Turns[1] = new(-800,1000);
        Require(areaCheck.Boundaries(2, 1) == null, "secondary window refuses discontinuity");
        Require(!areaCheck.NeedsReplica(2, null, 1, false, false), "unstable layout does not launch a window");
        Require(!areaCheck.CoversAll(2, null, 1), "reject missing middle");
        areaCheck.Turns[1] = new(-1968,1000);
        areaCheck.StartSeparator = null;
        Require(!areaCheck.CoversAll(2, null, 1), "require explicit leading marker");
        var queue = new HistoryQueue();
        var store = queue.History;
        string notification = "";
        using var status = ChatNav.Desktop.Program.HistoryStatusItem(queue, text => notification = text);
        status.PerformClick();
        Require(status.Text == "查看普通对话目录数量" && notification == "内存中有 0 个普通对话目录。常驻读取器待命",
                "tray reads initial state directly");
        var page = new ChatNav.Core.Frame(Guid.NewGuid(), 1, false, true,
            [new(PartKind.User,-1), new(PartKind.Text,1,"tail")]);
        var request = new HistoryRequest(page, "test", null);
        queue.Observe(request);
        queue.Observe(request with { Frame = page with { Sequence = 2 } });
        Require(queue.Pending() == null, "no reader for an unknown window");
        var source = request with { Owner = (IntPtr)123 };
        var guard = new HistoryQueue();
        void ObserveTwice(string title, string instance)
        {
            var f = page with { Session = Guid.NewGuid(),
                Parts = page.Parts.SetItem(0, page.Parts[0] with { Instance = instance }) };
            guard.Observe(source with { Title = title, Frame = f });
            guard.Observe(source with { Title = title, Frame = f with { Sequence = 2 } });
        }
        ObserveTwice("New chat", "prompt");
        var firstTicket = guard.Pending()!.Value.Ticket;
        Require(guard.TryStart(firstTicket) && !guard.TryStart(firstTicket) &&
                guard.Pending()?.Ticket == firstTicket, "one launch per ticket without invalidating the active reader");
        guard.Observe(null);
        ObserveTwice("New chat", "rebuilt");
        Require(guard.Pending() == null, "focus loss and rebuilt controls cannot reopen a copy");
        ObserveTwice("Generated title", "prompt");
        Require(guard.Pending() == null, "automatic title change with the same prompt cannot reopen a copy");
        ObserveTwice("Another title", "another instance");
        Require(guard.Pending() == null, "simultaneous title and UIA replacement cannot immediately open another copy");
        guard.ResetVisit();
        ObserveTwice("New chat", "prompt");
        Require(guard.TryStart(guard.Pending()!.Value.Ticket), "explicit sidebar revisit allows another attempt");
        guard.Enabled = false;
        guard.Enabled = true;
        ObserveTwice("New chat", "prompt");
        Require(guard.TryStart(guard.Pending()!.Value.Ticket), "explicit auto-completion toggle resets the guard");
        queue.Observe(source);
        Require(queue.Pending() == null, "resident waits for a second frame");
        queue.Observe(source with { Frame = page with { Sequence = 2 } });
        status.PerformClick();
        Require(notification.Contains("等待补全历史") && queue.Pending() != null, "tray query leaves pending work intact");
        var pending = queue.Pending()!.Value;
        var replica = new ConversationIndex(Guid.NewGuid());
        var session = replica.Export().Session;
        replica.Apply(new(session, 1, true, true,
            [new(PartKind.User,-1), new(PartKind.Text,1,"first"), new(PartKind.Assistant,-1),
             new(PartKind.Heading,2,"# Literal **heading**",2), new(PartKind.User,-1), new(PartKind.Text,3,"tail")]));
        var directory = replica.Export();
        int publications = 0;
        queue.ReplicaCommitted += (owner, primary) =>
        {
            publications++;
            Require(owner == (IntPtr)124 && primary == page.Session, "completion identifies the primary window and session");
            var published = Task.Run(() => queue.Pending() == null && store.CountChats == 1);
            Require(published.Wait(TimeSpan.FromSeconds(2)) && published.Result,
                    "notification runs after publishing and releasing the queue lock");
        };
        bool RejectReplica(Guid ticket, DirectoryView view, string title = "test")
        {
            try { queue.CommitReplica(ticket, title, view); return false; }
            catch (InvalidDataException) { return true; }
        }
        Require(RejectReplica(pending.Ticket, directory with { EndKnown = false }) &&
                RejectReplica(pending.Ticket, directory with { Session = page.Session }) &&
                RejectReplica(pending.Ticket, directory, "wrong"), "reject wrong secondary identity or partial result");
        Require(RejectReplica(pending.Ticket, directory with { Questions = [directory.Questions[0]] }) &&
                store.CountChats == 0, "reject replica with wrong live anchors");
        queue.Observe(null);
        queue.Observe(source);
        queue.Observe(source with { Frame = page with { Sequence = 2 } });
        Require(RejectReplica(pending.Ticket, directory), "returning to A invalidates old replica");
        pending = queue.Pending()!.Value;
        source = source with { Owner = (IntPtr)124 };
        queue.Observe(source);
        queue.Observe(source with { Frame = page with { Sequence = 2 } });
        Require(RejectReplica(pending.Ticket, directory) && store.CountChats == 0, "owner switch invalidates reader");
        var issued = queue.Pending()!.Value.Ticket;
        queue.CommitReplica(issued, "test", directory);
        status.PerformClick();
        Require(notification == "内存中有 1 个普通对话目录。常驻读取器上次补全 2 轮、1 个标题",
                "tray reads current directory and successful completion");
        var actual = new ConversationIndex(page.Session);
        actual.Apply(store.Enrich(page, "test", null));
        Require(queue.Pending() == null && actual.Export().Questions.Length == 2 &&
                actual.Export().Questions[0].Headings.Single().Path.Title == "# Literal **heading**" &&
                RejectReplica(issued, directory), "resident commits rendered titles exactly once");
        queue.Observe(source);
        queue.Observe(source with { Frame = page with { Sequence = 2 } });
        issued = queue.Pending()!.Value.Ticket;
        queue.Enabled = false;
        Require(queue.Pending() == null && RejectReplica(issued, directory), "disabling cancels resident work");
        Require(publications == 1, "only successful commits wake the controller");
        status.PerformClick();
        Require(notification.Contains("自动补全已关闭") && store.CountChats == 1, "tray reads disabled state");
        queue.Enabled = true;
        queue.Clear();
        status.PerformClick();
        Require(notification == "内存中有 0 个普通对话目录。常驻读取器待命", "tray reflects cleared cache");
        var observed = new ConversationLayout(Guid.Empty, 1, 261, 82, 1267, 1392, 396, 0, 4, new(277, 682, 313, 792));
        foreach (int count in new[] { 0, 1, 2, 4, 17 })
        {
            var area = Placement.Calculate(observed with { BuiltIn = null }, new(0, 0, 2560, 1392), 1, count, 247, 5);
            Require(count == 0 ? area.Rail == default :
                area.Rail == new Native.Rect(277, 737 - count * 5, 313, 737 + count * 5) &&
                area.Panel.Left == area.Rail.Right, $"centered timeline from first question ({count})");
        }
        var wide = Placement.Calculate(observed, new(0, 0, 2560, 1392), 1, 4, 247, 60);
        Require(wide.Rail.Left >= 313 && wide.Rail.Right <= 396, "reserve built-in timeline");
        var narrow = Placement.Calculate(observed with { TextLeft = 322 }, new(0, 0, 2560, 1392), 1, 36, 247, 60);
        Require(narrow.Rail.Bottom < 682 || narrow.Rail.Top > 792, "stack rail in narrow gutter");
        foreach (int dpi in new[] { 96, 120, 144 })
            foreach (int width in new[] { 374, 960, 1600 })
            {
                double scale = dpi / 96.0;
                var host = new Native.Rect(-2000, 0, -2000 + width, 990);
                var region = new ConversationLayout(Guid.Empty, 1, host.Left + 16, 88, host.Right, 948,
                                                    host.Left + width / 8, 0, 4);
                var layout = Placement.Calculate(region, host, scale, 52, 1560, 620);
                Require(layout.Rail.Left >= region.Left && layout.Rail.Bottom <= region.Bottom &&
                            layout.Panel.Left >= layout.Rail.Right - 6 && layout.Panel.Right <= region.Right &&
                            layout.Panel.Bottom <= region.Bottom && layout.Panel.Top >= region.Top &&
                            layout.Panel.Width > 0,
                        $"bounds at {dpi} dpi / {width}px width");
            }
    }

    static void NativeCases()
    {
        var session = Guid.NewGuid();
        var map = new ConversationIndex(session);
        var parts = ImmutableArray.CreateBuilder<Part>();
        foreach (string name in new[] { "first", "second", "third" })
        {
            parts.Add(new(PartKind.User, -1));
            parts.Add(new(PartKind.Text, 0, name));
        }
        map.Apply(new(session, 1, true, true, parts.ToImmutable()));
        var view = map.Export();
        var strip = new NavigationStrip(-300, 200, -264, 230) {
            Buttons = [new(-300, 200, -264, 210), new(-300, 210, -264, 220), new(-300, 220, -264, 230)]
        };
        var region = new ConversationLayout(session, 1, -320, 100, 720, 1100, 0, 0, 3, strip);
        var switching = new ConversationSwitch();
        switching.Attach(100);
        Require(switching.Waiting(549) && !switching.Waiting(550), "delay initial scan on attachment");
        Require(!switching.Press(-320, region, 600) && !switching.Press(-299, region, 600) &&
                !switching.Waiting(600), "body and official rail retain their input timing");
        Require(switching.Press(-321, region, 700) && switching.Waiting(1399) && !switching.Waiting(1400),
                "sidebar press defers the full capture");
        Require(switching.Press(-400, region, 1500) && switching.Press(-500, null, 2100) &&
                switching.Waiting(2799) && !switching.Waiting(2800), "rapid switches wait for the last press");
        switching.Attach(2900);
        Require(!switching.Press(-400, null, 3400), "window change forgets previous sidebar geometry");
        var click = NativeSelection.Hit(region, new(-299, 210))!.Value;
        Require(click.Index == 1 && click.Resolve(region, view, 1)?.Prompt == "second", "signed coordinates and edge");
        Require(NativeSelection.Hit(region, new(-264, 210)) == null &&
                NativeSelection.Hit(region, new(-300, 230)) == null, "outside hits ignored");
        Require(click.Resolve(region with { Session = Guid.NewGuid() }, view, 1) == null &&
                click.Resolve(region with { Sequence = 2 }, view, 1) == null, "session and sequence guard");
        Require(!NativeSelection.CanReuse(region with { BuiltIn = null }, view) &&
                !NativeSelection.CanReuse(region with { BuiltIn = strip with { Buttons = [] } }, view),
                "unverified strip falls back");
        var old = region with { BuiltIn = strip with { Buttons = strip.Buttons.RemoveAt(2) } };
        var earlier = NativeSelection.Hit(old, new(-299, 211))!.Value;
        Require(earlier.Resolve(region with { PromptTops = [-900, -500, 27] }, view, 1, out bool atPrompt)?.Prompt == "third" && atPrompt,
                "prepended history uses actual landing");
        Require(earlier.Resolve(region with { PromptTops = [27, 600, 900] }, view, 1) == null &&
                earlier.Resolve(region with { PromptTops = [-200, 21, 46] }, view, 1) == null,
                "reject stale or ambiguous landing");
        var tail = NativeSelection.Hit(region, new(-299, 225))!.Value;
        Require(earlier.Resolve(old with { ScrollPercent = 100 }, view, 1, out bool inferred)?.Prompt == "third" &&
                !inferred, "tail inference alone is not a measured prompt landing");
        var partial = view with { StartKnown = false };
        Require(click.Preview(region, view)?.Prompt == "second", "complete map previews clicked question");
        Require(click.Preview(region, partial) == null && click.Preview(old, view) == null &&
                click.Preview(region, view with { Session = Guid.NewGuid() }) == null &&
                click.Preview(region, view with { Sequence = 2 }) == null,
                "no speculative preview across missing or stale anchors");
        Require(tail.Preview(region with { ScrollPercent = 100 }, partial)?.Prompt == "third" &&
                tail.Preview(region with { ScrollPercent = 50 }, partial) == null &&
                tail.Preview(region with { ScrollPercent = 100 }, partial with { EndKnown = false }) == null,
                "partial preview only at confirmed tail");
        Require(tail.Resolve(old with { ScrollPercent = 100 }, view, 1)?.Prompt == "third" &&
                tail.Resolve(old with { ScrollPercent = 75 }, view, 1) == null, "shrinking timeline tail guard");
        var panel = Placement.BesideButton(region, new(-400, 0, 900, 1200), 1.5, 1200, click.Bounds);
        Require(panel.Left == strip.Right && panel.Top >= region.Top && panel.Bottom <= region.Bottom,
                "native panel does not cover timeline");
    }

    static void Render(bool dark, string folder)
    {
        NavigatorView.SetTheme(dark);
        var ui = new NavigatorView();
        var session = Guid.NewGuid();
        var index = new ConversationIndex(session);
        var parts = ImmutableArray.CreateBuilder<Part>();
        for (int i = 0; i < 7; i++)
        {
            parts.Add(new(PartKind.User, -1));
            parts.Add(
                new(PartKind.Text, i, i == 2 ? "长对话中如何快速定位某一轮回答里的具体小节？" : "提问 " + (i + 1)));
            parts.Add(new(PartKind.Assistant, -1));
            parts.Add(new(PartKind.Text, i + 10));
            if (i != 2)
                continue;
            foreach (var (depth, name)
                         in new(int, string)[] { (2, "一、导航设计"), (3, "按提问建立索引"), (4, "连续提问"),
                                                 (3, "构建多级目录"), (2, "二、窗口定位"), (3, "识别原文位置"),
                                                 (3, "自动扫描全部历史"), (2, "三、验收标准") })
                parts.Add(new(PartKind.Heading, parts.Count, name, depth));
        }
        index.Apply(new ChatNav.Core.Frame(session, 1, true, true, parts.ToImmutable()));
        var data = index.Export();
        var q = data.Questions[2];
        var region = new ConversationLayout(session, 1, 2, 0, 426, 482, 100, 2, 7) { PromptTops = [-240,-50,12,399,620] };
        ui.Render(data, q.Id, region);
        ui.ShowQuestion(q, "第 3 条提问");
        var canvas =
            new Canvas { Width = 426, Height = 482,
                         Background = (Brush) new BrushConverter().ConvertFrom(dark ? "#171819" : "#FFFFFF")! };
        var rail = (FrameworkElement)ui.Rail.Content;
        var panel = (FrameworkElement)ui.Panel.Content;
        ui.Rail.Content = ui.Panel.Content = null;
        rail.Width = 36;
        rail.Height = 70;
        panel.Width = Placement.PanelWidth;
        panel.Height = ui.DesiredHeight;
        Canvas.SetLeft(rail, 18);
        Canvas.SetTop(rail, 50);
        Canvas.SetLeft(panel, 54);
        Canvas.SetTop(panel, 27);
        canvas.Children.Add(rail);
        canvas.Children.Add(panel);
        void Relayout()
        {
            canvas.Measure(new Size(426, 482));
            canvas.Arrange(new Rect(0, 0, 426, 482));
            canvas.UpdateLayout();
        }
        void Save(string name, int height)
        {
            Relayout();
            var bitmap = new RenderTargetBitmap(426, height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(canvas);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            Directory.CreateDirectory(folder);
            using var f = File.Create(Path.Combine(folder, name + (dark ? "-dark.png" : "-light.png")));
            encoder.Save(f);
        }
        Save("directory", (int)ui.DesiredHeight + 54);
        var ticks = Buttons(rail).Select(b => (Border)b.Content).ToArray();
        Require(ticks.Length == 7 && ticks.All(t => t.ActualWidth == 6 && t.ActualHeight == 2) &&
                ticks[2].Background == ticks[3].Background && ticks[2].Background != ticks[1].Background,
                "idle strokes and visible prompts");
        var strip = new NavigationStrip(18, 50, 54, 120) {
            Buttons = Enumerable.Range(0,7).Select(i => new NavigationButton(18,50+i*10,54,60+i*10)).ToImmutableArray(),
            Current = [1,2]
        };
        ui.Render(data, q.Id, region with { BuiltIn = strip });
        Require(ticks[2].Background == ticks[1].Background && ticks[2].Background != ticks[3].Background,
                "sync native reading highlights");
        ui.Render(data, q.Id, region with { BuiltIn = strip with { Buttons = strip.Buttons.RemoveAt(0) } });
        Require(ticks[2].Background != ticks[1].Background && ticks[2].Background == ticks[3].Background,
                "use viewport when native count differs");
        ui.Highlight(2);
        panel.Visibility = Visibility.Hidden;
        var size = ui.MeasurePreview(q.Prompt, 370);
        var preview = (Border)ui.Preview.Content;
        ui.Preview.Content = null;
        Canvas.SetLeft(preview, 46);
        Canvas.SetTop(preview, Math.Round(75 - size.Height / 2));
        canvas.Children.Add(preview);
        Save("timeline", 160);
        Require(ticks.Select(t => t.ActualWidth).SequenceEqual(new double[] {14,20,26,20,14,10,6}) &&
                ticks[2].Background != ticks[3].Background && ticks[3].Background == ticks[6].Background &&
                preview.ActualWidth == 322, "hover widths, color and preview");
        canvas.Children.Remove(preview);
        ui.Preview.Content = preview;
        Require(ui.MeasurePreview(new string('测', 500), 188).Height <= 116, "long prompt clamped to four lines");
        panel.Visibility = Visibility.Visible;
        ui.Highlight(-1);
        Relayout();
        Guid? clicked = null;
        ui.Select += item => clicked = item.Id;
        Click(rail, "Question-3");
        Require(clicked == q.Id && Buttons(rail).Count() == 7, "question buttons");
        var history = (MenuItem)ui.Rail.ContextMenu.Items[0];
        ui.Render(data with { EndKnown = false }, q.Id, region);
        int firstClicks = 0;
        ui.FirstQuestion += () => firstClicks++;
        history.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Require(!history.IsEnabled && firstClicks == 0 && ui.Rail.ContextMenu.Items.Count == 1 &&
                AutomationProperties.GetName(history) == "回到第一条提问", "partial directory cannot trigger navigation");
        ui.Render(data, q.Id, region);
        history.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Require(history.IsEnabled && firstClicks == 1, "complete directory shortcut");
        ui.Fold += h =>
        {
            index.Expand(h.Target, !h.Expanded);
            ui.ShowQuestion(index.Export().Questions[2], "第 3 条提问");
        };
        int Headings() => Buttons(panel).Count(b => AutomationProperties.GetAutomationId(b).StartsWith("Heading-"));
        Require(Headings() == 7, "default depth");
        ui.ShowQuestion(q, "第 3 条提问", verifying: true);
        bool Enabled(string id) => Buttons(panel).Single(b => AutomationProperties.GetAutomationId(b) == id).IsEnabled;
        Require(Headings() == 7 && Enabled("Close") && !Enabled("Prompt") && !Enabled("Answer") &&
                !Enabled("Fold-2"), "preview is readable and dismissible but cannot navigate");
        ui.ShowQuestion(q, "第 3 条提问");
        Require(Enabled("Prompt") && Enabled("Answer") && Enabled("Fold-2"), "verified preview unlocks unchanged rows");
        Click(panel, "Fold-2");
        Relayout();
        Require(Headings() == 8, "open nested heading");
        Target? jump = null;
        ui.Jump += t => jump = t;
        Click(panel, "Heading-3");
        Require(jump?.Path?.Title == "连续提问", "exact nested target");
        Click(panel, "Fold-1");
        Relayout();
        Require(Headings() == 5, "fold branch");
        ui.FoldAll += (branch, expand) =>
        {
            index.Expand(branch, expand, true);
            ui.ShowQuestion(index.Export().Questions[2], "第 3 条提问");
        };
        Click(panel, "FoldAll");
        Relayout();
        Require(Headings() == 8, "expand entire outline");
        Click(panel, "FoldAll");
        Relayout();
        Require(Headings() == 3, "collapse entire outline");
        double compact = ui.DesiredHeight;
        ui.SetStatus("重试", true);
        Require(ui.DesiredHeight > compact, "status only when needed");
        ui.SetStatus("");
        ui.ShowQuestion(data.Questions[0], "第 1 条提问");
        Relayout();
        Click(panel, "Answer");
        Require(Headings() == 0 && jump == data.Questions[0].Answer, "no headings, answer jump");
        ui.Close();
    }

    static async Task NativeLive(bool far)
    {
        NavigatorView.SetTheme(false);
        using var controller = new OverlayController(new HistoryQueue());
        var host = Native.GetForegroundWindow();
        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int opened = 0, steps = 0;
        var changed = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        controller.Completed += (_, moves) => { steps += moves; ready.TrySetResult(true); };
        controller.NativeOpened += n => { opened++; changed.TrySetResult(n); };
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(6));
        var strip = controller.Region?.BuiltIn;
        Console.WriteLine($"native={strip?.Buttons.Length} indexed={controller.Directory?.Questions.Length} complete={controller.Directory?.Complete} reuse={controller.Reusing}");
        Require(controller.Reusing && !controller.UI.Rail.IsVisible && !controller.UI.Panel.IsVisible, "native only");
        var driver = await Task.Run(() => new NativeClickTest());
        try
        {
            int n = driver.Count;
            var sequence = far ? new[] { n-4, 9, 4, 1, 7, 10, -2, -1 } :
                new[] { n-1, n-2, n-2, n-1, n, n-3, n-1, n-2, n, n-1, n-3, n };
            int i = 0;
            foreach (int step in sequence)
            {
                int target = step < 0 ? controller.Region!.BuiltIn!.Buttons.Length + 1 + step : step;
                changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
                await Task.Run(() => driver.Click(target));
                int actual = await changed.Task.WaitAsync(TimeSpan.FromSeconds(3));
                await Task.Delay(far ? 780 : 340);
                var q = controller.Directory!.Questions.Single(q => q.Id == controller.OpenQuestion);
                bool landed = await Task.Run(() => driver.ConfirmLanding(q, target));
                Native.GetWindowRect(controller.UI.Panel.Handle, out var box);
                Console.WriteLine($"opened={actual} landed={landed} titles={q.Headings.Length} panelLeft={box.Left} scroll={controller.Region!.ScrollPercent:F2} count={controller.Region.BuiltIn!.Buttons.Length} local={controller.Directory.HasLocalHistory}");
                Require(actual == target && opened == ++i && landed &&
                        controller.Reusing && !controller.UI.Rail.IsVisible && controller.UI.Panel.IsVisible &&
                        box.Left >= strip!.Right && Native.GetForegroundWindow() == host &&
                        Buttons(controller.UI.Panel).Count(b => AutomationProperties.GetAutomationId(b).StartsWith("Heading-"))
                            == q.VisibleHeadings().Count(), "one matching directory");
            }
            Require(steps == 0 && opened == sequence.Length, "no additional jump");
            Click(controller.UI.Panel, "Close");
            await Task.Run(driver.ScrollOnly);
            await Task.Delay(2100);
            Require(!controller.UI.Panel.IsVisible && opened == sequence.Length, "passive refresh does not reopen");
            controller.SetNative(false);
            Require(controller.UI.Rail.IsVisible && !controller.Reusing, "tray fallback");
            controller.SetNative(true);
            Require(!controller.UI.Rail.IsVisible && controller.Reusing, "return to built-in timeline");
            controller.Toggle();
            Require(!controller.Reusing && !controller.UI.Panel.IsVisible, "suspend native monitoring");
        }
        finally
        {
            await Task.Run(driver.Dispose);
        }
    }

    static async Task Live(bool passive, bool simulate)
    {
        NavigatorView.SetTheme(false);
        using var controller = new OverlayController(new HistoryQueue(), restoreForTest: !passive);
        controller.SetNative(passive);
        var ui = controller.UI;
        var host = Native.GetForegroundWindow();
        Require(Native.IsChat(host), "ChatGPT foreground");
        var pending = new TaskCompletionSource<Outcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        controller.Completed += (status, steps) =>
        {
            Console.WriteLine($"status={status} steps={steps}");
            pending.TrySetResult(status);
        };
        async Task<Outcome> Wait()
        {
            var result = await pending.Task.WaitAsync(TimeSpan.FromSeconds(90));
            await Task.Delay(150);
            pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return result;
        }
        Require(await Wait() == Outcome.Updated && (ui.Rail.IsVisible || controller.Reusing), "navigation available");
        if (passive)
        {
            var view = controller.Directory!;
            var region = controller.Region!;
            Console.WriteLine($"visible={region.LoadedCount} indexed={view.Questions.Length} headings={view.Questions.Sum(q => q.Headings.Length)} scroll={region.ScrollPercent:F3}");
            Console.WriteLine($"native={region.BuiltIn?.Buttons.Length} current={region.BuiltIn?.Current.Length}");
            Require(view.HasLocalHistory && view.Complete && view.Questions[0].Number == 1 &&
                    view.Questions.Length > region.LoadedCount, "Codex background history");
            if (controller.Reusing)
            {
                Require(!ui.Rail.IsVisible, "no extra rail alongside official navigation");
                controller.SetNative(false);
                await Task.Delay(150);
                Require(ui.Rail.IsVisible && Buttons(ui.Rail).Count() == view.Questions.Length &&
                        !ui.Preview.IsVisible && !ui.Panel.IsVisible, "WPF timeline reflects full index");
                controller.SetNative(true);
                Require(controller.Reusing && !ui.Rail.IsVisible && !ui.Preview.IsVisible, "native handoff");
                if (simulate)
                {
                    // Feed the observer only. No real button input or host navigation.
                    Require(region.ScrollPercent >= 99.99, "already at end");
                    var last = region.BuiltIn!.Buttons[^1];
                    var point = new Native.Point(last.Left + 2, (last.Top + last.Bottom) / 2);
                    var opened = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                    controller.NativeOpened += i => opened.TrySetResult(i);
                    var elapsed = System.Diagnostics.Stopwatch.StartNew();
                    controller.ObserveButtons(1, point);
                    controller.ObserveButtons(2, point);
                    Console.WriteLine($"simulated selection to visible preview={elapsed.ElapsedMilliseconds} ms");
                    Require(ui.Panel.IsVisible && controller.OpenQuestion == null, "preview precedes verification");
                    int activated = await opened.Task.WaitAsync(TimeSpan.FromSeconds(3));
                    Console.WriteLine($"simulated selection to verified panel={elapsed.ElapsedMilliseconds} ms");
                    Require(activated == region.BuiltIn.Buttons.Length && ui.Panel.IsVisible &&
                            controller.OpenQuestion == view.Questions[^1].Id && controller.Region!.ScrollPercent == region.ScrollPercent,
                            "observer verifies current tail before enabling navigation");
                    await Task.Delay(120);
                    Click(ui.Panel, "Close");
                    pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
                }
            }
            for (int i = 0; i < 2; i++)
            {
                Require(await Wait() == Outcome.Updated &&
                        controller.Region!.ScrollPercent == region.ScrollPercent &&
                        controller.Directory!.Questions[0].Id == view.Questions[0].Id &&
                        controller.Directory.HasLocalHistory, "passive refresh preserves scroll and identity");
            }
            return;
        }
        if (controller.Reusing)
            throw new InvalidOperationException("Use --native for the built-in timeline or --live for the fallback rail");
        Native.GetWindowRect(ui.Rail.Handle, out var r);
        Console.WriteLine($"rail={r} count={Buttons(ui.Rail).Count()}");
        if (controller.Region?.BuiltIn is {} nav)
        {
            Console.WriteLine($"native={nav}");
            Require(r.Left >= nav.Right || r.Right <= nav.Left || r.Top >= nav.Bottom || r.Bottom <= nav.Top,
                    "native rail clear");
        }
        Require(r.Width >= 36 && r.Height >= 10, "native size");
        Require(ui.Rail.ActualWidth >= 35 && Buttons(ui.Rail).All(b => b.ActualWidth >= 35), "WPF content has width");
        var item = controller.Directory!.Questions.FirstOrDefault(q => q.Headings.Length > 0);
        int ordinal = item == null ? 1 : controller.Directory!.Questions.IndexOf(item) + 1;
        Click(ui.Rail, "Question-" + ordinal);
        var result = await Wait();
        Require(result == Outcome.Visible && ui.Panel.IsVisible && Native.GetForegroundWindow() == host,
                "prompt, open panel, focus");
        Native.GetWindowRect(ui.Panel.Handle, out var box);
        Console.WriteLine($"panel={box}");
        Require(box.Left >= r.Right - 7 && box.Width > 100, "panel right of rail");
        var fold = Buttons(ui.Panel).FirstOrDefault(b => AutomationProperties.GetAutomationId(b).StartsWith("Fold-"));
        if (fold != null)
        {
            string arrow = AutomationProperties.GetAutomationId(fold);
            Click(ui.Panel, arrow);
            Require(await Wait() == Outcome.Updated && ui.Panel.IsVisible, "toggle actual headings");
            Click(ui.Panel, arrow);
            Require(await Wait() == Outcome.Updated, "restore expansion");
        }
        var heading = Buttons(ui.Panel)
                          .Where(b => AutomationProperties.GetAutomationId(b).StartsWith("Heading-"))
                          .LastOrDefault();
        Console.WriteLine("target=" + (heading == null ? "Answer" : AutomationProperties.GetAutomationId(heading)));
        Click(ui.Panel, heading == null ? "Answer" : AutomationProperties.GetAutomationId(heading));
        Require(await Wait() == Outcome.Visible && !ui.Panel.IsVisible && Native.GetForegroundWindow() == host,
                "jump to content and preserve focus");
        controller.Toggle();
        Require(!ui.Rail.IsVisible && !ui.Panel.IsVisible, "pause");
        controller.Toggle();
        Require(await Wait() == Outcome.Updated && ui.Rail.IsVisible, "resume");
    }

    [STAThread]
    static int Main(string[] args)
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Startup += async (_, _) =>
        {
            try
            {
                if (args.Contains("--events"))
                {
                    var receiver = new FloatingWindow("ChatNav test");
                    int down = 0, up = 0;
                    System.Windows.Interop.HwndSource.FromHwnd(receiver.Handle)!.AddHook(
                        (IntPtr hwnd, int msg, IntPtr w, IntPtr l, ref bool handled) =>
                        {
                            if (msg == 0xff)
                            {
                                int flags = Native.MouseFlags(l);
                                if ((flags & 1) != 0) down++;
                                if ((flags & 2) != 0) up++;
                            }
                            return IntPtr.Zero;
                        });
                    Require(Native.WatchMouse(receiver.Handle), "register raw input");
                    await Task.Run(NativeClickTest.Probe);
                    Native.WatchMouse(IntPtr.Zero);
                    Console.WriteLine($"WM_INPUT down={down} up={up}");
                    receiver.Close();
                }
                else if (args.Contains("--rail"))
                    await TimelineTest.Run();
                else if (args.Contains("--native"))
                    await NativeLive(args.Contains("--far"));
                else if (args.Contains("--live") || args.Contains("--passive"))
                    await Live(args.Contains("--passive"), args.Contains("--sync"));
                else
                {
                    LayoutTests();
                    NativeCases();
                    string folder = args.FirstOrDefault() ?? "artifacts";
                    Render(false, folder);
                    Render(true, folder);
                    IncrementalViewTest.Run();
                }
                app.Shutdown(0);
            }
            catch (Exception e)
            {
                Console.Error.WriteLine(e);
                app.Shutdown(1);
            }
        };
        return app.Run();
    }
}
