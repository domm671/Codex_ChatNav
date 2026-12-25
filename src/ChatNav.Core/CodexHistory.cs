using System;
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
    private DateTime modified;
    private readonly List<Part> parts = new();
    private ImmutableArray<Message> history = [];
    private readonly HashSet<string> seen = new();
    private readonly Dictionary<string, string[]> aliases = new();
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
                return frame;
            if (thread != id || path == null || !File.Exists(path))
            {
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
            return Match(frame, nativeCount, thread, history, aliases);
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

    internal static Frame Match(Frame frame, int? nativeCount, Guid thread, ImmutableArray<Message> history,
                                Dictionary<string, string[]> aliases, bool ordinary = false)
    {
            var visible = Parser.Read(frame.Parts);
            // The host can prepend more buttons after a long jump. A shorter strip
            // is usable for live Codex only with several independent prompt anchors.
            bool shorter = nativeCount.HasValue && nativeCount.Value < history.Length;
            if (visible.Count == 0 || history.Length < visible.Count || nativeCount > history.Length ||
                (shorter && (ordinary || visible.Count < 2 || visible.Count > nativeCount ||
                             visible.Select(v => v.Prompt).Distinct().Take(2).Count() < 2)))
                return frame;
            // The title alone never authorizes displaying a local transcript.
            int match = -1;
            var prompts = visible.Select(v => (Full: Normalize(v.Prompt),
                Clean: Normalize(TimeLabel.Replace(v.Prompt, "")))).ToArray();
            for (int i = 0; i <= history.Length - visible.Count; i++)
            {
                if ((frame.AtStart && i != 0) || (frame.AtEnd && i + visible.Count != history.Length))
                    continue;
                bool equal = true;
                for (int j = 0; j < visible.Count; j++)
                {
                    var variants = aliases[history[i + j].MessageId!];
                    var (full, clean) = prompts[j];
                    if (!variants.Any(p => p.Length > 0 && (p == full || p == clean)))
                    {
                        equal = false;
                        break;
                    }
                }
                if (!equal)
                    continue;
                if (match >= 0)
                    return frame;
                match = i;
            }
            return match < 0 ? frame : frame with { Local = new(thread, history, match, ordinary) };
    }

    internal static string Normalize(string value) =>
        string.Concat(value.Where(c => !char.IsWhiteSpace(c) && c != '\u200b'));

    private static readonly Regex TimeLabel = new(@"\n[^\r\n]{0,24}?\d{1,2}:\d{2}\s*(?:AM|PM)?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    private void Reset()
    {
        parts.Clear();
        seen.Clear();
        aliases.Clear();
        lastPrompt = 0;
        unsupportedBranch = false;
        history = [];
        offset = 0;
    }

    // Only commit newline-terminated records. An in-progress write will be retried
    // at its original byte offset, including split multibyte UTF-8 characters.
    private void ReadChanges(string file)
    {
        var info = new FileInfo(file);
        if (info.Length < offset || (info.Length == offset && info.LastWriteTimeUtc != modified))
            Reset();
        modified = info.LastWriteTimeUtc;
        if (unsupportedBranch || info.Length == offset)
            return;
        using var input = Open(file);
        input.Position = offset;
        long remaining = info.Length - offset;
        byte[] buffer = new byte[65536];
        using var pending = new MemoryStream();
        int originalCount = parts.Count, reparseFrom = lastPrompt;
        while (remaining > 0)
        {
            int read = input.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
            if (read == 0)
                break;
            remaining -= read;
            int start = 0;
            for (int i = 0; i < read; i++)
            {
                if (buffer[i] != '\n')
                    continue;
                pending.Write(buffer, start, i - start);
                Consume(pending.GetBuffer().AsMemory(0, (int)pending.Length));
                if (unsupportedBranch)
                    return;
                offset += pending.Length + 1;
                pending.SetLength(0);
                start = i + 1;
            }
            pending.Write(buffer, start, read - start);
        }
        if (parts.Count != originalCount)
        {
            // Appends can finish the last in-progress answer or introduce new prompts.
            var tail = Parser.Read(parts.Skip(reparseFrom).ToImmutableArray());
            history = history.Take(Math.Max(0, history.Length - 1)).Concat(tail).ToImmutableArray();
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
        string text = string.Join("\n", item.GetProperty("content").EnumerateArray()
            .Where(c => c.TryGetProperty("type", out var t) && t.GetString() is "text" or "Text")
            .Select(c => c.GetProperty("text").GetString()));
        if (kind == "UserMessage")
        {
            lastPrompt = parts.Count;
            var display = DisplayPrompt(text, out var combined);
            aliases[id] = [Normalize(display), Normalize(text), Normalize(combined)];
            parts.Add(new(PartKind.User, -1, MessageId: id));
            parts.Add(new(PartKind.Text, -1, display));
        }
        else if (item.TryGetProperty("phase", out var phase) && phase.GetString() == "final_answer")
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
