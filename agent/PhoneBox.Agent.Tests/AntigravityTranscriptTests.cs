using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

namespace PhoneBox.Agent.Tests;

[Collection("Approval request expiry")]
public sealed class AntigravityTranscriptTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("phonebox-agy-transcript-").FullName;
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    [Fact]
    public void ParsesChatMessagesToolsThinkingAndPendingQuestion()
    {
        var lines = new[]
        {
            """{"step_index":0,"source":"USER_EXPLICIT","type":"USER_INPUT","status":"DONE","created_at":"2026-12-29T12:00:00Z","content":"<USER_REQUEST>\nFix the login bug\nWorkspace overview from FluxCode, the editor the user is working in.\nFolder: C:\\\n</USER_REQUEST>\n<ADDITIONAL_METADATA>\nnow\n</ADDITIONAL_METADATA>"}""",
            """{"step_index":1,"source":"MODEL","type":"PLANNER_RESPONSE","status":"DONE","created_at":"2026-12-29T12:00:02Z","model":"gemini-4-neon-xhigh","thinking":"Inspecting auth controller first.","tool_calls":[{"name":"read_file","args":{"Path":"\"D:\\\\app\\\\Auth.cs\""}},{"name":"run_command","args":{"CommandLine":"\"dotnet test\"","toolSummary":"\"Run unit tests\""}}]}""",
            """{"step_index":2,"source":"MODEL","type":"GENERIC","status":"DONE","created_at":"2026-12-29T12:00:03Z","content":"file text"}""",
            """{"step_index":3,"source":"MODEL","type":"GENERIC","status":"DONE","exit_code":1,"created_at":"2026-12-29T12:00:05Z","content":"1 failed"}""",
            """{"step_index":4,"source":"MODEL","type":"PLANNER_RESPONSE","status":"DONE","created_at":"2026-12-29T12:00:06Z","thinking":"Asking user which fix to apply.","content":"Found 2 options.","tool_calls":[{"name":"ask_question","args":{"questions":"[{\"question\":\"Which approach?\",\"options\":[\"Option A\",\"Option B\"],\"is_multi_select\":false}]"}}]}""",
        };

        var view = AntigravityTranscript.Parse(lines);
        Assert.Equal(2, view.Messages.Count);
        Assert.Equal("user", view.Messages[0].Role);
        Assert.Equal("Fix the login bug", view.Messages[0].Text);
        Assert.Equal("assistant", view.Messages[1].Role);
        Assert.Equal("Found 2 options.", view.Messages[1].Text);

        Assert.Equal(3, view.Steps.Count);
        Assert.Equal("read_file", view.Steps[0].Tool);
        Assert.Equal("Auth.cs", view.Steps[0].Detail);
        Assert.False(view.Steps[0].Running);
        Assert.False(view.Steps[0].Failed);

        Assert.Equal("run_command", view.Steps[1].Tool);
        Assert.Equal("Run unit tests", view.Steps[1].Detail);
        Assert.False(view.Steps[1].Running);
        Assert.True(view.Steps[1].Failed);

        Assert.Equal("ask_question", view.Steps[2].Tool);
        Assert.Equal("Which approach?", view.Steps[2].Detail);
        Assert.True(view.Steps[2].Running);

        Assert.Equal("Asking user which fix to apply.", view.Thinking);
        Assert.NotNull(view.PendingQuestion);
        Assert.Equal("Which approach?", view.PendingQuestion!.Question);
        Assert.Equal(new[] { "Option A", "Option B" }, view.PendingQuestion.Options);
        Assert.False(view.PendingQuestion.MultiSelect);

        // Chronological timeline carries interleaved user -> thought -> tools -> thought -> assistant -> ask_question
        Assert.Equal(7, view.Timeline.Count);
        Assert.Equal("user", view.Timeline[0].Kind);
        Assert.Equal("thought", view.Timeline[1].Kind);
        Assert.Equal("Thought", view.Timeline[1].Verb);
        Assert.Equal(1000, view.Timeline[1].DurationMs);
        Assert.Equal("Read", view.Timeline[2].Verb);
        Assert.Equal("Auth.cs", view.Timeline[2].Preview);
        Assert.Equal("Failed", view.Timeline[3].Verb);
        Assert.Equal("dotnet test", view.Timeline[3].Preview);
        Assert.True(view.Timeline[3].Mono);
        Assert.Equal("thought", view.Timeline[4].Kind);
        Assert.Equal("assistant", view.Timeline[5].Kind);
        Assert.Equal("Asking", view.Timeline[6].Verb);
        Assert.True(view.Timeline[6].Running);
    }

    [Fact]
    public void FindFileFindsTranscriptUnderAntigravityCliBrainAndRejectsBadIds()
    {
        Assert.Null(AntigravityTranscript.FindFile("../escape", _dir));
        var convId = "abc12345-6789-4def-8012-3456789abcde";
        var logsDir = Path.Combine(_dir, ".gemini", "antigravity-cli", "brain", convId, ".system_generated", "logs");
        Directory.CreateDirectory(logsDir);
        var file = Path.Combine(logsDir, "transcript.jsonl");
        File.WriteAllText(file, """{"type":"USER_INPUT","created_at":"2026-12-29T12:00:00Z","content":"Hello"}""" + "\n");

        var found = AntigravityTranscript.FindFile(convId, _dir);
        Assert.Equal(file, found);

        var running = new[] { new AgentSession("antigravity:" + convId, "antigravity", "demo-abc1", "demo", "idle", null, 1, 1) };
        var disabled = JsonSerializer.Serialize(AntigravityTranscript.ForPhone(false, running, "antigravity:" + convId, _dir));
        Assert.Contains("\"enabled\":false", disabled);
        Assert.DoesNotContain("Hello", disabled);

        var enabled = JsonSerializer.Serialize(AntigravityTranscript.ForPhone(true, running, "antigravity:" + convId, _dir));
        Assert.Contains("\"enabled\":true", enabled);
        Assert.Contains("Hello", enabled);
    }

    [Fact]
    public void FindsSessionsAndTranscriptUnderFluxCodeMultiAccountProfiles()
    {
        var convId = "86829dc2-1dcb-49e5-a7ba-ae4bc9f4d253";
        var acctRoot = Path.Combine(_dir, "AppData", "Roaming", "FluxCode", "accounts", "antigravity-2", ".gemini", "antigravity-cli");
        var logsDir = Path.Combine(acctRoot, "brain", convId, ".system_generated", "logs");
        Directory.CreateDirectory(logsDir);
        var file = Path.Combine(logsDir, "transcript.jsonl");
        var nowIso = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");
        File.WriteAllText(file,
            $$"""{"step_index":0,"source":"USER_EXPLICIT","type":"USER_INPUT","status":"DONE","created_at":"{{nowIso}}","content":"<USER_REQUEST>\nHello from account 2\n</USER_REQUEST>"}""" + "\n" +
            $$"""{"step_index":1,"source":"MODEL","type":"PLANNER_RESPONSE","status":"DONE","created_at":"{{nowIso}}","model":"gemini-neon","content":"Hi there!"}""" + "\n");

        var annDir = Path.Combine(acctRoot, "annotations");
        Directory.CreateDirectory(annDir);
        File.WriteAllText(Path.Combine(annDir, convId + ".pbtxt"), "title:\"Account 2 session\"\n");

        var found = AntigravityTranscript.FindFile(convId, _dir);
        Assert.Equal(file, found);

        var monitor = new SessionMonitor(NullLogger<SessionMonitor>.Instance);
        var sessions = monitor.ReadAntigravity(homeDir: _dir, titles: true).ToList();
        var s = Assert.Single(sessions);
        Assert.Equal("antigravity:" + convId, s.Id);
        Assert.Equal("Account 2 session", s.Title);
        Assert.Equal("gemini-neon", s.Model);
    }

    [Fact]
    public async Task AskQuestionHookQueuesChoicesOnPhoneAndReturnsSelectedOption()
    {
        var cfgPath = Path.Combine(_dir, "config.json");
        File.WriteAllText(cfgPath, """{"claude":{"timeoutSec":30},"antigravity":{"phoneApprovals":true}}""");
        var cfg = new ConfigStore(cfgPath);
        using var push = new PushStore(NullLogger<PushStore>.Instance, Path.Combine(_dir, "push.json"));
        var approvals = new ApprovalStore(push, NullLogger<ApprovalStore>.Instance);
        var sessions = new SessionMonitor(NullLogger<SessionMonitor>.Instance);
        Interlocked.Exchange(ref ApprovalStore.PhoneLastSeen, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

        var payload = JsonDocument.Parse("""
            {
              "hookEventName": "PreToolUse",
              "conversationId": "conv-q1",
              "cwd": "/work/phonebox",
              "toolCall": {
                "name": "ask_question",
                "args": {
                  "questions": [
                    {
                      "question": "Pick a browser?",
                      "options": ["FOSS Browser", "Cromite"],
                      "is_multi_select": false
                    }
                  ]
                }
              }
            }
            """).RootElement.Clone();

        var pending = AntigravityHook.HandleAsync(payload, cfg, approvals, sessions, CancellationToken.None);
        var card = Assert.Single(approvals.Snapshot(), a => a.Source == "Antigravity" && a.Kind == "question");
        Assert.Equal("Pick a browser?", card.Detail);
        Assert.Equal(2, card.Options!.Length);
        Assert.True(card.Custom);

        Assert.True(approvals.Decide(card.Id, "answer", "FOSS Browser"));
        var reply = JsonSerializer.Serialize(await pending);
        Assert.Contains("\"decision\":\"deny\"", reply);
        Assert.Contains("FOSS Browser", reply);
    }

    [Fact]
    public async Task DefaultQuestionsModeFailsOpenImmediatelyOnShellAndFileTools()
    {
        var cfgPath = Path.Combine(_dir, "config-qonly.json");
        File.WriteAllText(cfgPath, """{"antigravity":{"phoneApprovals":true}}""");
        var cfg = new ConfigStore(cfgPath);
        Assert.Equal("questions", cfg.Get().Antigravity.PhoneApprovalMode);
        Assert.Equal(120, cfg.Get().Antigravity.QuestionTimeoutSec);

        using var push = new PushStore(NullLogger<PushStore>.Instance, Path.Combine(_dir, "push-qonly.json"));
        var approvals = new ApprovalStore(push, NullLogger<ApprovalStore>.Instance);
        var sessions = new SessionMonitor(NullLogger<SessionMonitor>.Instance);
        Interlocked.Exchange(ref ApprovalStore.PhoneLastSeen, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

        var runCmd = JsonDocument.Parse("""
            {"hookEventName":"PreToolUse","conversationId":"c1","cwd":"/work",
             "toolCall":{"name":"run_command","args":{"CommandLine":"dotnet test"}}}
            """).RootElement.Clone();

        var result = await AntigravityHook.HandleAsync(runCmd, cfg, approvals, sessions, CancellationToken.None);
        Assert.Null(result);
        Assert.Empty(approvals.Snapshot());
    }

    [Fact]
    public async Task MultiQuestionAndMultiSelectAskQuestionCollectsAllAnswers()
    {
        var cfgPath = Path.Combine(_dir, "config-multi.json");
        File.WriteAllText(cfgPath, """{"antigravity":{"phoneApprovals":true,"phoneApprovalMode":"questions","questionTimeoutSec":30}}""");
        var cfg = new ConfigStore(cfgPath);
        using var push = new PushStore(NullLogger<PushStore>.Instance, Path.Combine(_dir, "push-multi.json"));
        var approvals = new ApprovalStore(push, NullLogger<ApprovalStore>.Instance);
        var sessions = new SessionMonitor(NullLogger<SessionMonitor>.Instance);
        Interlocked.Exchange(ref ApprovalStore.PhoneLastSeen, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

        var payload = JsonDocument.Parse("""
            {
              "hookEventName": "PreToolUse",
              "conversationId": "conv-multi",
              "cwd": "/work/phonebox",
              "toolCall": {
                "name": "ask_question",
                "args": {
                  "questions": [
                    {"question": "Which agents?", "options": ["Antigravity", "Claude Code"], "is_multi_select": true},
                    {"question": "Timeout?", "options": ["30s", "90s"], "is_multi_select": false}
                  ]
                }
              }
            }
            """).RootElement.Clone();

        var pending = AntigravityHook.HandleAsync(payload, cfg, approvals, sessions, CancellationToken.None);
        var q1 = Assert.Single(approvals.Snapshot());
        Assert.Equal("Question 1/2", q1.Tool);
        Assert.True(q1.MultiSelect);
        Assert.True(approvals.Decide(q1.Id, "answer", "Antigravity, Claude Code"));

        // Wait briefly for Q2 to appear
        Approval? q2 = null;
        for (var i = 0; i < 40 && q2 is null; i++)
        {
            q2 = approvals.Snapshot().FirstOrDefault(x => x.Id != q1.Id);
            if (q2 is null) await Task.Delay(10);
        }
        Assert.NotNull(q2);
        Assert.Equal("Question 2/2", q2!.Tool);
        Assert.False(q2.MultiSelect);
        Assert.True(approvals.Decide(q2.Id, "answer", "30s"));

        var reply = JsonSerializer.Serialize(await pending);
        Assert.Contains("Q1 (Which agents?): Antigravity, Claude Code", reply);
        Assert.Contains("Q2 (Timeout?): 30s", reply);
    }

    [Fact]
    public async Task PartialMultiQuestionSkipFailsOpenCleanlyToPc()
    {
        var cfgPath = Path.Combine(_dir, "config-skip.json");
        File.WriteAllText(cfgPath, """{"antigravity":{"phoneApprovals":true,"phoneApprovalMode":"questions","questionTimeoutSec":30}}""");
        var cfg = new ConfigStore(cfgPath);
        using var push = new PushStore(NullLogger<PushStore>.Instance, Path.Combine(_dir, "push-skip.json"));
        var approvals = new ApprovalStore(push, NullLogger<ApprovalStore>.Instance);
        var sessions = new SessionMonitor(NullLogger<SessionMonitor>.Instance);
        Interlocked.Exchange(ref ApprovalStore.PhoneLastSeen, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

        var payload = JsonDocument.Parse("""
            {
              "hookEventName": "PreToolUse",
              "conversationId": "conv-skip",
              "cwd": "/work/phonebox",
              "toolCall": {
                "name": "ask_question",
                "args": {
                  "questions": [
                    {"question": "First?", "options": ["A", "B"], "is_multi_select": false},
                    {"question": "Second?", "options": ["C", "D"], "is_multi_select": false}
                  ]
                }
              }
            }
            """).RootElement.Clone();

        var pending = AntigravityHook.HandleAsync(payload, cfg, approvals, sessions, CancellationToken.None);
        var q1 = Assert.Single(approvals.Snapshot());
        Assert.True(approvals.Decide(q1.Id, "answer", "A"));

        Approval? q2 = null;
        for (var i = 0; i < 40 && q2 is null; i++)
        {
            q2 = approvals.Snapshot().FirstOrDefault(x => x.Id != q1.Id);
            if (q2 is null) await Task.Delay(10);
        }
        Assert.NotNull(q2);
        // User taps "Mở trên IDE" (skip) on Q2 -> entire batch returns null (fail-open cleanly to IDE)
        Assert.True(approvals.Decide(q2!.Id, "skip"));
        Assert.Null(await pending);
    }

    [Fact]
    public async Task MultiQuestionBackNavigationRevisitsPreviousQuestionAndEmitsResolved()
    {
        var cfgPath = Path.Combine(_dir, "config-back.json");
        File.WriteAllText(cfgPath, """{"antigravity":{"phoneApprovals":true,"phoneApprovalMode":"questions","questionTimeoutSec":120}}""");
        var cfg = new ConfigStore(cfgPath);
        using var push = new PushStore(NullLogger<PushStore>.Instance, Path.Combine(_dir, "push-back.json"));
        var approvals = new ApprovalStore(push, NullLogger<ApprovalStore>.Instance);
        var sessions = new SessionMonitor(NullLogger<SessionMonitor>.Instance);
        Interlocked.Exchange(ref ApprovalStore.PhoneLastSeen, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

        var resolvedIds = new List<string>();
        approvals.Resolved += id => resolvedIds.Add(id);

        var payload = JsonDocument.Parse("""
            {
              "hookEventName": "PreToolUse",
              "conversationId": "conv-back",
              "cwd": "/work/phonebox",
              "toolCall": {
                "name": "ask_question",
                "args": {
                  "questions": [
                    {"question": "Pick color?", "options": ["Red", "Blue"], "is_multi_select": false},
                    {"question": "Pick size?", "options": ["S", "L"], "is_multi_select": false}
                  ]
                }
              }
            }
            """).RootElement.Clone();

        var pending = AntigravityHook.HandleAsync(payload, cfg, approvals, sessions, CancellationToken.None);
        var q1 = Assert.Single(approvals.Snapshot());
        Assert.False(q1.CanGoBack);
        Assert.Equal(1, q1.QuestionIndex);
        Assert.Equal(2, q1.QuestionTotal);
        Assert.Null(q1.PreviousAnswer);
        Assert.False(approvals.Decide(q1.Id, "back")); // Cannot go back from Q1

        Assert.True(approvals.Decide(q1.Id, "answer", "Red"));

        Approval? q2 = null;
        for (var i = 0; i < 40 && q2 is null; i++)
        {
            q2 = approvals.Snapshot().FirstOrDefault(x => x.Id != q1.Id);
            if (q2 is null) await Task.Delay(10);
        }
        Assert.NotNull(q2);
        Assert.True(q2!.CanGoBack);
        Assert.Equal(2, q2.QuestionIndex);
        Assert.Equal(2, q2.QuestionTotal);

        // Step back from Q2 to Q1 -> Q1 reappears with PreviousAnswer = "Red"
        Assert.True(approvals.Decide(q2.Id, "back"));
        Approval? q1Again = null;
        for (var i = 0; i < 40 && q1Again is null; i++)
        {
            q1Again = approvals.Snapshot().FirstOrDefault(x => x.Id != q2.Id);
            if (q1Again is null) await Task.Delay(10);
        }
        Assert.NotNull(q1Again);
        Assert.False(q1Again!.CanGoBack);
        Assert.Equal("Red", q1Again.PreviousAnswer);

        // Revise Q1 to "Blue", then answer Q2 with "L"
        Assert.True(approvals.Decide(q1Again.Id, "answer", "Blue"));
        Approval? q2Again = null;
        for (var i = 0; i < 40 && q2Again is null; i++)
        {
            q2Again = approvals.Snapshot().FirstOrDefault(x => x.Id != q1Again.Id);
            if (q2Again is null) await Task.Delay(10);
        }
        Assert.NotNull(q2Again);
        Assert.True(approvals.Decide(q2Again!.Id, "answer", "L"));

        var reply = JsonSerializer.Serialize(await pending);
        Assert.Contains("Q1 (Pick color?): Blue", reply);
        Assert.Contains("Q2 (Pick size?): L", reply);
        Assert.Contains(q1.Id, resolvedIds);
        Assert.Contains(q2.Id, resolvedIds);
        Assert.Contains(q1Again.Id, resolvedIds);
        Assert.Contains(q2Again.Id, resolvedIds);
    }
}
