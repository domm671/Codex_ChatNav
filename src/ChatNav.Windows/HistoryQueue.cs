using System;
using System.IO;
using System.Linq;
using ChatNav.Core;

namespace ChatNav.Windows;

public sealed record HistoryRequest(Frame Frame, string Title, int? NativeCount)
{
    public IntPtr Owner { get; init; }
}

// Only the most recent foreground chat may publish a request. Suspensions,
// successful local reads and switches invalidate an already issued ticket.
public sealed class HistoryQueue
{
    public ChatHistory History { get; } = new();
    public event Action<IntPtr, Guid>? ReplicaCommitted;
    private readonly object gate = new();
    private HistoryRequest? current;
    private Guid ticket;
    private bool enabled = true;
    private long observed;
    private int confirmations;
    private string resident = "待命";
    private (Guid Ticket, IntPtr Owner, string Title, string? FirstUser)? attempted;
    private long nextAutomaticAttempt;

    internal void Report(string message) { lock (gate) resident = message; }

    public bool Enabled
    {
        get { lock (gate) return enabled; }
        set
        {
            lock (gate)
            {
                enabled = value;
                if (!value) ResetVisit();
            }
        }
    }

    public void Clear()
    {
        lock (gate)
        {
            ResetVisit();
            resident = "待命";
            History.Clear();
        }
    }

    // Losing focus, an empty UIA frame or a new document session can invalidate
    // a ticket without the user actually switching conversations.
    public void ResetVisit()
    {
        lock (gate)
        {
            current = null;
            attempted = null;
            nextAutomaticAttempt = 0;
        }
    }

    public bool TryStart(Guid expected)
    {
        lock (gate)
        {
            if (Pending() is not {} work || work.Ticket != expected)
                return false;
            if (attempted?.Ticket == expected) return false;
            var request = work.Request;
            attempted = (expected, request.Owner, request.Title, FirstUser(request));
            // The client may rename a new chat and rebuild all its UIA nodes at
            // once. Limit automatic retries even if both identity hints changed.
            nextAutomaticAttempt = Environment.TickCount64 + 15000;
            return true;
        }
    }

    private static string? FirstUser(HistoryRequest request) =>
        request.Frame.Parts.FirstOrDefault(p => p.Kind == PartKind.User)?.Instance;

    public string Status
    {
        get
        {
            lock (gate)
            {
                if (!enabled) return "自动补全已关闭";
                var state = "常驻读取器" + resident;
                return current == null ? state : state + "，等待补全历史";
            }
        }
    }

    public void Observe(HistoryRequest? request)
    {
        lock (gate)
        {
            if (!enabled || request == null)
            {
                current = null;
                return;
            }
            if (current?.Frame.Session != request.Frame.Session || current.Title != request.Title ||
                current.Owner != request.Owner || Environment.TickCount64 - observed >= 8000)
            {
                if (attempted is {} prior && prior.Owner == request.Owner &&
                    (prior.Title == request.Title || (prior.FirstUser != null && prior.FirstUser == FirstUser(request))))
                {
                    current = null;
                    return;
                }
                ticket = Guid.NewGuid();
                confirmations = 1;
            }
            else if (current.Frame.Sequence < request.Frame.Sequence)
                confirmations = 2;
            current = request;
            observed = Environment.TickCount64;
        }
    }

    public (Guid Ticket, HistoryRequest Request)? Pending()
    {
        lock (gate)
        {
            long now = Environment.TickCount64;
            if (current == null || current.Owner == IntPtr.Zero || confirmations < 2 || now - observed >= 8000)
                return null;
            if (attempted is {} prior && prior.Ticket != ticket && now < nextAutomaticAttempt)
                return null;
            return (ticket, current);
        }
    }

    public void CommitReplica(Guid expected, string title, DirectoryView view)
    {
        HistoryRequest accepted;
        lock (gate)
        {
            if (Pending() is not {} work || work.Ticket != expected || work.Request.Title != title)
                throw new InvalidDataException("Expired request");
            accepted = work.Request;
            History.AcceptReplica(view, accepted.Frame, title, accepted.NativeCount);
            int headings = view.Questions.Sum(q => q.Headings.Length);
            resident = $"上次补全 {view.Questions.Length} 轮、{headings} 个标题";
            current = null;
        }
        // Notify only after publishing the verified snapshot and releasing the queue lock.
        ReplicaCommitted?.Invoke(accepted.Owner, accepted.Frame.Session);
    }
}
