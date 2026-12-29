using System.Text.Json;
using Arbiter.Protocol;
using Arbiter.Routing;
using Arbiter.Routing.Stage2;
using Arbiter.State;

namespace Arbiter.Tests.Routing.Stage2;

public class StateSummaryBuilderTests
{
    private static MessageContent Text(string value) =>
        MessageContent.FromJson(JsonSerializer.SerializeToElement(value));

    private static ChatTool Tool(string name) => new()
    {
        Type = "function",
        Function = new ChatFunction { Name = name, Description = $"Description for {name}" }
    };

    [Fact]
    public void Build_ProducesCompactSummaryWithCountsAndLanguages()
    {
        var longTail = new string('x', 5000) + " HISTORY_ONLY_MARKER";
        var request = new ChatCompletionRequest
        {
            Model = "gw/auto",
            Messages = new List<ChatMessage>
            {
                new()
                {
                    Role = "system",
                    Content = Text("You are a helpful coding assistant.")
                },
                new()
                {
                    Role = "user",
                    Content = Text(
                        "Please refactor src/Arbiter/Program.cs and src/Arbiter/Config/GatewayOptions.cs. " +
                        longTail)
                },
                new()
                {
                    Role = "assistant",
                    Content = Text("I will inspect the files."),
                    ToolCalls = new List<ChatToolCall>
                    {
                        new()
                        {
                            Id = "call_1",
                            Type = "function",
                            Function = new ChatToolCallFunction
                            {
                                Name = "read_file",
                                Arguments = """{"path":"tests/Arbiter.Tests/Api/ApiSurfaceTests.cs"}"""
                            }
                        },
                        new()
                        {
                            Id = "call_2",
                            Type = "function",
                            Function = new ChatToolCallFunction
                            {
                                Name = "read_file",
                                Arguments = """{"path":"web/app.ts"}"""
                            }
                        }
                    }
                },
                new()
                {
                    Role = "tool",
                    ToolCallId = "call_1",
                    Content = Text("error at scripts/deploy.sh")
                }
            },
            Tools = new List<ChatTool> { Tool("edit_file"), Tool("read_file") }
        };
        var state = new SessionState
        {
            SessionId = "s1",
            Phase = SessionPhase.CloudLedActive,
            TurnCount = 7
        };

        var summary = StateSummaryBuilder.Build(request, state);

        Assert.Equal(800, summary.PromptSnippet.Length);
        Assert.StartsWith("Please refactor src/Arbiter/Program.cs", summary.PromptSnippet);
        Assert.DoesNotContain("HISTORY_ONLY_MARKER", summary.PromptSnippet);
        Assert.DoesNotContain("HISTORY_ONLY_MARKER", summary.ToJson());
        Assert.Equal(5, summary.FileCount);
        Assert.Equal(2, summary.ToolCount);
        Assert.True(summary.TokenCount > 1000);
        Assert.Equal(new[] { "C#", "Shell", "TypeScript" }, summary.Languages);
        Assert.Equal("CloudLedActive", summary.Phase);
        Assert.Equal(7, summary.TurnCount);

        var json = summary.ToJson();
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.Equal(800, root.GetProperty("prompt_snippet").GetString()!.Length);
        Assert.Equal(5, root.GetProperty("file_count").GetInt32());
        Assert.Equal(summary.TokenCount, root.GetProperty("token_count").GetInt32());
        Assert.Equal(2, root.GetProperty("tool_count").GetInt32());
        Assert.Equal(3, root.GetProperty("languages").GetArrayLength());
        Assert.Equal("CloudLedActive", root.GetProperty("phase").GetString());
        Assert.Equal(7, root.GetProperty("turn_count").GetInt32());
        Assert.True(TokenEstimator.Estimate(json) < StateSummaryBuilder.MaxSummaryTokens);
    }

    [Fact]
    public void Build_HandlesEmptyRequestAndState()
    {
        var summary = StateSummaryBuilder.Build(new ChatCompletionRequest(), new SessionState());

        Assert.Equal(string.Empty, summary.PromptSnippet);
        Assert.Equal(0, summary.FileCount);
        Assert.Equal(0, summary.ToolCount);
        Assert.Empty(summary.Languages);
        Assert.Equal("Init", summary.Phase);
        Assert.Equal(0, summary.TurnCount);
        Assert.True(TokenEstimator.Estimate(summary.ToJson()) < 1500);
    }

    [Fact]
    public void Build_UsesOnlyLatestUserMessageForPromptSnippet()
    {
        var request = new ChatCompletionRequest
        {
            Messages = new List<ChatMessage>
            {
                new() { Role = "user", Content = Text("old user goal") },
                new() { Role = "assistant", Content = Text("old assistant reply") },
                new() { Role = "user", Content = Text("latest user goal") }
            }
        };

        var summary = StateSummaryBuilder.Build(request, new SessionState());

        Assert.Equal("latest user goal", summary.PromptSnippet);
    }

    [Fact]
    public void Build_DeduplicatesFilePathsAndMapsExtensions()
    {
        var request = new ChatCompletionRequest
        {
            Messages = new List<ChatMessage>
            {
                new()
                {
                    Role = "user",
                    Content = Text("Look at src/app.py and src/app.py, plus README.md and config.yaml.")
                },
                new()
                {
                    Role = "assistant",
                    ToolCalls = new List<ChatToolCall>
                    {
                        new()
                        {
                            Function = new ChatToolCallFunction
                            {
                                Name = "read_file",
                                Arguments = """{"path":"src/app.py"}"""
                            }
                        }
                    }
                }
            }
        };

        var summary = StateSummaryBuilder.Build(request, new SessionState());

        Assert.Equal(3, summary.FileCount);
        Assert.Equal(new[] { "Markdown", "Python", "YAML" }, summary.Languages);
    }

    [Fact]
    public void Build_HugeConversationStaysUnderTokenCap()
    {
        var messages = new List<ChatMessage>
        {
            new() { Role = "user", Content = Text(new string('a', 200_000)) }
        };
        for (var i = 0; i < 20; i++)
        {
            messages.Add(new ChatMessage
            {
                Role = "assistant",
                Content = Text($"thinking step {i} " + new string('b', 5000))
            });
        }

        var summary = StateSummaryBuilder.Build(
            new ChatCompletionRequest { Messages = messages },
            new SessionState { TurnCount = 99 });

        Assert.True(summary.PromptSnippet.Length <= StateSummaryBuilder.MaxPromptSnippetChars);
        Assert.True(TokenEstimator.Estimate(summary.ToJson()) <= StateSummaryBuilder.MaxSummaryTokens);
        Assert.True(summary.TokenCount > StateSummaryBuilder.MaxSummaryTokens);
    }
}
