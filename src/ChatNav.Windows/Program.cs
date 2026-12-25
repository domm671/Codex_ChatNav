using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using ChatNav.Core;
using ChatNav.Windows;

internal static class Program
{
    [DllImport("user32.dll")]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr value);

    static void Print(Result result, bool showText)
    {
        var view = result.View;
        Console.WriteLine($"status={result.Status} steps={result.Steps} count={view?.Questions.Length} " +
                          $"start={view?.StartKnown} end={view?.EndKnown}");
        if (view == null || result.Status != Outcome.Updated)
            return;
        int index = 0;
        foreach (var q in view.Questions)
        {
            var prompt = showText ? q.Prompt.ReplaceLineEndings(" ") : "";
            string label = showText ? " " + prompt[..Math.Min(60, prompt.Length)] : "";
            Console.WriteLine(
                $"[{++index}] number={q.Number?.ToString() ?? "?"} answer={q.Answer!=null} headings={q.Headings.Length} visible={q.VisibleHeadings().Count()}{label}");
            if (showText)
                for (int h = 0; h < q.Headings.Length; h++)
                {
                    var item = q.Headings[h];
                    Console.WriteLine(
                        $" {h+1} {new string(' ',item.Path.Depth*2)}{item.Path.Title.ReplaceLineEndings(" ")}");
                }
        }
    }

    static int Main(string[] args)
    {
        SetProcessDpiAwarenessContext(new IntPtr(-4));
        bool showText = args.Contains("--text");
        bool activate = args.Contains("--activate");
        string[] commands =
            args.Where(a => a != "--activate" && a != "--text" && a != "--restore" && a != "--trace" && a != "--local").ToArray();
        if (commands.Any(c => c != "earlier" && !c.StartsWith("last", StringComparison.Ordinal) &&
                              !c.StartsWith('@') && (c.Length == 0 || !char.IsAsciiDigit(c[0]))))
        {
            Console.Error.WriteLine("Unknown command. Use earlier, a question number or last.");
            return 3;
        }
        using var worker = new NavigationWorker(
            () => new WindowsConversationPort(activate, args.Contains("--restore"), args.Contains("--trace"),
                                              localHistory: args.Contains("--local")));
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            stop.Cancel();
        };
        var result = worker.RefreshAsync(stop.Token).GetAwaiter().GetResult();
        Print(result, showText);
        if (result.Status != Outcome.Updated || result.View == null)
            return 2;
        var original = result.View.Questions;
        foreach (string cmd in commands)
        {
            if (cmd == "earlier")
                result = worker.LoadEarlierAsync(token: stop.Token).GetAwaiter().GetResult();
            else
            {
                // Resolve all arguments against the initial snapshot so prepending history
                // never changes the meaning of a later selection.
                string[] ids = cmd.Split('.');
                bool absolute = ids[0].StartsWith('@');
                var source = absolute ? result.View!.Questions : original;
                if (absolute && !result.View!.StartKnown)
                    return 3;
                if (absolute)
                    ids[0] = ids[0][1..];
                if (ids[0] == "last")
                    ids[0] = source.Length.ToString();
                if (ids.Length > 2 || !int.TryParse(ids[0], out int index) || index < 1 || index > source.Length)
                    return 3;
                var q = source[index - 1];
                Target? target = q.Target;
                if (ids.Length == 2)
                {
                    if (ids[1] == "answer")
                        target = q.Answer;
                    else if (int.TryParse(ids[1], out int n) && n >= 1 && n <= q.Headings.Length)
                        target = q.Headings[n - 1].Target;
                    else
                        return 3;
                }
                if (target == null)
                    return 3;
                result = worker.JumpAsync(target, token: stop.Token).GetAwaiter().GetResult();
            }
            Print(result, showText);
            if (result.Status is not(Outcome.Visible or Outcome.StartReached or Outcome.MoreAvailable))
                return 4;
        }
        return result.Status == Outcome.MoreAvailable ? 5 : 0;
    }
}
