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
    private readonly object gate = new();
    private readonly List<Outline> outlines = new();
    public int CountChats { get { lock (gate) return outlines.Count; } }

    public void Clear()
    {
        lock (gate)
            outlines.Clear();
    }

    // Already rendered UIA text must not go through a Markdown parser a second time.
    public void AcceptReplica(DirectoryView view, Frame active, string title, int? nativeCount)
    {
        if (!view.Complete || view.Session == active.Session || view.Questions.IsEmpty ||
            string.IsNullOrWhiteSpace(title))
            throw new InvalidDataException("Incomplete secondary directory");
        var id = Guid.NewGuid();
        var aliases = new Dictionary<string, string[]>();
        var rows = ImmutableArray.CreateBuilder<Message>();
        foreach (var q in view.Questions)
        {
            var prompt = CodexHistory.Normalize(q.Prompt);
            if (prompt.Length == 0) throw new InvalidDataException("Missing prompt");
            var key = $"{id:D}/{rows.Count}";
            aliases.Add(key, [prompt]);
            rows.Add(new(q.Prompt, key, null, null, -1, q.Answer == null ? null : -1,
                q.Headings.Select(h => new Section(h.Path, -1)).ToImmutableArray()));
        }
        var item = new Outline(id, title, rows.ToImmutable(), aliases);
        if (active.HasLocalHistory ||
            !CodexHistory.Match(active, nativeCount, item.Id, item.Rows, item.Aliases, ordinary: true).HasLocalHistory)
            throw new InvalidDataException("Snapshot does not match active conversation");
        lock (gate)
            outlines.Add(item);
    }

    private static bool TitleMatches(string title, string candidate) =>
        candidate == title || $"ChatGPT - {candidate}" == title || $"{candidate} - ChatGPT" == title;

    public Frame Enrich(Frame frame, string title, int? nativeCount)
    {
        if (frame.HasLocalHistory || string.IsNullOrWhiteSpace(title))
            return frame;
        Outline[] candidates;
        lock (gate)
            candidates = outlines.Where(c => TitleMatches(title, c.Title)).ToArray();
        Frame? result = null;
        foreach (var c in candidates)
        {
            var match = CodexHistory.Match(frame, nativeCount, c.Id, c.Rows, c.Aliases, ordinary: true);
            if (!match.HasLocalHistory)
                continue;
            if (result != null)
                return frame;
            result = match;
        }
        return result ?? frame;
    }
}
