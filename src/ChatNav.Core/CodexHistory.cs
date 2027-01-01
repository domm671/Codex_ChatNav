using System;
using System.Buffers;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ChatNav.Core;

// Owned by the reader thread. No session content is written or sent elsewhere.
public sealed class CodexHistory(string home, Action<string>? trace = null)
{
    private readonly Dictionary<Guid, string> titles = new();
    private (long Length, DateTime Time)? catalogStamp;
    private Guid thread;
    private string? path;
    private long offset;
    private (long Length, DateTime Time)? scanned;
    private readonly List<Part> parts = new();
    private ImmutableArray<Message> history = [];
    private readonly HashSet<string> seen = new();
    private readonly Dictionary<string, string[]> aliases = new();
    private sealed record LiveAnchor(Guid Session, long Sequence, int Position, string Instance, string Prompt);
    private LiveAnchor? lastVisible;
    private int lastPrompt;
    private bool unsupportedBranch;
    private static FileStream Open(string name) =>
        new(name, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    private Guid? Resolve(string title)
    {
        var index = new FileInfo(Path.Combine(home, "session_index.jsonl"));
        if (!index.Exists || string.IsNullOrWhiteSpace(title))
            return null;
        var stamp = (index.Length, index.LastWriteTimeUtc);
        if (stamp != catalogStamp)
        {
            using var input = new StreamReader(Open(index.FullName));
            titles.Clear();
            while (input.ReadLine() is string line)
            {
                if (string.IsNullOrWhiteSpace(line))
                    continue;
                using var record = JsonDocument.Parse(line);
                var root = record.RootElement;
                if (root.TryGetProperty("id", out var id) && id.TryGetGuid(out var key) &&
                    root.TryGetProperty("thread_name", out var name))
                    titles[key] = name.GetString() ?? "";
            }
            catalogStamp = stamp;
        }
        var matches = titles.Where(p => p.Value == title).Take(2).ToArray();
        return matches.Length == 1 ? matches[0].Key : null;
    }

    public Frame Enrich(Frame frame, string title, int? nativeCount)
    {
        try
        {
            var id = Resolve(title);
            trace?.Invoke($"uniqueTitle={id.HasValue}");
            if (id == null)
            {
                lastVisible = null;
                return frame;
            }
            if (thread != id || path == null || !File.Exists(path))
            {
                lastVisible = null;
                var options = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 3,
                    AttributesToSkip = FileAttributes.ReparsePoint };
                var files = Directory.EnumerateFiles(Path.Combine(home, "sessions"),
                    $"rollout-*-{id:D}.jsonl", options).Take(2).ToArray();
                if (files.Length != 1)
                    return frame;
                thread = id.Value;
                path = files[0];
                Reset();
            }
            ReadChanges(path);
            if (unsupportedBranch)
                return frame;
            trace?.Invoke($"stored={history.Length}");
            return Match(frame, nativeCount);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or
                                   InvalidOperationException or KeyNotFoundException or FormatException or RegexMatchTimeoutException)
        {
            trace?.Invoke($"read error={ex.GetType().Name}");
            Reset();
            catalogStamp = null;
            return frame;
        }
    }

    private Frame Match(Frame frame, int? nativeCount)
    {
        if (lastVisible?.Session != frame.Session)
            lastVisible = null;
        var previous = lastVisible;
        var visible = Parser.Read(frame.Parts);
        if (visible.Count == 0 || history.IsEmpty)
            return frame;
        var prompts = new (string Full, string Clean)[visible.Count];
        for (int j = 0; j < visible.Count; j++)
        {
            string prompt = visible[j].Prompt, full = Normalize(prompt);
            var clean = TimeLabel.Replace(prompt, "");
            prompts[j] = (full, clean == prompt ? full : Normalize(clean));
        }
        bool Matches(int start, int count)
        {
            for (int j = 0; j < count; j++)
            {
                var variants = aliases[history[start + j].MessageId!];
                var (full, clean) = prompts[j];
                if (!MatchesPrompt(variants, full, clean))
                    return false;
            }
            return true;
        }

        Frame Bind(int start)
        {
            int overlap = Math.Min(history.Length - start, visible.Count);
            var tail = visible[^1];
            lastVisible = tail.Instance is {} instance && tail.Prompt.Length > 0
                ? new(frame.Session, frame.Sequence, start + visible.Count - 1, instance, tail.Prompt) : null;
            // A UIA-only suffix belongs to this capture, never to the JSONL reader.
            var messages = overlap == visible.Count ? history : history.AddRange(visible.Skip(overlap));
            return frame with { Local = new(thread, messages, start, frame.Parts, visible) };
        }

        // The log, the mounted range and the native buttons advance independently.
        // Only consecutive captures may use a live control to bridge a pending
        // append. After a gap, require an independent match against the log.
        if (previous != null && frame.Sequence == previous.Sequence + 1)
        {
            int row = visible.FindIndex(m => m.Instance == previous.Instance);
            int start = previous.Position - row;
            if (row >= 0 && visible[row].Prompt == previous.Prompt &&
                start >= 0 && start <= history.Length && (!frame.AtStart || start == 0) &&
                Matches(start, Math.Min(visible.Count, history.Length - start)))
                return Bind(start);
        }

        if (history.Length < visible.Count || nativeCount > history.Length)
            return frame;
        // A reader attaching after virtualization may see just one prompt and
        // fewer buttons than stored turns. In that case require a unique match
        // across the entire log before using either scroll boundary.
        int last = history.Length - visible.Count;
        bool shortStrip = nativeCount < history.Length;
        if (shortStrip && visible.Count > 1 && prompts.All(p => p.Clean == prompts[0].Clean))
            return frame;

        bool checkAll = shortStrip && visible.Count == 1;
        int earliest = frame.AtEnd ? last : 0, latest = frame.AtStart ? 0 : last;
        int match = -1;
        for (int i = checkAll ? 0 : earliest; i <= (checkAll ? last : latest); i++)
        {
            if (!Matches(i, visible.Count))
                continue;
            if (match >= 0)
                return frame;
            match = i;
        }
        return match < earliest || match > latest ? frame : Bind(match);
    }

    private static bool MatchesPrompt(string[] variants, string full, string clean)
    {
        foreach (string p in variants)
            if (p.Length > 0 && (p == full || p == clean))
                return true;
        return false;
    }

    private static string Normalize(string value)
    {
        static bool Keep(char c) => !char.IsWhiteSpace(c) && c != '\u200b';
        int length = 0;
        foreach (char c in value)
            if (Keep(c)) length++;
        if (length == value.Length) return value;
        return string.Create(length, value, static (span, text) =>
        {
            int i = 0;
            foreach (char c in text)
                if (Keep(c)) span[i++] = c;
        });
    }

    private static readonly Regex TimeLabel = new(@"\n[^\r\n]{0,24}?\d{1,2}:\d{2}\s*(?:AM|PM)?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    private void Reset()
    {
        parts.Clear();
        seen.Clear();
        aliases.Clear();
        lastPrompt = 0;
        lastVisible = null;
        unsupportedBranch = false;
        history = [];
        offset = 0;
        scanned = null;
    }

    // Only commit newline-terminated records. An unchanged partial line can wait
    // until the next write, then it is read from its original byte offset.
    private void ReadChanges(string file)
    {
        var info = new FileInfo(file);
        var stamp = (info.Length, info.LastWriteTimeUtc);
        if (scanned == stamp)
            return;
        if (info.Length < offset || (scanned is {} previous && info.Length <= previous.Length))
            Reset();
        if (unsupportedBranch)
            return;
        using var input = Open(file);
        input.Position = offset;
        int originalCount = parts.Count;
        var buffer = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            Scan(input, buffer, info.Length);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
        if (unsupportedBranch)
        {
            // Remember the rejected file without retaining an unusable transcript.
            Reset();
            unsupportedBranch = true;
            scanned = stamp;
            return;
        }
        if (input.Position == info.Length)
            scanned = stamp;
        if (parts.Count != originalCount)
        {
            // Only the last prompt and its answer can change on a later append.
            var tail = Parser.Read(parts.ToImmutableArray());
            history = history.Take(Math.Max(0, history.Length - 1)).Concat(tail).ToImmutableArray();
            if (lastPrompt > 0)
            {
                parts.RemoveRange(0, lastPrompt);
                if (parts.Capacity > 4096 && parts.Count < parts.Capacity / 4)
                    parts.TrimExcess();
                lastPrompt = 0;
            }
        }
    }

    // A long tool output can mention only one marker. Require the same pair
    // as Consume even when the two markers occur in different blocks.
    private struct LineMarkers
    {
        private bool rollback, completed, message;
        public bool Include(ReadOnlySpan<byte> bytes)
        {
            rollback |= bytes.IndexOf("thread_rolled_back"u8) >= 0;
            completed |= bytes.IndexOf("item_completed"u8) >= 0;
            message |= bytes.IndexOf("UserMessage"u8) >= 0 || bytes.IndexOf("AgentMessage"u8) >= 0;
            return rollback || (completed && message);
        }
    }

    private void Scan(FileStream input, byte[] buffer, long length)
    {
        int carry = 0;
        var markers = new LineMarkers();
        while (input.Position < length)
        {
            long start = input.Position - carry;
            int read = input.Read(buffer, carry, (int)Math.Min(buffer.Length - carry, length - input.Position));
            if (read == 0) return;
            var block = buffer.AsMemory(0, carry + read);
            int end;
            while ((end = block.Span.IndexOf((byte)'\n')) >= 0)
            {
                var line = block[..end];
                if (start == offset)
                    Consume(line);
                else if (markers.Include(line.Span))
                {
                    // An unusually long candidate was scanned in pieces. Only
                    // materialize it once, at the exact length, after its newline.
                    long size = start + end - offset;
                    if (size > Array.MaxLength) throw new IOException("Oversized history record");
                    var bytes = GC.AllocateUninitializedArray<byte>((int)size);
                    long resume = input.Position;
                    input.Position = offset;
                    input.ReadExactly(bytes);
                    input.Position = resume;
                    Consume(bytes);
                }
                if (unsupportedBranch) return;
                markers = default;
                start += end + 1;
                offset = start;
                block = block[(end + 1)..];
            }
            // Keep small split lines intact. For larger ones, preserve enough
            // overlap to detect either event marker split across two reads.
            if (block.Length > buffer.Length / 2)
            {
                markers.Include(block.Span);
                block = block[^("thread_rolled_back"u8.Length - 1)..];
            }
            carry = block.Length;
            block.Span.CopyTo(buffer);
        }
    }

    private void Consume(ReadOnlyMemory<byte> bytes)
    {
        if (bytes.Span.IndexOf("thread_rolled_back"u8) < 0 &&
            (bytes.Span.IndexOf("item_completed"u8) < 0 ||
             (bytes.Span.IndexOf("UserMessage"u8) < 0 && bytes.Span.IndexOf("AgentMessage"u8) < 0)))
            return;
        using var record = JsonDocument.Parse(bytes);
        var root = record.RootElement;
        if (root.GetProperty("type").GetString() != "event_msg")
            return;
        var payload = root.GetProperty("payload");
        string? type = payload.GetProperty("type").GetString();
        if (type == "thread_rolled_back")
        {
            unsupportedBranch = true;
            return;
        }
        if (type != "item_completed")
            return;
        var item = payload.GetProperty("item");
        string? kind = item.GetProperty("type").GetString();
        if (kind is not ("UserMessage" or "AgentMessage"))
            return;
        string? id = item.GetProperty("id").GetString();
        if (string.IsNullOrEmpty(id) || !seen.Add(id))
            return;
        if (kind == "AgentMessage" && (!item.TryGetProperty("phase", out var phase) || phase.GetString() != "final_answer"))
            return;
        string text = string.Join("\n", item.GetProperty("content").EnumerateArray()
            .Where(c => c.TryGetProperty("type", out var t) && t.GetString() is "text" or "Text")
            .Select(c => c.GetProperty("text").GetString()));
        if (kind == "UserMessage")
        {
            lastPrompt = parts.Count;
            var display = DisplayPrompt(text, out var combined);
            string normalized = Normalize(display);
            aliases[id] = display == text && combined.Length == 0
                ? [normalized] : [normalized, Normalize(text), Normalize(combined)];
            parts.Add(new(PartKind.User, -1, MessageId: id));
            parts.Add(new(PartKind.Text, -1, display));
        }
        else
        {
            parts.Add(new(PartKind.Assistant, -1));
            parts.Add(new(PartKind.Text, -1));
            AddHeadings(parts, text);
        }
    }

    private static string DisplayPrompt(string text, out string combined)
    {
        combined = "";
        text = text.Trim();
        const string prefix = "<send_user_message_question_reply>";
        const string suffix = "</send_user_message_question_reply>";
        if (text.StartsWith(prefix, StringComparison.Ordinal) && text.EndsWith(suffix, StringComparison.Ordinal))
        {
            using var data = JsonDocument.Parse(text[prefix.Length..^suffix.Length]);
            combined = string.Join("\n", data.RootElement.EnumerateArray()
                .Select(x => x.GetProperty("question").GetString() + "\n" + x.GetProperty("answer").GetString()));
            return string.Join("\n", data.RootElement.EnumerateArray().Select(x => x.GetProperty("answer").GetString()));
        }
        return Plain(text);
    }

    private static readonly Regex Links = new(@"!?\[([^\]\r\n]+)\]\([^\r\n)]*\)", RegexOptions.None,
                                               TimeSpan.FromMilliseconds(100));
    private static string Plain(string text) => Links.Replace(text, "$1").Replace("**", "").Replace("__", "")
        .Replace("\x60", "").Trim();

    private static void AddHeadings(List<Part> parts, string text)
    {
        using var reader = new StringReader(text);
        char fence = '\0';
        int width = 0;
        while (reader.ReadLine() is string line)
        {
            var s = line.AsSpan().TrimStart(' ');
            if (line.Length - s.Length > 3 || s.IsEmpty)
                continue;
            int n = 0;
            while (n < s.Length && s[n] == s[0])
                n++;
            if (s[0] is '\x60' or '~' && n >= 3)
            {
                if (fence == '\0')
                {
                    fence = s[0];
                    width = n;
                }
                else if (s[0] == fence && n >= width && s[n..].Trim().IsEmpty)
                    fence = '\0';
                continue;
            }
            if (fence != '\0' || s[0] != '#' || n > 6 || n == s.Length || !char.IsWhiteSpace(s[n]))
                continue;
            var title = s[n..].TrimEnd();
            var stripped = title.TrimEnd('#');
            if (!stripped.IsEmpty && char.IsWhiteSpace(stripped[^1]))
                title = stripped;
            parts.Add(new(PartKind.Heading, -1, Plain(title.ToString()), n));
        }
    }
}
