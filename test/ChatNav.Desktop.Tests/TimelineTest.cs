using System;
using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using ChatNav.Core;
using ChatNav.Desktop;
using ChatNav.Windows;

internal static class TimelineTest
{
    [DllImport("user32.dll")] static extern bool GetCursorPos(out Native.Point position);
    [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(Native.Point position);
    [DllImport("user32.dll")] static extern void mouse_event(uint flags, uint x, uint y, uint data, UIntPtr info);

    static void Check(bool ok, string test)
    {
        if (!ok)
            throw new InvalidOperationException(test);
        Console.WriteLine("PASS " + test);
    }

    // No real chat is attached. Exercise actual hit testing on a transparent WPF HWND.
    internal static async Task Run()
    {
        NavigatorView.SetTheme(false);
        var ui = new NavigatorView();
        var host = Native.GetForegroundWindow();
        Check(GetCursorPos(out var initial), "cursor position");
        var point = initial;
        var area = System.Windows.Forms.Screen.FromPoint(new(initial.X, initial.Y)).WorkingArea;
        var bounds = new Native.Rect(area.Left, area.Top, area.Right, area.Bottom);
        double scale = Native.GetDpiForWindow(host) / 96.0;
        bool Safe() => GetCursorPos(out var current) && current == point && Native.GetForegroundWindow() == host &&
                       !Native.Down(1) && !Native.Down(2);
        try
        {
            foreach (var count in new[] { 1, 2, 4 })
            {
                var session = Guid.NewGuid();
                var index = new ConversationIndex(session);
                var parts = ImmutableArray.CreateBuilder<Part>();
                for (int i = 0; i < count; i++)
                {
                    parts.Add(new(PartKind.User, -1));
                    parts.Add(new(PartKind.Text, i, "提问 " + (i + 1)));
                    parts.Add(new(PartKind.Assistant, -1));
                    parts.Add(new(PartKind.Heading, i + 5, "测试标题", 2));
                }
                index.Apply(new(session, 1, true, true, parts.ToImmutable()));
                var data = index.Export();
                var region = new ConversationLayout(session, 1, bounds.Left + bounds.Width / 3, bounds.Top,
                    bounds.Right, bounds.Bottom, bounds.Left + bounds.Width / 2, 0, count);
                var place = Placement.Calculate(region, bounds, scale, count, 247, 5);
                Guid? selected = null;
                void Open(Question item)
                {
                    selected = item.Id;
                    ui.ShowQuestion(item, "测试");
                    ui.Panel.Place(place.Panel);
                }
                ui.Select += Open;
                ui.Render(data, data.Questions[0].Id, region);
                ui.Rail.Place(place.Rail);
                await Task.Delay(220);
                async Task Move(int ordinal)
                {
                    Check(Safe(), "pointer idle and focus preserved");
                    point = new(place.Rail.Right - 3, place.Rail.Top + (int)((ordinal + .5) * 10 * scale));
                    Check(WindowFromPoint(point) == ui.Rail.Handle && SetCursorPos(point.X, point.Y),
                          $"row {ordinal+1}/{count} accepts input beyond visible stroke");
                    await Task.Delay(170);
                    Check(Safe() && ui.Preview.IsVisible && Native.GetWindowRect(ui.Preview.Handle, out var rect) &&
                          Math.Abs(rect.Top + rect.Height / 2 - point.Y) <= 2 &&
                          Math.Abs(rect.Left - (place.Rail.Right - 8 * scale)) <= 2, "anchored preview");
                }
                if (count > 1)
                    await Move(count - 1);
                await Move(0);
                Check(Safe() && WindowFromPoint(point) == ui.Rail.Handle && ui.Rail.IsMouseOver, "test window hit");
                mouse_event(2, 0, 0, 0, UIntPtr.Zero);
                mouse_event(4, 0, 0, 0, UIntPtr.Zero);
                await Task.Delay(150);
                Check(selected == data.Questions[0].Id && ui.Panel.IsVisible && !ui.Preview.IsVisible &&
                      Safe(), $"click row 1 of {count}, show panel, retain focus");
                ui.Select -= Open;
                ui.Panel.Hide();
                if (count == 4)
                {
                    Check(Safe() && WindowFromPoint(point) == ui.Rail.Handle, "context target");
                    mouse_event(8, 0, 0, 0, UIntPtr.Zero);
                    mouse_event(16, 0, 0, 0, UIntPtr.Zero);
                    await Task.Delay(200);
                    Check(ui.Rail.ContextMenu.IsOpen && !ui.Preview.IsVisible && Safe(), "history menu without activation");
                    ui.Rail.ContextMenu.IsOpen = false;
                }
                ui.Rail.Hide();
                Check(!ui.Preview.IsVisible, "preview hidden");
            }
        }
        finally
        {
            ui.Close();
            if (Safe())
                SetCursorPos(initial.X, initial.Y);
        }
    }
}
