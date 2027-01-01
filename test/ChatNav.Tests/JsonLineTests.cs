using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using ChatNav.Core;

internal static partial class Program
{
    static void JsonLineTests()
    {
        using var home = new TestHome();
        var id = Guid.NewGuid();
        Directory.CreateDirectory(Path.Combine(home.Path, "sessions"));
        var file = Path.Combine(home.Path, "sessions", $"rollout-2026-{id}.jsonl");
        File.WriteAllText(Path.Combine(home.Path, "session_index.jsonl"),
                          JsonSerializer.Serialize(new { id, thread_name = "fixture" }) + "\n");
        string Line(string key, string text, bool answer = false) =>
            JsonSerializer.Serialize(new { type = "event_msg", payload = new { type = "item_completed",
                item = new { type = answer ? "AgentMessage" : "UserMessage", id = key, phase = "final_answer",
                    content = new[] { new { type = "text", text } } } } }) + "\n";
        Frame Tail(CodexHistory reader, string prompt, int n) =>
            reader.Enrich(Page(1, false, true, U(), T(0, prompt)), "fixture", n);
        static string SplitMarker(string line, string marker, int split) =>
            new string(' ', 65536 - line.IndexOf(marker, StringComparison.Ordinal) - split) + line;

        Check("late attachment to a single mounted Codex prompt builds the same index on the first capture", () =>
        {
            File.WriteAllText(file, Line("u1", "start") + Line("a1", "## Intro", true) +
                                    Line("u2", "middle") + Line("u3", "last"));
            var mounted = Page(2, false, true, U() with { Instance = "last" }, T(9, "last"), T(10, "10:06 AM"));
            var early = new CodexHistory(home.Path);
            var index = new ConversationIndex(Session);
            var all = Full(1, U(), T(1, "start"), A(), H(2, 2, "Intro"), U(), T(3, "middle"),
                           U() with { Instance = "last" }, T(4, "last"), T(5, "10:06 AM"));
            index.Apply(early.Enrich(all, "fixture", 3));
            index.Apply(early.Enrich(mounted, "fixture", 2));
            var warm = index.Export();
            Expect(warm.HasLocalHistory && warm.Questions.Length == 3, "reader attached before virtualization");

            var late = new CodexHistory(home.Path);
            var fake = new Fake(late.Enrich(mounted with { Sequence = 1 }, "fixture", 2));
            using var worker = new NavigationWorker(() => fake);
            var cold = worker.RefreshAsync().Result.View!;
            Expect(cold.HasLocalHistory && cold.Complete && cold.WindowStart == 2 && cold.Questions[0].Number == 1 &&
                   cold.Questions.Select(q => q.Prompt).SequenceEqual(warm.Questions.Select(q => q.Prompt)) &&
                   cold.Questions[0].Headings.Single().Path.Title == "Intro" && fake.Captures == 1 && fake.Moves.Count == 0,
                   "late reader recovers full directory without scrolling or waiting");
            fake.Page = late.Enrich(mounted, "fixture", 2);
            Expect(worker.RefreshAsync().Result.View!.Questions == cold.Questions, "stable on the next refresh");
        });
        Check("a short native strip requires a globally unique single prompt and consistent boundaries", () =>
        {
            File.WriteAllText(file, Line("u1", "重复") + Line("u2", "中间") + Line("u3", "**重复**"));
            Frame Read(bool top, bool bottom, string text) => new CodexHistory(home.Path).Enrich(
                Page(1, top, bottom, U(), T(4, text), T(5, "09:42 AM")), "fixture", 2);
            Expect(!Read(false, true, "重复").HasLocalHistory && !Read(true, false, "重复").HasLocalHistory &&
                   !Read(false, false, "重复").HasLocalHistory, "first and last do not resolve repeated aliases");
            Expect(!Read(false, true, "中间").HasLocalHistory && !Read(true, false, "中间").HasLocalHistory &&
                   !Read(true, true, "中间").HasLocalHistory && !Read(false, false, "wrong").HasLocalHistory,
                   "reject wrong position or wrong prompt");
            var index = new ConversationIndex(Session);
            index.Apply(Read(false, false, "中间"));
            var view = index.Export();
            Expect(view.Complete && view.WindowStart == 1 && view.Questions.Length == 3 &&
                   index.Find(view.Questions[0].Target).State == Lookup.Earlier &&
                   index.Find(view.Questions[1].Target) == new Location(Lookup.Ready, 4) &&
                   index.Find(view.Questions[2].Target).State == Lookup.Later, "bind only mounted question");
        });
        Check("verified Codex tail grows before the native strip or the UIA viewport catches up", () =>
        {
            var reader = new CodexHistory(home.Path);
            var index = new ConversationIndex(Session);
            File.WriteAllText(file, Line("u1", "A") + Line("u2", "B"));
            var b = Page(1, false, true, U() with { Instance = "row-b" }, T(9, "B"));
            index.Apply(reader.Enrich(b, "fixture", 2));
            var previous = index.Export().Questions[1];
            File.AppendAllText(file, Line("u3", "C"));
            index.Apply(reader.Enrich(b with { Sequence = 2 }, "fixture", 2));
            var after = index.Export();
            Expect(after.HasLocalHistory && after.Questions.Length == 3 && after.Questions[1].Id == previous.Id &&
                   after.Questions[2].Prompt == "C" && index.Find(after.Questions[2].Target).State == Lookup.Later,
                   "new local question is indexed while only the previous tail is mounted");
            index.Apply(reader.Enrich(b with { Sequence = 3, AtEnd = false }, "fixture", 2));
            Expect(index.Export().Questions == after.Questions, "content growth changes the scroll percentage");
            var c = Page(4, false, true, U() with { Instance = "row-c" }, T(20, "C"));
            index.Apply(reader.Enrich(c, "fixture", 2));
            Expect(index.Export().Questions == after.Questions && index.Find(after.Questions[2].Target).Slot == 20,
                   "the new row becomes the only mounted question while the strip still lags");
            index.Apply(reader.Enrich(c with { Sequence = 5 }, "fixture", 3));
            Expect(index.Export().Questions == after.Questions, "buttons catch up without duplicating the question");
            var switched = c with { Session = Guid.NewGuid(), Sequence = 6 };
            var pending = switched with { Parts = c.Parts.Add(U()).Add(T(21, "unverified")) };
            Expect(!reader.Enrich(pending, "fixture", 2).HasLocalHistory,
                   "a new session cannot extend the previous session's live anchor");
            Expect(reader.Enrich(switched with { Sequence = 7 }, "fixture", 2).IndexedCount == 3,
                   "a new session can independently match a unique stored prompt");
            Expect(new CodexHistory(home.Path).Enrich(Range(1, true, true, "A", "B", "C"), "fixture", 2)
                   .IndexedCount == 3, "mounted prompts can outnumber old buttons");
        });
        Check("UIA append survives a delayed JSONL write without losing the Codex prefix", () =>
        {
            var reader = new CodexHistory(home.Path);
            File.WriteAllText(file, Line("u1", "A") + Line("u2", "B"));
            var b = Page(1, false, true, U() with { Instance = "row-b" }, T(8, "B"));
            var fake = new Fake(reader.Enrich(b, "fixture", 2));
            using var worker = new NavigationWorker(() => fake);
            var initial = worker.RefreshAsync().Result.View!;
            var bc = b with { Sequence = 2, Parts = b.Parts.Add(U() with { Instance = "row-c" })
                                                       .Add(T(9, "C")).Add(T(10, "11:30 AM")) };
            var line = Line("u3", "C");
            File.AppendAllText(file, line[..^1]);
            fake.Page = reader.Enrich(bc, "fixture", 2);
            var live = worker.RefreshAsync().Result.View!;
            Expect(live.Questions.Length == 3 && live.WindowStart == 1 && live.Questions[0].Id == initial.Questions[0].Id &&
                   live.Questions[2].Prompt.StartsWith("C", StringComparison.Ordinal), "live append with old strip");
            var c = Page(3, false, true, U() with { Instance = "row-c" }, T(21, "C"), T(22, "11:30 AM"));
            fake.Page = reader.Enrich(c, "fixture", 2);
            var pending = worker.RefreshAsync().Result.View!;
            Expect(pending.WindowStart == 2 && pending.Questions[2].Id == live.Questions[2].Id,
                   "the previous anchor leaves the screen before the log catches up");
            File.AppendAllText(file, "\n");
            fake.Page = reader.Enrich(c with { Sequence = 4 }, "fixture", 2);
            var final = worker.RefreshAsync().Result.View!;
            Expect(final.HasLocalHistory && final.Questions.Select(q => q.Prompt).SequenceEqual(["A", "B", "C"]) &&
                   final.Questions[2].Id == live.Questions[2].Id && fake.Moves.Count == 0,
                   "JSONL confirmation keeps the new question and never scrolls");
        });
        Check("a new native button cannot turn the previous Codex tail into a partial last question", () =>
        {
            var reader = new CodexHistory(home.Path);
            File.WriteAllText(file, Line("u1", "A") + Line("u2", "B"));
            var b = Page(1, false, true, U() with { Instance = "row-b" }, T(8, "B"));
            var index = new ConversationIndex(Session);
            index.Apply(reader.Enrich(b, "fixture", 2));
            var original = index.Export();
            index.Apply(reader.Enrich(b with { Sequence = 2 }, "fixture", 3));
            var waiting = index.Export();
            Expect(waiting.Complete && waiting.Questions == original.Questions, "preserve verified map until text arrives");
            var bc = Page(3, false, true, U() with { Instance = "row-b" }, T(8, "B"),
                          U() with { Instance = "row-c" }, T(9, "C"));
            index.Apply(reader.Enrich(bc, "fixture", 3));
            var third = index.Export().Questions[2];
            File.AppendAllText(file, Line("u3", "D"));
            var edited = bc with { Sequence = 4, Parts = bc.Parts.SetItem(3, T(9, "D")) };
            index.Apply(reader.Enrich(edited, "fixture", 3));
            Expect(index.Export().Questions[2].Prompt == "D" && index.Find(third.Target).State == Lookup.Stale,
                   "an edited temporary question cannot keep the old target by reusing a control");
        });
        Check("a disjoint Codex tail waits for a unique committed prompt while the native strip is short", () =>
        {
            var reader = new CodexHistory(home.Path);
            File.WriteAllText(file, Line("u1", "A") + Line("u2", "B"));
            var b = Page(1, false, true, U() with { Instance = "row-b" }, T(2, "B"));
            var c = Page(2, false, true, U() with { Instance = "row-c" }, T(3, "C"));
            Expect(reader.Enrich(b, "fixture", 2).IndexedCount == 2, "initial history");
            Expect(!reader.Enrich(c, "fixture", 2).HasLocalHistory, "no overlap or log entry yet");
            File.AppendAllText(file, Line("u3", "C"));
            Expect(reader.Enrich(c with { Sequence = 3 }, "fixture", 2).IndexedCount == 3,
                   "an intervening unmatched capture does not permanently hide a new prompt");
            File.AppendAllText(file, Line("u4", "B"));
            var repeat = Page(4, false, true, U() with { Instance = "another" }, T(4, "B"));
            Expect(!reader.Enrich(repeat, "fixture", 3).HasLocalHistory, "do not guess from a repeated prompt");
        });
        Check("Codex append requires the same live anchor and a matching transcript", () =>
        {
            File.WriteAllText(file, Line("u1", "A") + Line("u2", "B"));
            var b = Page(1, false, true, U() with { Instance = "row-b" }, T(8, "B"));
            foreach (var mismatch in new[] {
                Page(2, false, true, U() with { Instance = "row-b" }, T(9, "edited"), U(), T(10, "C")),
                Page(2, false, true, U() with { Instance = "another" }, T(9, "B"), U(), T(10, "C")),
                Page(2, false, true, U() with { Instance = "row-b" }, T(9, "B"), U(), T(10, "C"))
                    with { Session = Guid.NewGuid() } })
            {
                var reader = new CodexHistory(home.Path);
                Expect(reader.Enrich(b, "fixture", 2).HasLocalHistory, "initial history");
                Expect(!reader.Enrich(mismatch, "fixture", 3).HasLocalHistory, "reject unverified append");
            }
        });
        Check("history scan catches every split of the event and rollback markers", () =>
        {
            const string item = "item_completed", rollback = "thread_rolled_back";
            for (int split = 1; split < item.Length; split++)
            {
                File.WriteAllText(file, SplitMarker(Line("u", "start"), item, split) + Line("v", "end"));
                Expect(Tail(new CodexHistory(home.Path), "end", 2).IndexedCount == 2, "item boundary");
            }
            for (int split = 1; split < rollback.Length; split++)
            {
                File.WriteAllText(file, Line("u", "start"));
                var reader = new CodexHistory(home.Path);
                Expect(Tail(reader, "start", 1).HasLocalHistory, "initial record");
                File.AppendAllText(file, SplitMarker(
                    "{\"type\":\"event_msg\",\"payload\":{\"type\":\"thread_rolled_back\"}}\n", rollback, split));
                Expect(!Tail(reader, "start", 1).HasLocalHistory, "rollback boundary");
            }
        });
        Check("unchanged partial UTF-8 input waits for a complete record and survives truncation", () =>
        {
            var reader = new CodexHistory(home.Path);
            var line = Line("u2", "placeholder").Replace("placeholder", "中文");
            var bytes = Encoding.UTF8.GetBytes(line);
            int split = bytes.AsSpan().IndexOf("中"u8) + 1;
            File.WriteAllText(file, Line("u1", "first"));
            using (var f = File.Open(file, FileMode.Append)) f.Write(bytes, 0, split);
            Expect(Tail(reader, "first", 1).IndexedCount == 1 && Tail(reader, "first", 1).IndexedCount == 1,
                   "incomplete UTF-8 did not commit");
            using (var f = File.Open(file, FileMode.Append)) f.Write(bytes, split, bytes.Length - split - 1);
            Expect(!Tail(reader, "中文", 2).HasLocalHistory, "missing newline");
            File.AppendAllText(file, "\n");
            Expect(Tail(reader, "中文", 2).IndexedCount == 2, "completed exactly once");
            File.WriteAllText(file, Line("u1", "first"));
            Expect(Tail(reader, "first", 1).IndexedCount == 1, "truncated");
            var stamp = File.GetLastWriteTimeUtc(file);
            File.WriteAllText(file, Line("u1", "other"));
            File.SetLastWriteTimeUtc(file, stamp.AddSeconds(3));
            Expect(Tail(reader, "other", 1).IndexedCount == 1, "same-length rewrite");
        });
        Check("large skipped and relevant records preserve adjacent lines and incremental answer headings", () =>
        {
            var reader = new CodexHistory(home.Path);
            string huge = new('x', 256 * 1024);
            File.WriteAllText(file, Line("1", "first") + "{\"type\":\"ignored\",\"data\":\"" + huge + "\"}\r\n" +
                                   Line("2", "second"));
            Expect(Tail(reader, "second", 2).IndexedCount == 2, "skip irrelevant spans");
            // Put the AgentMessage marker several reads after item_completed.
            string answer = Line("a2", "## Middle\n" + huge + "\n### Detail", true)
                .Replace("\"AgentMessage\"", new string(' ', 150000) + "\"AgentMessage\"");
            File.AppendAllText(file, answer[..^1]);
            Expect(Tail(reader, "second", 2).IndexedCount == 2, "pending answer");
            File.AppendAllText(file, "\n" + answer + Line("3", "third"));
            var index = new ConversationIndex(Session);
            index.Apply(Tail(reader, "third", 3));
            var rows = index.Export().Questions;
            Expect(rows.Length == 3 && rows[0].Prompt == "first" &&
                   rows[1].Headings.Select(h => h.Path.Title).SequenceEqual(["Middle", "Detail"]),
                   "long answer appears once");
            File.AppendAllText(file, Line("a3", "# Last", true) + Line("4", "fourth"));
            index.Apply(Tail(reader, "fourth", 4) with { Sequence = 2 });
            rows = index.Export().Questions;
            Expect(rows.Length == 4 && rows[1].Headings.Length == 2 && rows[2].Headings.Single().Path.Title == "Last",
                   "completed prompt prefix retained");
        });
        Check("Codex reuses unchanged rows, remaps live slots and invalidates another thread's targets", () =>
        {
            var other = Guid.NewGuid();
            File.AppendAllText(Path.Combine(home.Path, "session_index.jsonl"),
                JsonSerializer.Serialize(new { id = other, thread_name = "other" }) + "\n");
            var data = Line("u1", "A") + Line("a1", "## Same", true) +
                       Line("u2", "B") + Line("a2", "## Same", true);
            File.WriteAllText(file, data);
            File.WriteAllText(Path.Combine(home.Path, "sessions", $"rollout-2026-{other}.jsonl"), data);
            var reader = new CodexHistory(home.Path);
            var first = reader.Enrich(Range(1, true, false, "A"), "fixture", 2);
            var replaced = first with { Parts = Full(1, U(), T(17, "other")).Parts };
            var unrelated = new ConversationIndex(Session);
            unrelated.Apply(replaced);
            Expect(!replaced.HasLocalHistory && replaced.IndexedCount == null &&
                   unrelated.Export().Questions.Single().Prompt == "other", "changed parts cannot inherit a match");

            var index = new ConversationIndex(Session);
            index.Apply(first);
            var before = index.Export();
            var second = Page(2, false, true, U(), T(21, "B"), A(), H(22, 2, "Same"));
            index.Apply(reader.Enrich(second, "fixture", 2));
            var after = index.Export();
            Expect(after.HasLocalHistory && before.Questions == after.Questions &&
                   before.WindowStart == 0 && after.WindowStart == 1 && after.Sequence == 2, "window metadata");
            var q = before.Questions[1];
            Expect(index.Find(before.Questions[0].Target).State == Lookup.Earlier &&
                   index.Find(q.Target).Slot == 21 && index.Find(q.Answer!).Slot == 22 &&
                   index.Find(q.Headings[0].Target).Slot == 22, "latest slots");
            index.Apply(reader.Enrich(Range(3, true, false, "A"), "other", 2));
            Expect(index.Export().HasLocalHistory && index.Export().Questions != after.Questions &&
                   index.Find(q.Target).State == Lookup.Stale, "new local thread with the same length");
        });
    }
}
