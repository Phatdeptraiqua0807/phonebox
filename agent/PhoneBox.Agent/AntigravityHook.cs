using System.Text.Json;
using System.Text.Json.Nodes;

namespace PhoneBox.Agent;

/// <summary>
/// Antigravity integration: a PreToolUse hook in ~/.gemini/config/hooks.json posts mutating and external tool calls
/// (shell commands, file writes/edits, MCP calls, browser actions) to this agent, which shows an Allow / Deny card on
/// the paired phone and returns the decision as JSON on stdout. No answer (no phone, switch off, timeout, unknown
/// input shape, or any error) produces empty output so Antigravity fails open to its own prompt.
/// <para>
/// Hook contract: https://antigravity.google/docs/hooks
/// </para>
/// </summary>
public static class AntigravityHook
{
    public const string Endpoint = "/api/hooks/antigravity/permission";
    public const string HookKey = "phonebox-approvals";
    internal const string QuestionsMatcher = "ask_question";
    internal const string AllMatcher = "run_command|write_file|edit_file|call_mcp_tool|mcp_.*|browser_.*|manage_task|schedule|ask_question";
    internal const string DefaultMatcher = QuestionsMatcher;

    internal static string MatcherFor(string? mode) =>
        string.Equals(mode, "all", StringComparison.OrdinalIgnoreCase) ? AllMatcher : QuestionsMatcher;

    private static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    public static readonly string HooksPath = Path.Combine(Home, ".gemini", "config", "hooks.json");

    private sealed record ParsedQuestion(string Text, ApprovalOption[] Options, bool MultiSelect);

    /// <summary>Handles one PreToolUse hook call; returns the JSON for the hook to print, or null to fail open.</summary>
    public static async Task<object?> HandleAsync(JsonElement input, ConfigStore cfg, ApprovalStore approvals,
        SessionMonitor sessions, CancellationToken aborted)
    {
        var ag = cfg.Get().Antigravity;
        if (!ag.PhoneApprovals) return null;

        if (TryParseQuestions(input, cfg, sessions) is { } batch)
        {
            var timeoutSec = Math.Clamp(ag.QuestionTimeoutSec, 10, 300);
            var answers = new string?[batch.Questions.Count];
            var i = 0;
            while (i < batch.Questions.Count)
            {
                var q = batch.Questions[i];
                var now = approvals.AgentNow();
                var toolLabel = batch.Questions.Count > 1 ? $"Question {i + 1}/{batch.Questions.Count}" : "Question";
                var card = new Approval(
                    Id: ApprovalStore.NewId(),
                    Source: "Antigravity",
                    Session: batch.ConvId,
                    Project: batch.Project,
                    Cwd: batch.Cwd,
                    Tool: toolLabel,
                    Detail: q.Text.Length > 2000 ? q.Text[..2000] + "…" : q.Text,
                    Description: q.MultiSelect ? "Chọn một hoặc nhiều đáp án" : null,
                    CreatedAt: now,
                    ExpiresAt: now + timeoutSec * 1000L,
                    Kind: "question",
                    Options: q.Options,
                    Custom: true,
                    Reply: true,
                    MultiSelect: q.MultiSelect,
                    CanGoBack: i > 0,
                    PreviousAnswer: answers[i],
                    QuestionIndex: i + 1,
                    QuestionTotal: batch.Questions.Count);

                var answer = await approvals.AskAsync(card, aborted);
                if (answer == ApprovalStore.BackSentinel)
                {
                    if (i > 0) i--;
                    continue;
                }
                // Any skip ("Mở trên IDE"), timeout, offline phone, or cancel aborts the whole batch cleanly
                // so Antigravity shows the complete native ask_question dialog on PC without partial answers.
                if (string.IsNullOrWhiteSpace(answer)) return null;
                answers[i] = answer.Trim();
                i++;
            }

            var reason = batch.Questions.Count == 1
                ? $"User answered on PhoneBox: {answers[0]}. Use this answer directly and do not call ask_question again for this question."
                : "User answered on PhoneBox:\n"
                  + string.Join("\n", batch.Questions.Select((q, idx) => $"Q{idx + 1} ({q.Text}): {answers[idx]}"))
                  + "\nUse these answers directly and do not call ask_question again for these questions.";
            return new { decision = "deny", reason };
        }

        // In default "questions" mode (recommended when Antigravity runs with Full Access on PC), never block
        // shell commands, file writes/edits, or MCP calls: fail open immediately with zero prompt.
        if (!string.Equals(ag.PhoneApprovalMode, "all", StringComparison.OrdinalIgnoreCase)) return null;

        if (ToPermissionRequest(input) is not { } request) return null;
        // without an answer Antigravity may run it by a saved permission, so a request the phone cannot show whole is asked there
        if (ClaudeHook.TooLongForPhone(request))
        {
            approvals.Skipped("Antigravity", "the request is too long for the phone's card; Antigravity asks");
            return new { decision = "force_ask", reason = "PhoneBox: this request is too long to be shown whole on the phone." };
        }
        var decision = await ClaudeHook.DecideAsync(request, cfg, approvals, sessions, aborted, "Antigravity", "antigravity:", allowQuestions: false);
        return Output(decision);
    }

    private sealed record QuestionBatch(string ConvId, string Project, string Cwd, List<ParsedQuestion> Questions);

    private static QuestionBatch? TryParseQuestions(JsonElement input, ConfigStore cfg, SessionMonitor sessions)
    {
        if (input.ValueKind != JsonValueKind.Object) return null;
        if (Str(input, "hookEventName") != "PreToolUse") return null;
        if (!input.TryGetProperty("toolCall", out var toolCall) || toolCall.ValueKind != JsonValueKind.Object) return null;
        if (!string.Equals(Str(toolCall, "name"), "ask_question", StringComparison.OrdinalIgnoreCase)) return null;
        if (!toolCall.TryGetProperty("args", out var args) || args.ValueKind != JsonValueKind.Object) return null;
        if (!args.TryGetProperty("questions", out var questions) || questions.ValueKind != JsonValueKind.Array || questions.GetArrayLength() is < 1 or > 8)
            return null;

        var parsed = new List<ParsedQuestion>();
        foreach (var qObj in questions.EnumerateArray())
        {
            if (qObj.ValueKind != JsonValueKind.Object) return null;
            var qText = Str(qObj, "question")?.Trim();
            if (string.IsNullOrWhiteSpace(qText)) return null;
            var multi = qObj.TryGetProperty("is_multi_select", out var ms) && ms.ValueKind == JsonValueKind.True;
            if (!qObj.TryGetProperty("options", out var rawOpts) || rawOpts.ValueKind != JsonValueKind.Array || rawOpts.GetArrayLength() is < 1 or > 8)
                return null;

            var options = new List<ApprovalOption>();
            foreach (var item in rawOpts.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String || item.GetString()?.Trim() is not { Length: > 0 } label) return null;
                if (options.Any(o => o.Value.Equals(label, StringComparison.OrdinalIgnoreCase))) continue;
                options.Add(new ApprovalOption(label, label, null));
            }
            if (options.Count == 0) return null;
            parsed.Add(new ParsedQuestion(qText, options.ToArray(), multi));
        }
        if (parsed.Count == 0) return null;

        var cwd = Str(input, "cwd") is { Length: > 0 } c ? c
            : input.TryGetProperty("workspacePaths", out var roots) && roots.ValueKind == JsonValueKind.Array
              && roots.EnumerateArray().FirstOrDefault() is { ValueKind: JsonValueKind.String } first ? first.GetString() ?? "" : "";
        var convId = Str(input, "conversationId") ?? "";
        var session = convId.Length > 0 ? sessions.Snapshot().FirstOrDefault(s => s.Id == "antigravity:" + convId) : null;
        var project = session?.Title ?? session?.Project ?? (cwd.Length > 0 ? Path.GetFileName(cwd.TrimEnd('\\', '/')) : "Antigravity");
        if (string.IsNullOrWhiteSpace(project)) project = "Antigravity";
        var safeCwd = cwd.Length <= 1000 ? cwd : "…" + cwd[^999..];
        return new QuestionBatch(convId, project, safeCwd, parsed);
    }

    /// <summary>
    /// Antigravity's PreToolUse stdout JSON for a phone decision:
    /// - "auto_approve" approves the tool call when Antigravity's default policy would otherwise prompt (while honoring
    ///   explicit user-configured rules); "allow" alone still delegates to normal permission prompts.
    /// - "deny" hard-blocks execution with a reason.
    /// - null produces empty stdout so Antigravity fails open to its own prompt.
    /// </summary>
    internal static object? Output(string? decision) => decision switch
    {
        "allow" or "always" => new { decision = "auto_approve" },
        "deny" => new
        {
            decision = "deny",
            reason = "Denied from the PhoneBox panel.",
        },
        _ => null,
    };

    /// <summary>
    /// Translates an Antigravity PreToolUse stdin payload into the PermissionRequest shape the shared approval flow
    /// reads (tool_name, tool_input, cwd, session_id). Never reads or forwards lastUserInput or transcriptPath.
    /// Returns null on any missing or unrecognized shape so the hook fails open.
    /// </summary>
    internal static JsonElement? ToPermissionRequest(JsonElement input)
    {
        if (input.ValueKind != JsonValueKind.Object) return null;
        if (Str(input, "hookEventName") != "PreToolUse") return null;
        if (!input.TryGetProperty("toolCall", out var toolCall) || toolCall.ValueKind != JsonValueKind.Object) return null;
        if (Str(toolCall, "name") is not { Length: > 0 } name) return null;

        var cwd = Str(input, "cwd") is { Length: > 0 } c ? c
            : input.TryGetProperty("workspacePaths", out var roots) && roots.ValueKind == JsonValueKind.Array
              && roots.EnumerateArray().FirstOrDefault() is { ValueKind: JsonValueKind.String } first ? first.GetString() ?? "" : "";

        var args = toolCall.TryGetProperty("args", out var a) && a.ValueKind == JsonValueKind.Object ? a : default;

        var request = new JsonObject
        {
            ["cwd"] = cwd,
            ["session_id"] = Str(input, "conversationId") ?? "",
        };

        switch (name)
        {
            case "run_command":
                if (Str(args, "CommandLine") is not { Length: > 0 } command) return null;
                request["tool_name"] = "Bash";
                request["tool_input"] = new JsonObject { ["command"] = command };
                break;

            case "write_file":
                if (Str(args, "Path") is not { Length: > 0 } writePath) return null;
                var writeInput = new JsonObject { ["file_path"] = writePath };
                if (Str(args, "Content") is { } content) writeInput["content"] = content;
                request["tool_name"] = "Write";
                request["tool_input"] = writeInput;
                break;

            case "edit_file":
                if (Str(args, "Path") is not { Length: > 0 } editPath) return null;
                var editInput = new JsonObject { ["file_path"] = editPath };
                if (Str(args, "Replacement") is { } replacement) editInput["new_string"] = replacement;
                else if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("Edits", out var edits) && edits.ValueKind == JsonValueKind.Array)
                {
                    var mapped = new JsonArray();
                    foreach (var e in edits.EnumerateArray())
                    {
                        if (Str(e, "Replacement") is { } rep)
                            mapped.Add(new JsonObject { ["new_string"] = rep });
                    }
                    if (mapped.Count > 0) editInput["edits"] = mapped;
                }
                request["tool_name"] = "Edit";
                request["tool_input"] = editInput;
                break;

            case "call_mcp_tool":
                var server = Str(args, "ServerName") ?? "mcp";
                var tool = Str(args, "ToolName") ?? "tool";
                request["tool_name"] = $"mcp__{server}__{tool}";
                request["tool_input"] = McpArguments(args);
                break;

            default:
                request["tool_name"] = name;
                request["tool_input"] = args.ValueKind == JsonValueKind.Object
                    ? JsonNode.Parse(args.GetRawText()) as JsonObject ?? new JsonObject()
                    : new JsonObject();
                break;
        }

        return JsonSerializer.SerializeToElement(request);
    }

    private static JsonObject McpArguments(JsonElement args)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty("Arguments", out var m)) return new JsonObject();
        if (m.ValueKind == JsonValueKind.Object) return JsonNode.Parse(m.GetRawText()) as JsonObject ?? new JsonObject();
        if (m.ValueKind != JsonValueKind.String) return new JsonObject();
        var text = m.GetString() ?? "";
        try { if (JsonNode.Parse(text) is JsonObject obj) return obj; }
        catch (JsonException) { }
        return new JsonObject { ["input"] = text };
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    // ---------------------------------------------------------------- install / remove the hook in ~/.gemini/config/hooks.json

    /// <summary>
    /// Antigravity executes command hooks via sh on macOS/Linux and cmd.exe on Windows. Both exit 0 with empty stdout
    /// when PhoneBox is closed or unreachable so Antigravity fails open without logging a hook failure.
    /// </summary>
    internal static string HookCommand(int port, bool windows) => windows
        ? $"curl.exe -s --noproxy 127.0.0.1 --max-time 3600 -X POST http://127.0.0.1:{port}{Endpoint} -H \"Content-Type: application/json\" --data-binary \"@-\" || exit /b 0"
        : $"curl -s --noproxy 127.0.0.1 --max-time 3600 -X POST http://127.0.0.1:{port}{Endpoint} -H \"Content-Type: application/json\" --data-binary \"@-\" || exit 0";

    public static object Status() => Status(HooksPath);

    internal static object Status(string path) => new { installed = Installed(path), path };

    public static bool Installed() => Installed(HooksPath);

    internal static bool Installed(string path)
    {
        try
        {
            if (!File.Exists(path)) return false;
            var root = JsonNode.Parse(SharedFile.ReadAllText(path), documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            return root is JsonObject obj && HasOurs(obj);
        }
        catch { return false; }
    }

    internal static bool IsOurs(JsonNode? hook) => ClaudeHook.IsOurs(hook, Endpoint);

    private static bool HasOurs(JsonObject root)
    {
        foreach (var (_, entry) in root)
        {
            if (entry is not JsonObject hookSpec || hookSpec["PreToolUse"] is not JsonArray groups) continue;
            foreach (var group in groups)
            {
                if (group is JsonObject g && g["hooks"] is JsonArray handlers && handlers.Any(IsOurs))
                    return true;
            }
        }
        return false;
    }

    public static string? Configure(bool install, int port, int timeoutSec, string? mode = null) =>
        Configure(install, port, timeoutSec, HooksPath, OperatingSystem.IsWindows(), mode);

    /// <summary>
    /// Installs or removes the PhoneBox PreToolUse hook entry (<see cref="HookKey"/>) in ~/.gemini/config/hooks.json,
    /// preserving every other hook and writing a .phonebox.bak backup first. Returns an error message, or null on success.
    /// </summary>
    internal static string? Configure(bool install, int port, int timeoutSec, string path, bool windows, string? mode = null)
    {
        try
        {
            JsonObject root;
            string? text;
            try { text = File.ReadAllText(path); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { text = null; }

            if (!install && (text is null || string.IsNullOrWhiteSpace(text))) return null;

            if (text is not null)
            {
                if (string.IsNullOrWhiteSpace(text)) root = new JsonObject();
                else
                {
                    root = JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject
                           ?? throw new InvalidDataException("hooks.json is not a JSON object");
                    if (!install && !HasOurs(root) && root[HookKey] is null) return null;
                    AppPaths.WriteAllTextPrivate(path + ".phonebox.bak", text);
                }
            }
            else root = new JsonObject();

            // Remove any existing PhoneBox hook entry (ours by key or any handler posting to our endpoint).
            root.Remove(HookKey);
            foreach (var key in root.Select(kv => kv.Key).ToList())
            {
                if (root[key] is not JsonObject spec || spec["PreToolUse"] is not JsonArray groups) continue;
                var removedFromSpec = false;
                foreach (var group in groups.ToList())
                {
                    if (group is not JsonObject g || g["hooks"] is not JsonArray handlers) continue;
                    var ours = handlers.Where(IsOurs).ToList();
                    if (ours.Count == 0) continue;
                    foreach (var h in ours) handlers.Remove(h);
                    removedFromSpec = true;
                    if (handlers.Count == 0) groups.Remove(group);
                }
                if (removedFromSpec)
                {
                    if (groups.Count == 0) spec.Remove("PreToolUse");
                    if (spec.Count == 0) root.Remove(key);
                }
            }

            if (install)
            {
                var matcher = MatcherFor(mode);
                // Multi-question batches can step through several prompts sequentially; give curl enough headroom
                // while still keeping single-prompt timeout tight for single-card approvals.
                var hookTimeout = Math.Min(3600, Math.Clamp(timeoutSec, 10, 3600) + (matcher == QuestionsMatcher ? 180 : 15));
                root[HookKey] = new JsonObject
                {
                    ["PreToolUse"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["matcher"] = matcher,
                            ["hooks"] = new JsonArray
                            {
                                new JsonObject
                                {
                                    ["type"] = "command",
                                    ["command"] = HookCommand(port, windows),
                                    ["timeout"] = hookTimeout,
                                },
                            },
                        },
                    },
                };
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp = path + ".tmp";
            AppPaths.WriteAllTextPrivate(tmp, root.ToJsonString(new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            }));
            try { File.Move(tmp, path, overwrite: true); }
            catch
            {
                try { File.Delete(tmp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                throw;
            }
            return null;
        }
        catch (Exception ex) { return ex.Message; }
    }
}
