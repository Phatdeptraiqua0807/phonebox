using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PhoneBox.Agent;

/// <param name="Detail">Concise human-readable summary of what the tool touched or did.</param>
public sealed record AntigravityStep(string Tool, string? Detail, long At, bool Running, bool Failed = false);

/// <summary>An active ask_question tool call parsed from the transcript when waiting for user input.</summary>
public sealed record AntigravityPendingQuestion(string Question, string[] Options, bool MultiSelect);

/// <summary>
/// A single chronological event in an Antigravity session stream (user turn, thought summary, tool execution, or assistant reply),
/// matching an IDE/editor timeline layout with real per-step durations and expandable details.
/// </summary>
public sealed record AntigravityTimelineItem(
    string Id,
    string Kind,
    string? Icon,
    string? Verb,
    string? Preview,
    bool Mono,
    string? Text,
    long At,
    long? DurationMs,
    bool Running = false,
    bool Failed = false);

public sealed record AntigravityConversationView(
    IReadOnlyList<ConversationMessage> Messages,
    IReadOnlyList<AntigravityStep> Steps,
    string? Thinking,
    AntigravityPendingQuestion? PendingQuestion,
    IReadOnlyList<AntigravityTimelineItem> Timeline);

/// <summary>
/// Reads the tail of an Antigravity conversation from ~/.gemini/antigravity/brain/&lt;id&gt;/.system_generated/logs/transcript.jsonl
/// (or ~/.gemini/antigravity-cli/brain/...) for the live AI session panel on the phone: recent chat messages, tool steps,
/// latest thinking summary, and any pending ask_question prompt. Read-only, local, and opt-in via Antigravity.ShareConversation.
/// </summary>
public static partial class AntigravityTranscript
{
    private static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    internal const int TailBytes = 1 * 1024 * 1024;
    internal const int MaxLineChars = 1 * 1024 * 1024;
    internal const int MaxMessages = 40;
    internal const int MaxSteps = 24;
    internal const int MaxTimeline = 80;
    internal const int MaxTextChars = 6000;
    internal const int MaxThinkingChars = 1600;
    internal const int MaxDetailChars = 120;
    internal const int MaxExpandChars = 1400;
    internal const int MaxCachedFiles = 2;
    internal const int CacheIdleSeconds = 30;

    private static ReadOnlySpan<byte> Utf8Bom => [0xEF, 0xBB, 0xBF];

    private sealed record CacheEntry(long Length, DateTime Written, AntigravityConversationView View, DateTime Used);
    private static readonly ConcurrentDictionary<string, CacheEntry> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static void Trim(IEnumerable<string> runningConvIds, bool enabled, DateTime? now = null)
    {
        if (Cache.IsEmpty) return;
        var ids = enabled ? runningConvIds.ToHashSet(StringComparer.OrdinalIgnoreCase) : [];
        var t = now ?? DateTime.UtcNow;
        foreach (var (key, entry) in Cache)
        {
            var convId = ConvIdFromPath(key);
            if (convId is null || !ids.Contains(convId) || (t - entry.Used).TotalSeconds > CacheIdleSeconds)
                Cache.TryRemove(key, out _);
        }
    }

    private static string? ConvIdFromPath(string transcriptPath)
    {
        // .../<root>/brain/<convId>/.system_generated/logs/transcript.jsonl
        var logsDir = Path.GetDirectoryName(transcriptPath);
        var sysDir = logsDir is null ? null : Path.GetDirectoryName(logsDir);
        var convDir = sysDir is null ? null : Path.GetDirectoryName(sysDir);
        return convDir is null ? null : Path.GetFileName(convDir);
    }

    [GeneratedRegex("^[A-Za-z0-9_-]{4,128}$")]
    private static partial Regex ConvIdPattern();

    [GeneratedRegex("<USER_REQUEST>\\s*(.*?)\\s*</USER_REQUEST>", RegexOptions.Singleline)]
    private static partial Regex UserRequestBlock();

    [GeneratedRegex("<(ADDITIONAL_METADATA|USER_SETTINGS_CHANGE|SYSTEM_MESSAGE)>.*?</\\1>", RegexOptions.Singleline)]
    private static partial Regex WrapperBlock();

    /// <summary>
    /// Enumerates all Antigravity data roots under <paramref name="home"/>: the default ~/.gemini/antigravity and
    /// ~/.gemini/antigravity-cli roots plus any isolated FluxCode multi-account profiles under
    /// AppData/Roaming/FluxCode/accounts/*/.gemini/antigravity(-cli).
    /// </summary>
    internal static IEnumerable<(string RootPath, bool IsCli)> EnumerateRoots(string home)
    {
        yield return (Path.Combine(home, ".gemini", "antigravity"), false);
        yield return (Path.Combine(home, ".gemini", "antigravity-cli"), true);

        var fluxAccounts = Path.Combine(home, "AppData", "Roaming", "FluxCode", "accounts");
        if (!Directory.Exists(fluxAccounts)) yield break;

        string[] acctDirs;
        try { acctDirs = Directory.GetDirectories(fluxAccounts); }
        catch { yield break; }

        foreach (var acct in acctDirs)
        {
            yield return (Path.Combine(acct, ".gemini", "antigravity"), false);
            yield return (Path.Combine(acct, ".gemini", "antigravity-cli"), true);
        }
    }

    public static string? FindFile(string convId, string? homeDir = null)
    {
        if (!ConvIdPattern().IsMatch(convId)) return null;
        var home = homeDir ?? Home;
        string? best = null;
        var bestWrite = DateTime.MinValue;
        foreach (var (rootPath, _) in EnumerateRoots(home))
        {
            var path = Path.Combine(rootPath, "brain", convId, ".system_generated", "logs", "transcript.jsonl");
            try
            {
                var fi = new FileInfo(path);
                if (fi.Exists && fi.LastWriteTimeUtc >= bestWrite)
                {
                    best = fi.FullName;
                    bestWrite = fi.LastWriteTimeUtc;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return best;
    }

    public static object ForPhone(bool enabled, IReadOnlyList<AgentSession> running, string id, string? homeDir = null)
    {
        const string prefix = "antigravity:";
        Trim(running.Where(s => s.Tool == "antigravity" && s.Id.StartsWith(prefix, StringComparison.Ordinal))
            .Select(s => s.Id[prefix.Length..]), enabled);
        if (!enabled) return new { enabled = false };
        var live = running.FirstOrDefault(s => s.Id == id && s.Tool == "antigravity");
        var file = live is null || !id.StartsWith(prefix, StringComparison.Ordinal)
            ? null : FindFile(id[prefix.Length..], homeDir);
        var view = file is null ? Empty : Read(file);
        return new
        {
            enabled = true,
            messages = view.Messages,
            steps = view.Steps,
            thinking = view.Thinking,
            pendingQuestion = view.PendingQuestion,
            timeline = view.Timeline,
        };
    }

    public static AntigravityConversationView Read(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return Empty;
            if (Cache.TryGetValue(path, out var hit) && hit.Length == info.Length && hit.Written == info.LastWriteTimeUtc)
            {
                Cache[path] = hit with { Used = DateTime.UtcNow };
                return hit.View;
            }
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var length = fs.Length;
            var start = Math.Max(0, length - TailBytes);
            var toRead = (int)(length - start);
            fs.Seek(start, SeekOrigin.Begin);
            var buf = ArrayPool<byte>.Shared.Rent(Math.Max(1, toRead));
            string text;
            try
            {
                var read = 0;
                while (read < toRead)
                {
                    var n = fs.Read(buf, read, toRead - read);
                    if (n <= 0) break;
                    read += n;
                }
                var span = buf.AsSpan(0, read);
                if (start == 0 && span.StartsWith(Utf8Bom)) span = span[3..];
                text = Encoding.UTF8.GetString(span);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buf);
            }
            var lines = text.Split('\n').Skip(start > 0 ? 1 : 0);
            var view = Parse(lines);
            Cache[path] = new CacheEntry(length, info.LastWriteTimeUtc, view, DateTime.UtcNow);
            if (Cache.Count > MaxCachedFiles)
            {
                foreach (var old in Cache.Where(kv => kv.Key != path).OrderBy(kv => kv.Value.Used).Take(Cache.Count - MaxCachedFiles))
                    Cache.TryRemove(old.Key, out _);
            }
            return view;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Empty; }
    }

    private static AntigravityConversationView Empty => new([], [], null, null, []);

    private sealed class MutableStep
    {
        public string Tool { get; init; } = "";
        public string? Detail { get; init; }
        public long At { get; init; }
        public bool Running { get; set; }
        public bool Failed { get; set; }
    }

    private sealed class MutableTimelineItem
    {
        public string Id { get; init; } = "";
        public string Kind { get; init; } = "";
        public string? Icon { get; init; }
        public string VerbDone { get; init; } = "";
        public string VerbRunning { get; init; } = "";
        public string? Verb { get; set; }
        public string? Preview { get; init; }
        public bool Mono { get; init; }
        public string? Text { get; set; }
        public long At { get; set; }
        public long? DurationMs { get; set; }
        public bool Running { get; set; }
        public bool Failed { get; set; }
        public MutableTimelineItem? ParentThought { get; init; }
        public long PlannerAt { get; init; }
    }

    internal static AntigravityConversationView Parse(IEnumerable<string> lines)
    {
        var messages = new List<ConversationMessage>();
        var steps = new List<MutableStep>();
        var timeline = new List<MutableTimelineItem>();
        var pendingSteps = new Queue<(MutableStep Step, MutableTimelineItem Item)>();
        string? latestThinking = null;
        AntigravityPendingQuestion? pendingQuestion = null;
        long lastDoneAt = 0;
        var seq = 0;

        foreach (var rawLine in lines)
        {
            var line = rawLine.TrimEnd('\r');
            if (line.Length is 0 or > MaxLineChars) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var rec = doc.RootElement;
                var type = Str(rec, "type");
                var at = Millis(Str(rec, "created_at"));
                var status = Str(rec, "status");
                var stepIdx = rec.TryGetProperty("step_index", out var si) && si.ValueKind == JsonValueKind.Number && si.TryGetInt32(out var sidx) ? sidx : ++seq;

                switch (type)
                {
                    case "USER_INPUT":
                    {
                        var text = CleanUserText(Str(rec, "content"));
                        if (text is not null)
                        {
                            messages.Add(new ConversationMessage("user", text, at));
                            timeline.Add(new MutableTimelineItem
                            {
                                Id = $"u-{stepIdx}-{timeline.Count}",
                                Kind = "user",
                                Text = text,
                                At = at,
                            });
                        }
                        while (pendingSteps.Count > 0)
                        {
                            var (st, it) = pendingSteps.Dequeue();
                            st.Running = false;
                            it.Running = false;
                            it.Verb = it.Failed ? "Failed" : it.VerbDone;
                        }
                        pendingQuestion = null;
                        latestThinking = null;
                        if (at > 0) lastDoneAt = at;
                        break;
                    }

                    case "PLANNER_RESPONSE":
                    {
                        var thinking = CleanThinking(Str(rec, "thinking"));
                        if (thinking is not null) latestThinking = thinking;

                        var hasToolCalls = rec.TryGetProperty("tool_calls", out var tcs)
                            && tcs.ValueKind == JsonValueKind.Array
                            && tcs.GetArrayLength() > 0;

                        MutableTimelineItem? thoughtItem = null;
                        if (thinking is not null)
                        {
                            long? thoughtDur = !hasToolCalls && at > 0 && lastDoneAt > 0
                                ? ClampDuration(at - lastDoneAt)
                                : null;
                            thoughtItem = new MutableTimelineItem
                            {
                                Id = $"th-{stepIdx}",
                                Kind = "thought",
                                Icon = "thought",
                                VerbDone = "Thought",
                                VerbRunning = "Thinking",
                                Verb = "Thought",
                                Preview = Limit(OneLine(thinking), MaxDetailChars),
                                Mono = false,
                                Text = thinking,
                                At = at,
                                DurationMs = thoughtDur,
                            };
                            timeline.Add(thoughtItem);
                        }

                        var reply = CleanAssistantText(Str(rec, "content"));
                        if (reply is not null)
                        {
                            if (messages.Count > 0 && messages[^1].Role == "assistant" && pendingSteps.Count == 0 && (steps.Count == 0 || steps[^1].At <= messages[^1].At))
                                messages[^1] = messages[^1] with { Text = Limit(messages[^1].Text + "\n\n" + reply, MaxTextChars), At = at > 0 ? at : messages[^1].At };
                            else
                                messages.Add(new ConversationMessage("assistant", reply, at));

                            timeline.Add(new MutableTimelineItem
                            {
                                Id = $"a-{stepIdx}-{timeline.Count}",
                                Kind = "assistant",
                                Text = reply,
                                At = at,
                            });
                        }

                        if (hasToolCalls)
                        {
                            var callIdx = 0;
                            foreach (var tc in tcs.EnumerateArray())
                            {
                                var toolName = Str(tc, "name");
                                if (string.IsNullOrWhiteSpace(toolName)) continue;
                                var trimmed = toolName.Trim();
                                var args = tc.TryGetProperty("args", out var a) && a.ValueKind == JsonValueKind.Object ? a : default;
                                var isErr = status == "ERROR";
                                var step = new MutableStep
                                {
                                    Tool = trimmed,
                                    Detail = Detail(trimmed, args),
                                    At = at,
                                    Running = !isErr,
                                    Failed = isErr,
                                };
                                steps.Add(step);

                                var desc = DescribeTool(trimmed, args);
                                var tlItem = new MutableTimelineItem
                                {
                                    Id = $"tc-{stepIdx}-{callIdx++}",
                                    Kind = "tool",
                                    Icon = desc.Icon,
                                    VerbDone = desc.VerbDone,
                                    VerbRunning = desc.VerbRunning,
                                    Verb = isErr ? "Failed" : desc.VerbRunning,
                                    Preview = desc.Preview,
                                    Mono = desc.Mono,
                                    Text = desc.ExpandText,
                                    At = at,
                                    Running = !isErr,
                                    Failed = isErr,
                                    ParentThought = thoughtItem,
                                    PlannerAt = at,
                                };
                                timeline.Add(tlItem);

                                if (step.Running) pendingSteps.Enqueue((step, tlItem));
                                if (trimmed.Equals("ask_question", StringComparison.OrdinalIgnoreCase))
                                    pendingQuestion = ParsePendingQuestion(args);
                            }
                        }

                        if (status == "ERROR")
                        {
                            while (pendingSteps.Count > 0)
                            {
                                var (s, it) = pendingSteps.Dequeue();
                                s.Running = false;
                                s.Failed = true;
                                it.Running = false;
                                it.Failed = true;
                                it.Verb = "Failed";
                            }
                            pendingQuestion = null;
                        }
                        else if (!hasToolCalls && status == "DONE")
                        {
                            while (pendingSteps.Count > 0)
                            {
                                var (s, it) = pendingSteps.Dequeue();
                                s.Running = false;
                                it.Running = false;
                                it.Verb = it.Failed ? "Failed" : it.VerbDone;
                            }
                            pendingQuestion = null;
                        }
                        if (at > 0 && !hasToolCalls) lastDoneAt = at;
                        break;
                    }

                    case "GENERIC":
                    {
                        var isStillRunning = string.Equals(status, "RUNNING", StringComparison.OrdinalIgnoreCase);
                        var content = Str(rec, "content");
                        var (createdMs, completedMs, bodyPreview) = ParseGenericMeta(content, at);

                        if (pendingSteps.Count > 0)
                        {
                            if (isStillRunning)
                            {
                                var (_, activeItem) = pendingSteps.Peek();
                                if (createdMs > 0)
                                {
                                    activeItem.At = createdMs;
                                    if (activeItem.ParentThought is { DurationMs: null } pt && activeItem.PlannerAt > 0)
                                        pt.DurationMs = ClampDuration(createdMs - activeItem.PlannerAt);
                                }
                            }
                            else
                            {
                                var (finished, item) = pendingSteps.Dequeue();
                                finished.Running = false;
                                item.Running = false;
                                var exitFailed = rec.TryGetProperty("exit_code", out var ec) && ec.ValueKind == JsonValueKind.Number && ec.TryGetInt32(out var code) && code != 0;
                                if (exitFailed || string.Equals(status, "ERROR", StringComparison.OrdinalIgnoreCase))
                                {
                                    finished.Failed = true;
                                    item.Failed = true;
                                }
                                item.Verb = item.Failed ? "Failed" : item.VerbDone;

                                if (createdMs > 0)
                                {
                                    item.At = createdMs;
                                    if (item.ParentThought is { DurationMs: null } pt && item.PlannerAt > 0)
                                        pt.DurationMs = ClampDuration(createdMs - item.PlannerAt);
                                }
                                if (createdMs > 0 && completedMs > 0)
                                    item.DurationMs = ClampDuration(completedMs - createdMs);
                                else if (at > 0 && item.At > 0)
                                    item.DurationMs = ClampDuration(at - item.At);

                                if (item.Icon == "shell" && bodyPreview is { Length: > 0 })
                                    item.Text = string.IsNullOrEmpty(item.Text)
                                        ? bodyPreview
                                        : Limit(item.Text + "\n\n" + bodyPreview, MaxExpandChars);

                                if (completedMs > 0) lastDoneAt = completedMs;
                                else if (at > 0) lastDoneAt = at;

                                if (finished.Tool.Equals("ask_question", StringComparison.OrdinalIgnoreCase))
                                    pendingQuestion = null;
                            }
                        }
                        break;
                    }

                    case "ERROR_MESSAGE":
                    {
                        while (pendingSteps.Count > 0)
                        {
                            var (s, it) = pendingSteps.Dequeue();
                            s.Running = false;
                            s.Failed = true;
                            it.Running = false;
                            it.Failed = true;
                            it.Verb = "Failed";
                        }
                        pendingQuestion = null;
                        break;
                    }
                }
            }
            catch (JsonException) { /* line still being written */ }
        }

        // Only keep latestThinking when the turn is still in flight or has active steps, so idle chats stay clean.
        var active = pendingSteps.Count > 0;
        return new AntigravityConversationView(
            messages.Skip(Math.Max(0, messages.Count - MaxMessages)).ToList(),
            steps.Skip(Math.Max(0, steps.Count - MaxSteps))
                .Select(s => new AntigravityStep(s.Tool, s.Detail, s.At, s.Running, s.Failed))
                .ToList(),
            active ? latestThinking : null,
            pendingQuestion,
            timeline.Skip(Math.Max(0, timeline.Count - MaxTimeline))
                .Select(t => new AntigravityTimelineItem(
                    t.Id, t.Kind, t.Icon, t.Verb, t.Preview, t.Mono, t.Text, t.At, t.DurationMs, t.Running, t.Failed))
                .ToList());
    }

    private sealed record ToolDescription(string Icon, string VerbDone, string VerbRunning, string Preview, bool Mono, string? ExpandText);

    private static ToolDescription DescribeTool(string tool, JsonElement args)
    {
        var summary = ArgStr(args, "toolSummary");
        switch (tool)
        {
            case "run_command":
            {
                var cmd = ArgStr(args, "CommandLine");
                var preview = !string.IsNullOrWhiteSpace(cmd)
                    ? Limit(OneLine(cmd), MaxDetailChars)
                    : !string.IsNullOrWhiteSpace(summary) ? Limit(OneLine(summary), MaxDetailChars) : "command";
                var expand = !string.IsNullOrWhiteSpace(cmd)
                    ? (!string.IsNullOrWhiteSpace(summary) ? $"{OneLine(summary)}\n$ {Limit(cmd.Trim(), 800)}" : $"$ {Limit(cmd.Trim(), 800)}")
                    : null;
                return new("shell", "Ran", "Running", preview, true, expand);
            }
            case "read_file":
            {
                var path = ArgStr(args, "Path");
                var file = BasenameOrFallback(path, "file");
                var sl = ArgStr(args, "StartLine");
                var el = ArgStr(args, "EndLine");
                var range = !string.IsNullOrEmpty(sl) && !string.IsNullOrEmpty(el) ? $":{sl}-{el}" : "";
                return new("read", "Read", "Reading", Limit(file + range, MaxDetailChars), true, path is { Length: > 0 } ? path + range : null);
            }
            case "edit_file":
            {
                var path = ArgStr(args, "Path");
                var file = BasenameOrFallback(path, "file");
                return new("edit", "Edited", "Editing", Limit(file, MaxDetailChars), true, path);
            }
            case "write_file":
            {
                var path = ArgStr(args, "Path");
                var file = BasenameOrFallback(path, "file");
                return new("write", "Wrote", "Writing", Limit(file, MaxDetailChars), true, path);
            }
            case "update_steps":
            {
                string? expand = null;
                if (ArgJson(args, "steps") is { ValueKind: JsonValueKind.Array } arr && arr.GetArrayLength() > 0)
                {
                    var sb = new StringBuilder();
                    foreach (var item in arr.EnumerateArray())
                    {
                        var st = Str(item, "status") ?? "";
                        var title = Str(item, "title") ?? "";
                        if (title.Length == 0) continue;
                        var mark = st == "done" ? "[x]" : st == "in_progress" ? "[~]" : "[ ]";
                        sb.Append(mark).Append(' ').AppendLine(title);
                    }
                    if (sb.Length > 0) expand = sb.ToString().TrimEnd();
                }
                return new("step", "Done", "Updating", "update_steps", true, expand);
            }
            case "search_web":
            {
                var q = ArgStr(args, "query") ?? summary ?? "web";
                return new("web", "Searched", "Searching", Limit(OneLine(q), MaxDetailChars), false, q.Length > 60 ? q : null);
            }
            case "ask_question":
            {
                var pq = ParsePendingQuestion(args);
                var preview = pq?.Question ?? "question";
                var expand = pq is { Options.Length: > 0 }
                    ? pq.Question + "\n• " + string.Join("\n• ", pq.Options)
                    : pq?.Question;
                return new("ask", "Asked", "Asking", Limit(OneLine(preview), MaxDetailChars), false, expand);
            }
            case "invoke_subagent":
            {
                var role = ArgStr(args, "Role") ?? "subagent";
                var prompt = ArgStr(args, "Prompt");
                return new("agent", "Delegated", "Delegating", Limit(OneLine(role), MaxDetailChars), false, prompt is { Length: > 0 } ? Limit(prompt, 500) : null);
            }
            case "call_mcp_tool":
            {
                var srv = ArgStr(args, "ServerName");
                var name = ArgStr(args, "ToolName");
                var label = (srv, name) switch
                {
                    ({ Length: > 0 }, { Length: > 0 }) => $"{srv} › {name}",
                    (_, { Length: > 0 }) => name,
                    _ => srv ?? "mcp",
                };
                return new("tool", "Done", "Running", Limit(label, MaxDetailChars), true, summary);
            }
            case "mcp_agy-fast_fast_apply_edits":
            {
                var files = new List<string>();
                if (ArgJson(args, "edits") is { ValueKind: JsonValueKind.Array } arr)
                {
                    foreach (var e in arr.EnumerateArray())
                        if (Str(e, "path") is { Length: > 0 } ep)
                            files.Add(BasenameOrFallback(ep, ep));
                }
                var preview = files.Count > 0 ? string.Join(", ", files) : (summary ?? "apply_edits");
                var expand = files.Count > 0 && !string.IsNullOrWhiteSpace(summary)
                    ? $"{OneLine(summary)}\n{string.Join("\n", files)}"
                    : summary;
                return new("edit", "Edited", "Editing", Limit(preview, MaxDetailChars), files.Count > 0, expand);
            }
            case "mcp_agy-fast_fast_batch_search":
                return new("search", "Searched", "Searching", Limit(OneLine(summary ?? "batch_search"), MaxDetailChars), false, null);
            case "mcp_agy-fast_fast_run_checks":
                return new("shell", "Checked", "Checking", Limit(OneLine(summary ?? "run_checks"), MaxDetailChars), false, null);
            case "mcp_agy-fast_fast_quick_outline" or "mcp_agy-fast_fast_read_slices":
                return new("read", "Read", "Reading", Limit(OneLine(summary ?? tool), MaxDetailChars), false, null);
            default:
            {
                var det = Detail(tool, args);
                var label = !string.IsNullOrWhiteSpace(det) ? det : tool;
                return new("tool", "Done", "Running", Limit(OneLine(label), MaxDetailChars), string.IsNullOrWhiteSpace(summary), null);
            }
        }
    }

    private static string BasenameOrFallback(string? path, string fallback)
    {
        if (string.IsNullOrWhiteSpace(path)) return fallback;
        var file = Path.GetFileName(path.TrimEnd('\\', '/'));
        return string.IsNullOrEmpty(file) ? path : file;
    }

    private static long? ClampDuration(long deltaMs) => deltaMs is >= 0 and <= 600_000 ? deltaMs : null;

    private static (long CreatedMs, long CompletedMs, string? BodyPreview) ParseGenericMeta(string? content, long fallbackAt)
    {
        if (string.IsNullOrEmpty(content)) return (fallbackAt, fallbackAt, null);
        long created = 0, completed = 0;
        var bodyStart = 0;
        var pos = 0;
        for (var i = 0; i < 4 && pos < content.Length; i++)
        {
            var nl = content.IndexOf('\n', pos);
            var end = nl < 0 ? content.Length : nl;
            var line = content[pos..end].TrimEnd('\r');
            if (line.StartsWith("Created At:", StringComparison.OrdinalIgnoreCase))
            {
                created = Millis(line["Created At:".Length..].Trim());
                bodyStart = nl < 0 ? content.Length : nl + 1;
            }
            else if (line.StartsWith("Completed At:", StringComparison.OrdinalIgnoreCase))
            {
                completed = Millis(line["Completed At:".Length..].Trim());
                bodyStart = nl < 0 ? content.Length : nl + 1;
            }
            else
            {
                break;
            }
            pos = nl < 0 ? content.Length : nl + 1;
        }
        var rest = bodyStart < content.Length ? content[bodyStart..].Trim() : "";
        var bodyPreview = rest.Length > 0 ? Limit(rest, 500) : null;
        return (created > 0 ? created : fallbackAt, completed > 0 ? completed : fallbackAt, bodyPreview);
    }

    internal static string? CleanUserText(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var text = raw;
        var match = UserRequestBlock().Match(text);
        if (match.Success)
            text = match.Groups[1].Value;
        else
            text = WrapperBlock().Replace(text, "");

        // FluxCode appends a workspace overview directly after the user prompt inside <USER_REQUEST>.
        var overviewIdx = text.IndexOf("Workspace overview from FluxCode", StringComparison.Ordinal);
        if (overviewIdx >= 0) text = text[..overviewIdx];

        text = text.Trim();
        if (text.Length == 0) return null;
        return Limit(text, MaxTextChars);
    }

    private static string? CleanAssistantText(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var text = raw.Trim();
        return text.Length == 0 ? null : Limit(text, MaxTextChars);
    }

    private static string? CleanThinking(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var text = raw.Trim();
        return text.Length == 0 ? null : Limit(text, MaxThinkingChars);
    }

    private static string Limit(string text, int max) => text.Length > max ? text[..max] + "…" : text;

    /// <summary>
    /// Antigravity's transcript.jsonl stores string tool args as JSON-encoded strings (e.g. "\"C:\\file\"").
    /// Unwraps one layer when present so summaries and file paths render cleanly.
    /// </summary>
    internal static string? ArgStr(JsonElement args, string name)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(name, out var v)) return null;
        if (v.ValueKind != JsonValueKind.String) return null;
        var s = v.GetString();
        if (string.IsNullOrEmpty(s)) return null;
        if (s.Length >= 2 && s[0] == '"' && s[^1] == '"')
        {
            try
            {
                var unquoted = JsonSerializer.Deserialize<string>(s);
                if (unquoted is not null) return unquoted;
            }
            catch (JsonException) { }
        }
        return s;
    }

    private static JsonElement? ArgJson(JsonElement args, string name)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(name, out var v)) return null;
        if (v.ValueKind is JsonValueKind.Array or JsonValueKind.Object) return v.Clone();
        if (v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } raw)
        {
            try
            {
                using var d = JsonDocument.Parse(raw);
                return d.RootElement.Clone();
            }
            catch (JsonException) { }
        }
        return null;
    }

    internal static string? Detail(string tool, JsonElement args)
    {
        if (args.ValueKind != JsonValueKind.Object) return null;

        // toolSummary is concise and authored directly for display (run_command, agy-fast MCP tools, etc.)
        if (ArgStr(args, "toolSummary") is { Length: > 0 } summary)
            return Limit(OneLine(summary), MaxDetailChars);

        switch (tool)
        {
            case "read_file" or "write_file" or "edit_file":
            {
                var path = ArgStr(args, "Path");
                if (string.IsNullOrWhiteSpace(path)) return null;
                var file = Path.GetFileName(path.TrimEnd('\\', '/'));
                return string.IsNullOrEmpty(file) ? Limit(path, MaxDetailChars) : file;
            }
            case "run_command":
            {
                var cmd = ArgStr(args, "CommandLine");
                if (string.IsNullOrWhiteSpace(cmd)) return null;
                return ClaudeTranscript.Program(cmd) ?? Limit(OneLine(cmd), 60);
            }
            case "search_web":
            {
                var q = ArgStr(args, "query");
                return string.IsNullOrWhiteSpace(q) ? null : Limit(OneLine(q), MaxDetailChars);
            }
            case "call_mcp_tool":
            {
                var srv = ArgStr(args, "ServerName");
                var name = ArgStr(args, "ToolName");
                return (srv, name) switch
                {
                    ({ Length: > 0 }, { Length: > 0 }) => $"{srv} › {name}",
                    (_, { Length: > 0 }) => name,
                    _ => srv,
                };
            }
            case "invoke_subagent":
                return ArgStr(args, "Role") is { Length: > 0 } role ? Limit(role, MaxDetailChars) : null;
            case "manage_task":
                return ArgStr(args, "Action");
            case "update_steps":
            {
                if (ArgJson(args, "steps") is { ValueKind: JsonValueKind.Array } arr)
                {
                    foreach (var item in arr.EnumerateArray())
                        if (Str(item, "status") == "in_progress" && Str(item, "title") is { Length: > 0 } title)
                            return Limit(title, MaxDetailChars);
                    return $"{arr.GetArrayLength()} steps";
                }
                return null;
            }
            case "ask_question":
                return ParsePendingQuestion(args)?.Question is { Length: > 0 } question ? Limit(question, MaxDetailChars) : null;
            default:
            {
                if (ArgStr(args, "Path") is { Length: > 0 } p)
                    return Path.GetFileName(p.TrimEnd('\\', '/'));
                if (ArgStr(args, "Description") is { Length: > 0 } d)
                    return Limit(OneLine(d), MaxDetailChars);
                return null;
            }
        }
    }

    internal static AntigravityPendingQuestion? ParsePendingQuestion(JsonElement args)
    {
        if (ArgJson(args, "questions") is not { ValueKind: JsonValueKind.Array } list || list.GetArrayLength() == 0)
            return null;
        var first = list[0];
        if (first.ValueKind != JsonValueKind.Object) return null;
        var q = Str(first, "question")?.Trim();
        if (string.IsNullOrEmpty(q)) return null;
        var opts = new List<string>();
        if (first.TryGetProperty("options", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var o in arr.EnumerateArray())
                if (o.ValueKind == JsonValueKind.String && o.GetString()?.Trim() is { Length: > 0 } s)
                    opts.Add(s);
        }
        var multi = first.TryGetProperty("is_multi_select", out var ms) && ms.ValueKind == JsonValueKind.True;
        return new AntigravityPendingQuestion(Limit(q, 500), opts.ToArray(), multi);
    }

    private static string OneLine(string s) => s.Replace('\r', ' ').Replace('\n', ' ').Trim();

    private static long Millis(string? iso) =>
        DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t.ToUnixTimeMilliseconds() : 0;

    private static string? Str(JsonElement e, string p) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
