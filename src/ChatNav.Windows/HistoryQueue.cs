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
    private readonly object gate = new();
    private HistoryRequest? current;
    private Guid ticket;
    private bool enabled = true;
    private long observed;
    private int confirmations;
    private string resident = "待命";

    internal void Report(string message) { lock (gate) resident = message; }

    public bool Enabled
    {
        get { lock (gate) return enabled; }
        set
        {
            lock (gate)
            {
                enabled = value;
                if (!value) current = null;
            }
        }
    }

    public void Clear()
    {
        lock (gate)
        {
            current = null;
            resident = "待命";
            History.Clear();
        }
    }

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
            return current != null && current.Owner != IntPtr.Zero && confirmations >= 2 &&
                   Environment.TickCount64 - observed < 8000 ? (ticket, current) : null;
    }

    public void CommitReplica(Guid expected, string title, DirectoryView view)
    {
        lock (gate)
        {
            if (Pending() is not {} work || work.Ticket != expected || work.Request.Title != title)
                throw new InvalidDataException("Expired request");
            History.AcceptReplica(view, work.Request.Frame, title, work.Request.NativeCount);
            int headings = view.Questions.Sum(q => q.Headings.Length);
            resident = $"上次补全 {view.Questions.Length} 轮、{headings} 个标题";
            current = null;
        }
    }
}
