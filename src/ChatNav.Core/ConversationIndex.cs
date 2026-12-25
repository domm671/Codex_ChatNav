using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

namespace ChatNav.Core;

public enum Merge
{
    Applied,
    Stale,
    WrongSession,
    Gap,
    Ambiguous
}
public enum Lookup
{
    Ready,
    Earlier,
    Later,
    Stale,
    Unavailable,
    Uncertain
}
public readonly record struct Location(Lookup State, int Slot = -1);

// Owned by one navigation worker. Only immutable DirectoryView objects leave that worker.
public sealed class ConversationIndex(Guid session)
{
    private sealed class Row(Message message)
    {
        internal readonly Guid Id = Guid.NewGuid();
        internal Message Value = message;
        internal int Revision;
        internal Message? Source;
        internal readonly Dictionary<HeadingPath, bool> Expansion = new();

        internal void Update(Message incoming)
        {
            if (!incoming.IsContinuationOf(Value))
            {
                Revision++;
                Expansion.Clear();
            }
            Value = incoming;
        }

        internal Question Export(Guid session, int? number)
        {
            var sections = Value.Sections;
            var items = ImmutableArray.CreateBuilder<Heading>(sections.Length);
            for (int i = 0; i < sections.Length; i++)
            {
                var path = sections[i].Path;
                bool children = i + 1 < sections.Length && sections[i + 1].Path.Depth > path.Depth;
                items.Add(new Heading(path, new Target(session, Id, Destination.Heading, Revision, path), children,
                                      children && Expansion.GetValueOrDefault(path, path.Depth == 1)));
            }
            return new Question(Id, number, Value.Prompt, new Target(session, Id, Destination.Question),
                                Value.AnswerSlot.HasValue ? new Target(session, Id, Destination.Answer, Revision)
                                                          : null,
                                items.MoveToImmutable());
        }
    }

    private List<Row> rows = new();
    private Guid? localThread;
    private bool ordinary;
    private int first, last;
    private bool startKnown, endKnown, uncertain;
    private long sequence = -1;
    public Guid Session => session;
    internal bool StartKnown => startKnown && !uncertain;
    internal bool EndKnown => endKnown && !uncertain;
    internal int LocalPosition(Target target) => localThread.HasValue && target.Session == session
        ? rows.FindIndex(r => r.Id == target.QuestionId) : -1;
    public DirectoryView Export() =>
        new(session, sequence, StartKnown, EndKnown,
            rows.Select((row, i) => row.Export(session, StartKnown ? i + 1 : null)).ToImmutableArray())
            { WindowStart = first, HasLocalHistory = localThread.HasValue, IsChatSnapshot = ordinary };

    public bool Expand(Target heading, bool expanded, bool all = false)
    {
        var row = rows.Find(r => r.Id == heading.QuestionId);
        if (heading.Session != session || heading.Kind != Destination.Heading || heading.Path == null || row == null ||
            row.Revision != heading.Revision || !row.Value.Sections.Any(s => s.Path.Parent == heading.Path))
            return false;
        if (all)
        {
            foreach (var section in row.Value.Sections)
                if (section.Path.Parent is {} parent)
                    row.Expansion[parent] = expanded;
        }
        else
            row.Expansion[heading.Path] = expanded;
        return true;
    }

    // Candidate offset = incoming index 0's position in the previous contiguous window.
    // Match sequences, never a set of prompt strings. Multiple identical messages remain separate.
    private (Merge Status, int Offset) Align(List<Message> incoming, Frame frame)
    {
        if (rows.Count == 0 || (startKnown && frame.AtStart))
            return (Merge.Applied, 0);
        var candidates = new Dictionary<int, (int Anchors, int Length)>();
        for (int offset = 1 - incoming.Count; offset < rows.Count; offset++)
        {
            if ((startKnown && offset < 0) || (frame.AtStart && offset > 0))
                continue;
            int left = Math.Max(0, -offset), right = Math.Min(incoming.Count, rows.Count - offset);
            int anchors = 0;
            bool valid = true;
            for (int i = left; i < right; i++)
            {
                var old = rows[offset + i].Value;
                var next = incoming[i];
                if (!old.SameQuestion(next))
                {
                    valid = false;
                    break;
                }
                // A runtime ID is merely corroborating evidence within a live region.
                if ((next.MessageId != null && old.MessageId == next.MessageId) ||
                    (next.Instance != null && old.Instance == next.Instance))
                    anchors++;
            }
            if (valid)
                candidates.Add(offset, (anchors, right - left));
        }
        if (candidates.Count == 0)
            return (Merge.Gap, 0);
        var best = candidates.OrderByDescending(c => c.Value.Anchors).ThenByDescending(c => c.Value.Length).First();
        if (candidates.Count > 1)
        {
            if (candidates.Count(c => c.Value == best.Value) != 1)
                return (Merge.Ambiguous, 0);
            // A longer repeating run alone does not prove which copy is on screen.
            var overlap = incoming.Skip(Math.Max(0, -best.Key)).Take(best.Value.Length);
            if (best.Value.Anchors == 0 && overlap.Select(m => m.Prompt).Distinct().Take(2).Count() < 2)
                return (Merge.Ambiguous, 0);
        }
        return (Merge.Applied, best.Key);
    }

    // Local history owns ordering. Only the verified slice gets live UIA slots.
    private Merge ApplyLocal(LocalWindow local, List<Message> visible)
    {
        first = local.Offset;
        last = first + visible.Count;
        var next = new List<Row>(local.Messages.Length);
        bool samePrefix = localThread == local.Thread;
        for (int i = 0; i < local.Messages.Length; i++)
        {
            var message = local.Messages[i];
            bool live = i >= first && i < last;
            if (live)
                message = visible[i - first] with { Prompt = message.Prompt, MessageId = message.MessageId };
            samePrefix = samePrefix && i < rows.Count && rows[i].Value.MessageId == message.MessageId &&
                         rows[i].Value.Prompt == message.Prompt;
            if (samePrefix)
            {
                var row = rows[i];
                // Keep the rendered heading spelling after leaving the viewport.
                if (live || !ReferenceEquals(row.Source, local.Messages[i]))
                    row.Update(message);
                next.Add(row);
            }
            else
                next.Add(new Row(message));
            next[i].Source = local.Messages[i];
        }
        rows = next;
        localThread = local.Thread;
        ordinary = local.Ordinary;
        startKnown = endKnown = true;
        uncertain = false;
        return Merge.Applied;
    }

    public Merge Apply(Frame frame)
    {
        if (frame.Session != session)
            return Merge.WrongSession;
        if (frame.Sequence <= sequence)
            return Merge.Stale;
        sequence = frame.Sequence;
        var incoming = Parser.Read(frame.Parts);
        if (frame.Local is {} local)
            return ApplyLocal(local, incoming);
        if (localThread.HasValue)
        {
            localThread = null;
            ordinary = false;
            rows.Clear();
            startKnown = endKnown = false;
        }
        if (incoming.Count == 0 && !(frame.AtStart && frame.AtEnd))
        {
            uncertain = true;
            return Merge.Gap;
        }
        var (status, offset) = Align(incoming, frame);
        if (status != Merge.Applied && frame.AtStart && frame.AtEnd)
        {
            // A full replacement is authoritative, even after a previous partial view.
            rows.Clear();
            status = Merge.Applied;
            offset = 0;
        }
        if (status != Merge.Applied)
        {
            // Never navigate using slots from before a missed overlap.
            uncertain = true;
            return status;
        }
        var merged = rows.Take(Math.Max(0, offset)).ToList();
        bool replaced = false;
        first = merged.Count;
        for (int i = 0; i < incoming.Count; i++)
        {
            int previous = i + offset;
            var next = incoming[i];
            if (!replaced && previous >= 0 && previous < rows.Count)
            {
                var existing = rows[previous];
                if (existing.Value.SameQuestion(next) && existing.Value.Prompt == next.Prompt)
                {
                    if (existing.Value.ResponseId != null && next.ResponseId != null &&
                        existing.Value.ResponseId != next.ResponseId)
                        replaced = true;
                    existing.Update(next);
                    merged.Add(existing);
                    continue;
                }
                // A confirmed edit at a known position invalidates all later branch targets.
                replaced = true;
            }
            merged.Add(new Row(next));
        }
        last = merged.Count;
        if (!replaced && !frame.AtEnd)
            merged.AddRange(rows.Skip(Math.Max(0, offset + incoming.Count)));
        if (replaced)
            endKnown = false;
        startKnown |= frame.AtStart;
        endKnown |= frame.AtEnd;
        rows = merged;
        uncertain = false;
        return Merge.Applied;
    }

    public Location Find(Target target)
    {
        if (target.Session != session)
            return new(Lookup.Stale);
        if (uncertain)
            return new(Lookup.Uncertain);
        int position = rows.FindIndex(r => r.Id == target.QuestionId);
        if (position < 0)
            return new(Lookup.Stale);
        var row = rows[position];
        if (target.Kind != Destination.Question && target.Revision != row.Revision)
            return new(Lookup.Stale);
        if (position < first)
            return new(Lookup.Earlier);
        if (position >= last)
            return new(Lookup.Later);
        var msg = row.Value;
        int? slot =
            target.Kind switch { Destination.Question => msg.UserSlot, Destination.Answer => msg.AnswerSlot,
                                 Destination.Heading => msg.Sections.FirstOrDefault(s => s.Path == target.Path)?.Slot,
                                 _ => null };
        return slot is >= 0 ? new(Lookup.Ready, slot.Value) : new(Lookup.Unavailable);
    }
}
