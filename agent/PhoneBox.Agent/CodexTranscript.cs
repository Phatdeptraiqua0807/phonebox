using System.Globalization;
using System.Text;
using System.Text.Json;

namespace PhoneBox.Agent;

/// <summary>Public chat and tool names from a Codex rollout. Tool inputs, outputs and reasoning stay local.</summary>
internal static class CodexTranscript
{
    private const int TailBytes = 2 * 1024 * 1024;
    private const int MaxMessages = 30;
    private const int MaxSteps = 12;
    private const int MaxTextChars = 4000;

    public static object ForPhone(bool enabled, string id, Func<string, string?> rolloutOf)
    {
        if (!enabled) return new { enabled = false };

        var path = rolloutOf(id);
        var view = path is null ? new ConversationView([], []) : Read(path);
        return new { enabled = true, messages = view.Messages, steps = view.Steps };
    }

    internal static ConversationView Read(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var length = stream.Length;
            var count = (int)Math.Min(length, TailBytes);
            var start = stream.Seek(length - count, SeekOrigin.Begin);
            var bytes = new byte[count];
            var read = stream.ReadAtLeast(bytes, count, false);
            var lines = Encoding.UTF8.GetString(bytes, 0, read).Split('\n');
            // A writer can be in the middle of appending a record. Read it on the next poll.
            return Parse(lines.Skip(start > 0 ? 1 : 0).SkipLast(1));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new ConversationView([], []);
        }
    }

    internal static ConversationView Parse(IEnumerable<string> lines)
    {
        var messages = new Queue<ConversationMessage>();
        var steps = new Queue<(string Id, string Tool, long At)>();
        var pending = new HashSet<string>(StringComparer.Ordinal);

        foreach (var line in lines)
        {
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                var type = Text(root, "type");
                if (type is not ("event_msg" or "response_item") || !Object(root, "payload", out var payload))
                    continue;
                var at = DateTimeOffset.TryParse(Text(root, "timestamp"), CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out var time) ? time.ToUnixTimeMilliseconds() : 0;
                var kind = Text(payload, "type");

                if (type == "event_msg")
                {
                    // Older Codex versions record the prompt directly. Newer ones use a typed user item.
                    if (kind == "user_message")
                        AddMessage("user", Text(payload, "message"), at);
                    else if (kind == "item_completed" && Object(payload, "item", out var item)
                        && Text(item, "type") == "UserMessage")
                        AddMessage("user", Content(item, "text"), at);
                    else if (kind is "task_started" or "task_complete" or "task_failed" or "turn_aborted")
                        pending.Clear();
                    continue;
                }

                if (kind == "message" && Text(payload, "role") == "assistant")
                {
                    AddMessage("assistant", Content(payload, "output_text"), at);
                    continue;
                }

                if (Text(payload, "call_id") is not { Length: > 0 } id) continue;
                if (kind is "function_call_output" or "custom_tool_call_output")
                    pending.Remove(id);
                else if ((kind is "function_call" or "custom_tool_call")
                    && Text(payload, "name") is { Length: > 0 and <= 160 } tool && pending.Add(id))
                {
                    steps.Enqueue((id, tool, at));
                    if (steps.Count > MaxSteps) pending.Remove(steps.Dequeue().Id);
                }
            }
            catch (JsonException) { /* A malformed rollout line does not hide the rest of the conversation. */ }
        }

        return new ConversationView(messages.ToArray(), steps.Select(step =>
            new ConversationStep(step.Tool, null, step.At, pending.Contains(step.Id))).ToArray());

        void AddMessage(string role, string? text, long at)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            // Some rollouts include both the legacy message event and the new typed item.
            if (messages.LastOrDefault() is { } last && last.Role == role && last.Text == text
                && Math.Abs(at - last.At) < 1000) return;
            messages.Enqueue(new ConversationMessage(role, text.Length > MaxTextChars ? text[..MaxTextChars] : text, at));
            if (messages.Count > MaxMessages) messages.Dequeue();
        }
    }

    private static bool Object(JsonElement parent, string key, out JsonElement child)
    {
        child = default;
        return parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(key, out child)
            && child.ValueKind == JsonValueKind.Object;
    }

    private static string? Text(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value)
            && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string? Content(JsonElement item, string textType)
    {
        if (!item.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
            return null;
        return string.Join("\n", content.EnumerateArray().Where(part => Text(part, "type") == textType)
            .Select(part => Text(part, "text")).Where(text => !string.IsNullOrEmpty(text)));
    }
}
