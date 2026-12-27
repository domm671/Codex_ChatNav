using System;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using ChatNav.Core;

namespace ChatNav.Desktop;

internal sealed partial class NavigatorView
{
    public FloatingWindow Rail { get; } = new("ChatNav · 提问导航");
    public FloatingWindow Panel { get; } = new("ChatNav · 回答目录");
    public event Action<Question>? Select;
    public event Action<Target>? Jump;
    public event Action<Heading>? Fold;
    public event Action<Target, bool>? FoldAll;
    public event Action? FirstQuestion, Dismiss, Retry;
    readonly ScrollViewer outline = Scroll();
    readonly TextBlock footer = Label("", 12), caption = Label("", 12, true), tally = Label("", 11);
    readonly StackPanel entries = new();
    readonly Button action, prompt, answer, toggleAll;
    readonly DockPanel foot = new(), answerRow = new();
    double bodyHeight;
    bool expandAll;
    Question? displayed;
    internal double DesiredHeight => bodyHeight + (foot.Visibility == Visibility.Visible ? 28 : 0);

    static Brush BrushOf(string key) => (Brush)Application.Current.FindResource(key);
    static TextBlock Label(string text, double size = 13, bool bold = false) => new() {
        Text = text, FontSize = size, FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
        VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis
    };

    public static void SetTheme(bool dark)
    {
        var resources = Application.Current.Resources;
        resources.MergedDictionaries.Clear();
        resources.MergedDictionaries.Add(new ResourceDictionary {
            Source = new Uri("pack://application:,,,/ChatNav.Desktop;component/Controls.xaml", UriKind.Absolute)
        });
        void Add(string key, string light, string night)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(dark ? night : light));
            brush.Freeze();
            resources[key] = brush;
        }
        Add("Surface", "#FFFFFF", "#222426");
        Add("Edge", "#E5E5E5", "#454649");
        Add("Ink", "#1A1C1F", "#F4F4F5");
        Add("Muted", "#66686B", "#B5B5B7");
        Add("Tint", "#E5E5E5", "#454649");
        Add("Hover", "#F3F3F3", "#333537");
        Add("Tick", "#D2D3D2", "#535457");
        Add("TickActive", "#767779", "#AAAEB2");
        Add("TickHover", "#1A1C1F", "#F4F4F5");
        Add("PreviewEdge", "#E5E5E5", "#454649");
    }

    static ScrollViewer Scroll() => new() { HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                                            VerticalScrollBarVisibility = ScrollBarVisibility.Hidden, Focusable = false,
                                            CanContentScroll = false };

    static Button ButtonOf(string id, object? content, string hint, Action click)
    {
        var button = new Button { Content = content, Height = 31 };
        AutomationProperties.SetAutomationId(button, id);
        AutomationProperties.SetName(button, hint);
        button.ToolTip = new TextBlock { Text = hint, MaxWidth = 290, TextWrapping = TextWrapping.Wrap };
        button.Click += (_, _) => click();
        return button;
    }

    static Path Icon(string geometry, double size = 14) => new() { Data = Geometry.Parse(geometry),
                                                                   StrokeThickness = 1.5,
                                                                   StrokeStartLineCap = PenLineCap.Round,
                                                                   StrokeEndLineCap = PenLineCap.Round,
                                                                   StrokeLineJoin = PenLineJoin.Round,
                                                                   Width = size,
                                                                   Height = size,
                                                                   HorizontalAlignment = HorizontalAlignment.Center,
                                                                   VerticalAlignment = VerticalAlignment.Center,
                                                                   Stretch = Stretch.Uniform,
                                                                   Stroke = BrushOf("Muted") };

    static Border Card(UIElement child) => new() {
        Margin = new Thickness(7),
        CornerRadius = new CornerRadius(10),
        BorderThickness = new Thickness(1),
        Padding = new Thickness(6),
        Background = BrushOf("Surface"),
        BorderBrush = BrushOf("Edge"),
        Child = child,
        Effect = new DropShadowEffect { BlurRadius = 10, ShadowDepth = 2, Direction = 270,
                                        Color = Colors.Black, Opacity = 0.13 }
    };

    static Border Line() => new() { Height = 1, Margin = new Thickness(5, 6, 5, 6), Background = BrushOf("Edge") };
    static void DockTo(DockPanel dock, UIElement item, Dock side)
    {
        DockPanel.SetDock(item, side);
        dock.Children.Add(item);
    }
    static string Short(string text, int max)
    {
        string line = text.ReplaceLineEndings(" ").Trim();
        return line.Length <= max ? line : line[..max] + "…";
    }

    public NavigatorView()
    {
        foreach (var window in new[] { Rail, Panel, Preview })
        {
            window.FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI, Microsoft YaHei");
            window.Foreground = BrushOf("Ink");
            TextOptions.SetTextFormattingMode(window, TextFormattingMode.Display);
        }
        InitializeTimeline();

        var panel = new DockPanel();
        var top = new DockPanel();
        var close = ButtonOf("Close", Icon("M1,1 L11,11 M11,1 L1,11", 12), "收起目录", () => Dismiss?.Invoke());
        close.Width = 28;
        close.Height = 27;
        DockTo(top, close, Dock.Right);
        caption.Margin = new Thickness(6, 0, 0, 0);
        caption.Foreground = BrushOf("Muted");
        top.Children.Add(caption);
        DockTo(panel, top, Dock.Top);
        prompt = ButtonOf("Prompt", Label(""), "定位用户提问", () =>
        {
            if (displayed != null)
                Jump?.Invoke(displayed.Target);
        });
        prompt.Padding = new Thickness(7, 2, 7, 3);
        DockTo(panel, prompt, Dock.Top);
        DockTo(panel, Line(), Dock.Top);
        toggleAll = ButtonOf("FoldAll", null, "展开全部", () =>
        {
            if (displayed?.Headings.FirstOrDefault(h => h.HasChildren) is {} branch)
                FoldAll?.Invoke(branch.Target, expandAll);
        });
        toggleAll.Foreground = BrushOf("Muted");
        toggleAll.Height = 28;
        DockTo(answerRow, toggleAll, Dock.Right);
        tally.Foreground = BrushOf("Muted");
        tally.Margin = new Thickness(5, 0, 0, 0);
        var jumpRow = new StackPanel { Orientation = Orientation.Horizontal };
        jumpRow.Children.Add(Icon("M2,3 H14 M4,10 L8,6 12,10 M8,6 V16", 14));
        var jumpLabel = Label("回答开头", 13, true);
        jumpLabel.Margin = new Thickness(8, 0, 0, 0);
        jumpRow.Children.Add(jumpLabel);
        answer = ButtonOf("Answer", jumpRow, "定位回答开头",
                          () =>
                          {
                              if (displayed?.Answer is {} a)
                                  Jump?.Invoke(a);
                          });
        answer.Height = 28;
        DockTo(answerRow, answer, Dock.Left);
        answerRow.Children.Add(tally);
        DockTo(panel, answerRow, Dock.Top);

        footer.Foreground = BrushOf("Muted");
        footer.Margin = new Thickness(6, 0, 2, 0);
        action = ButtonOf("Continue", Label("继续查找", 12, true), "继续查找目标", () => Retry?.Invoke());
        action.Foreground = BrushOf("Muted");
        action.Height = 24;
        DockTo(foot, action, Dock.Right);
        foot.Children.Add(footer);
        foot.Height = 28;
        DockTo(panel, foot, Dock.Bottom);

        outline.Content = entries;
        panel.Children.Add(outline);
        Panel.Content = Card(panel);
        SetStatus("");
    }

    public void SetStatus(string text, bool retry = false)
    {
        foot.Visibility = retry || (text.Length > 0 && text != "已定位到原文") ? Visibility.Visible : Visibility.Collapsed;
        footer.Text = text;
        footer.ToolTip = footer.Text;
        action.Visibility = retry ? Visibility.Visible : Visibility.Collapsed;
    }

    // Each click handler owns exactly one immutable heading. Reuse the line only
    // if the full target (including revision, path and occurrence) still agrees.
    sealed class HeadingLine(Heading item, Button link, Button? arrow) : DockPanel
    {
        public Heading Item { get; } = item;
        public void Renumber(int ordinal)
        {
            AutomationProperties.SetAutomationId(link, "Heading-" + ordinal);
            if (arrow != null)
                AutomationProperties.SetAutomationId(arrow, "Fold-" + ordinal);
        }
    }

    HeadingLine MakeLine(Heading item, int ordinal)
    {
        Button? arrow = null;
        if (item.HasChildren)
        {
            arrow = ButtonOf("Fold-" + ordinal, Icon(item.Expanded ? "M1,2 L6,7 11,2" : "M3,1 L8,6 3,11", 9),
                             item.Expanded ? "折叠子标题" : "展开子标题", () => Fold?.Invoke(item));
            arrow.Width = 24;
            arrow.Height = 24;
            arrow.Padding = new Thickness(0);
        }
        var text = Label(item.Path.Title, 13, item.Path.Depth == 1);
        var link = ButtonOf("Heading-" + ordinal, text, Short(item.Path.Title, 240), () => Jump?.Invoke(item.Target));
        link.Height = 28;
        link.Padding = new Thickness(item.HasChildren ? 4 : 28, 0, 6, 0);
        if (item.Path.Depth > 1)
            link.Foreground = BrushOf("Muted");
        var line = new HeadingLine(item, link, arrow) { Height = 29 };
        for (int i = 1; i < Math.Min(6, item.Path.Depth); i++)
        {
            var guide = new Border { Width = 16, Child = new Border {
                Width = 1, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0,0,4,0),
                Background = BrushOf("Edge") } };
            DockTo(line, guide, Dock.Left);
        }
        if (arrow != null)
            DockTo(line, arrow, Dock.Left);
        line.Children.Add(link);
        return line;
    }

    void UpdateLines(Heading[] visible, bool keep)
    {
        // Folding a branch changes a single contiguous range. Keep both sides
        // attached and remove hidden descendants rather than caching controls.
        var lines = entries.Children;
        int oldCount = lines.Count;
        int limit = keep ? Math.Min(oldCount, visible.Length) : 0;
        int start = 0, tail = 0;
        while (start < limit && lines[start] is HeadingLine first && first.Item == visible[start])
            start++;
        while (start + tail < limit && lines[oldCount - 1 - tail] is HeadingLine last &&
               last.Item == visible[visible.Length - 1 - tail])
            tail++;
        if (start + tail == 0)
            lines.Clear();
        else if (oldCount > start + tail)
            lines.RemoveRange(start, oldCount - start - tail);
        int end = visible.Length - tail;
        for (int i = start; i < end; i++)
        {
            var line = MakeLine(visible[i], i + 1);
            if (tail == 0)
                lines.Add(line);
            else
                lines.Insert(i, line);
        }
        if (oldCount != visible.Length)
            for (int i = end; i < visible.Length; i++)
                ((HeadingLine)lines[i]).Renumber(i + 1);
    }

    public void ShowQuestion(Question q, string title, bool verifying = false)
    {
        caption.Text = verifying ? title + " · 核对中" : title;
        prompt.IsEnabled = answerRow.IsEnabled = entries.IsEnabled = !verifying;
        bool keep = displayed?.Id == q.Id && displayed.Target == q.Target;
        bool samePrompt = keep && displayed!.Prompt == q.Prompt;
        if (samePrompt && displayed!.Answer == q.Answer && displayed.Headings.SequenceEqual(q.Headings))
            return;
        displayed = q;
        if (!samePrompt)
        {
            var snippet = Label(q.Prompt.Length == 0 ? "用户提问" : Short(q.Prompt, 158), 14, true);
            snippet.TextWrapping = TextWrapping.Wrap;
            snippet.LineHeight = 21;
            snippet.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
            snippet.MaxHeight = 42;
            snippet.Measure(new Size(Placement.PanelWidth - 42, 42));
            prompt.Height = snippet.DesiredSize.Height + 5;
            prompt.Content = snippet;
            prompt.ToolTip =
                new TextBlock { Text = Short(q.Prompt, 250), TextWrapping = TextWrapping.Wrap, MaxWidth = 280 };
        }
        answer.IsEnabled = q.Answer != null;
        tally.Text = q.Headings.Length + " 个标题";
        expandAll = q.Headings.Any(h => h.HasChildren && !h.Expanded);
        string actionText = expandAll ? "全部展开" : "全部收起";
        if (toggleAll.Content is not TextBlock label || label.Text != actionText)
        {
            toggleAll.Content = Label(actionText, 12);
            AutomationProperties.SetName(toggleAll, actionText);
            toggleAll.ToolTip = null;
        }
        toggleAll.Visibility = q.Headings.Any(h => h.HasChildren) ? Visibility.Visible : Visibility.Collapsed;
        var visible = q.VisibleHeadings().ToArray();
        UpdateLines(visible, keep);
        if (visible.Length == 0)
        {
            var empty = Label(q.Answer == null ? "等待回答…" : "本轮回答没有标题", 12);
            empty.HorizontalAlignment = HorizontalAlignment.Center;
            empty.Height = 35;
            empty.Foreground = BrushOf("Muted");
            entries.Children.Add(empty);
        }
        if (!keep)
            outline.ScrollToTop();
        bodyHeight = 28 + 27 + prompt.Height + 13 + 28 + (visible.Length == 0 ? 35 : Math.Min(12, visible.Length) * 29);
    }

    // Hidden windows still own their controls and the last immutable directory.
    // A brief focus change can keep both if the next capture is the same session.
    internal void ReleaseConversation(Guid? keepSession = null)
    {
        if (keepSession.HasValue && (last == null || last.Session == keepSession) &&
            (displayed == null || displayed.Target.Session == keepSession))
            return;
        LeaveTimeline();
        last = null;
        viewport = null;
        marker = null;
        active.Clear();
        nodes.Clear();
        railItems.Children.Clear();
        firstQuestion.IsEnabled = false;
        previewText.Text = "";
        displayed = null;
        entries.Children.Clear();
        prompt.Content = prompt.ToolTip = null;
        caption.Text = tally.Text = "";
        bodyHeight = 0;
    }

    internal void Close()
    {
        LeaveTimeline();
        Preview.Close();
        Rail.Close();
        Panel.Close();
    }
}
