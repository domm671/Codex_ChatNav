using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;

namespace ChatNav.Core;

// In-memory outlines from verified secondary ChatGPT windows.
public sealed class ChatHistory
{
    private sealed record Outline(Guid Id, string Title, ImmutableArray<Message> Rows,
                                  Dictionary<string, string[]> Aliases);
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
    public void AcceptReplica(DirectoryView view, Frame active, string title, int? nativeCount)
    {
        if (!view.Complete || view.Session == active.Session || view.Questions.IsEmpty || active.HasLocalHistory ||
            string.IsNullOrWhiteSpace(title))
            throw new InvalidDataException("Incomplete secondary directory");
        // Logical UTF-16 character budget, independent of CLR object overhead.
        long size = title.Length;
        void CheckSize()
        {
            if (size <= maxCharacters) return;
            lock (gate)
                if (FindGroup(title) is {} stale) Remove(stale);
            throw new InvalidDataException("Secondary directory exceeds cache budget");
        }
        var id = Guid.NewGuid();
        var aliases = new Dictionary<string, string[]>();
        var rows = ImmutableArray.CreateBuilder<Message>();
        foreach (var q in view.Questions)
        {
            size += q.Prompt.Length;
            foreach (var heading in q.Headings) size += heading.Path.Title.Length;
            CheckSize();
            var prompt = CodexHistory.Normalize(q.Prompt);
            if (prompt.Length == 0) throw new InvalidDataException("Missing prompt");
            var key = $"{id:D}/{rows.Count}";
            size += (long)key.Length + prompt.Length;
            CheckSize();
            aliases.Add(key, [prompt]);
            rows.Add(new(q.Prompt, key, null, null, -1, q.Answer == null ? null : -1,
                q.Headings.Select(h => new Section(h.Path, -1)).ToImmutableArray()));
        }
        var item = new Outline(id, title, rows.ToImmutable(), aliases);
        if (!CodexHistory.Match(active, nativeCount, item.Id, item.Rows, item.Aliases, ordinary: true).HasLocalHistory)
            throw new InvalidDataException("Snapshot does not match active conversation");
        lock (gate)
        {
            var previous = FindGroup(title);
            var items = previous?.Value.Items ?? [];
            size += previous?.Value.Characters ?? 0;
            if (previous != null) Remove(previous);
            // If this entire group cannot fit, invalidate just that group and
            // report failure to the resident reader before evicting other titles.
            if (items.Length >= maxOutlines || size > maxCharacters)
                throw new InvalidDataException("Related directories exceed cache budget");
            var group = new Group(previous?.Value.Key ?? GroupKey(title).ToString(), items.Add(item), size);
            while (count + group.Items.Length > maxOutlines || characters + size > maxCharacters)
                Remove(recent.Last!);
            groups.Add(group.Key, recent.AddFirst(group));
            count += group.Items.Length;
            characters += size;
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
