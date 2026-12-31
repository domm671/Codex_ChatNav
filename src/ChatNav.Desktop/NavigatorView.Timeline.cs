using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using ChatNav.Core;
using ChatNav.Windows;

namespace ChatNav.Desktop;

internal sealed partial class NavigatorView
{
    internal FloatingWindow Preview { get; } = new("ChatNav · 提问预览", clickThrough: true, fadeIn: true);
    readonly TextBlock previewText = Label("", 14);
    readonly DispatcherTimer delay = new() { Interval = TimeSpan.FromMilliseconds(45) };
    readonly MenuItem firstQuestion = new() { Header = "回到第一条提问", IsEnabled = false };
    readonly ScrollViewer list = Scroll();
    readonly StackPanel railItems = new();
    readonly List<Button> nodes = new();
    readonly HashSet<int> active = new();
    DirectoryView? last;
    Guid? marker;
    int hover = -1;
    ConversationLayout? viewport;

    void InitializeTimeline()
    {
        // Retain the fractional row pitch at 125% DPI. Round only the painted edges.
        Rail.UseLayoutRounding = false;
        list.Content = railItems;
        Rail.Content = list;
        AutomationProperties.SetAutomationId(firstQuestion, "FirstQuestion");
        AutomationProperties.SetName(firstQuestion, (string)firstQuestion.Header);
        firstQuestion.Click += (_, _) =>
        {
            if (last?.Complete == true) FirstQuestion?.Invoke();
        };
        Rail.ContextMenu = new ContextMenu { Items = { firstQuestion } };
        Rail.ContextMenuOpening += (_, _) => LeaveTimeline();
        Rail.MouseLeave += (_, _) => LeaveTimeline();
        Rail.IsVisibleChanged += (_, _) =>
        {
            if (!Rail.IsVisible)
            {
                LeaveTimeline();
                Rail.ContextMenu.IsOpen = false;
            }
        };
        Panel.IsVisibleChanged += (_, _) =>
        {
            if (Panel.IsVisible)
                HidePreview();
        };

        previewText.TextWrapping = TextWrapping.Wrap;
        previewText.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
        previewText.LineHeight = 21;
        previewText.MaxHeight = 84;
        previewText.Foreground = BrushOf("TickHover");
        var card = Card(previewText);
        card.BorderBrush = BrushOf("PreviewEdge");
        card.CornerRadius = new CornerRadius(10);
        card.Padding = new Thickness(9, 8, 9, 8);
        Preview.Content = card;
        delay.Tick += (_, _) => ShowPreview();
    }

    Button Node(int index)
    {
        var line = new Border { Height = 2, Width = 6 };
        var button = new Button {
            Style = (Style)Application.Current.FindResource("TimelineButton"),
            Height = Placement.RowHeight, Content = line
        };
        AutomationProperties.SetAutomationId(button, "Question-" + (index + 1));
        button.MouseEnter += (_, _) =>
        {
            if (Rail.ContextMenu.IsOpen)
                return;
            Highlight(index);
            if (Panel.IsVisible)
                return;
            if (Preview.IsVisible)
                ShowPreview();
            else
                delay.Start();
        };
        button.Click += (_, _) =>
        {
            HidePreview();
            if (last != null && index < nodes.Count && nodes[index] == button)
                Select?.Invoke(last.Questions[index]);
        };
        return button;
    }

    internal void Highlight(int index, bool repaint = false)
    {
        int previous = hover;
        hover = index;
        var idle = BrushOf("Tick");
        var current = BrushOf("TickActive");
        var focused = BrushOf("TickHover");
        // Only the two neighborhoods change while tracking the pointer along a long history.
        void Paint(int start, int end)
        {
            for (int i = Math.Max(0, start); i < Math.Min(end, nodes.Count); i++)
            {
                var line = (Border)nodes[i].Content;
                double width = index < 0 ? 6 : Math.Abs(i - index) switch { 0 => 26, 1 => 20, 2 => 14, 3 => 10, _ => 6 };
                if ((double)line.GetAnimationBaseValue(FrameworkElement.WidthProperty) != width)
                {
                    double from = line.Width;
                    line.Width = width;
                    if (Rail.IsVisible && SystemParameters.ClientAreaAnimation)
                        line.BeginAnimation(FrameworkElement.WidthProperty,
                            new DoubleAnimation(from, width, TimeSpan.FromMilliseconds(60)) {
                                FillBehavior = FillBehavior.Stop, EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
                            });
                    else
                        line.BeginAnimation(FrameworkElement.WidthProperty, null);
                }
                line.Background = i == index ? focused : index < 0 && active.Contains(i) ? current : idle;
            }
        }
        if (repaint || previous < 0 || index < 0)
            Paint(0, nodes.Count);
        else if (previous != index)
        {
            Paint(previous - 3, previous + 4);
            Paint(index - 3, index + 4);
        }
    }

    void LeaveTimeline()
    {
        HidePreview();
        if (hover >= 0)
            Highlight(-1);
    }

    void HidePreview()
    {
        delay.Stop();
        if (Preview.IsVisible)
            Preview.Hide();
    }

    internal Size MeasurePreview(string prompt, double width)
    {
        previewText.Text = string.IsNullOrWhiteSpace(prompt) ? "用户提问" : Short(prompt, 512);
        var card = (Border)Preview.Content;
        card.Width = Math.Min(322, width);
        card.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return card.DesiredSize;
    }

    void ShowPreview()
    {
        delay.Stop();
        if (!Rail.IsVisible || Panel.IsVisible || last == null || viewport == null ||
            hover < 0 || hover >= nodes.Count || !nodes[hover].IsMouseOver ||
            !Native.GetWindowRect(Rail.Handle, out var rail))
        {
            HidePreview();
            return;
        }
        var node = nodes[hover];
        double scale = VisualTreeHelper.GetDpi(node).DpiScaleX;
        int Px(double value) => (int)Math.Round(value * scale);
        int x = rail.Right - Px(1);
        var size = MeasurePreview(last.Questions[hover].Prompt, Math.Max(1, viewport.Right - x) / scale);
        int height = Px(size.Height);
        int middle = (int)node.PointToScreen(new Point(0, node.ActualHeight / 2)).Y;
        int top = Math.Clamp(middle - height / 2, viewport.Top, Math.Max(viewport.Top, viewport.Bottom - height));
        x -= Px(7); // card shadow
        Preview.Place(new(x, top, x + Px(size.Width), top + height));
    }

    public void Render(DirectoryView view, Guid? selected, ConversationLayout region)
    {
        // Nodes capture their index. A stable prefix is safe even when the tail
        // changes, but prepending or editing must replace every shifted node.
        int shared = 0;
        if (last?.Session == view.Session)
            while (shared < nodes.Count && shared < view.Questions.Length &&
                   last.Questions[shared].Id == view.Questions[shared].Id)
                shared++;
        bool changed = shared != nodes.Count || shared != view.Questions.Length;
        if (changed)
        {
            if (hover >= shared)
                LeaveTimeline();
            double scroll = list.VerticalOffset;
            bool followTail = shared > 0 && shared == nodes.Count && view.HasLocalHistory &&
                              region.ScrollPercent >= 99.99 && scroll >= list.ScrollableHeight &&
                              hover < 0 && !Rail.IsMouseOver;
            Guid? first = last?.Questions.FirstOrDefault()?.Id;
            if (nodes.Count > shared)
            {
                railItems.Children.RemoveRange(shared, nodes.Count - shared);
                nodes.RemoveRange(shared, nodes.Count - shared);
            }
            for (int i = shared; i < view.Questions.Length; i++)
            {
                var b = Node(i);
                nodes.Add(b);
                railItems.Children.Add(b);
            }
            if (shared == 0)
            {
                int offset = view.Questions.TakeWhile(q => q.Id != first).Count();
                list.ScrollToVerticalOffset(offset < nodes.Count ? scroll + Placement.RowHeight * offset : 0);
            }
            else if (followTail)
                list.ScrollToBottom();
        }
        int target = -1;
        active.Clear();
        // A native highlight is a reading hint only. It may cover several questions.
        var strip = region.BuiltIn;
        bool synced = view.Complete && strip != null && strip.Buttons.Length == nodes.Count && !strip.Current.IsEmpty;
        if (synced)
            active.UnionWith(strip!.Current);
        var idle = BrushOf("Tick");
        var current = BrushOf("TickActive");
        for (int i = 0; i < nodes.Count; i++)
        {
            var q = view.Questions[i];
            if (selected == q.Id)
                target = i;
            int local = i - view.WindowStart;
            if (selected == q.Id || (!synced && (uint)local < region.PromptTops.Length &&
                (uint)region.PromptTops[local] < region.Bottom - region.Top))
                active.Add(i);
            if (hover < 0)
            {
                var line = (Border)nodes[i].Content;
                var brush = active.Contains(i) ? current : idle;
                if (line.Background != brush)
                    line.Background = brush;
            }
            if (i >= shared || last!.Questions[i].Prompt != q.Prompt || last.Questions[i].Number != q.Number)
            {
                string label = q.Number.HasValue ? $"第 {q.Number} 条" : "已加载 · " + (i + 1);
                AutomationProperties.SetName(nodes[i], label + "  " + Short(q.Prompt, 112));
            }
        }
        last = view;
        firstQuestion.IsEnabled = view.Complete && !view.Questions.IsEmpty;
        viewport = region;
        if (changed && hover >= 0)
            Highlight(hover, repaint: true);
        if (Preview.IsVisible)
            ShowPreview();
        if (target >= 0 && (target >= shared || marker != selected) && !Rail.IsMouseOver)
        {
            var node = nodes[target];
            node.Dispatcher.BeginInvoke(() =>
            {
                if (node.Parent == railItems && marker == selected && !Rail.IsMouseOver)
                    node.BringIntoView();
            });
        }
        marker = selected;
    }

    internal double Center(Guid? id)
    {
        if (id == null || last == null)
            return Placement.RowHeight / 2.0;
        int index = last.Questions.TakeWhile(q => q.Id != id).Count();
        return index < nodes.Count ? (index + .5) * Placement.RowHeight - list.VerticalOffset : Placement.RowHeight / 2.0;
    }
}
