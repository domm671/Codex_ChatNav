using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace ChatNav.Core;

public enum ActionKind
{
    Reveal,
    Center,
    Earlier,
    Later
}
public enum Alignment
{
    Visible,
    Hidden,
    Missing
}

// All members run on a single background thread. Slots may only be used with the
// frame that produced them. Implementations must check the host before acting.
public interface IConversationPort : IDisposable
{
    Frame Capture();
    bool IsCurrent(Frame frame);
    Alignment Inspect(Frame frame, int slot);
    bool Move(Frame frame, ActionKind action, int slot);
}

// Called on the reader thread after a passive capture has been validated and merged.
public interface IDirectoryObserver
{
    void Observe(Frame frame, DirectoryView view);
}

public interface IQuestionTimeline
{
    bool SelectQuestion(Frame frame, int index);
}

public enum Outcome
{
    Updated,
    Visible,
    StartReached,
    MoreAvailable,
    Uncertain,
    Ambiguous,
    Stale,
    Inactive,
    Unavailable,
    NotVisible,
    Cancelled,
    Timeout
}
public sealed record Result(Outcome Status, DirectoryView? View, int Steps);
public sealed record Budget(int MaxSteps = 6, int Milliseconds = 3000, int SettleMilliseconds = 180);

public sealed class NavigationWorker : IDisposable
{
    private enum Operation
    {
        Refresh,
        LoadEarlier,
        Jump,
        Expand,
        ExpandAll
    }
    private sealed record Request(Operation Op, Target? Target, bool Expanded, long? ExpectedSequence, Budget Budget,
                                  CancellationTokenSource Stop, TaskCompletionSource<Result> Completion);
    private readonly BlockingCollection<Request> queue = new();
    private readonly object gate = new();
    private readonly Thread worker;
    private Request? current;
    private ConversationIndex? index;
    private long? publishedSequence;
    private bool disposed;

    public NavigationWorker(Func<IConversationPort> createPort)
    {
        worker = new Thread(() => Run(createPort)) { IsBackground = true, Name = "ChatNav.Reader" };
        if (OperatingSystem.IsWindows())
            worker.SetApartmentState(ApartmentState.MTA);
        worker.Start();
    }

    public Task<Result> RefreshAsync(CancellationToken token = default) => Post(Operation.Refresh, null, false, null,
                                                                                token);
    public Task<Result> LoadEarlierAsync(Budget? budget = null,
                                         CancellationToken token = default) => Post(Operation.LoadEarlier, null, false,
                                                                                    budget, token);
    public Task<Result> JumpAsync(Target target, Budget? budget = null,
                                  CancellationToken token = default) => Post(Operation.Jump, target, false, budget,
                                                                             token);
    public Task<Result> ExpandAsync(Target target, bool expanded,
                                    CancellationToken token = default) => Post(Operation.Expand, target, expanded, null,
                                                                               token);

    public Task<Result> ExpandAllAsync(Target branch, bool expanded, CancellationToken token = default) =>
        Post(Operation.ExpandAll, branch, expanded, null, token);

    public Task<Result> ExpandCachedAsync(Target target, bool expanded, long expectedSequence,
                                          CancellationToken token = default) =>
        Post(Operation.Expand, target, expanded, null, token, expectedSequence);

    public Task<Result> ExpandAllCachedAsync(Target branch, bool expanded, long expectedSequence,
                                             CancellationToken token = default) =>
        Post(Operation.ExpandAll, branch, expanded, null, token, expectedSequence);

    public void Cancel()
    {
        lock (gate) current?.Stop.Cancel();
    }

    private Task<Result> Post(Operation op, Target? target, bool expanded, Budget? budget, CancellationToken token,
                              long? expectedSequence = null)
    {
        budget ??= new();
        if (budget.MaxSteps < 0 || budget.Milliseconds <= 0 || budget.SettleMilliseconds < 0)
            throw new ArgumentOutOfRangeException(nameof(budget));
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (token.IsCancellationRequested)
                return Task.FromResult(new Result(Outcome.Cancelled, null, 0));
            current?.Stop.Cancel();
            current = new(op, target, expanded, expectedSequence, budget, CancellationTokenSource.CreateLinkedTokenSource(token),
                          new(TaskCreationOptions.RunContinuationsAsynchronously));
            queue.Add(current);
            return current.Completion.Task;
        }
    }

    private void Run(Func<IConversationPort> createPort)
    {
        IConversationPort? port = null;
        try
        {
            foreach (var request in queue.GetConsumingEnumerable())
            {
                Result result;
                try
                {
                    request.Stop.Token.ThrowIfCancellationRequested();
                    port ??= createPort();
                    result = Execute(port, request);
                }
                catch (OperationCanceledException)
                {
                    result = new(Outcome.Cancelled, null, 0);
                }
                catch (Exception ex) when (ex is COMException or InvalidOperationException or TimeoutException)
                {
                    index = null;
                    result = new(ex is TimeoutException ? Outcome.Timeout : Outcome.Unavailable, null, 0);
                }
                catch (Exception ex)
                {
                    index = null;
                    request.Completion.TrySetException(ex);
                    result = new(Outcome.Unavailable, null, 0);
                }
                lock (gate)
                {
                    if (current != request || request.Stop.IsCancellationRequested)
                        result = new(Outcome.Cancelled, null, result.Steps);
                    // Even a cancelled capture can replace the port's layout before index.Apply.
                    publishedSequence = result.Status is Outcome.Updated or Outcome.Visible or Outcome.StartReached
                        ? result.View?.Sequence : null;
                    if (ReferenceEquals(current, request))
                        current = null;
                    request.Completion.TrySetResult(result);
                    request.Stop.Dispose();
                }
            }
        }
        finally
        {
            port?.Dispose();
        }
    }

    private Result Execute(IConversationPort port, Request request)
    {
        var timer = Stopwatch.StartNew();
        var token = request.Stop.Token;
        var budget = request.Budget;
        int steps = 0, corrections = 0, stalled = 0;
        bool triedTimeline = false;
        double? before = null;
        Guid? session = null;
        Result Finish(Outcome status) => new(status, index?.Export(), steps);
        void Check()
        {
            token.ThrowIfCancellationRequested();
            if (timer.ElapsedMilliseconds >= budget.Milliseconds)
                throw new TimeoutException();
        }
        // Folding only changes presentation. Expand validates the session, row, revision and branch.
        if (request.Op is Operation.Expand or Operation.ExpandAll &&
            request.ExpectedSequence is long expected && expected == publishedSequence &&
            index != null && index.Expand(request.Target!, request.Expanded, request.Op == Operation.ExpandAll))
            return Finish(Outcome.Updated);

        while (true)
        {
            Check();
            var frame = port.Capture();
            Check();
            if (!port.IsCurrent(frame))
            {
                index = null;
                return Finish(Outcome.Inactive);
            }
            Check();
            if (index?.Session != frame.Session)
                index = new ConversationIndex(frame.Session);
            if ((session.HasValue && session != frame.Session) ||
                (request.Target != null && request.Target.Session != frame.Session))
                return Finish(Outcome.Stale);
            session = frame.Session;
            var merge = index.Apply(frame);
            if (request.Op == Operation.Refresh && merge is Merge.Gap or Merge.Ambiguous)
            {
                // A manual scroll can skip every cached anchor. Restart from this window
                // on passive refresh only. Never rebind a pending jump to this new list.
                index = new ConversationIndex(frame.Session);
                merge = index.Apply(frame);
            }
            if (merge != Merge.Applied)
                return Finish(merge switch { Merge.Ambiguous => Outcome.Ambiguous, Merge.Gap => Outcome.Uncertain,
                                             _ => Outcome.Stale });

            if (request.Op == Operation.Refresh)
            {
                var view = index.Export();
                if (port is IDirectoryObserver observer)
                    observer.Observe(frame, view);
                return new(Outcome.Updated, view, steps);
            }
            if (request.Op is Operation.Expand or Operation.ExpandAll)
                return Finish(index.Expand(request.Target!, request.Expanded, request.Op == Operation.ExpandAll)
                              ? Outcome.Updated : Outcome.Stale);

            if (before.HasValue && frame.ScrollPercent.HasValue)
                stalled = Math.Abs(before.Value - frame.ScrollPercent.Value) < 0.001 ? stalled + 1 : 0;
            ActionKind action;
            int slot = -1;
            if (request.Op == Operation.LoadEarlier)
            {
                if (frame.AtStart)
                    return Finish(Outcome.StartReached);
                action = ActionKind.Earlier;
            }
            else
            {
                var location = index.Find(request.Target!);
                switch (location.State)
                {
                case Lookup.Ready:
                    slot = location.Slot;
                    var hit = port.Inspect(frame, slot);
                    Check();
                    if (!port.IsCurrent(frame))
                    {
                        index = null;
                        return Finish(Outcome.Inactive);
                    }
                    if (hit == Alignment.Visible)
                        return Finish(Outcome.Visible);
                    if (hit == Alignment.Missing)
                        return Finish(Outcome.Unavailable);
                    if (corrections >= 2)
                        return Finish(Outcome.NotVisible);
                    action = corrections++ == 0 ? ActionKind.Reveal : ActionKind.Center;
                    break;
                case Lookup.Earlier:
                    action = ActionKind.Earlier;
                    break;
                case Lookup.Later:
                    action = ActionKind.Later;
                    break;
                case Lookup.Stale:
                    return Finish(Outcome.Stale);
                case Lookup.Uncertain:
                    return Finish(Outcome.Uncertain);
                default:
                    return Finish(Outcome.Unavailable);
                }
            }
            if (steps >= budget.MaxSteps || stalled >= 2)
                return Finish(Outcome.MoreAvailable);
            if (!port.IsCurrent(frame))
            {
                index = null;
                return Finish(Outcome.Inactive);
            }
            Check();
            before = frame.ScrollPercent;
            // Try the native timeline once, then verify the actual landing on the next capture.
            bool seek = false;
            if (request.Op == Operation.Jump && !triedTimeline && action is ActionKind.Earlier or ActionKind.Later)
            {
                triedTimeline = true;
                int position = index.LocalPosition(request.Target!);
                if (position >= 0 && port is IQuestionTimeline timeline)
                    seek = timeline.SelectQuestion(frame, position);
            }
            if (!seek && !port.Move(frame, action, slot))
                return Finish(Outcome.Unavailable);
            steps++;
            Check();
            int remaining = Math.Max(0, budget.Milliseconds - (int)timer.ElapsedMilliseconds);
            token.WaitHandle.WaitOne(Math.Min(budget.SettleMilliseconds, remaining));
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed)
                return;
            disposed = true;
            current?.Stop.Cancel();
            queue.CompleteAdding();
        }
        // An outstanding provider call can return late. Do not block a UI indefinitely.
        if (worker.Join(1000))
            queue.Dispose();
    }
}
