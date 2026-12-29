using System.Text.Json;
using Arbiter.Protocol;
using Arbiter.Routing;
using Arbiter.Routing.Escalation;
using Arbiter.State;

namespace Arbiter.Tests.Routing.Escalation;

public class HandoffCompactorTests
{
    private readonly HandoffCompactor _compactor = new();

    private static ChatMessage Message(string role, string text) => new()
    {
        Role = role,
        Content = MessageContent.FromJson(JsonSerializer.SerializeToElement(text))
    };

    private static ChatMessage ToolCall(string path, string? key = null) => new()
    {
        Role = "assistant",
        ToolCalls =
        [
            new ChatToolCall
            {
                Id = "call_" + path,
                Type = "function",
                Function = new ChatToolCallFunction
                {
                    Name = "edit_file",
                    Arguments = JsonSerializer.Serialize(new Dictionary<string, string>
                    {
                        [key ?? "path"] = path
                    })
                }
            }
        ]
    };

    private static HandoffRequest FailedThreadRequest(
        string? pinnedPlan = null,
        string? latestError = "error CS1002: ; expected")
    {
        var history = new List<ChatMessage>
        {
            Message("system", "You are a precise coding agent."),
            Message("user", "Fix the build in src/App.")
        };

        for (var i = 0; i < 8; i++)
        {
            history.Add(ToolCall($"src/File{i}.cs"));
            history.Add(Message("tool", $"FAIL turn {i}: error CS{i} DROPPED_SENTINEL_{i}"));
        }

        history.Add(Message("user", "still broken @cloud"));

        return new HandoffRequest
        {
            SystemPrompt = "You are a precise coding agent.",
            FirstUserMessage = "Fix the build in src/App.",
            State = new SessionState
            {
                SessionId = "s-1",
                PinnedPlanSummary = pinnedPlan
            },
            Messages = history,
            Escalation = new EscalationSignal
            {
                Kind = EscalationSignalKind.Frustration,
                Detail = "user correction detected",
                Timing = EscalationSignalTiming.PreTurn
            },
            LatestError = latestError
        };
    }

    [Fact]
    public void FailedLocalThread_CompactsToSystemGoalAndHandoff()
    {
        var request = FailedThreadRequest();
        var result = _compactor.Compact(request);

        Assert.Equal(3, result.Messages.Count);
        Assert.Equal("system", result.Messages[0].Role);
        Assert.Equal(request.SystemPrompt, result.Messages[0].Content?.ExtractText());
        Assert.Equal("user", result.Messages[1].Role);
        Assert.Equal(request.FirstUserMessage, result.Messages[1].Content?.ExtractText());
        Assert.Equal("user", result.Messages[2].Role);
        Assert.Equal(result.HandoffBlock, result.Messages[2].Content?.ExtractText());

        Assert.Contains("[Arbiter escalation: Frustration]", result.HandoffBlock);
        Assert.Contains("Files touched: src/File0.cs", result.HandoffBlock);
        Assert.Contains("src/File7.cs", result.HandoffBlock);
        Assert.Contains("Latest failing error: error CS1002: ; expected", result.HandoffBlock);
        Assert.Contains(
            "Request: continue from this point using a cloud frontier model.",
            result.HandoffBlock);
    }

    [Fact]
    public void PinnedPlan_IsIncludedAsUserMessageBeforeHandoff()
    {
        var request = FailedThreadRequest(pinnedPlan: "1. Edit src/App.cs\n2. Run tests");

        var result = _compactor.Compact(request);

        Assert.Equal(4, result.Messages.Count);
        Assert.Equal("user", result.Messages[2].Role);
        Assert.Equal(
            "Pinned plan from planning phase:\n1. Edit src/App.cs\n2. Run tests",
            result.Messages[2].Content?.ExtractText());
        Assert.Equal(result.HandoffBlock, result.Messages[3].Content?.ExtractText());
    }

    [Fact]
    public void Compactor_DoesNotMutateOrLatchSessionState()
    {
        var request = FailedThreadRequest(pinnedPlan: "plan");

        _ = _compactor.Compact(request);

        Assert.False(request.State.CloudLatched);
        Assert.Equal(SessionPhase.Init, request.State.Phase);
        Assert.Null(request.State.EscalationReason);
        Assert.Equal("plan", request.State.PinnedPlanSummary);
    }

    [Fact]
    public void DistinctFiles_AreListedOnceInFirstSeenOrder_CappedAtTwenty()
    {
        var history = new List<ChatMessage>
        {
            ToolCall("src/B.cs", "file_path"),
            ToolCall("src/A.cs", "path"),
            ToolCall("src/B.cs", "file_path")
        };

        for (var i = 0; i < 25; i++)
        {
            history.Add(ToolCall($"src/F{i}.cs"));
        }

        var request = FailedThreadRequest(latestError: "none");
        request.Messages = history;

        var result = _compactor.Compact(request);
        var filesLine = result.HandoffBlock
            .Split('\n')
            .Single(line => line.StartsWith("Files touched: ", StringComparison.Ordinal));
        var files = filesLine["Files touched: ".Length..].Split(", ");

        Assert.Equal(20, files.Length);
        Assert.Equal("src/B.cs", files[0]);
        Assert.Equal("src/A.cs", files[1]);
        Assert.Equal("src/F0.cs", files[2]);
        Assert.Equal("src/F17.cs", files[19]);
        Assert.Equal(files.Length, files.Distinct().Count());
    }

    [Fact]
    public void LongError_IsTruncatedFromHeadToStayWithinTokenBudget()
    {
        const string headMarker = "HEAD_MARKER";
        const string tailMarker = "TAIL_MARKER";
        var longError = headMarker + new string('x', 20_000) + tailMarker;
        var request = FailedThreadRequest(latestError: longError);

        var result = _compactor.Compact(request);

        Assert.True(TokenEstimator.Estimate(result.HandoffBlock) <= HandoffCompactor.MaxHandoffTokens);
        Assert.DoesNotContain(headMarker, result.HandoffBlock);
        Assert.Contains(tailMarker, result.HandoffBlock);
        Assert.Contains("Request: continue from this point using a cloud frontier model.", result.HandoffBlock);
    }

    [Fact]
    public void LongFileList_IsTruncatedFromTailToStayWithinTokenBudget()
    {
        var history = new List<ChatMessage>();
        for (var i = 0; i < 20; i++)
        {
            var longPath = $"src/{new string((char)('a' + i), 450)}/File{i}.cs";
            history.Add(ToolCall(longPath));
        }

        var request = FailedThreadRequest(latestError: null);
        request.Messages = history;

        var result = _compactor.Compact(request);

        Assert.True(TokenEstimator.Estimate(result.HandoffBlock) <= HandoffCompactor.MaxHandoffTokens);
        Assert.Contains("Latest failing error: none captured", result.HandoffBlock);
        Assert.Contains("src/" + new string('a', 450) + "/File0.cs", result.HandoffBlock);
        Assert.DoesNotContain("src/" + new string('t', 450) + "/File19.cs", result.HandoffBlock);
    }

    [Fact]
    public void NullErrorAndNoFiles_UseNoneCapturedFallback()
    {
        var request = FailedThreadRequest(latestError: null);
        request.Messages = [Message("user", "Fix the build")];

        var result = _compactor.Compact(request);

        Assert.Contains("Files touched: none captured", result.HandoffBlock);
        Assert.Contains("Latest failing error: none captured", result.HandoffBlock);
    }

    [Fact]
    public void DroppedTurns_DoNotLeakIntoResult()
    {
        var request = FailedThreadRequest();
        var result = _compactor.Compact(request);

        var resultText = string.Join(
            "\n",
            result.Messages.Select(message => message.Content?.ExtractText() ?? string.Empty));

        for (var i = 0; i < 8; i++)
        {
            Assert.DoesNotContain($"DROPPED_SENTINEL_{i}", resultText);
        }

        Assert.All(result.Messages, message =>
        {
            Assert.NotEqual("tool", message.Role);
            Assert.NotEqual("assistant", message.Role);
        });
    }
}
