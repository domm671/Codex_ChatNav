using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

namespace ChatNav.Core;

// In-memory outlines assembled while browsing an ordinary ChatGPT conversation.
public sealed class ChatHistory
{
    private sealed record Outline(Guid Id, Guid Source, string Title, ImmutableArray<Message> Rows,
                                  Dictionary<string, string[]> Aliases, long Characters);
    private sealed record Group(string Key, ImmutableArray<Outline> Items, long Characters);
    private const string Prefix = "ChatGPT - ", Suffix = " - ChatGPT";
    private readonly object gate = new();
    private readonly Dictionary<string, LinkedListNode<Group>> groups = new(StringComparer.Ordinal);
    private readonly LinkedList<Group> recent = new();
    private readonly int maxOutlines, maxCharacters;
    private int count;
    private long characters;
    public int CountChats { get { lock (gate) return count; } }

    public ChatHistory() : this(64, 2_000_000) { }

    public ChatHistory(int maxOutlines, int maxCharacters)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxOutlines);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxCharacters);
        this.maxOutlines = maxOutlines;
        this.maxCharacters = maxCharacters;
    }

    public void Clear()
    {
        lock (gate)
        {
            groups.Clear();
            recent.Clear();
            count = 0;
            characters = 0;
        }
    }

    // Evict related titles together so removing one ambiguous candidate cannot
    // make another appear unique. Only TitleMatches authorizes a lookup.
    private static ReadOnlySpan<char> GroupKey(ReadOnlySpan<char> title)
    {
        while (title.StartsWith(Prefix, StringComparison.Ordinal)) title = title[Prefix.Length..];
        while (title.EndsWith(Suffix, StringComparison.Ordinal)) title = title[..^Suffix.Length];
        // The two wrappers can share the middle space in "ChatGPT - - ChatGPT".
        return title.SequenceEqual("ChatGPT -") ? "- ChatGPT" : title;
    }

    private LinkedListNode<Group>? FindGroup(string title) =>
        groups.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(GroupKey(title), out var node) ? node : null;

    private void Remove(LinkedListNode<Group> node)
    {
        groups.Remove(node.Value.Key);
        recent.Remove(node);
        count -= node.Value.Items.Length;
        characters -= node.Value.Characters;
    }

    // Already rendered UIA text must not go through a Markdown parser a second time.
    public bool TryRemember(DirectoryView view, Frame active, string title, int? nativeCount)
    {
        if (!view.Complete || view.Session != active.Session || view.Sequence != active.Sequence ||
            view.HasLocalHistory || active.HasLocalHistory || view.Questions.IsDefaultOrEmpty ||
            string.IsNullOrWhiteSpace(title) || nativeCount.HasValue && nativeCount != view.Questions.Length)
            return false;
        // Logical UTF-16 character budget, independent of CLR object overhead.
        long size = title.Length;
        bool Fits()
        {
            if (size <= maxCharacters) return true;
            lock (gate)
                if (FindGroup(title) is {} stale) Remove(stale);
            return false;
        }
        var id = Guid.NewGuid();
        var aliases = new Dictionary<string, string[]>();
        var rows = ImmutableArray.CreateBuilder<Message>();
        foreach (var q in view.Questions)
        {
            size += q.Prompt.Length;
            foreach (var heading in q.Headings) size += heading.Path.Title.Length;
            if (!Fits()) return false;
            var prompt = CodexHistory.Normalize(q.Prompt);
            if (prompt.Length == 0) return false;
            var key = $"{id:D}/{rows.Count}";
            size += (long)key.Length + prompt.Length;
            if (!Fits()) return false;
            aliases.Add(key, [prompt]);
            rows.Add(new(q.Prompt, key, null, null, -1, q.Answer == null ? null : -1,
                q.Headings.Select(h => new Section(h.Path, -1)).ToImmutableArray()));
        }
        var item = new Outline(id, active.Session, title, rows.ToImmutable(), aliases, size);
        var match = CodexHistory.Match(active, nativeCount, id, item.Rows, aliases, ordinary: true);
        if (match.VerifiedLocal?.Offset != view.WindowStart)
            return false;
        lock (gate)
        {
            var previous = FindGroup(title);
            var items = previous?.Value.Items ?? [];
            size += previous?.Value.Characters ?? 0;
            if (previous != null) Remove(previous);
            // Streaming changes replace this visit's snapshot. Other visits with
            // the same title remain distinct candidates until uniquely matched.
            for (int i = 0; i < items.Length; i++)
            {
                if (items[i].Source != active.Session) continue;
                size -= items[i].Characters;
                items = items.RemoveAt(i);
                break;
            }
            if (items.Length >= maxOutlines || size > maxCharacters)
                return false;
            var group = new Group(previous?.Value.Key ?? GroupKey(title).ToString(), items.Add(item), size);
            while (count + group.Items.Length > maxOutlines || characters + size > maxCharacters)
                Remove(recent.Last!);
            groups.Add(group.Key, recent.AddFirst(group));
            count += group.Items.Length;
            characters += size;
            return true;
        }
    }

    private static bool TitleMatches(string title, string candidate) =>
        candidate == title ||
        (title.StartsWith(Prefix, StringComparison.Ordinal) && title.AsSpan(Prefix.Length).SequenceEqual(candidate)) ||
        (title.EndsWith(Suffix, StringComparison.Ordinal) && title.AsSpan()[..^Suffix.Length].SequenceEqual(candidate));

    public Frame Enrich(Frame frame, string title, int? nativeCount)
    {
        if (frame.HasLocalHistory || string.IsNullOrWhiteSpace(title))
            return frame;
        LinkedListNode<Group>? node;
        lock (gate)
            node = FindGroup(title);
        if (node == null) return frame;
        Frame? result = null;
        foreach (var c in node.Value.Items)
        {
            // Do not replace a live, scroll-assembled index with its own copy.
            if (c.Source == frame.Session) return frame;
            if (!TitleMatches(title, c.Title)) continue;
            var match = CodexHistory.Match(frame, nativeCount, c.Id, c.Rows, c.Aliases, ordinary: true);
            if (!match.HasLocalHistory)
                continue;
            if (result != null)
                return frame;
            result = match;
        }
        if (result == null) return frame;
        lock (gate)
        {
            // Insertions replace the entire node. Never publish a stale match.
            if (node.List == null) return frame;
            if (node != recent.First)
            {
                recent.Remove(node);
                recent.AddFirst(node);
            }
            return result;
        }
    }
}
