using System;
using System.Threading;

namespace ChatNav.Windows;

// Independent MTA worker for the lifetime of the tray process. Only immutable
// frame data crosses threads. All accessibility objects stay on their own MTA.
public sealed class ResidentHistory : IDisposable
{
    readonly CancellationTokenSource stop = new();
    readonly Thread thread;
    static IntPtr opening;
    public static bool OpeningFor(IntPtr owner) => owner != IntPtr.Zero && Volatile.Read(ref opening) == owner;

    public ResidentHistory(HistoryQueue queue)
    {
        thread = new Thread(() => Run(queue)) { IsBackground = true, Name = "ChatNav history" };
        if (OperatingSystem.IsWindows()) thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
    }

    void Run(HistoryQueue queue)
    {
        var last = Guid.Empty;
        var replica = new ReplicaWindow();
        while (!stop.Token.WaitHandle.WaitOne(220))
        {
            if (queue.Pending() is not {} work || last == work.Ticket || !ReplicaWindow.InputIdle()) continue;
            if (replica.HasOpenCopy)
            {
                queue.Report("上一个副窗口尚未关闭，暂停创建新窗口");
                continue;
            }
            last = work.Ticket;
            if (!queue.TryStart(last)) continue;
            bool Valid() => !stop.IsCancellationRequested && queue.Pending()?.Ticket == work.Ticket;
            string phase = "准备读取";
            void Report(string step)
            {
                phase = step;
                queue.Report(step);
            }
            try
            {
                Volatile.Write(ref opening, work.Request.Owner);
                var view = replica.Read(work.Request, Valid, Report, () => Volatile.Write(ref opening, IntPtr.Zero));
                if (!Valid()) throw new OperationCanceledException();
                phase = "校验目录";
                queue.CommitReplica(work.Ticket, work.Request.Title, view);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                queue.Report(Valid() ? $"未能补全（{phase}，{e.GetType().Name}）" : "待命");
            }
            finally { Volatile.Write(ref opening, IntPtr.Zero); }
        }
    }

    public void Dispose()
    {
        stop.Cancel();
        if (thread.Join(18000)) stop.Dispose();
    }
}
