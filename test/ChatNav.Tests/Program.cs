using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ChatNav.Core;

internal static partial class Program
{
    static readonly Guid Session = Guid.NewGuid();
    static readonly Budget Fast = new(6, 2500, 0);
    static int passed;
    static void Expect(bool ok, string reason)
    {
        if (!ok)
            throw new Exception(reason);
    }
    static void Check(string name, Action test)
    {
        test();
        Console.WriteLine("PASS " + name);
        passed++;
    }
    static Part U(string? id = null) => new(PartKind.User, -1, MessageId: id);
    static Part A(string? id = null) => new(PartKind.Assistant, -1, ResponseId: id);
    static Part T(int slot, string text) => new(PartKind.Text, slot, text);
    static Part H(int slot, int level, string text) => new(PartKind.Heading, slot, text, level);
    static Frame Page(long seq, bool top, bool bottom, params Part[] parts) => new(Session, seq, top, bottom,
                                                                                   parts.ToImmutableArray());
    static Frame Full(long seq, params Part[] parts) => Page(seq, true, true, parts);
    static Frame Range(long seq, bool top, bool bottom, params string[] prompts) => Page(
        seq, top, bottom, prompts.SelectMany((p, i) => new[] { U(), T(i, p), A(), H(10 + i, 2, "Same") }).ToArray());

    static void IndexTests()
    {
        Check("every user prompt, including consecutive messages and one run with multiple assistant segments",
              () =>
              {
                  var index = new ConversationIndex(Session);
                  index.Apply(Full(1, A(), H(0, 2, "orphan"), U(), T(1, "first"), U(), T(2, "second"), A(),
                                   T(3, "progress"), A(), H(4, 2, "Solution"), A(), H(5, 2, "Results"), U(),
                                   T(6, "third")));
                  var q = index.Export().Questions;
                  Expect(q.Length == 3 && q[0].Answer == null && q[2].Answer == null, "split");
                  Expect(q[1].Headings.Length == 2 && index.Find(q[1].Answer!).Slot == 3, "assistant fragments");
                  Expect(q.Select(x => x.Number).SequenceEqual(new int?[] { 1, 2, 3 }), "absolute numbers");
              });
        Check("single user, no title, ignore code and bold body",
              () =>
              {
                  var index = new ConversationIndex(Session);
                  index.Apply(Full(1, U(), T(0, "Q"), A(), T(1, "# code"), T(2, "**bold**"),
                                   new Part(PartKind.Ignore, 3, "tool", 2)));
                  var q = index.Export().Questions.Single();
                  Expect(q.Headings.IsEmpty && index.Find(q.Target) == new Location(Lookup.Ready, 0), "no headings");
                  Expect(index.Find(q.Answer!).Slot == 1, "answer");
              });
        Check("missing prompt text has an entry without a false scroll destination",
              () =>
              {
                  var index = new ConversationIndex(Session);
                  index.Apply(Full(1, U(), A(), H(2, 2, "title")));
                  Expect(index.Find(index.Export().Questions.Single().Target).State == Lookup.Unavailable,
                         "attachment");
              });
        Check(
            "real tree depth, skipped levels, default expand, collapse and streaming append",
            () =>
            {
                var index = new ConversationIndex(Session);
                var frame =
                    Full(1, U(), T(1, "Q"), A(), H(2, 2, "Top"), H(3, 4, "Middle"), H(4, 6, "Deep"), H(5, 2, "Next"));
                index.Apply(frame);
                Question Current() => index.Export().Questions.Single();
                var before = Current();
                Expect(
                    before.VisibleHeadings().Select(x => x.Path.Title).SequenceEqual(new[] { "Top", "Middle", "Next" }),
                    "initial");
                Expect(index.Expand(before.Headings[1].Target, true), "expand");
                index.Apply(frame with { Sequence = 2, Parts = frame.Parts.Add(H(6, 3, "More")) });
                Expect(Current().VisibleHeadings().Count() == 5 && Current().Id == before.Id, "stream keeps expansion");
                Expect(index.Expand(before.Headings[0].Target, false) && Current().VisibleHeadings().Count() == 3,
                       "collapse");
                Expect(before.VisibleHeadings().Count() == 3, "immutable snapshot");
            });
        Check("expand all within one answer and reject stale targets", () =>
        {
            var index = new ConversationIndex(Session);
            index.Apply(Full(1, U(), T(1, "Q"), A(), H(2, 1, "A"), H(3, 2, "B"), H(4, 3, "C"),
                                U(), T(5, "Q2"), A(), H(6, 1, "A"), H(7, 2, "B")));
            var branch = index.Export().Questions[0].Headings[0].Target;
            Expect(index.Expand(branch, true, true) && index.Export().Questions[0].VisibleHeadings().Count() == 3, "expand all");
            Expect(index.Expand(branch, false, true) && index.Export().Questions[0].VisibleHeadings().Count() == 1 &&
                   index.Export().Questions[1].VisibleHeadings().Count() == 2, "collapse only first");
            Expect(!index.Expand(branch with { Revision = branch.Revision + 1 }, true, true), "stale group");
        });
        Check("same titles in different prompts, branches and sibling positions",
              () =>
              {
                  var index = new ConversationIndex(Session);
                  index.Apply(Full(1, U(), T(1, "prefix"), T(2, "a"), A(), H(3, 2, "X"), H(4, 3, "Y"), H(5, 3, "Y"),
                                   H(6, 2, "Z"), H(7, 3, "Y"), U(), T(8, "prefix"), T(9, "b"), A(), H(10, 2, "X")));
                  var q = index.Export().Questions;
                  var all = q.SelectMany(x => x.Headings).ToArray();
                  Expect(all[2].Path.Occurrence == 2 && all[4].Path.Occurrence == 1, "path");
                  Expect(all.Select(x => index.Find(x.Target).Slot).SequenceEqual(new[] { 3, 4, 5, 6, 7, 10 }),
                         "locations");
              });
        Check("regeneration invalidates previous targets, including unchanged heading names",
              () =>
              {
                  var index = new ConversationIndex(Session);
                  index.Apply(Full(1, U(), T(0, "Q"), A("v1"), H(1, 2, "Same")));
                  var q = index.Export().Questions.Single();
                  index.Apply(Full(2, U(), T(5, "Q"), A("v2"), H(6, 2, "Same")));
                  Expect(index.Find(q.Headings[0].Target).State == Lookup.Stale &&
                             index.Find(q.Answer!).State == Lookup.Stale,
                         "regen");
                  Expect(index.Find(q.Target).Slot == 5, "question remains");
                  var current = index.Export().Questions.Single();
                  index.Apply(Full(3, U(), T(0, "Q"), A("v2"), H(4, 2, "Replacement")));
                  Expect(index.Find(current.Headings[0].Target).State == Lookup.Stale, "replacement");
              });
        Check("editing an earlier prompt invalidates the prior branch",
              () =>
              {
                  var index = new ConversationIndex(Session);
                  index.Apply(Range(1, true, true, "A", "B", "C"));
                  var before = index.Export().Questions;
                  index.Apply(Range(2, true, true, "A", "B2", "C"));
                  Expect(index.Find(before[0].Target).State == Lookup.Ready &&
                             index.Find(before[2].Target).State == Lookup.Stale,
                         "branch");
              });
        Check("prepend, evict, return, remap local slots without renumbering targets",
              () =>
              {
                  var index = new ConversationIndex(Session);
                  index.Apply(Range(1, false, true, "C", "D"));
                  var q = index.Export().Questions;
                  Expect(q[0].Number == null, "unknown start");
                  index.Apply(Range(2, false, false, "B", "C"));
                  Expect(index.Find(q[1].Target).State == Lookup.Later, "later");
                  index.Apply(Range(3, true, false, "A", "B"));
                  Expect(index.Export().Complete && index.Export().Questions.Length == 4, "complete");
                  index.Apply(Range(4, false, true, "B", "C", "D"));
                  Expect(index.Find(q[0].Target).Slot == 1 && index.Export().Questions[2].Id == q[0].Id, "remap");
                  Expect(index.Find(index.Export().Questions[0].Target).State == Lookup.Earlier, "earlier");
              });
        Check("identical user text stays distinct, partial duplicate alone is ambiguous",
              () =>
              {
                  var index = new ConversationIndex(Session);
                  index.Apply(Range(1, true, true, "repeat", "other", "repeat"));
                  var q = index.Export().Questions;
                  Expect(q[0].Id != q[2].Id, "duplicates merged");
                  Expect(index.Apply(Range(2, false, false, "repeat")) == Merge.Ambiguous, "ambiguous");
                  Expect(index.Find(q[0].Target).State == Lookup.Uncertain, "unsafe old slots");
                  Expect(index.Apply(Range(3, false, true, "other", "repeat")) == Merge.Applied &&
                             index.Find(q[2].Target).Slot == 1,
                         "context");
              });
        Check("stable message IDs distinguish identical text",
              () =>
              {
                  var index = new ConversationIndex(Session);
                  index.Apply(Full(1, U("a"), T(0, "same"), U("b"), T(1, "same")));
                  var q = index.Export().Questions;
                  index.Apply(Page(2, false, true, U("b"), T(8, "same")));
                  Expect(index.Find(q[1].Target).Slot == 8 && index.Find(q[0].Target).State == Lookup.Earlier, "ID");
              });
        Check("repeated sequence without anchors is ambiguous; complete replacement recovers",
              () =>
              {
                  var index = new ConversationIndex(Session);
                  index.Apply(Range(1, false, true, "echo", "echo", "echo"));
                  var old = index.Export().Questions.First().Target;
                  Expect(index.Apply(Range(2, false, false, "echo", "echo")) == Merge.Ambiguous, "repeating run");
                  Expect(index.Apply(Range(3, true, true, "new")) == Merge.Applied && index.Export().Complete,
                         "full frame");
                  Expect(index.Find(old).State == Lookup.Stale, "old question");
              });
        Check("regenerated answer invalidates the old branch suffix",
              () =>
              {
                  var index = new ConversationIndex(Session);
                  index.Apply(Full(1, U("id"), T(1, "Q"), A("r1"), H(2, 2, "H"), U(), T(3, "follow-up")));
                  var later = index.Export().Questions.Last().Target;
                  index.Apply(Page(2, true, false, U("id"), T(1, "Q"), A("r2"), H(2, 2, "H")));
                  Expect(index.Find(later).State == Lookup.Stale && !index.Export().EndKnown, "old branch suffix");
              });
        Check("no overlap, stale frame and foreign session cannot supply a target",
              () =>
              {
                  var index = new ConversationIndex(Session);
                  index.Apply(Range(5, false, true, "B"));
                  var q = index.Export().Questions[0];
                  Expect(index.Apply(Range(4, true, true, "old")) == Merge.Stale, "stale");
                  Expect(index.Apply(Range(8, true, true, "other") with { Session = Guid.NewGuid() }) ==
                             Merge.WrongSession,
                         "foreign");
                  Expect(index.Apply(Range(6, true, false, "A")) == Merge.Gap && !index.Export().Complete, "gap");
                  Expect(index.Find(q.Target).State == Lookup.Uncertain, "unsafe");
              });
    }
    sealed class Fake(Frame initial) : IConversationPort, IQuestionTimeline, IDirectoryObserver
    {
        public Action<Frame, DirectoryView>? OnObserve;
        public void Observe(Frame frame, DirectoryView view) => OnObserve?.Invoke(frame, view);
        public Frame Page = initial;
        public bool Current = true;
        public Alignment Hit = Alignment.Hidden;
        public Action<ActionKind>? OnMove;
        public Func<int, bool>? Select;
        public bool SelectQuestion(Frame frame, int index) => Select?.Invoke(index) ?? false;
        public Action? CaptureHook;
        public readonly List<ActionKind> Moves = new();
        private long seq;
        public long Captures => seq;
        public Frame Capture()
        {
            var snapshot = Page with { Sequence = ++seq };
            CaptureHook?.Invoke();
            return snapshot;
        }
        public bool IsCurrent(Frame frame) => Current && frame.Sequence == seq;
        public Alignment Inspect(Frame frame, int slot) => Hit;
        public bool Move(Frame frame, ActionKind action, int slot)
        {
            Moves.Add(action);
            OnMove?.Invoke(action);
            return Current;
        }
        public void Dispose()
        {
        }
    }

    static void WorkerTests()
    {
        static Frame Branch() => Full(0, U(), T(0, "Q"), A(), H(1, 1, "A"), H(2, 2, "B"), H(3, 3, "C"));
        Check("cached folds reuse the verified view, jumps and ordinary folds still capture", () =>
        {
            var fake = new Fake(Branch()) { Hit = Alignment.Visible };
            using var worker = new NavigationWorker(() => fake);
            var view = worker.RefreshAsync().Result.View!;
            var target = view.Questions[0].Headings[0].Target;
            var folded = worker.ExpandCachedAsync(target, false, view.Sequence).Result;
            Expect(folded.Status == Outcome.Updated && folded.View!.Sequence == view.Sequence &&
                   folded.View.Questions[0].VisibleHeadings().Count() == 1, "fold");
            var all = worker.ExpandAllCachedAsync(target, true, view.Sequence).Result;
            Expect(all.Status == Outcome.Updated && all.View!.Questions[0].VisibleHeadings().Count() == 3 &&
                   view.Questions[0].VisibleHeadings().Count() == 2 && fake.Captures == 1, "expand all");
            Expect(worker.JumpAsync(target, Fast).Result.Status == Outcome.Visible && fake.Captures == 2, "verify jump");
            Expect(worker.ExpandAsync(target, false).Result.Status == Outcome.Updated && fake.Captures == 3, "fresh");
        });
        Check("outdated fold sequence, revision, branch or session requires a fresh capture", () =>
        {
            var fake = new Fake(Branch());
            using var worker = new NavigationWorker(() => fake);
            var view = worker.RefreshAsync().Result.View!;
            var target = view.Questions[0].Headings[0].Target;
            worker.RefreshAsync().Wait();
            var result = worker.ExpandCachedAsync(target, false, view.Sequence).Result;
            Expect(result.Status == Outcome.Updated && result.View!.Sequence == 3 && fake.Captures == 3, "old view");
            foreach (var invalid in new[] { target with { Revision = target.Revision + 1 },
                                            view.Questions[0].Headings[2].Target,
                                            target with { Session = Guid.NewGuid() } })
            {
                var before = fake.Captures;
                result = worker.ExpandAllCachedAsync(invalid, true, before).Result;
                Expect(result.Status == Outcome.Stale && fake.Captures == before + 1, "invalid branch");
                worker.RefreshAsync().Wait();
            }
        });
        Check("a superseded capture invalidates cached folding before a session switch", () =>
        {
            var fake = new Fake(Branch());
            using var worker = new NavigationWorker(() => fake);
            var view = worker.RefreshAsync().Result.View!;
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            fake.CaptureHook = () =>
            {
                entered.Set();
                if (!release.Wait(2000)) throw new TimeoutException();
            };
            var reading = worker.RefreshAsync();
            Expect(entered.Wait(1500), "reader start");
            fake.Page = Branch() with { Session = Guid.NewGuid() };
            var fold = worker.ExpandCachedAsync(view.Questions[0].Headings[0].Target, false, view.Sequence);
            release.Set();
            Expect(reading.Result.Status == Outcome.Cancelled && fold.Result.Status == Outcome.Stale &&
                   fake.Captures == 3 && fake.Moves.Count == 0, "must recheck switched session");
        });
        Check("read only refresh, bounded on-demand loading and earlier target",
              () =>
              {
                  var fake = new Fake(Range(0, false, true, "C", "D"));
                  using var w = new NavigationWorker(() => fake);
                  var last = w.RefreshAsync().Result.View!.Questions.Last();
                  Expect(fake.Moves.Count == 0, "passive scrolling");
                  fake.OnMove = a =>
                  {
                      fake.Page = a == ActionKind.Later   ? Range(0, false, true, "C", "D")
                                  : fake.Moves.Count == 1 ? Range(0, false, false, "B", "C")
                                                          : Range(0, true, false, "A", "B");
                  };
                  Expect(w.LoadEarlierAsync(Fast with { MaxSteps = 1 }).Result.Status == Outcome.MoreAvailable,
                         "limit");
                  var top = w.LoadEarlierAsync(Fast).Result;
                  Expect(top.Status == Outcome.StartReached && top.View!.Questions.Length == 4, "history");
                  fake.Hit = Alignment.Visible;
                  fake.OnMove = a => fake.Page =
                      fake.Moves.Count == 3 ? Range(0, false, false, "B", "C") : Range(0, false, true, "C", "D");
                  var jump = w.JumpAsync(last.Target, Fast).Result;
                  Expect(jump.Status == Outcome.Visible && jump.Steps == 2 && fake.Moves.Last() == ActionKind.Later,
                         "return");
                  fake.OnMove = a => fake.Page = Range(0, false, false, "B", "C");
                  Expect(w.JumpAsync(top.View!.Questions[1].Target, Fast).Result.Status == Outcome.Visible &&
                             fake.Moves.Last() == ActionKind.Earlier,
                         "earlier target");
              });
        Check("visible targets do not scroll, obscured target needs validation",
              () =>
              {
                  var fake = new Fake(Range(0, true, true, "Q")) { Hit = Alignment.Visible };
                  using var w = new NavigationWorker(() => fake);
                  var target = w.RefreshAsync().Result.View!.Questions[0].Headings[0].Target;
                  Expect(w.JumpAsync(target, Fast).Result.Steps == 0, "already visible");
                  fake.Hit = Alignment.Hidden;
                  Expect(w.JumpAsync(target, Fast).Result.Status == Outcome.NotVisible, "false positive");
                  fake.OnMove = action =>
                  {
                      if (action == ActionKind.Center)
                          fake.Hit = Alignment.Visible;
                  };
                  var ok = w.JumpAsync(target, Fast).Result;
                  Expect(ok.Steps == 2 && ok.Status == Outcome.Visible, "correction");
              });
        Check("session changes after scroll and stale target cannot cause a second action",
              () =>
              {
                  var fake = new Fake(Range(0, true, true, "Q"));
                  using var w = new NavigationWorker(() => fake);
                  var target = w.RefreshAsync().Result.View!.Questions[0].Target;
                  fake.OnMove = a => fake.Page = fake.Page with { Session = Guid.NewGuid() };
                  Expect(w.JumpAsync(target, Fast).Result.Status == Outcome.Stale, "switched");
                  Expect(w.JumpAsync(target, Fast).Result.Status == Outcome.Stale && fake.Moves.Count == 1,
                         "old request");
              });
        Check("foreground loss stops correction",
              () =>
              {
                  var fake = new Fake(Range(0, true, true, "Q"));
                  using var w = new NavigationWorker(() => fake);
                  var target = w.RefreshAsync().Result.View!.Questions[0].Target;
                  fake.CaptureHook = () => fake.Current = false;
                  Expect(w.JumpAsync(target, Fast).Result.Status == Outcome.Inactive && fake.Moves.Count == 0,
                         "background");
              });
        Check("cancelled COM read cannot publish stale results",
              () =>
              {
                  var fake = new Fake(Range(0, true, true, "old"));
                  using var w = new NavigationWorker(() => fake);
                  using var entered = new ManualResetEventSlim();
                  using var release = new ManualResetEventSlim();
                  fake.CaptureHook = () =>
                  {
                      entered.Set();
                      if (!release.Wait(2000))
                          throw new TimeoutException();
                  };
                  var slow = w.RefreshAsync();
                  Expect(entered.Wait(1500), "reader start");
                  fake.Page = Range(0, true, true, "new");
                  var latest = w.RefreshAsync();
                  release.Set();
                  Expect(slow.Result.Status == Outcome.Cancelled && slow.Result.View == null, "cancelled");
                  Expect(latest.Result.View!.Questions.Single().Prompt == "new", "latest");
              });
        Check("external cancellation during scroll and recovery",
              () =>
              {
                  var fake = new Fake(Range(0, true, true, "Q"));
                  using var w = new NavigationWorker(() => fake);
                  using var token = new CancellationTokenSource();
                  var target = w.RefreshAsync().Result.View!.Questions[0].Target;
                  fake.OnMove =
                      _ => token.Cancel();
                  Expect(w.JumpAsync(target, Fast, token.Token).Result.Status == Outcome.Cancelled, "cancel");
                  Expect(w.RefreshAsync().Result.Status == Outcome.Updated && fake.Moves.Count == 1, "resume");
              });
        Check("manual viewport gap requires fresh targets",
              () =>
              {
                  var fake = new Fake(Range(0, false, true, "bottom"));
                  using var w = new NavigationWorker(() => fake);
                  var old = w.RefreshAsync().Result.View!.Questions[0].Target;
                  fake.Page = Range(0, true, false, "top");
                  Expect(w.JumpAsync(old, Fast).Result.Status == Outcome.Uncertain, "gap must stop navigation");
                  var reset = w.RefreshAsync().Result.View!;
                  Expect(reset.Questions.Single().Prompt == "top" && !reset.Complete, "rebase");
                  Expect(w.JumpAsync(old, Fast).Result.Status == Outcome.Stale && fake.Moves.Count == 0,
                         "wrong destination");
              });
        Check("new jump supersedes a pending jump before a second scroll",
              () =>
              {
                  var fake = new Fake(Range(0, true, true, "one", "two"));
                  using var w = new NavigationWorker(() => fake);
                  var q = w.RefreshAsync().Result.View!.Questions;
                  using var entered = new ManualResetEventSlim();
                  using var release = new ManualResetEventSlim();
                  fake.OnMove =
                      _ =>
                  {
                      entered.Set();
                      if (!release.Wait(2000))
                          throw new TimeoutException();
                  };
                  var first = w.JumpAsync(q[0].Target, Fast);
                  Expect(entered.Wait(1500), "start first jump");
                  var second = w.JumpAsync(q[1].Target, Fast);
                  fake.Hit = Alignment.Visible;
                  release.Set();
                  Expect(first.Result.Status == Outcome.Cancelled && second.Result.Status == Outcome.Visible &&
                             fake.Moves.Count == 1,
                         "supersede");
              });
        Check("stalled history and slow provider obey action budgets",
              () =>
              {
                  var fake = new Fake(Range(0, false, true, "Q") with { ScrollPercent = 100 });
                  using var w = new NavigationWorker(() => fake);
                  var result = w.LoadEarlierAsync(Fast).Result;
                  Expect(result.Status == Outcome.MoreAvailable && result.Steps == 2, "stalled");
                  fake.CaptureHook = () => Thread.Sleep(30);
                  Expect(w.LoadEarlierAsync(Fast with { Milliseconds = 5 }).Result.Status == Outcome.Timeout &&
                             fake.Moves.Count == 2,
                         "timeout");
              });
    }
    static void LocalTests()
    {
        using var home = new TestHome();
        var id = Guid.NewGuid();
        var catalog = Path.Combine(home.Path, "session_index.jsonl");
        var file = Path.Combine(home.Path, "sessions", $"rollout-2026-{id}.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        string Entry(Guid key, string name) => JsonSerializer.Serialize(new { id = key, thread_name = name }) + "\n";
        string Line(string kind, string key, string text, string phase = "final_answer") =>
            JsonSerializer.Serialize(new { type = "event_msg", payload = new { type = "item_completed",
                item = new { type = kind, id = key, phase, content = new[] {
                    new { type = kind == "UserMessage" ? "text" : "Text", text } } } } }) + "\n";
        File.WriteAllText(catalog, Entry(id, "old") + Entry(id, "current"));
        const string reply = "<send_user_message_question_reply>\n[{\"question\":\"确认\",\"answer\":\"同意\"}]\n</send_user_message_question_reply>\n";
        var data = Line("UserMessage", "u1", "first") +
                   Line("AgentMessage", "progress", "# working", "commentary") +
                   Line("AgentMessage", "a1", "## **Overview**\n~~~markdown\n## sample\n~~~\n### [Details](url)") +
                   Line("UserMessage", "u2", reply) + Line("UserMessage", "u3", "last");
        File.WriteAllText(file, data);
        var local = new CodexHistory(home.Path);
        Frame Last() => local.Enrich(Page(0, false, true, U(), T(0, "last"), T(1, "10:06 AM")), "current", 3);
        Check("Codex reads all prompts, answers and real headings without moving the host", () =>
        {
            var fake = new Fake(Last());
            using var worker = new NavigationWorker(() => fake);
            var view = worker.RefreshAsync().Result.View!;
            Expect(view.HasLocalHistory && view.Complete && view.WindowStart == 2 && view.Questions.Length == 3,
                   "background full directory");
            Expect(view.Questions[1].Prompt == "同意" && view.Questions[1].Answer == null &&
                   view.Questions[0].Headings.Select(h => h.Path.Title).SequenceEqual(new[] { "Overview", "Details" }),
                   "markdown and reply");
            fake.Page = Last();
            Expect(worker.RefreshAsync().Result.View!.Questions[0].Id == view.Questions[0].Id &&
                   fake.Moves.Count == 0, "passive");
        });
        Check("explicit local heading jump verifies the new UIA slice", () =>
        {
            var fake = new Fake(Last()) { Hit = Alignment.Visible };
            int calls = 0;
            fake.Select = n =>
            {
                Expect(n == 0, "ordinal");
                calls++;
                fake.Page = local.Enrich(Page(0, true, false, U(), T(1, "first"), A(), H(2, 2, "Overview"),
                    H(3, 3, "Details")), "current", 3);
                return true;
            };
            using var worker = new NavigationWorker(() => fake);
            var target = worker.RefreshAsync().Result.View!.Questions[0].Headings[1].Target;
            Expect(calls == 0 && worker.JumpAsync(target, Fast).Result.Status == Outcome.Visible &&
                   calls == 1 && fake.Moves.Count == 0, "explicit activation");
        });
        Check("wrong title, stale native count and mismatched content remain partial", () =>
        {
            var last = Range(0, false, true, "last");
            Expect(!local.Enrich(last, "old", 3).HasLocalHistory && !local.Enrich(last, "current", 4).HasLocalHistory &&
                   !local.Enrich(Range(0, false, true, "wrong"), "current", 3).HasLocalHistory, "reject");
        });
        Check("incremental append tolerates partial writes and skips duplicate records", () =>
        {
            var next = Line("UserMessage", "u4", "more");
            File.AppendAllText(file, Line("AgentMessage", "a3", "# Latest") + next[..10]);
            Expect(Last().HasLocalHistory, "pending record");
            File.AppendAllText(file, next[10..] + next);
            var frame = local.Enrich(Range(1, false, true, "more"), "current", 4);
            var map = new ConversationIndex(Session);
            map.Apply(frame);
            var view = map.Export();
            Expect(view.Questions.Length == 4 && view.Questions[2].Headings.Single().Path.Title == "Latest",
                   "incremental tail");
        });
        Check("truncation reloads the history and duplicate titles disable local display", () =>
        {
            File.WriteAllText(file, data);
            Expect(Last().HasLocalHistory, "truncated");
            File.AppendAllText(catalog, Entry(Guid.NewGuid(), "current"));
            Expect(!Last().HasLocalHistory, "same title");
        });
        Check("unresolved rollback stays on the visible window", () =>
        {
            File.WriteAllText(catalog, Entry(id, "current"));
            File.AppendAllText(file, "{\"type\":\"event_msg\",\"payload\":{\"type\":\"thread_rolled_back\"}}\n");
            Expect(!Last().HasLocalHistory && !Last().HasLocalHistory, "rollback fallback");
        });
    }

    static void ChatTests()
    {
        var bottom = Range(1, false, true, "last");
        Check("ordinary snapshot supplies the whole directory without a scroll", () =>
        {
            var cache = FromObservedChat();
            var fake = new Fake(cache.Enrich(bottom, "demo", 3));
            using var worker = new NavigationWorker(() => fake);
            var view = worker.RefreshAsync().Result.View!;
            Expect(view.Complete && view.IsChatSnapshot && view.WindowStart == 2 && view.Questions.Sum(q => q.Headings.Length) == 3 &&
                   view.Questions[0].Headings[1].Path.Depth == 2 && view.Questions[1].Answer == null &&
                   fake.Moves.Count == 0, "cached window");
            cache.Clear();
            fake.Page = cache.Enrich(bottom, "demo", 3);
            Expect(!worker.RefreshAsync().Result.View!.IsChatSnapshot, "cleared");
        });
        ChatHistory FromObservedChat(ChatHistory? cache = null)
        {
            var index = new ConversationIndex(Guid.NewGuid());
            var frame = Page(1, true, true, U(), T(1, "first"), A(), H(2, 2, "Section"),
                H(3, 3, "Child"), U(), T(4, "middle"), U(), T(5, "last"), A(), H(6, 1, "End"))
                with { Session = index.Session };
            Expect(index.Apply(frame) == Merge.Applied, "observed index");
            var history = cache ?? new ChatHistory();
            Expect(history.TryRemember(index.Export(), frame, "demo", null), "save directory");
            return history;
        }
        Check("passive refresh waits for user-loaded overlap without scrolling or selecting", () =>
        {
            var cache = new ChatHistory(1, 1000);
            var fake = new Fake(Range(1, false, true, "middle", "last"))
            {
                Select = _ => throw new Exception("unexpected activation"),
                OnObserve = (frame, view) => cache.TryRemember(view, frame, "demo", 3)
            };
            using var worker = new NavigationWorker(() => fake);
            for (int i = 0; i < 4; i++)
                Expect(!worker.RefreshAsync().Result.View!.Complete && cache.CountChats == 0, "partial view");
            fake.Page = Range(0, true, false, "first", "middle");
            var view = worker.RefreshAsync().Result.View!;
            Expect(view.Complete && !view.IsChatSnapshot && view.Questions.Length == 3 &&
                   cache.CountChats == 1 && !cache.Enrich(fake.Page, "demo", 3).HasLocalHistory, "live directory");
            fake.Page = fake.Page with { Parts = fake.Page.Parts.Add(H(25, 3, "child")) };
            var updated = worker.RefreshAsync().Result.View!;
            Expect(updated.Questions[0].Id == view.Questions[0].Id && cache.CountChats == 1, "replace same visit");
            fake.Page = cache.Enrich(bottom with { Session = Guid.NewGuid() }, "demo", 3);
            var restored = worker.RefreshAsync().Result.View!;
            Expect(restored.IsChatSnapshot && restored.WindowStart == 2 && restored.Questions.Length == 3 &&
                   restored.Questions[1].Headings.Last().Path.Title == "child" && fake.Moves.Count == 0 &&
                   fake.Captures == 7 && cache.CountChats == 1, "read back after switching away and returning");
        });
        Check("streaming, repeated prompts and chat switches keep passive navigation read-only", () =>
        {
            var fake = new Fake(Page(0, true, false, U(), T(0, "new")))
            {
                Select = _ => throw new Exception("unexpected timeline activation"),
                OnMove = _ => throw new Exception("unexpected scroll")
            };
            using var worker = new NavigationWorker(() => fake);
            DirectoryView Refresh()
            {
                var result = worker.RefreshAsync().Result;
                Expect(result.Status == Outcome.Updated && result.Steps == 0, "read only");
                return result.View!;
            }
            var initial = Refresh();
            fake.Page = fake.Page with { Parts = fake.Page.Parts.Add(A()).Add(H(1, 2, "answer")) };
            var streamed = Refresh();
            Expect(streamed.Questions.Single().Id == initial.Questions.Single().Id &&
                   streamed.Questions[0].Headings.Length == 1, "first answer appears in place");
            var next = Guid.NewGuid();
            fake.Page = Range(0, false, true, "same", "same", "last") with { Session = next };
            Expect(Refresh().Questions.Length == 3, "new conversation");
            fake.Page = Range(0, true, false, "first", "same", "same") with { Session = next };
            var ambiguous = Refresh();
            Expect(!ambiguous.Complete && ambiguous.Questions.Length == 3 &&
                   ambiguous.Questions.All(q => q.Prompt != "last"), "never guess overlap from repeats");
            fake.Page = bottom;
            Expect(Refresh().Questions.Single().Prompt == "last" && fake.Captures == 5, "return to original chat");
        });
        Check("missing overlap, inactive windows and stale frames cannot populate ordinary history", () =>
        {
            var cache = new ChatHistory();
            int seen = 0;
            var fake = new Fake(bottom)
            {
                OnObserve = (frame, view) => { seen++; cache.TryRemember(view, frame, "demo", null); }
            };
            using var worker = new NavigationWorker(() => fake);
            worker.RefreshAsync().Wait();
            fake.Page = Range(0, true, false, "first");
            Expect(!worker.RefreshAsync().Result.View!.Complete, "gap restarts from loaded range");
            fake.Current = false;
            fake.Page = Range(0, true, true, "first", "last");
            Expect(worker.RefreshAsync().Result.Status == Outcome.Inactive && seen == 2, "ignore inactive page");
            var index = new ConversationIndex(Session);
            var frame = fake.Page with { Sequence = 1 };
            index.Apply(frame);
            var view = index.Export();
            Expect(!cache.TryRemember(view, frame with { Sequence = 2 }, "demo", 2) &&
                   !cache.TryRemember(view, frame with { Session = Guid.NewGuid() }, "demo", 2) &&
                   !cache.TryRemember(view, frame, "demo", 3) &&
                   !cache.TryRemember(view, frame with { Parts = bottom.Parts }, "demo", 2) &&
                   !cache.TryRemember(view with { WindowStart = 1 }, frame, "demo", 2) &&
                   cache.CountChats == 0 && fake.Moves.Count == 0, "reject unverified directory");
        });
        Check("ordinary offscreen heading jump pages only on explicit selection and verifies the landing", () =>
        {
            var cache = FromObservedChat();
            Frame Main(Frame frame) => cache.Enrich(frame, "demo", null);
            var fake = new Fake(Main(bottom)) { Hit = Alignment.Visible };
            var attempts = new List<int>();
            fake.Select = i => { attempts.Add(i); return false; };
            fake.OnMove = action => fake.Page = fake.Moves.Count == 1
                ? Main(Range(0, false, false, "middle"))
                : Main(Page(0, true, false, U(), T(1, "first"), A(), H(2, 2, "Section"), H(3, 3, "Child")));
            using var worker = new NavigationWorker(() => fake);
            var target = worker.RefreshAsync().Result.View!.Questions[0].Headings[1].Target;
            var result = worker.JumpAsync(target, Fast).Result;
            Expect(result.Status == Outcome.Visible && attempts.SequenceEqual([0]) &&
                   fake.Moves.SequenceEqual([ActionKind.Earlier, ActionKind.Earlier]), "verified fallback");
        });
        Check("ordinary history requires unique matching live anchors and compatible button count", () =>
        {
            var cache = FromObservedChat();
            Expect(cache.Enrich(bottom, "demo", 3).HasLocalHistory &&
                   !cache.Enrich(bottom, "other", 3).HasLocalHistory &&
                   !cache.Enrich(bottom, "demo", 4).HasLocalHistory &&
                   !cache.Enrich(Range(1, false, true, "mismatch"), "demo", 3).HasLocalHistory, "guard");
            FromObservedChat(cache);
            Expect(!cache.Enrich(bottom, "demo", 3).HasLocalHistory, "ambiguous");
        });
    }

    sealed class TestHome : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("ChatNavTest-").FullName;
        public void Dispose() => Directory.Delete(Path, true);
    }

    static void Main()
    {
        IndexTests();
        IndexReuseTests();
        WorkerTests();
        LocalTests();
        JsonLineTests();
        ChatTests();
        ChatHistoryBudgetTests.Run(Check);
        Console.WriteLine($"Passed {passed} tests");
    }
}
