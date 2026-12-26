using System;
using System.Collections.Generic;

namespace ChatNav.Windows;

// Per-turn UIA groups in the ordinary client. Coordinates are content bounds,
// not the visible scroll viewport. Virtual spacers leave large gaps at either end.
public readonly record struct TurnBounds(int Top, int Bottom);
public sealed class OrdinaryLayout
{
    public readonly List<TurnBounds> Turns = new();
    public TurnBounds Container;
    public TurnBounds? StartSeparator;
    public bool Ambiguous;

    public bool CoversAll(int prompts, int? nativeCount, double scale)
    {
        var edges = Boundaries(prompts, scale);
        return edges is (true, true) && (nativeCount == null || nativeCount == prompts);
    }

    // An unproven boundary is not evidence of another turn. In particular a
    // streaming answer can scroll, resize and leave a large blank area below it.
    public bool NeedsReplica(int prompts, int? nativeCount, double scale, bool atStart, bool atEnd)
    {
        if (atStart && atEnd || Boundaries(prompts, scale) is not {} edges)
            return false;
        if (nativeCount.HasValue)
            return nativeCount.Value > prompts;

        // Allow for the header (96 DIP) and normal inter-turn gap (48 DIP).
        bool prefix = !atStart && !edges.Start && (long)Turns[0].Top - Container.Top > 144 * scale;
        bool suffix = prompts > 1 && !atEnd && !edges.End && (long)Container.Bottom - Turns[^1].Bottom > 144 * scale;
        return prefix || suffix;
    }

    public (bool Start, bool End)? Boundaries(int prompts, double scale)
    {
        if (Ambiguous || prompts == 0 || Turns.Count != prompts || Container.Bottom <= Container.Top)
            return null;
        bool first = StartSeparator is {} start && Math.Abs((long)start.Top - Container.Top) <= 2 * scale &&
                     start.Bottom > start.Top && start.Bottom - start.Top <= 96 * scale &&
                     Turns[0].Top - start.Bottom >= -2 * scale && Turns[0].Top - start.Bottom <= 48 * scale;
        int last = Turns[0].Top;
        foreach (var row in Turns)
        {
            long gap = (long)row.Top - last;
            if (row.Bottom <= row.Top || gap < -2 * scale || gap > 48 * scale)
                return null;
            last = row.Bottom;
        }
        return (first, Math.Abs((long)Container.Bottom - last) <= 3 * scale);
    }
}
