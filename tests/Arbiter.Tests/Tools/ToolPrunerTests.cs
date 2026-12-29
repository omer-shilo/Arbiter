using System.Text.Json;
using Arbiter.Config;
using Arbiter.Protocol;
using Arbiter.State;
using Arbiter.Tools;
using Microsoft.Extensions.Logging;

namespace Arbiter.Tests.Tools;

public class ToolPrunerTests
{
    private static GatewayOptions AllowDestructiveOptions(int maxToolsPerTurn = 10)
    {
        var options = new GatewayOptions();
        options.Tools.DestructivePolicy = "allow";
        options.Limits.MaxToolsPerTurn = maxToolsPerTurn;
        return options;
    }

    private static MessageContent Text(string value) =>
        MessageContent.FromJson(JsonSerializer.SerializeToElement(value));

    private static ChatMessage User(string text) => new() { Role = "user", Content = Text(text) };

    private static ChatMessage AssistantWithCalls(params string[] names) => new()
    {
        Role = "assistant",
        Content = Text("calling tools"),
        ToolCalls = names.Select((name, index) => new ChatToolCall
        {
            Id = $"call_{index}",
            Type = "function",
            Function = new ChatToolCallFunction { Name = name, Arguments = "{}" }
        }).ToList()
    };

    private static ChatTool Tool(string name, string description) => new()
    {
        Type = "function",
        Function = new ChatFunction
        {
            Name = name,
            Description = description,
            Parameters = JsonDocument.Parse("""{"type":"object","properties":{}}""").RootElement.Clone()
        }
    };

    private static List<ChatTool> Fixture60Tools()
    {
        var tools = new List<ChatTool>();

        // 15 filesystem tools.
        tools.Add(Tool("edit_file", "Edit the contents of an existing file"));
        tools.Add(Tool("write_file", "Write a file to disk"));
        tools.Add(Tool("read_file", "Read a file from disk"));
        tools.Add(Tool("create_file", "Create a new file"));
        tools.Add(Tool("delete_file", "Delete a file from disk"));
        tools.Add(Tool("move_file", "Move a file to another path"));
        tools.Add(Tool("copy_file", "Copy a file to another path"));
        tools.Add(Tool("rename_file", "Rename a file"));
        tools.Add(Tool("file_info", "Show metadata about a file"));
        tools.Add(Tool("patch_file", "Patch a file with a diff"));
        tools.Add(Tool("append_file", "Append text to a file"));
        tools.Add(Tool("apply_patch", "Apply a patch to files"));
        tools.Add(Tool("list_directory", "List a directory"));
        tools.Add(Tool("search_files", "Search files for text"));
        tools.Add(Tool("make_directory", "Create a directory"));

        // 15 git tools.
        for (var i = 0; i < 15; i++)
        {
            tools.Add(Tool($"git_action_{i}", $"Git repository operation {i}: branch, commit, diff, merge, rebase, status"));
        }

        // 15 database tools.
        for (var i = 0; i < 15; i++)
        {
            tools.Add(Tool($"db_query_{i}", $"Query a postgres database with SQL statement {i}"));
        }

        // 15 docs tools.
        for (var i = 0; i < 15; i++)
        {
            tools.Add(Tool($"docs_search_{i}", $"Search documentation pages and markdown guides {i}"));
        }

        return tools;
    }

    [Fact]
    public void Selection_From60Tools_ChoosesAtMost10AndRelevantFileEditingTools()
    {
        var tools = Fixture60Tools();
        Assert.Equal(60, tools.Count);
        var messages = new List<ChatMessage>
        {
            User("Please edit a file: src/Arbiter/Program.cs. Write the file and patch the file to fix syntax.")
        };
        var pruner = new ToolPruner(AllowDestructiveOptions());
        var state = new SessionState();

        var result = pruner.Prune(tools, messages, state);

        Assert.True(result.Selected.Count <= 10, $"selected {result.Selected.Count}");
        var selectedNames = result.Selected.Select(t => t.Function.Name).ToList();
        Assert.Contains("edit_file", selectedNames);
        Assert.Contains("write_file", selectedNames);
        Assert.Contains("patch_file", selectedNames);
        Assert.DoesNotContain(selectedNames, name => name.StartsWith("git_", StringComparison.Ordinal));
        Assert.DoesNotContain(selectedNames, name => name.StartsWith("db_", StringComparison.Ordinal));
        Assert.DoesNotContain(selectedNames, name => name.StartsWith("docs_", StringComparison.Ordinal));
        Assert.Contains("git_action_0", result.Dropped);
        Assert.Contains("db_query_0", result.Dropped);
        Assert.Empty(result.BlockedDestructive);
    }

    [Fact]
    public void Continuity_LowScoringToolUsedInPreviousAssistantTurnSurvivesCap()
    {
        var tools = new List<ChatTool>
        {
            Tool("edit_file", "Edit a file"),
            Tool("rare_tool", "Obscure operation")
        };
        var messages = new List<ChatMessage>
        {
            AssistantWithCalls("rare_tool"),
            User("edit the file and continue")
        };
        var pruner = new ToolPruner(AllowDestructiveOptions(maxToolsPerTurn: 1));
        var state = new SessionState();

        var result = pruner.Prune(tools, messages, state);

        Assert.Single(result.Selected);
        Assert.Equal("rare_tool", result.Selected[0].Function.Name);
    }

    [Fact]
    public void DestructivePolicy_BlockRemovesExecuteAndBashFromSelected()
    {
        var options = new GatewayOptions();
        options.Tools.DestructivePolicy = "block";
        var tools = new List<ChatTool>
        {
            Tool("execute", "Execute a shell command"),
            Tool("bash", "Run a bash command"),
            Tool("read_file", "Read a file")
        };
        var messages = new List<ChatMessage> { User("execute bash read_file") };
        var pruner = new ToolPruner(options);

        var result = pruner.Prune(tools, messages, new SessionState());

        Assert.Equal(new[] { "read_file" }, result.Selected.Select(t => t.Function.Name));
        Assert.Contains("execute", result.BlockedDestructive);
        Assert.Contains("bash", result.BlockedDestructive);
        Assert.DoesNotContain("execute", result.Selected.Select(t => t.Function.Name));
        Assert.DoesNotContain("bash", result.Selected.Select(t => t.Function.Name));
        Assert.DoesNotContain("execute", result.Dropped);
        Assert.DoesNotContain("bash", result.Dropped);
    }

    [Fact]
    public void DestructivePolicy_AllowKeepsExecuteAndBash()
    {
        var options = new GatewayOptions();
        options.Tools.DestructivePolicy = "allow";
        var tools = new List<ChatTool>
        {
            Tool("execute", "Execute a shell command"),
            Tool("bash", "Run a bash command"),
            Tool("read_file", "Read a file")
        };
        var messages = new List<ChatMessage> { User("execute bash read_file") };
        var pruner = new ToolPruner(options);

        var result = pruner.Prune(tools, messages, new SessionState());

        var names = result.Selected.Select(t => t.Function.Name).ToList();
        Assert.Contains("execute", names);
        Assert.Contains("bash", names);
        Assert.Contains("read_file", names);
        Assert.Empty(result.BlockedDestructive);
    }

    [Fact]
    public void CloudPinning_FirstLatchedCallPinsSelection_SecondDifferentContextReturnsSameSet()
    {
        var tools = Fixture60Tools();
        var pruner = new ToolPruner(AllowDestructiveOptions());
        var state = new SessionState { CloudLatched = true };
        Assert.Empty(state.PinnedToolNames);

        var first = pruner.Prune(
            tools,
            new List<ChatMessage> { User("edit the file src/Arbiter/Program.cs and patch the file") },
            state);

        var pinned = state.PinnedToolNames.ToList();
        Assert.NotEmpty(pinned);
        Assert.Equal(first.Selected.Select(t => t.Function.Name), pinned);

        var second = pruner.Prune(
            tools,
            new List<ChatMessage> { User("query the postgres database with a SQL query") },
            state);

        Assert.Equal(pinned, second.Selected.Select(t => t.Function.Name));
        Assert.DoesNotContain("db_query_0", second.Selected.Select(t => t.Function.Name));
        Assert.Equal(pinned, state.PinnedToolNames);
    }

    [Fact]
    public void CloudPinning_PreviousTurnToolMissingFromPinIsAppendedExactlyOnce()
    {
        var tools = new List<ChatTool>
        {
            Tool("read_file", "Read a file"),
            Tool("list_directory", "List a directory"),
            Tool("git_status", "Show git status"),
            Tool("git_diff", "Show git diff")
        };
        var messages = new List<ChatMessage>
        {
            AssistantWithCalls("git_status"),
            User("continue")
        };
        var state = new SessionState
        {
            CloudLatched = true,
            PinnedToolNames = new List<string> { "read_file", "list_directory" }
        };
        var logger = new RecordingLogger<ToolPruner>();
        var pruner = new ToolPruner(AllowDestructiveOptions(), logger);

        var first = pruner.Prune(tools, messages, state);

        Assert.Equal(
            new[] { "read_file", "list_directory", "git_status" },
            first.Selected.Select(t => t.Function.Name));
        Assert.Equal(1, first.Selected.Count(t => t.Function.Name == "git_status"));
        Assert.Contains(logger.Entries, entry => entry.Contains("cache", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(new[] { "read_file", "list_directory" }, state.PinnedToolNames);

        var second = pruner.Prune(tools, messages, state);
        Assert.Equal(1, second.Selected.Count(t => t.Function.Name == "git_status"));
    }

    [Fact]
    public void CloudPinning_LatchedSessionOnlyReturnsIntersectionWithCurrentlyAvailableTools()
    {
        var tools = new List<ChatTool>
        {
            Tool("read_file", "Read a file"),
            Tool("db_query_0", "Query a postgres database")
        };
        var state = new SessionState
        {
            CloudLatched = true,
            PinnedToolNames = new List<string> { "read_file", "removed_tool" }
        };
        var pruner = new ToolPruner(AllowDestructiveOptions());

        var result = pruner.Prune(tools, new List<ChatMessage> { User("query postgres database") }, state);

        Assert.Equal(new[] { "read_file" }, result.Selected.Select(t => t.Function.Name));
        Assert.Contains("db_query_0", result.Dropped);
    }

    [Fact]
    public void NonLatchedSession_PrunesFreelyEachTurn_AndDoesNotPin()
    {
        var tools = Fixture60Tools();
        var pruner = new ToolPruner(AllowDestructiveOptions());
        var state = new SessionState { CloudLatched = false };

        var first = pruner.Prune(
            tools,
            new List<ChatMessage> { User("edit the file src/Arbiter/Program.cs and patch the file") },
            state);
        var firstNames = first.Selected.Select(t => t.Function.Name).ToList();
        Assert.Contains("edit_file", firstNames);

        var second = pruner.Prune(
            tools,
            new List<ChatMessage> { User("query the postgres database with SQL") },
            state);
        var secondNames = second.Selected.Select(t => t.Function.Name).ToList();

        Assert.Contains(secondNames, name => name.StartsWith("db_query_", StringComparison.Ordinal));
        Assert.DoesNotContain("edit_file", secondNames);
        Assert.Empty(state.PinnedToolNames);
    }

    [Fact]
    public void EmptyOrNullTools_PassesThrough()
    {
        var pruner = new ToolPruner(AllowDestructiveOptions());
        var messages = new List<ChatMessage> { User("edit file") };

        var nullResult = pruner.Prune(null, messages, new SessionState());
        var emptyResult = pruner.Prune(new List<ChatTool>(), messages, new SessionState());

        Assert.Empty(nullResult.Selected);
        Assert.Empty(nullResult.Dropped);
        Assert.Empty(nullResult.BlockedDestructive);
        Assert.Empty(emptyResult.Selected);
        Assert.Empty(emptyResult.Dropped);
        Assert.Empty(emptyResult.BlockedDestructive);
    }

    [Fact]
    public void Determinism_RepeatedPruneOnIdenticalInputReturnsIdenticalOutput()
    {
        var tools = Fixture60Tools();
        var messages = new List<ChatMessage>
        {
            User("edit a file src/Arbiter/Program.cs and patch the file"),
            AssistantWithCalls("read_file", "edit_file")
        };
        var pruner = new ToolPruner(AllowDestructiveOptions());
        var state = new SessionState();

        var first = pruner.Prune(tools, messages, state);
        var second = pruner.Prune(tools, messages, state);

        Assert.Equal(first.Selected.Select(t => t.Function.Name), second.Selected.Select(t => t.Function.Name));
        Assert.Equal(first.Dropped, second.Dropped);
        Assert.Equal(first.BlockedDestructive, second.BlockedDestructive);
    }

    [Fact]
    public void Determinism_DoesNotDependOnInputDictionaryOrdering()
    {
        var pruner = new ToolPruner(AllowDestructiveOptions(maxToolsPerTurn: 1));
        var messages = new List<ChatMessage> { User("query the postgres database") };
        var forward = new List<ChatTool>
        {
            Tool("docs_search", "Search documentation"),
            Tool("db_query", "Query a postgres database"),
            Tool("git_status", "Show git status")
        };
        var reversed = Enumerable.Reverse(forward).ToList();

        var resultForward = pruner.Prune(forward, messages, new SessionState());
        var resultReversed = pruner.Prune(reversed, messages, new SessionState());

        Assert.Equal("db_query", resultForward.Selected[0].Function.Name);
        Assert.Equal("db_query", resultReversed.Selected[0].Function.Name);
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<string> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Entries.Add(formatter(state, exception));
        }
    }
}
