using System.Text.Json;
using Arbiter.Protocol;
using Arbiter.Routing.Escalation;
using Xunit;

namespace Arbiter.Tests.Routing.Escalation;

public class MalformedToolCallDetectorTests
{
    private const string ReadFileParameters =
        """{"type":"object","properties":{"path":{"type":"string"},"content":{"type":"string"}},"required":["path","content"]}""";

    private static ChatToolCall Call(string? name, string arguments) => new()
    {
        Id = "call_1",
        Type = "function",
        Function = new ChatToolCallFunction { Name = name, Arguments = arguments }
    };

    [Fact]
    public void BadJson_ProducesSignalWithParseDetail()
    {
        var detector = new MalformedToolCallDetector();
        var tools = new List<ChatTool> { Tool("read_file") };

        // Truncated object — unrepairable.
        var signal = detector.Detect(
            new List<ChatToolCall> { Call("read_file", "{\"path\": \"a.txt\"") }, tools);

        Assert.NotNull(signal);
        Assert.Equal(EscalationSignalKind.MalformedToolCall, signal!.Kind);
        Assert.Equal(EscalationSignalTiming.InFlight, signal.Timing);
        Assert.Equal("arguments is not a valid JSON object", signal.Detail);
    }

    [Fact]
    public void UnknownToolName_ProducesSignalWithToolDetail()
    {
        var detector = new MalformedToolCallDetector();
        var tools = new List<ChatTool> { Tool("read_file") };

        var signal = detector.Detect(
            new List<ChatToolCall> { Call("write_file", "{\"path\": \"a.txt\"}") }, tools);

        Assert.NotNull(signal);
        Assert.Equal(EscalationSignalKind.MalformedToolCall, signal!.Kind);
        Assert.Equal(EscalationSignalTiming.InFlight, signal.Timing);
        Assert.Equal("unknown tool 'write_file'", signal.Detail);
    }

    [Fact]
    public void MissingRequiredField_ProducesSignalWithFieldDetail()
    {
        var detector = new MalformedToolCallDetector();
        var tools = new List<ChatTool> { Tool("read_file") };

        // 'path' present, 'content' (required) missing.
        var signal = detector.Detect(
            new List<ChatToolCall> { Call("read_file", "{\"path\": \"a.txt\"}") }, tools);

        Assert.NotNull(signal);
        Assert.Equal(EscalationSignalKind.MalformedToolCall, signal!.Kind);
        Assert.Equal(EscalationSignalTiming.InFlight, signal.Timing);
        Assert.Equal("missing required field 'content' for tool 'read_file'", signal.Detail);
    }

    [Fact]
    public void ValidCall_ProducesNoSignal()
    {
        var detector = new MalformedToolCallDetector();
        var tools = new List<ChatTool> { Tool("read_file") };

        var signal = detector.Detect(
            new List<ChatToolCall>
            {
                Call("read_file", "{\"path\": \"a.txt\", \"content\": \"hello\"}")
            },
            tools);

        Assert.Null(signal);
    }

    [Fact]
    public void TrailingComma_RepairRescuesFixture()
    {
        var detector = new MalformedToolCallDetector();
        var tools = new List<ChatTool> { Tool("read_file") };

        // Invalid JSON (trailing comma) that the bounded repair rescues.
        var signal = detector.Detect(
            new List<ChatToolCall> { Call("read_file", "{\"path\": \"a.txt\", \"content\": \"hi\",}") },
            tools);

        Assert.Null(signal);
    }

    [Fact]
    public void Repair_StripsTrailingCommasAndEscapesRawNewlines()
    {
        Assert.Equal("{\"a\": 1}", MalformedToolCallDetector.Repair("{\"a\": 1,}"));
        Assert.Equal("{\"a\": [1, 2]}", MalformedToolCallDetector.Repair("{\"a\": [1, 2,]}"));

        // A raw newline inside a string is escaped; existing escapes are kept.
        var broken = "{\"text\": \"line1\nline2\\nkeep\",}";
        var repaired = MalformedToolCallDetector.Repair(broken);
        Assert.Equal("{\"text\": \"line1\\nline2\\nkeep\"}", repaired);
        using var doc = JsonDocument.Parse(repaired);
        Assert.Equal("line1\nline2\nkeep", doc.RootElement.GetProperty("text").GetString());
    }

    [Fact]
    public void Repair_KeepsCommaBraceInsideStrings()
    {
        // The ',}' inside the string literal must not be treated as a trailing comma.
        var broken = "{\"pattern\": \"a,}\", \"n\": 1,}";
        var repaired = MalformedToolCallDetector.Repair(broken);
        Assert.Equal("{\"pattern\": \"a,}\", \"n\": 1}", repaired);
    }

    [Fact]
    public void ValidJson_WithEscapedSequences_IsNotCorrupted()
    {
        var detector = new MalformedToolCallDetector();
        var tools = new List<ChatTool> { Tool("echo") };

        // Valid JSON containing \n, \" and \\ escapes — repair must never run on it.
        var signal = detector.Detect(
            new List<ChatToolCall> { Call("echo", "{\"text\": \"a\\nb\\\"c\\\\d\"}") }, tools);

        Assert.Null(signal);
    }

    [Fact]
    public void InvalidJson_WithEscapedSequences_RepairPreservesEscapes()
    {
        var detector = new MalformedToolCallDetector();
        var tools = new List<ChatTool> { Tool("echo") };

        // Same escapes, but the fixture is invalid (trailing comma): repair runs
        // and must preserve the escaped sequences intact.
        var signal = detector.Detect(
            new List<ChatToolCall> { Call("echo", "{\"text\": \"a\\nb\\\"c\\\\d\",}") }, tools);

        Assert.Null(signal);
    }

    [Fact]
    public void NonObjectArguments_ProducesSignal()
    {
        var detector = new MalformedToolCallDetector();
        var tools = new List<ChatTool> { Tool("read_file") };

        var signal = detector.Detect(
            new List<ChatToolCall> { Call("read_file", "[1, 2]") }, tools);

        Assert.NotNull(signal);
        Assert.Equal("arguments is not a valid JSON object", signal!.Detail);
    }

    [Fact]
    public void EmptyArguments_ProducesSignal()
    {
        var detector = new MalformedToolCallDetector();
        var tools = new List<ChatTool> { Tool("read_file") };

        var signal = detector.Detect(
            new List<ChatToolCall> { Call("read_file", string.Empty) }, tools);

        Assert.NotNull(signal);
        Assert.Equal("arguments is not a valid JSON object", signal!.Detail);
    }

    [Fact]
    public void NullToolCalls_ProducesNoSignal()
    {
        var detector = new MalformedToolCallDetector();
        Assert.Null(detector.Detect(null, new List<ChatTool> { Tool("read_file") }));
    }

    [Fact]
    public void MultipleCalls_ReturnsFirstFailure()
    {
        var detector = new MalformedToolCallDetector();
        var tools = new List<ChatTool> { Tool("read_file") };

        var signal = detector.Detect(
            new List<ChatToolCall>
            {
                Call("read_file", "{\"path\": \"a.txt\", \"content\": \"ok\"}"),
                Call("nope", "{}"),
                Call("read_file", "{bad")
            },
            tools);

        Assert.NotNull(signal);
        Assert.Equal("unknown tool 'nope'", signal!.Detail);
    }

    [Fact]
    public void ToolWithoutRequiredList_SkipsFieldCheck()
    {
        var detector = new MalformedToolCallDetector();
        var tool = new ChatTool { Function = new ChatFunction { Name = "ping" } };

        var signal = detector.Detect(
            new List<ChatToolCall> { Call("ping", "{\"anything\": 1}") },
            new List<ChatTool> { tool });

        Assert.Null(signal);
    }

    [Fact]
    public void ToolWithNonArrayRequired_SkipsFieldCheck()
    {
        var detector = new MalformedToolCallDetector();
        var tool = new ChatTool
        {
            Function = new ChatFunction
            {
                Name = "odd",
                Parameters = JsonSerializer.Deserialize<JsonElement>("""{"required": "oops"}""")
            }
        };

        var signal = detector.Detect(
            new List<ChatToolCall> { Call("odd", "{}") },
            new List<ChatTool> { tool });

        Assert.Null(signal);
    }

    [Fact]
    public void RequiredList_WithNonStringItems_ChecksOnlyStrings()
    {
        var detector = new MalformedToolCallDetector();
        var tool = new ChatTool
        {
            Function = new ChatFunction
            {
                Name = "mixed",
                Parameters = JsonSerializer.Deserialize<JsonElement>("""{"required": ["path", 42]}""")
            }
        };

        // 'path' is required and present; the numeric item is ignored.
        var signal = detector.Detect(
            new List<ChatToolCall> { Call("mixed", "{\"path\": \"a.txt\"}") },
            new List<ChatTool> { tool });

        Assert.Null(signal);
    }

    private static ChatTool Tool(string name) => new()
    {
        Function = new ChatFunction
        {
            Name = name,
            Parameters = name == "read_file"
                ? JsonSerializer.Deserialize<JsonElement>(ReadFileParameters)
                : null
        }
    };
}