using System;
using ChatNav.Core;
using ChatNav.Windows;

namespace ChatNav.Desktop;

// A selection is valid only for a matched press and release and a fresh host snapshot.
// The highlighted item(s) are deliberately not used as evidence of a click.
internal readonly record struct NativeSelection(Guid Session, int Count, int Index, NavigationButton Bounds)
{
    public static NativeSelection? Hit(ConversationLayout? layout, Native.Point point)
    {
        if (layout?.BuiltIn is not {} strip || point.X < strip.Left || point.X >= strip.Right ||
            point.Y < strip.Top || point.Y >= strip.Bottom)
            return null;
        NativeSelection? result = null;
        for (int i = 0; i < strip.Buttons.Length; i++)
        {
            var button = strip.Buttons[i];
            if (!button.Contains(point.X, point.Y))
                continue;
            if (result.HasValue)
                return null;
            result = new(layout.Session, strip.Buttons.Length, i, button);
        }
        return result;
    }

    // The strip can gain a button before the corresponding prompt arrives. Keep
    // observing the click, but do not bind it to the previous end of the chat.
    private bool CanMap(ConversationLayout layout, DirectoryView view) =>
        CanReuse(layout, view) && Session == view.Session && (uint)Index < Count &&
        (!view.Complete || Math.Max(Count, layout.BuiltIn!.Buttons.Length) <= view.Questions.Length);

    // Before scrolling, the current viewport is not evidence of the target.
    // Only a complete one-to-one map or the already visible tail is unambiguous.
    public Question? Preview(ConversationLayout layout, DirectoryView view)
    {
        if (!CanMap(layout, view) ||
            layout.BuiltIn!.Buttons.Length != Count || layout.BuiltIn.Buttons[Index] != Bounds)
            return null;
        if (view.Complete && view.Questions.Length == Count)
            return view.Questions[Index];
        return Index == Count - 1 && layout.ScrollPercent >= 99.99 && view.EndKnown && !view.Questions.IsEmpty
            ? view.Questions[^1] : null;
    }

    public Question? Resolve(ConversationLayout layout, DirectoryView view, double scale) =>
        Resolve(layout, view, scale, out _);

    public Question? Resolve(ConversationLayout layout, DirectoryView view, double scale, out bool atPrompt)
    {
        atPrompt = false;
        if (!CanMap(layout, view) || layout.BuiltIn is not {} strip ||
            (strip.Buttons.Length == Count && strip.Buttons[Index] != Bounds))
            return null;
        if (strip.Buttons.Length < Count)
        {
            // Returning to the tail can evict the oldest page. Only the observed
            // end is a safe anchor when the clicked button no longer exists.
            if (Index == Count - 1 && layout.ScrollPercent >= 99.99 && view.EndKnown && !view.Questions.IsEmpty)
                return view.Questions[^1];
            return null;
        }
        if (view.Complete && view.Questions.Length == Count && strip.Buttons.Length == Count)
            return view.Questions[Index];

        // When Chromium prepends history the original number can refer to a different
        // question. The actual landing point is stronger evidence than that number.
        int found = -1;
        for (int i = 0; i < layout.PromptTops.Length; i++)
        {
            int y = layout.PromptTops[i];
            if (y < 0 || y > 56 * scale)
                continue;
            if (found >= 0)
                return null;
            found = view.WindowStart + i;
        }
        if (Index == Count - 1 && layout.ScrollPercent >= 99.99 && view.EndKnown && !view.Questions.IsEmpty)
            return view.Questions[^1];
        if (found >= 0 && found < view.Questions.Length)
        {
            // A new scrollbar/strip can be published one frame before the new text.
            // A prepended page can shift the clicked ordinal only by its added size.
            if (view.Complete && (found < Index || found > Index + view.Questions.Length - Count))
                return null;
            atPrompt = true;
            return view.Questions[found];
        }
        // Close to the bottom the last question may not be able to scroll to the top.
        if (layout.ScrollPercent >= 99.99 && view.EndKnown)
        {
            int tail = view.Questions.Length - (Count - Index);
            if (tail >= view.WindowStart && tail < view.WindowStart + layout.LoadedCount)
                return view.Questions[tail];
        }
        return null;
    }

    // Prefer the WPF rail while native buttons lag behind a verified Codex
    // index. Ordinary chats may legitimately expose only the mounted range.
    public static bool CanReuse(ConversationLayout? layout, DirectoryView? view) =>
        layout?.BuiltIn is {} strip && view != null && layout.Session == view.Session &&
        layout.Sequence == view.Sequence && strip.Buttons.Length > 0 && strip.Buttons.Length >= layout.LoadedCount &&
        (!view.HasLocalHistory || strip.Buttons.Length >= view.Questions.Length);
}
