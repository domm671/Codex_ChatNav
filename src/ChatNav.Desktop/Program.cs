using System;
using System.Drawing;
using System.Threading;
using System.Windows;
using ChatNav.Windows;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace ChatNav.Desktop;

internal static class Program
{
    internal static Forms.ToolStripMenuItem HistoryStatusItem(HistoryQueue queue, Action<string> notify)
    {
        var item = new Forms.ToolStripMenuItem("查看普通对话目录数量");
        item.Click += (_, _) => notify($"内存中有 {queue.History.CountChats} 个普通对话目录。{queue.Status}");
        return item;
    }

    [STAThread]
    static void Main()
    {
        using var instance = new Mutex(true, @"Local\ChatNav.Desktop.1", out bool first);
        if (!first)
            return;
        Forms.Application.SetHighDpiMode(Forms.HighDpiMode.PerMonitorV2);
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        static bool SystemDark() => Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                                                      "AppsUseLightTheme", 1) is 0;
        bool dark = SystemDark();
        NavigatorView.SetTheme(dark);
        var queue = new HistoryQueue();
        var controller = new OverlayController(queue);
        using var resident = new ResidentHistory(queue);
        using var icon = MakeIcon();
        using var tray = new Forms.NotifyIcon { Icon = icon, Text = "ChatNav · 对话导航", Visible = true };
        using var menu = new Forms.ContextMenuStrip();
        var toggle = menu.Items.Add("暂停导航");
        var native = new Forms.ToolStripMenuItem("优先使用官方导航条") { Checked = true, CheckOnClick = true };
        menu.Items.Add(native);
        native.Click += (_, _) => controller.SetNative(native.Checked);
        var follow = new Forms.ToolStripMenuItem("跟随系统主题") { Checked = true, CheckOnClick = true };
        menu.Items.Add(follow);
        var theme = menu.Items.Add(dark ? "切换浅色" : "切换深色");
        var auto = new Forms.ToolStripMenuItem("自动补全普通对话（临时副窗口）") { Checked = true, CheckOnClick = true };
        menu.Items.Add(auto);
        auto.Click += (_, _) => queue.Enabled = auto.Checked;
        var clear = menu.Items.Add("清空普通对话目录");
        menu.Items.Add(HistoryStatusItem(queue, Notify));
        var quit = menu.Items.Add("退出 ChatNav");
        void Watch() => controller.Report += message =>
            tray.ShowBalloonTip(1800, "ChatNav", message, Forms.ToolTipIcon.Info);
        Watch();
        void Notify(string text) => tray.ShowBalloonTip(3500, "ChatNav", text, Forms.ToolTipIcon.Info);
        clear.Click += (_, _) =>
        {
            queue.Clear();
            Notify("已清空内存中的普通对话目录");
        };
        void Toggle()
        {
            controller.Toggle();
            toggle.Text = controller.Paused ? "恢复导航" : "暂停导航";
            tray.Text = controller.Paused ? "ChatNav · 已暂停" : "ChatNav · 对话导航";
        }
        toggle.Click += (_, _) => Toggle();
        void ApplyTheme(bool next)
        {
            if (dark == next || app.Dispatcher.HasShutdownStarted)
                return;
            bool paused = controller.Paused;
            controller.Dispose();
            dark = next;
            theme.Text = dark ? "切换浅色" : "切换深色";
            NavigatorView.SetTheme(dark);
            controller = new OverlayController(queue);
            if (!native.Checked)
                controller.SetNative(false);
            Watch();
            if (paused)
                controller.Toggle();
        }
        void SyncTheme()
        {
            if (follow.Checked)
                ApplyTheme(SystemDark());
        }
        void PreferenceChanged(object sender, UserPreferenceChangedEventArgs e) =>
            app.Dispatcher.BeginInvoke(SyncTheme);
        SystemEvents.UserPreferenceChanged += PreferenceChanged;
        follow.Click += (_, _) => SyncTheme();
        theme.Click += (_, _) =>
        {
            follow.Checked = false;
            ApplyTheme(!dark);
        };
        tray.DoubleClick += (_, _) => Toggle();
        tray.ContextMenuStrip = menu;
        quit.Click += (_, _) => app.Shutdown();
        try
        {
            app.Run();
        }
        finally
        {
            SystemEvents.UserPreferenceChanged -= PreferenceChanged;
            tray.Visible = false;
            controller.Dispose();
        }
    }

    private static Icon MakeIcon()
    {
        using var bitmap = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bitmap);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using var green = new SolidBrush(Color.FromArgb(8, 127, 111));
        g.FillEllipse(green, 0, 0, 32, 32);
        using var pen = new Pen(Color.White, 2.4f);
        for (int y = 10; y <= 22; y += 6)
        {
            g.FillEllipse(Brushes.White, 7, y - 1.5f, 3, 3);
            g.DrawLine(pen, 13, y, y == 22 ? 21 : 25, y);
        }
        var handle = bitmap.GetHicon();
        try
        {
            using var borrowed = Icon.FromHandle(handle);
            return (Icon)borrowed.Clone();
        }
        finally
        {
            Native.DestroyIcon(handle);
        }
    }
}
