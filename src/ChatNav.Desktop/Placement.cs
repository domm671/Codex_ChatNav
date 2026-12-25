using System;
using ChatNav.Windows;

namespace ChatNav.Desktop;

internal readonly record struct Placement(Native.Rect Rail, Native.Rect Panel)
{
    internal const int RowHeight = 10, RailWidth = 36, PanelWidth = 322 + 14;
    internal static Native.Rect BesideButton(ConversationLayout region, Native.Rect host, double scale,
                                              double desiredHeight, NavigationButton button)
    {
        int Px(double value) => (int)Math.Round(value * scale);
        int left = Math.Max(button.Right, region.BuiltIn!.Right);
        int top = Math.Max(region.Top, host.Top) + Px(8);
        int bottom = Math.Min(region.Bottom, host.Bottom) - Px(8);
        int width = Math.Min(Px(PanelWidth), Math.Min(region.Right, host.Right) - left);
        int height = Math.Min(Px(desiredHeight), bottom - top);
        if (width < Px(128) || height < Px(120))
            return default;
        var y = Math.Clamp((button.Top + button.Bottom) / 2 - Px(48), top, bottom - height);
        return new(left, y, left + width, y + height);
    }

    internal static Placement Calculate(ConversationLayout region, Native.Rect host, double scale, int rowCount,
                                        double desiredPanelHeight, double selectedCenter)
    {
        int Px(double dip) => (int)Math.Round(dip * scale);
        int left = Math.Max(region.Left, host.Left), right = Math.Min(region.Right, host.Right);
        int top = Math.Max(region.Top, host.Top) + Px(8), bottom = Math.Min(region.Bottom, host.Bottom) - Px(8);
        if (rowCount < 1 || right - left < Px(188) || bottom - top < Px(120))
            return default;
        int width = Px(RailWidth);
        int x = left + Px(16);
        int available = bottom - top;
        int Height(int space) => (int)Math.Ceiling(Math.Min(rowCount, Math.Floor(space / (RowHeight * scale))) *
                                                   RowHeight * scale);
        int railHeight = Height(available);
        int y = top + (available - railHeight) / 2;
        // Manual fallback must leave the original controls clickable.
        if (region.BuiltIn is {} nav && x < nav.Right && x + width > nav.Left)
        {
            if (nav.Right + width < region.TextLeft && nav.Right + width + Px(120) < right)
                x = nav.Right;
            else
            {
                int above = nav.Top - top - Px(4), below = bottom - nav.Bottom - Px(4);
                if (Math.Max(above, below) >= Px(RowHeight))
                {
                    railHeight = Height(Math.Max(above, below));
                    y = above >= below ? nav.Top - railHeight - Px(4) : nav.Bottom + Px(4);
                }
                else if (nav.Right + width + Px(120) <= right)
                    x = nav.Right;
                else
                    return default;
            }
        }
        int panelX = x + width;
        int panelWidth = Math.Min(Px(PanelWidth), right - panelX);
        int panelHeight = Math.Min(Px(desiredPanelHeight), available);
        int panelY = Math.Clamp(y + Px(selectedCenter - 48), top, bottom - panelHeight);
        return new(new(x, y, x + width, y + railHeight), new(panelX, panelY, panelX + panelWidth, panelY + panelHeight));
    }
}
