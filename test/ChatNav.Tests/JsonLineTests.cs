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
