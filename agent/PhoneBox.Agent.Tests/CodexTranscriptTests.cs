using System.Text.Json;
using PhoneBox.Agent;
using Xunit;

namespace PhoneBox.Agent.Tests;

public sealed class CodexTranscriptTests
{
    [Fact]
    public void Parses_public_chat_and_tool_lifecycle_without_private_fields()
    {
        var view = CodexTranscript.Parse([
            """{"type":"event_msg","payload":{"type":"item_completed","item":{"type":"UserMessage","content":[{"type":"text","text":"Build the project"}]}}}""",
            """{"type":"response_item","payload":{"type":"message","role":"developer","content":[{"type":"output_text","text":"Private instruction"}]}}""",
            """{"type":"response_item","payload":{"type":"reasoning","summary":[{"text":"Private reasoning"}]}}""",
            """{"type":"response_item","payload":{"type":"custom_tool_call","name":"functions.exec","call_id":"first","input":"private arguments"}}""",
            """{"type":"response_item","payload":{"type":"custom_tool_call_output","call_id":"first","output":"private results"}}""",
            """{"type":"response_item","payload":{"type":"message","role":"assistant","phase":"commentary","content":[{"type":"output_text","text":"Checking the build"}]}}""",
            """{"type":"response_item","payload":{"type":"function_call","name":"check_build","call_id":"second"}}""",
            """{"type":""",
        ]);

        Assert.Collection(view.Messages,
            m => Assert.Equal(("user", "Build the project"), (m.Role, m.Text)),
            m => Assert.Equal(("assistant", "Checking the build"), (m.Role, m.Text)));
        Assert.Collection(view.Steps,
            s => Assert.Equal(("functions.exec", false), (s.Tool, s.Running)),
            s => Assert.Equal(("check_build", true), (s.Tool, s.Running)));
        Assert.All(view.Steps, s => Assert.Null(s.Detail));
    }

    [Fact]
    public void Does_not_resolve_a_rollout_when_sharing_is_off()
    {
        var response = CodexTranscript.ForPhone(false, "codex:example", _ => throw new InvalidOperationException());
        Assert.False(JsonSerializer.SerializeToElement(response).GetProperty("enabled").GetBoolean());
    }
}
