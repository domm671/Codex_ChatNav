using System;
using System.Collections.Immutable;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using ChatNav.Core;
using ChatNav.Desktop;
using ChatNav.Windows;

internal static class IncrementalViewTest
{
    static void Check(bool ok, string description)
    {
        if (!ok)
            throw new InvalidOperationException(description);
        Console.WriteLine("PASS " + description);
    }

    static void Layout(FrameworkElement element, double width, double height)
    {
        element.Measure(new Size(width, height));
        element.Arrange(new Rect(0, 0, width, height));
        element.UpdateLayout();
    }

    static void Outline(NavigatorView ui, Guid session)
    {
        var id = Guid.NewGuid();
        var headings = ImmutableArray.CreateBuilder<Heading>(60);
        HeadingPath? parent = null;
        for (int i = 1; i <= 60; i++)
        {
            bool child = i is 3 or 4 or 6;
            var path = new HeadingPath(child ? parent : null, child ? 2 : 1, "重复标题", i);
            if (!child) parent = path;
            headings.Add(new(path, new(session, id, Destination.Heading, 1, path), i is 2 or 5, i is 2 or 5));
        }
        var q = new Question(id, 1, "提问", new(session, id, Destination.Question),
                             new(session, id, Destination.Answer, 1), headings.MoveToImmutable());
        var panel = (Border)ui.Panel.Content;
        ui.Panel.Content = null;
        var scroll = ((DockPanel)panel.Child).Children.OfType<ScrollViewer>().Single();
        var entries = (StackPanel)scroll.Content;
        Button Find(string key) => entries.Children.OfType<DockPanel>().SelectMany(row => row.Children.OfType<Button>())
            .Single(b => AutomationProperties.GetAutomationId(b) == key);
        void Relayout() => Layout(panel, Placement.PanelWidth, ui.DesiredHeight);
        ui.ShowQuestion(q, "提问");
        Relayout();
        scroll.ScrollToVerticalOffset(29);
        Relayout();
        var before = entries.Children.Cast<UIElement>().ToArray();
        var link = Find("Heading-5");
        var fold = Find("Fold-5");
        var closed = q with { Headings = q.Headings.SetItem(1, q.Headings[1] with { Expanded = false }) };
        ui.ShowQuestion(closed, "提问", verifying: true);
        Relayout();
        Check(entries.Children.Count == 58 && entries.Children[0] == before[0] &&
              entries.Children.Cast<UIElement>().Skip(2).SequenceEqual(before.Skip(4)) &&
              scroll.VerticalOffset == 29, "fold retains 57 unaffected lines and scroll offset");
        Check(Find("Heading-3") == link && Find("Fold-3") == fold && !link.IsEnabled && !fold.IsEnabled &&
              AutomationProperties.GetName(Find("Fold-2")) == "展开子标题", "renumbered lines obey preview lock");
        ui.ShowQuestion(closed, "提问");
        Target? jumped = null;
        Heading? folded = null;
        ui.Jump += target => jumped = target;
        ui.Fold += item => folded = item;
        link.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        fold.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(link.IsEnabled && fold.IsEnabled && jumped == q.Headings[4].Target && folded == q.Headings[4],
              "duplicate titles retain exact target and branch");
        ui.ShowQuestion(q, "提问");
        Check(entries.Children.Count == 60 && Find("Fold-5") == fold && Find("Heading-5") == link &&
              AutomationProperties.GetName(Find("Fold-2")) == "折叠子标题", "expanded suffix gets its old IDs back");
        var revised = q with {
            Answer = q.Answer! with { Revision = 2 },
            Headings = q.Headings.Select(h => h with { Target = h.Target with { Revision = 2 } }).ToImmutableArray()
        };
        ui.ShowQuestion(revised, "提问");
        Find("Heading-5").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(jumped == revised.Headings[4].Target, "identical wording with a newer revision updates click target");
        var retained = Find("Heading-5");
        ui.ReleaseConversation(session);
        Check(Find("Heading-5") == retained, "brief focus changes keep the current answer");
        ui.ReleaseConversation(Guid.NewGuid());
        Check(entries.Children.Count == 0 && ui.DesiredHeight == 0, "switching sessions drops hidden heading controls");
        ui.ShowQuestion(q, "提问");
        Check(Find("Heading-5") != retained, "released panel can rebuild the same question");
    }

    static void Timeline(NavigatorView ui, Guid session)
    {
        Question NewQuestion(int number)
        {
            var id = Guid.NewGuid();
            return new(id, number, "同名提问", new(session, id, Destination.Question), null, []);
        }
        var list = (ScrollViewer)ui.Rail.Content;
        ui.Rail.Content = null;
        var stack = (StackPanel)list.Content;
        var view = new DirectoryView(session, 1, true, true,
                                     Enumerable.Range(1, 500).Select(NewQuestion).ToImmutableArray());
        void Render(DirectoryView data)
        {
            ui.Render(data, null, new(session, data.Sequence, 0, 0, 600, 600, 100, 0, 1));
            Layout(list, Placement.RailWidth, 300);
        }
        Render(view);
        list.ScrollToVerticalOffset(150);
        Layout(list, Placement.RailWidth, 300);
        var before = stack.Children.Cast<Button>().ToArray();
        ui.Highlight(499);
        var added = view with { Sequence = 2, Questions = view.Questions.Add(NewQuestion(501)) };
        Render(added);
        var last = (Button)stack.Children[500];
        Check(stack.Children.Count == 501 && stack.Children.Cast<Button>().Take(500).SequenceEqual(before) &&
              list.VerticalOffset == 150 && ((Border)last.Content).Width == 20,
              "append keeps 500 buttons, scroll and hover neighborhood");
        ui.Highlight(-1);
        list.ScrollToVerticalOffset(list.ScrollableHeight);
        Layout(list, Placement.RailWidth, 300);
        var longer = added with { Sequence = 3, HasLocalHistory = true, Questions = added.Questions.Add(NewQuestion(502)) };
        ui.Render(longer, null, new(session, 3, 0, 0, 600, 600, 100, 0, 1, ScrollPercent: 100));
        Layout(list, Placement.RailWidth, 300);
        Check(list.VerticalOffset == list.ScrollableHeight && list.ScrollableHeight > 0 &&
              AutomationProperties.GetName((Button)stack.Children[501]).StartsWith("第 502 条", StringComparison.Ordinal),
              "a Codex rail at the bottom keeps the newly appended node in view");
        list.ScrollToVerticalOffset(150);
        Layout(list, Placement.RailWidth, 300);
        var updated = view.Questions[0] with { Number = null, Prompt = "修改过的提问" };
        Render(view with { Sequence = 3, Questions = view.Questions.SetItem(0, updated) });
        Question? selected = null;
        ui.Select += q => selected = q;
        before[0].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(selected == updated && stack.Children.Count == 500 &&
              AutomationProperties.GetName(before[0]) == "已加载 · 1  修改过的提问", "reused button reads current prompt and number");
        var first = NewQuestion(1);
        Render(view with { Sequence = 4, Questions = view.Questions.Insert(0, first) });
        selected = null;
        last.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        before[0].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(selected == null && list.VerticalOffset == 150 + Placement.RowHeight, "prepend preserves anchor and rejects stale buttons");
        ((Button)stack.Children[0]).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(selected == first, "prepended duplicate selects the new first question");
        var stale = (Button)stack.Children[0];
        ui.ReleaseConversation();
        selected = null;
        stale.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(selected == null && stack.Children.Count == 0, "idle release drops the timeline and invalidates clicks");
        Render(view with { Questions = [first] });
        ((Button)stack.Children[0]).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(selected == first && stack.Children.Count == 1, "timeline supports navigation after idle release");
    }

    public static void Run()
    {
        var ui = new NavigatorView();
        try
        {
            var session = Guid.NewGuid();
            Outline(ui, session);
            Timeline(ui, session);
        }
        finally { ui.Close(); }
    }
}
