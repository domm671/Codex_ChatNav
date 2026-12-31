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
        private readonly Dictionary<HeadingPath, bool> expansion = new();
        private Question? snapshot;
        private bool dirty;

        internal bool Matches(Question question) => !dirty && ReferenceEquals(snapshot, question);

        internal bool MatchesLocal(Message stored, Message? live)
        {
            if (Value.MessageId != null)
                return Value.MessageId == stored.MessageId && Value.Prompt == stored.Prompt;
            // Confirm a pending UIA row against the original live text. The
            // canonical JSONL prompt may omit a timestamp or choice labels.
            return live != null && Value.Instance != null && Value.Instance == live.Instance &&
                   Value.Prompt == live.Prompt;
        }

        internal bool SetExpanded(HeadingPath path, bool expanded)
        {
            if (expansion.GetValueOrDefault(path, path.Depth == 1) == expanded)
                return false;
            expansion[path] = expanded;
            dirty = true;
            return true;
        }

        internal void Update(Message incoming)
        {
            if (!incoming.IsContinuationOf(Value))
            {
                Revision++;
                expansion.Clear();
                snapshot = null;
            }
            // A streaming answer can appear or gain headings without changing revision.
            else if (incoming.AnswerSlot.HasValue != Value.AnswerSlot.HasValue ||
                     incoming.Sections.Length != Value.Sections.Length)
                dirty = true;
            // Slots belong to the latest capture even when the exported row is identical.
            Value = incoming;
        }

        internal Question Export(Guid session, int? number)
        {
            var previous = snapshot;
            if (previous != null && !dirty)
                return snapshot = previous.Number == number ? previous : previous with { Number = number };

            var sections = Value.Sections;
            var items = ImmutableArray.CreateBuilder<Heading>(sections.Length);
            for (int i = 0; i < sections.Length; i++)
            {
                var path = sections[i].Path;
                bool children = i + 1 < sections.Length && sections[i + 1].Path.Depth > path.Depth;
                bool expanded = children && expansion.GetValueOrDefault(path, path.Depth == 1);
                // IsContinuationOf guarantees identical paths throughout the cached prefix.
                var old = previous != null && i < previous.Headings.Length ? previous.Headings[i] : null;
                if (old != null)
                    items.Add(old.HasChildren == children && old.Expanded == expanded ? old :
                              old with { HasChildren = children, Expanded = expanded });
                else
                    items.Add(new Heading(path, new Target(session, Id, Destination.Heading, Revision, path),
                                          children, expanded));
            }
            dirty = false;
            var question = previous?.Target ?? new Target(session, Id, Destination.Question);
            var answer = Value.AnswerSlot.HasValue
                ? previous?.Answer ?? new Target(session, Id, Destination.Answer, Revision) : null;
            return snapshot = new Question(Id, number, Value.Prompt, question, answer, items.MoveToImmutable());
        }
    }

    private List<Row> rows = new();
    private ImmutableArray<Question> questions = [];
    private Guid? localThread;
    private int first, last;
    private bool startKnown, endKnown, uncertain;
    private long sequence = -1;
    public Guid Session => session;
    internal bool StartKnown => startKnown && !uncertain;
    internal bool EndKnown => endKnown && !uncertain;
    internal int LocalPosition(Target target) => localThread.HasValue && target.Session == session
        ? rows.FindIndex(r => r.Id == target.QuestionId) : -1;
    private void SetRows(List<Row> next)
    {
        rows = next;
        // Drop obsolete rows during a multi-step jump even if no view is exported until landing.
        if (questions.Length != rows.Count)
            questions = [];
        for (int i = 0; i < questions.Length; i++)
            if (!rows[i].Matches(questions[i]))
            {
                questions = [];
                break;
            }
    }

    public DirectoryView Export()
    {
        if (questions.Length != rows.Count || (!questions.IsEmpty && questions[0].Number.HasValue != StartKnown))
        {
            var items = ImmutableArray.CreateBuilder<Question>(rows.Count);
            for (int i = 0; i < rows.Count; i++)
                items.Add(rows[i].Export(session, StartKnown ? i + 1 : null));
            questions = items.MoveToImmutable();
        }
        return new(session, sequence, StartKnown, EndKnown, questions)
            { WindowStart = first, HasLocalHistory = localThread.HasValue };
    }

    public bool Expand(Target heading, bool expanded, bool all = false)
    {
        var row = rows.Find(r => r.Id == heading.QuestionId);
        if (heading.Session != session || heading.Kind != Destination.Heading || heading.Path == null || row == null ||
            row.Revision != heading.Revision || !row.Value.Sections.Any(s => s.Path.Parent == heading.Path))
            return false;
        bool changed = false;
        if (all)
        {
            foreach (var section in row.Value.Sections)
                if (section.Path.Parent is {} parent)
                    changed |= row.SetExpanded(parent, expanded);
        }
        else
            changed = row.SetExpanded(heading.Path, expanded);
        if (changed)
            questions = [];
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
    private Merge ApplyLocal(LocalWindow local, IReadOnlyList<Message> visible)
    {
        first = local.Offset;
        last = first + visible.Count;
        var next = rows.Count == local.Messages.Length ? rows : new List<Row>(local.Messages.Length);
        bool samePrefix = localThread == local.Thread;
        for (int i = 0; i < local.Messages.Length; i++)
        {
            var message = local.Messages[i];
            bool live = i >= first && i < last;
            if (live)
                message = visible[i - first] with { Prompt = message.Prompt, MessageId = message.MessageId };
            samePrefix = samePrefix && i < rows.Count &&
                         rows[i].MatchesLocal(message, live ? visible[i - first] : null);
            Row row;
            if (samePrefix)
            {
                row = rows[i];
                // Keep the rendered heading spelling after leaving the viewport.
                if (live || !ReferenceEquals(row.Source, local.Messages[i]))
                    row.Update(message);
            }
            else
                row = new Row(message);
            row.Source = local.Messages[i];
            if (next == rows)
                next[i] = row;
            else
                next.Add(row);
        }
        SetRows(next);
        localThread = local.Thread;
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
        // Only the exact parts used to verify a history slice can supply its live slots.
        if (frame.VerifiedLocal is {} local)
            return ApplyLocal(local, local.Visible);
        var incoming = Parser.Read(frame.Parts);
        if (localThread.HasValue)
        {
            localThread = null;
            rows.Clear();
            questions = [];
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
        SetRows(merged);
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
