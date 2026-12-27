using System;
using System.IO;
using ChatNav.Core;

internal static class ChatHistoryBudgetTests
{
    private static Frame Page(string prompt = "Q") => new(Guid.NewGuid(), 1, true, true,
        [new(PartKind.User, -1), new(PartKind.Text, 0, prompt)]);

    private static void Add(ChatHistory cache, string title, string heading = "H", string prompt = "Q")
    {
        var frame = Page(prompt);
        var replica = new ConversationIndex(frame.Session);
        replica.Apply(frame with { Parts = frame.Parts.Add(new(PartKind.Assistant, -1))
            .Add(new(PartKind.Heading, 1, heading, 1)) });
        cache.AcceptReplica(replica.Export(), Page(prompt), title, 1);
    }

    private static bool Hit(ChatHistory cache, string title, string prompt = "Q") =>
        cache.Enrich(Page(prompt), title, 1).HasLocalHistory;

    private static void Require(bool ok)
    {
        if (!ok) throw new Exception("Unexpected ordinary cache contents");
    }

    private static void Reject(Action attempt)
    {
        try { attempt(); }
        catch (InvalidDataException) { return; }
        throw new Exception("Oversized directory reported success");
    }

    internal static void Run(Action<string, Action> check)
    {
        check("ordinary cache promotes unique hits but not mismatches", () =>
        {
            var cache = new ChatHistory(2, 1000);
            Add(cache, "A");
            Add(cache, "B");
            Require(Hit(cache, "ChatGPT - A") && !Hit(cache, "B", "other"));
            Add(cache, "C");
            Require(cache.CountChats == 2 && Hit(cache, "A - ChatGPT") && !Hit(cache, "B") && Hit(cache, "C"));
        });
        check("ordinary cache evicts ambiguous versions and overlapping aliases together", () =>
        {
            void Verify(string first, string second, string common)
            {
                var cache = new ChatHistory(3, 1000);
                Add(cache, first);
                Add(cache, second);
                Add(cache, "B");
                Require(!Hit(cache, common));
                Add(cache, "C");
                Require(cache.CountChats == 2 && !Hit(cache, first) && !Hit(cache, second) && !Hit(cache, common)
                    && Hit(cache, "B") && Hit(cache, "C"));
            }
            Verify("A", "A", "A");
            Verify("A", "ChatGPT - A", "ChatGPT - A");
            Verify("ChatGPT - A", "A - ChatGPT", "ChatGPT - A - ChatGPT");
            Verify("ChatGPT", "ChatGPT - ChatGPT", "ChatGPT - ChatGPT");
            Verify("ChatGPT -", "- ChatGPT", "ChatGPT - - ChatGPT");
        });
        check("ordinary cache does not widen title matching for related entries", () =>
        {
            var cache = new ChatHistory(3, 1000);
            Add(cache, "ChatGPT - A");
            Require(!Hit(cache, "A") && !Hit(cache, "ChatGPT - ChatGPT - ChatGPT - A"));
            Add(cache, "A", prompt: "different");
            Require(Hit(cache, "ChatGPT - A") && Hit(cache, "ChatGPT - A", "different"));
        });
        check("ordinary character budget covers headings and resets on clear", () =>
        {
            var cache = new ChatHistory(10, 150);
            Add(cache, "A");
            Add(cache, "B");
            Add(cache, "C", new string('h', 90));
            Require(cache.CountChats == 1 && Hit(cache, "C"));
            cache.Clear();
            Add(cache, "A");
            Add(cache, "B");
            Require(cache.CountChats == 2 && Hit(cache, "A") && Hit(cache, "B") && !Hit(cache, "C"));
        });
        check("oversized entries and groups fail without displacing unrelated chats", () =>
        {
            var cache = new ChatHistory(5, 200);
            Add(cache, "A");
            Add(cache, "B");
            Reject(() => Add(cache, "C", prompt: new string('q', 300)));
            Require(cache.CountChats == 2 && Hit(cache, "A") && Hit(cache, "B"));
            Reject(() => Add(cache, "ChatGPT - A", new string('h', 130)));
            Require(cache.CountChats == 1 && Hit(cache, "B") && !Hit(cache, "ChatGPT - A"));
            Reject(() => Add(cache, "B", new string('h', 300)));
            Require(cache.CountChats == 0 && !Hit(cache, "B"));
            var single = new ChatHistory(1, 1000);
            Add(single, "A");
            Reject(() => Add(single, "A"));
            Require(single.CountChats == 0 && !Hit(single, "A"));
        });
    }
}
