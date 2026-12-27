using System;
using System.Linq;
using System.Collections.Immutable;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using ChatNav.Core;
using ChatNav.Windows;

namespace ChatNav.Desktop;

// A sidebar press can replace the entire document. Keep the last viewport edge
// while the old layout is detached so rapid switches restart the same delay.
internal sealed class ConversationSwitch
{
    int? left;
    long until;
    public bool Waiting(long now) => now < until;
    public void Attach(long now)
    {
        left = null;
        until = now + 450;
    }
    public bool Press(int x, ConversationLayout? layout, long now)
    {
        var edge = layout?.Left ?? left;
        if (edge == null || x >= edge.Value) return false;
        left = edge;
        until = now + 700;
        return true;
    }
}

internal sealed class OverlayController : IDisposable
{
    // A late port creation belongs only to the worker that requested it.
    sealed class ReaderConnection(IntPtr window, bool restore, ChatHistory history)
    {
        internal WindowsConversationPort? Port { get; private set; }
        internal IConversationPort Open() => Port = new WindowsConversationPort(targetWindow: window,
            restoreForTest: restore, localHistory: true, ordinaryHistory: history);
    }

    readonly ConversationSwitch switching = new();
    readonly NavigatorView ui = new();
    readonly DispatcherTimer clock = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(95) };
    readonly DispatcherTimer inputRefresh = new(DispatcherPriority.Input);
    readonly Native.EventHandler changes;
    readonly IntPtr focusHook, moveHook;
    NavigationWorker? worker;
    ReaderConnection? reader;
    ConversationLayout? layout;
    DirectoryView? view;
    IntPtr host;
    Native.Rect previous;
    long refreshAt;
    const int IdleReleaseMilliseconds = 60_000;
    long releaseAt;
    int generation;
    bool busy, searching, disposed, tracking, lastMouse, watching;
    bool historyReady;
    NativeSelection? down, pending;
    Guid? candidate;
    int? nativeIndex;
    long pendingUntil;
    internal bool PreferNative { get; private set; } = true;
    internal bool Reusing => PreferNative && watching && NativeSelection.CanReuse(layout, view);
    internal Guid? OpenQuestion => open;
    internal event Action<int>? NativeOpened;
    Guid? open;
    static readonly Budget JumpBudget = new(1024, 300000);
    Target? retry;
    public bool Paused { get; private set; }
    public event Action<string>? Report;
    public event Action<Outcome, int>? Completed;
    internal NavigatorView UI => ui;
    internal DirectoryView? Directory => view;
    internal ConversationLayout? Region => layout;

    readonly bool restoreForTest;
    readonly HistoryQueue queue;
    public OverlayController(HistoryQueue queue, bool restoreForTest = false)
    {
        this.queue = queue;
        this.restoreForTest = restoreForTest;
        ui.Select += Select;
        ui.Dismiss += Dismiss;
        ui.FirstQuestion += () =>
        {
            if (view is { Complete: true, Questions.IsEmpty: false })
                Select(view.Questions[0]);
        };
        ui.Fold += h => Fold(h.Target, !h.Expanded, false);
        ui.FoldAll += (branch, expand) => Fold(branch, expand, true);
        ui.Jump += Jump;
        ui.Retry += () =>
        {
            if (retry != null)
                Jump(retry);
        };
        inputRefresh.Tick += (_, _) =>
        {
            inputRefresh.Stop();
            if (!tracking || disposed || Paused || searching)
                return;
            if (busy)
                RefreshSoon(60);
            else
            {
                refreshAt = 0;
                Tick();
            }
        };
        ui.Rail.ManualWheel += () =>
        {
            if (ui.Rail.IsMouseOver || ui.Panel.IsMouseOver || !Native.OverHost(host, Native.MessagePoint()))
                return;
            down = pending = null;
            if (searching)
                Cancel();
            RefreshSoon(85);
        };
        ui.Rail.MouseButtons += ObserveButtons;
        clock.Tick += (_, _) => Tick();
        queue.ReplicaCommitted += OnReplicaCommitted;
        changes = (_, evt, hwnd, obj, _, _, _) =>
        {
            if (disposed)
                return;
            if (evt == 3 || (hwnd == host && obj == 0))
                clock.Dispatcher.BeginInvoke(DispatcherPriority.Input, Tick);
        };
        // Out-of-process foreground and location notifications. Timer also covers missed notifications.
        focusHook = Native.SetWinEventHook(3, 3, IntPtr.Zero, changes, 0, 0, 2);
        moveHook = Native.SetWinEventHook(0x800B, 0x800B, IntPtr.Zero, changes, 0, 0, 2);
        clock.Start();
        clock.Dispatcher.BeginInvoke(DispatcherPriority.Background, Tick);
    }

    void OnReplicaCommitted(IntPtr owner, Guid session)
    {
        // Runs on the resident reader. All controller state belongs to the dispatcher.
        clock.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            if (disposed || Paused || !tracking || owner != host || view?.Session != session || view.Complete)
                return;
            historyReady = true;
            Tick();
        });
    }

    void Fold(Target target, bool expand, bool all)
    {
        if (pending != null || open != target.QuestionId || view == null || view.Session != target.Session ||
            layout?.Session != view.Session || layout.Sequence != view.Sequence)
            return;
        long sequence = view.Sequence;
        Request(w => all ? w.ExpandAllCachedAsync(target, expand, sequence)
                         : w.ExpandCachedAsync(target, expand, sequence));
    }

    // Coalesce input bursts without continually postponing the first capture.
    void RefreshSoon(int milliseconds)
    {
        if (inputRefresh.IsEnabled)
            return;
        inputRefresh.Interval = TimeSpan.FromMilliseconds(milliseconds);
        inputRefresh.Start();
    }

    internal void Toggle()
    {
        Paused = !Paused;
        Tick();
    }

    internal void SetNative(bool enabled)
    {
        PreferNative = enabled;
        Dismiss();
        UpdateMouse();
        Draw(previous);
    }

    private void Tick()
    {
        if (disposed)
            return;
        if (!tracking && worker != null && Environment.TickCount64 >= releaseAt)
        {
            DetachReader();
            ui.ReleaseConversation();
        }
        var fg = Native.GetForegroundWindow();
        if (!Paused && fg != host && ResidentHistory.OpeningFor(host)) return;
        if (Paused || fg == IntPtr.Zero || Native.IsIconic(fg) || (fg != host && !Native.IsChat(fg)))
        {
            if (tracking)
                Suspend();
            return;
        }
        if (fg != host)
        {
            Suspend();
            DetachReader();
            host = fg;
            reader = new ReaderConnection(fg, restoreForTest, queue.History);
            worker = new NavigationWorker(reader.Open);
        }
        if (!Native.GetWindowRect(host, out var window))
        {
            Suspend();
            return;
        }
        if (!tracking)
        {
            tracking = true;
            previous = window;
            refreshAt = 0;
            switching.Attach(Environment.TickCount64);
        }
        if (switching.Waiting(Environment.TickCount64)) return;
        if (window != previous)
        {
            down = pending = null;
            if (layout != null)
            {
                var dx = window.Left - previous.Left;
                var dy = window.Top - previous.Top;
                layout = layout with { Left = layout.Left + dx,
                                       Right = layout.Right + dx,
                                       Top = layout.Top + dy,
                                       Bottom = layout.Bottom + dy,
                                       TextLeft = layout.TextLeft + dx,
                                       BuiltIn = layout.BuiltIn is {} strip ? new NavigationStrip(strip.Left + dx, strip.Top + dy,
                                                                                  strip.Right + dx, strip.Bottom + dy)
                                       { Current = strip.Current, Buttons = strip.Buttons.Select(b => new NavigationButton(b.Left + dx,
                                           b.Top + dy, b.Right + dx, b.Bottom + dy)).ToImmutableArray() }
                                                                            : null };
                Draw(window);
            }
            previous = window;
            refreshAt = 0;
        }
        bool pressed = Native.Down(1) || Native.Down(2);
        if ((open != null || searching || pending != null) &&
            (Native.Down(0x1B) || (pressed && !lastMouse && down == null && !ui.Rail.IsMouseOver && !ui.Panel.IsMouseOver)))
            Dismiss();
        lastMouse = pressed;
        if (!busy && ((historyReady && pending == null && down == null) || Environment.TickCount64 >= refreshAt))
        {
            historyReady = false;
            Request(w => w.RefreshAsync(), passive: true);
        }
    }

    // Let the reader release its own COM objects. Its last scan may still be in progress.
    void DetachReader()
    {
        host = IntPtr.Zero;
        var old = worker;
        worker = null;
        reader = null;
        if (old != null)
            _ = Task.Run(old.Dispose);
    }

    void Suspend()
    {
        queue.Observe(null);
        historyReady = false;
        down = pending = null;
        tracking = false;
        releaseAt = Environment.TickCount64 + IdleReleaseMilliseconds;
        Cancel();
        ui.Rail.Hide();
        ui.Panel.Hide();
        view = null;
        layout = null;
        open = null;
    }

    void Cancel()
    {
        inputRefresh.Stop();
        generation++;
        if (busy)
            worker?.Cancel();
        busy = false;
        SetSearching(false);
        retry = null;
        ui.SetStatus("");
    }

    void SetSearching(bool value)
    {
        searching = value;
        UpdateMouse();
    }

    void UpdateMouse()
    {
        bool needed = !disposed && tracking && (searching || layout != null || switching.Waiting(Environment.TickCount64));
        if (needed && !watching)
            watching = Native.WatchMouse(ui.Rail.Handle);
        if (!needed && watching)
        {
            Native.WatchMouse(IntPtr.Zero);
            watching = false;
            down = null;
        }
    }

    internal void ObserveButtons(int flags, Native.Point point)
    {
        if (!tracking || disposed || Paused)
            return;
        var hit = Reusing ? NativeSelection.Hit(layout, point) : null;
        if (hit != null && !Native.OverHost(host, point))
            hit = null;
        if ((flags & 1) != 0)
        {
            if (pending != null && ui.Panel.IsMouseOver && hit == null)
                return;
            down = hit;
            pending = null;
            if (hit != null && searching)
                Cancel();
            if (hit == null && Native.OverHost(host, point))
            {
                if (switching.Press(point.X, layout, Environment.TickCount64))
                {
                    queue.ResetVisit();
                    historyReady = false;
                    open = null;
                    view = null;
                    layout = null;
                    Cancel();
                    ui.Rail.Hide();
                    ui.Panel.Hide();
                    refreshAt = 0;
                    return;
                }
                if (open != null || searching)
                    Dismiss();
                RefreshSoon(140);
            }
        }
        if ((flags & 2) == 0)
            return;
        var start = down;
        down = null;
        if (start == null || start != hit)
            return;
        // ChatGPT owns the jump. Revalidate the selection after the click.
        Cancel();
        open = null;
        pending = hit;
        candidate = null;
        nativeIndex = start.Value.Index;
        var preview = start.Value.Preview(layout!, view!);
        if (preview != null)
            Draw(previous, preview);
        else
            ui.Panel.Hide();
        int wait = preview != null ? 32 : 90;
        refreshAt = Environment.TickCount64 + wait;
        RefreshSoon(wait);
        pendingUntil = refreshAt + 1500;
    }

    void Dismiss()
    {
        pending = down = null;
        nativeIndex = null;
        Cancel();
        open = null;
        ui.Panel.Hide();
        Draw(previous);
    }

    void Select(Question question)
    {
        pending = null;
        open = question.Id;
        Draw(previous);
        Request(w => w.JumpAsync(question.Target, JumpBudget), question.Target, scroll: true);
    }

    void Jump(Target target)
    {
        pending = null;
        // Keep the target clear for UIA hit testing and for reading after a successful jump.
        ui.Panel.Hide();
        open = null;
        Request(w => w.JumpAsync(target, JumpBudget), target, scroll: true);
    }

    void Draw(Native.Rect window, Question? preview = null)
    {
        if (view == null || layout == null || view.Questions.IsEmpty || !tracking)
            return;
        var region = layout;
        var pos = Math.Clamp(view.WindowStart + region.ActiveIndex, 0, view.Questions.Length - 1);
        var selected = preview ?? view.Questions.FirstOrDefault(q => q.Id == open);
        if (selected == null)
            open = null;
        if (selected != null)
        {
            var label = selected.Number.HasValue
                            ? $"第 {selected.Number} 条提问"
                            : $"已加载 · {view.Questions.IndexOf(selected)+1}   /   {view.Questions.Length}";
            ui.ShowQuestion(selected, view.IsChatSnapshot ? label + " · 历史快照" : label, preview != null);
        }
        double scale = Math.Max(1, Native.GetDpiForWindow(host) / 96.0);
        if (Reusing)
        {
            ui.Rail.Hide();
            if (selected == null)
                ui.Panel.Hide();
            else
            {
                var buttons = region.BuiltIn!.Buttons;
                int index = view.Complete && buttons.Length == view.Questions.Length
                    ? view.Questions.IndexOf(selected) : nativeIndex ?? -1;
                if ((uint)index >= buttons.Length)
                {
                    ui.Panel.Hide();
                    return;
                }
                var button = buttons[index];
                ui.Panel.Place(Placement.BesideButton(region, window, scale, ui.DesiredHeight, button));
            }
            return;
        }
        var placement =
            Placement.Calculate(region, window, scale, view.Questions.Length, ui.DesiredHeight, ui.Center(open));
        ui.Render(view, open ?? view.Questions[pos].Id, region);
        ui.Rail.Place(placement.Rail);
        if (selected == null)
            ui.Panel.Hide();
        else
            ui.Panel.Place(placement.Panel);
    }

    async void Request(Func<NavigationWorker, Task<Result>> operation, Target? target = null, bool passive = false,
                       bool scroll = false)
    {
        if (worker == null || !tracking || disposed)
            return;
        int stamp = ++generation;
        // A cached fold cannot take the place of a pending wheel refresh.
        if (passive || scroll)
            inputRefresh.Stop();
        busy = true;
        SetSearching(scroll);
        if (!passive)
        {
            retry = null;
            ui.SetStatus(scroll ? "正在定位…" : "");
        }
        Result result;
        try
        {
            result = await operation(worker);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            result = new(Outcome.Unavailable, null, 0);
        }
        if (disposed || stamp != generation)
            return;
        busy = false;
        SetSearching(false);
        // A local fold does not renew the UIA frame or the replica ticket.
        bool localFold = !passive && !scroll && result.View != null && result.View.Session == view?.Session &&
                         result.View.Sequence == view.Sequence;
        if (!localFold)
            refreshAt = Environment.TickCount64 + (open.HasValue ? 1150 : 1850);
        if (Native.GetForegroundWindow() != host && ResidentHistory.OpeningFor(host)) return;
        if (Native.GetForegroundWindow() != host || Native.IsIconic(host))
        {
            Suspend();
            return;
        }
        var next = localFold ? layout : reader?.Port?.Layout;
        if (result.View == null || next == null || result.View.Session != next.Session ||
            result.View.Sequence != next.Sequence || result.View.Questions.IsEmpty)
        {
            queue.Observe(null);
            historyReady = false;
            ui.Rail.Hide();
            ui.Panel.Hide();
            open = null;
            view = null;
            layout = null;
            pending = down = null;
            UpdateMouse();
            if (!passive)
                Report?.Invoke("当前无法读取对话，请稍后重试");
            Completed?.Invoke(result.Status, result.Steps);
            return;
        }
        if (view?.Session != next.Session)
        {
            ui.ReleaseConversation(next.Session);
            historyReady = false;
            open = null;
            retry = null;
            ui.SetStatus("");
        }
        view = result.View;
        layout = next;
        if (view.Complete)
            historyReady = false;
        if (!localFold)
            queue.Observe(view.Complete ? null : reader?.Port?.MissingHistory);
        UpdateMouse();
        int? opened = null;
        Question? preview = null;
        if (passive && pending is {} click)
        {
            pending = null;
            if (click.Session == next.Session && Environment.TickCount64 <= pendingUntil)
            {
                var question = click.Resolve(next, view, Math.Max(1, Native.GetDpiForWindow(host) / 96.0), out bool atPrompt);
                bool direct = view.Complete && view.Questions.Length == click.Count &&
                              next.BuiltIn?.Buttons.Length == click.Count;
                if (question != null && (direct || candidate == question.Id))
                {
                    open = question.Id;
                    nativeIndex = Math.Max(0, click.Index + next.BuiltIn!.Buttons.Length - click.Count);
                    opened = click.Index + 1;
                }
                else
                {
                    candidate = question?.Id;
                    pending = click;
                    if (question != null && ((atPrompt && view.Complete) || click.Preview(next, view)?.Id == question.Id))
                    {
                        nativeIndex = click.Index + next.BuiltIn!.Buttons.Length - click.Count;
                        preview = question;
                    }
                    int delay = question == null ? 80 : 32;
                    refreshAt = Environment.TickCount64 + delay;
                    RefreshSoon(delay);
                }
            }
        }
        if (!passive)
        {
            bool again = result.Status == Outcome.MoreAvailable && target != null;
            string message =
                result.Status switch { Outcome.Visible => "已定位到原文",
                                       Outcome.MoreAvailable => "目标还未进入视口",
                                       Outcome.StartReached => "已加载到对话开头",
                                       Outcome.Ambiguous => "有多个匹配，已停止跳转",
                                       Outcome.Uncertain => "前后内容无法对应，请重新选择",
                                       Outcome.NotVisible => "未能确认目标可见",
                                       Outcome.Unavailable => "当前无法定位",
                                       Outcome.Stale => "对话已变化，请重新选择",
                                       _ => "" };
            if (again)
                retry = target;
            if (target != null && result.Status is not Outcome.Visible)
                open = target.QuestionId;
            ui.SetStatus(message, again);
        }
        Draw(previous, preview);
        if (opened.HasValue && ui.Panel.IsVisible)
            NativeOpened?.Invoke(opened.Value);
        Completed?.Invoke(result.Status, result.Steps);
    }

    public void Dispose()
    {
        queue.ReplicaCommitted -= OnReplicaCommitted;
        queue.Observe(null);
        disposed = true;
        clock.Stop();
        if (focusHook != IntPtr.Zero)
            Native.UnhookWinEvent(focusHook);
        if (moveHook != IntPtr.Zero)
            Native.UnhookWinEvent(moveHook);
        Cancel();
        ui.Close();
        worker?.Dispose();
    }
}
