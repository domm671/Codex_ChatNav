using System;
using System.Collections.Generic;
using System.Collections.Immutable;

namespace ChatNav.Core;

// Slot is scoped to a single capture. Only the host adapter owns the corresponding UI objects.
public enum PartKind
{
    User,
    Assistant,
    Text,
    Heading,
    Ignore
}
public sealed record Part(PartKind Kind, int Slot, string Text = "", int Level = 0, string? MessageId = null,
                          string? ResponseId = null, string? Instance = null);

public sealed record Frame(Guid Session, long Sequence, bool AtStart, bool AtEnd, ImmutableArray<Part> Parts,
                           double? ScrollPercent = null)
{
    internal LocalWindow? Local { get; init; }
    internal LocalWindow? VerifiedLocal => Local?.Captured == Parts ? Local : null;
    public bool HasLocalHistory => VerifiedLocal != null;
    public int? IndexedCount => VerifiedLocal?.Messages.Length;
}

internal sealed record LocalWindow(Guid Thread, ImmutableArray<Message> Messages, int Offset, bool Ordinary,
                                   ImmutableArray<Part> Captured, IReadOnlyList<Message> Visible);

public sealed record HeadingPath(HeadingPath? Parent, int Level, string Title, int Occurrence)
{
    public int Depth { get; } = (Parent?.Depth ?? 0) + 1;
}
public enum Destination
{
    Question,
    Answer,
    Heading
}
public sealed record Target(Guid Session, Guid QuestionId, Destination Kind, int Revision = 0,
                            HeadingPath? Path = null);

public sealed record Heading(HeadingPath Path, Target Target, bool HasChildren, bool Expanded);
public sealed record Question(Guid Id, int? Number, string Prompt, Target Target, Target? Answer,
                              ImmutableArray<Heading> Headings)
{
    // Headings are stored in reading order. A collapsed parent hides all its descendants.
    public IEnumerable<Heading> VisibleHeadings()
    {
        int collapsedDepth = int.MaxValue;
        foreach (var heading in Headings)
        {
            if (heading.Path.Depth > collapsedDepth)
                continue;
            yield return heading;
            collapsedDepth = heading.HasChildren && !heading.Expanded ? heading.Path.Depth : int.MaxValue;
        }
    }
}

public sealed record DirectoryView(Guid Session, long Sequence, bool StartKnown, bool EndKnown,
                                   ImmutableArray<Question> Questions)
{
    public int WindowStart { get; init; }
    public bool HasLocalHistory { get; init; }
    public bool IsChatSnapshot { get; init; }
    public bool Complete => StartKnown && EndKnown;
}

internal sealed record Section(HeadingPath Path, int Slot);

internal sealed record Message(string Prompt, string? MessageId, string? ResponseId, string? Instance, int UserSlot,
                               int? AnswerSlot, ImmutableArray<Section> Sections)
{
    public bool SameQuestion(Message other)
    {
        if (MessageId != null && other.MessageId != null)
            return MessageId == other.MessageId;
        return Prompt.Length != 0 && Prompt == other.Prompt;
    }

    public bool IsContinuationOf(Message old)
    {
        if (Prompt != old.Prompt || ResponseId != old.ResponseId || (old.AnswerSlot.HasValue && !AnswerSlot.HasValue) ||
            Sections.Length < old.Sections.Length)
            return false;
        for (int i = 0; i < old.Sections.Length; i++)
            if (Sections[i].Path != old.Sections[i].Path)
                return false;
        return true;
    }
}

internal static class Parser
{
    public static List<Message> Read(ImmutableArray<Part> parts)
    {
        var result = new List<Message>();
        for (int i = 0; i < parts.Length;)
        {
            var marker = parts[i++];
            if (marker.Kind != PartKind.User)
                continue; // orphaned answer before the first visible prompt
            var prompt = new List<string>();
            var sections = ImmutableArray.CreateBuilder<Section>();
            var counts = new Dictionary<(HeadingPath?, int, string), int>();
            HeadingPath? parent = null;
            int? user = null, answer = null;
            bool inAnswer = false;
            string? response = null;
            while (i < parts.Length && parts[i].Kind != PartKind.User)
            {
                var p = parts[i++];
                if (p.Kind == PartKind.Assistant)
                {
                    inAnswer = true;
                    response = p.ResponseId ?? response;
                    continue;
                }
                if (p.Kind is not(PartKind.Text or PartKind.Heading))
                    continue;
                if (!inAnswer)
                {
                    if (string.IsNullOrWhiteSpace(p.Text))
                        continue;
                    user ??= p.Slot;
                    prompt.Add(p.Text.Trim());
                    continue;
                }
                answer ??= p.Slot;
                if (p.Kind != PartKind.Heading || p.Level is < 1 or > 9 || string.IsNullOrWhiteSpace(p.Text))
                    continue;
                while (parent != null && parent.Level >= p.Level)
                    parent = parent.Parent;
                var key = (parent, p.Level, p.Text.Trim());
                int occurrence = counts.GetValueOrDefault(key) + 1;
                counts[key] = occurrence;
                parent = new HeadingPath(parent, p.Level, key.Item3, occurrence);
                sections.Add(new Section(parent, p.Slot));
            }
            result.Add(new Message(string.Join("\n", prompt), marker.MessageId, response, marker.Instance, user ?? -1,
                                   answer, sections.ToImmutable()));
        }
        return result;
    }
}
