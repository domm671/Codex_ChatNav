using System;
using System.Linq;
using ChatNav.Core;

internal static partial class Program
{
    static void IndexReuseTests()
    {
        Check("unchanged local directory reuses all rows while remapping live slots", () =>
        {
            var copy = new ConversationIndex(Guid.NewGuid());
            var observed = Range(1, true, true, "A", "B") with { Session = copy.Session };
            copy.Apply(observed);
            var first = Range(1, true, false, "A");
            var cache = new ChatHistory();
            Expect(cache.TryRemember(copy.Export(), observed, "demo", 2), "save observed directory");
            var replaced = cache.Enrich(first, "demo", 2) with { Parts = Full(1, U(), T(17, "other")).Parts };
            var unrelated = new ConversationIndex(Session);
            unrelated.Apply(replaced);
            Expect(!replaced.HasLocalHistory && replaced.IndexedCount == null &&
                   unrelated.Export().Questions.Single().Prompt == "other", "changed parts cannot inherit a match");
            var index = new ConversationIndex(Session);
            index.Apply(cache.Enrich(first, "demo", 2));
            var before = index.Export();
            var second = Page(2, false, true, U(), T(21, "B"), A(), H(22, 2, "Same"));
            index.Apply(cache.Enrich(second, "demo", 2));
            var after = index.Export();
            Expect(after.IsChatSnapshot && before.Questions == after.Questions &&
                   before.WindowStart == 0 && after.WindowStart == 1 && after.Sequence == 2, "window metadata");
            var q = before.Questions[1];
            Expect(index.Find(before.Questions[0].Target).State == Lookup.Earlier &&
                   index.Find(q.Target).Slot == 21 && index.Find(q.Answer!).Slot == 22 &&
                   index.Find(q.Headings[0].Target).Slot == 22, "latest slots");
            cache.Clear();
            Expect(cache.TryRemember(copy.Export(), observed, "demo", 2), "save observed directory");
            index.Apply(cache.Enrich(first with { Sequence = 3 }, "demo", 2));
            Expect(index.Export().Questions != after.Questions && index.Find(q.Target).State == Lookup.Stale,
                   "new local thread with the same length");
        });
        Check("answer arrival, repeated headings and streamed descendants invalidate only changed exports", () =>
        {
            var index = new ConversationIndex(Session);
            var frame = Full(1, U(), T(0, "A"), U(), T(1, "B"));
            index.Apply(frame);
            var initial = index.Export().Questions;
            frame = frame with { Sequence = 2, Parts = frame.Parts.Add(A()).Add(T(2, "body")) };
            index.Apply(frame);
            var answered = index.Export().Questions;
            Expect(initial[1].Answer == null && answered[1].Answer != null &&
                   ReferenceEquals(initial[1].Target, answered[1].Target), "new answer without a heading");
            frame = frame with { Sequence = 3, Parts = frame.Parts.Add(H(3, 2, "X")).Add(H(4, 2, "X")) };
            index.Apply(frame);
            var before = index.Export().Questions[1];
            index.Apply(frame with { Sequence = 4, Parts = frame.Parts.Add(H(5, 3, "child")) });
            var after = index.Export().Questions[1];
            Expect(ReferenceEquals(before.Headings[0], after.Headings[0]) && !before.Headings[1].HasChildren &&
                   after.Headings[1].HasChildren && ReferenceEquals(before.Headings[1].Target, after.Headings[1].Target)
                   && index.Find(after.Headings[1].Target).Slot == 4, "second sibling gains a child");
            Expect(index.Expand(after.Headings[1].Target, false), "fold second sibling");
            var folded = index.Export().Questions;
            Expect(folded[1].VisibleHeadings().Count() == 2 && after.VisibleHeadings().Count() == 3 &&
                   ReferenceEquals(folded[0], initial[0]) && ReferenceEquals(folded[1].Headings[2], after.Headings[2]),
                   "immutable snapshots");
            Expect(index.Expand(after.Headings[1].Target, false, true) && index.Export().Questions == folded,
                   "unchanged expansion");
            index.Apply(frame with { Sequence = 5, Parts = frame.Parts.Add(H(5, 3, "edited")) });
            Expect(index.Find(after.Headings[1].Target).State == Lookup.Stale &&
                   index.Export().Questions[1].Headings[1].Expanded, "new revision resets expansion");
        });
        Check("numbering changes on prepend, uncertain overlap and recovery keep immutable targets", () =>
        {
            var index = new ConversationIndex(Session);
            index.Apply(Range(1, false, true, "B", "C"));
            var b = index.Export().Questions[0];
            index.Apply(Range(2, true, false, "A", "B"));
            var numbered = index.Export().Questions[1];
            Expect(b.Number == null && numbered.Number == 2 && b.Headings == numbered.Headings &&
                   ReferenceEquals(b.Target, numbered.Target), "prepend");
            Expect(index.Apply(Range(3, false, false, "other")) == Merge.Gap, "gap");
            var uncertain = index.Export();
            Expect(!uncertain.Complete && uncertain.Questions.All(q => q.Number == null) &&
                   index.Find(b.Target).State == Lookup.Uncertain, "temporarily hidden numbers");
            index.Apply(Range(4, true, true, "A", "B", "C"));
            var recovered = index.Export();
            Expect(recovered.Complete && recovered.Questions[1].Number == 2 && index.Find(b.Target).Slot == 1,
                   "restore numbers and live slots");
        });
    }
}
