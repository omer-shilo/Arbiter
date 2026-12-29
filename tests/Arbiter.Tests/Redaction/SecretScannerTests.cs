using System.Text.Json;
using System.Text.RegularExpressions;
using Arbiter.Protocol;
using Arbiter.Redaction;

namespace Arbiter.Tests.Redaction;

public class SecretScannerTests
{
    private static string SlackToken() =>
        string.Join("-", "xoxb", "123456789012", "123456789012", "abcdefghijklmnop");

    public static TheoryData<string, string> RegexRuleFixtures => new()
    {
        { "anthropic", "sk-ant-api03-AbCdEfGhIjKlMnOpQrStUvWxYz0123456789" },
        { "openai", "sk-proj-AbCdEfGhIjKlMnOpQrStUvWxYz0123456789" },
        { "aws", "AKIAIOSFODNN7EXAMPLE" },
        { "jwt", "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk" },
        { "sql-connection", "Server=db.internal;Database=app;User Id=sa;Password=SuperSecret123!;" },
        { "data-source-connection", "Data Source=db.internal;User Id=sa;Password=AnotherSecret456!" },
        { "postgres-uri", "postgres://admin:hunter2@db.internal:5432/app" },
        { "postgresql-uri", "postgresql://admin:hunter2@db.internal:5432/app" },
        { "mysql-uri", "mysql://admin:hunter2@db.internal:3306/app" },
        { "mongodb-uri", "mongodb://admin:hunter2@db.internal:27017/app" },
        { "mongodb-srv-uri", "mongodb+srv://admin:hunter2@cluster0.example.net/app" },
        { "github-ghp", "ghp_1234567890abcdefghijklmnopqrstuvwxyz" },
        { "github-pat", "github_pat_1234567890abcdefghijklmnopqrstuvwxyz_ABCDEF" },
        { "slack", SlackToken() }
    };

    [Theory]
    [MemberData(nameof(RegexRuleFixtures))]
    public void RegexRule_RedactsSecret_WithPlaceholderAndMapping(string rule, string secret)
    {
        var scanner = new SecretScanner();

        var result = scanner.Redact($"before {secret} after");

        Assert.DoesNotContain(secret, result.Redacted);
        Assert.Equal("before __SECRET_01__ after", result.Redacted);
        Assert.True(result.Placeholders.TryGetValue("__SECRET_01__", out var original), rule);
        Assert.Equal(secret, original);
        Assert.Single(result.Placeholders);
    }

    [Fact]
    public void MultipleSecrets_GetStableFirstSeenPlaceholders()
    {
        var scanner = new SecretScanner();
        const string aws = "AKIAIOSFODNN7EXAMPLE";
        const string anthropic = "sk-ant-api03-AbCdEfGhIjKlMnOpQrStUvWxYz0123456789";
        var slack = SlackToken();
        var text = $"first {aws} then {anthropic} and {slack} and again {aws}";

        var result = scanner.Redact(text);

        Assert.Equal(
            "first __SECRET_01__ then __SECRET_02__ and __SECRET_03__ and again __SECRET_01__",
            result.Redacted);
        Assert.Equal(aws, result.Placeholders["__SECRET_01__"]);
        Assert.Equal(anthropic, result.Placeholders["__SECRET_02__"]);
        Assert.Equal(slack, result.Placeholders["__SECRET_03__"]);
        Assert.Equal(3, result.Placeholders.Count);
    }

    [Fact]
    public void PlaceholderFormat_IsTwoDigitZeroPadded()
    {
        var scanner = new SecretScanner();
        // Exactly 16 characters after AKIA, unique per key.
        var keys = Enumerable.Range(0, 11)
            .Select(i => $"AKIA{i:D12}" + new string((char)('A' + i), 4))
            .ToArray();
        var text = string.Join(' ', keys);

        var result = scanner.Redact(text);

        Assert.Contains("__SECRET_01__", result.Redacted);
        Assert.Contains("__SECRET_11__", result.Redacted);
        Assert.Equal(11, result.Placeholders.Count);
        foreach (var placeholder in result.Placeholders.Keys)
        {
            Assert.Matches(new Regex(@"^__SECRET_\d{2}__$"), placeholder);
        }
    }

    [Fact]
    public void EntropyPass_RedactsRandomBase64ishToken()
    {
        var scanner = new SecretScanner();
        const string token = "Zx9Qm2Lp7Rt4Vw8Ky3Nb6Hc1Fd5Jg0S+Ab";
        Assert.True(token.Length >= 20);

        var result = scanner.Redact($"token={token} done");

        Assert.DoesNotContain(token, result.Redacted);
        Assert.Contains("__SECRET_01__", result.Redacted);
        Assert.Equal(token, result.Placeholders["__SECRET_01__"]);
    }

    [Fact]
    public void EntropyPass_RedactsLongBase64ishTokenWithoutSymbols()
    {
        var scanner = new SecretScanner();
        const string token = "Zx9Qm2Lp7Rt4Vw8Ky3Nb6Hc1Fd5Jg0SAb";
        Assert.True(token.Length >= 24);
        Assert.DoesNotContain("+", token);
        Assert.DoesNotContain("/", token);
        Assert.DoesNotContain("=", token);

        var result = scanner.Redact($"value {token} end");

        Assert.DoesNotContain(token, result.Redacted);
        Assert.Equal("value __SECRET_01__ end", result.Redacted);
        Assert.Equal(token, result.Placeholders["__SECRET_01__"]);
    }

    [Fact]
    public void EntropyPass_LeavesOrdinaryProseAndIdentifiersAlone()
    {
        var scanner = new SecretScanner();
        const string prose =
            "The quick brown fox jumps over the lazy dog, then writes a small helper function for the parser.";
        const string identifiers =
            "userName databaseConnectionOptions getUserName databaseConnectionOptions2 HttpClientFactoryOptions";

        var proseResult = scanner.Redact(prose);
        var identifierResult = scanner.Redact(identifiers);

        Assert.Equal(prose, proseResult.Redacted);
        Assert.Empty(proseResult.Placeholders);
        Assert.Equal(identifiers, identifierResult.Redacted);
        Assert.Empty(identifierResult.Placeholders);
    }

    [Fact]
    public void EmptyText_ReturnsEmptyWithNoPlaceholders()
    {
        var result = new SecretScanner().Redact(string.Empty);

        Assert.Equal(string.Empty, result.Redacted);
        Assert.Empty(result.Placeholders);
    }

    [Fact]
    public void RedactMessages_RedactsTextParts_LeavesNonTextPartsUntouched_AndDoesNotMutateInput()
    {
        const string secret = "sk-ant-api03-AbCdEfGhIjKlMnOpQrStUvWxYz0123456789";
        var contentJson = JsonDocument.Parse($$$"""
            [
              {"type":"text","text":"here is the key {{{secret}}}"},
              {"type":"image_url","image_url":{"url":"https://example.test/image.png","detail":"high"},"cache_control":{"type":"ephemeral"}}
            ]
            """).RootElement.Clone();
        var message = new ChatMessage
        {
            Role = "user",
            Content = MessageContent.FromJson(contentJson)
        };
        var messages = new List<ChatMessage> { message };
        var originalRaw = message.Content!.Value.Raw.GetRawText();

        var (redactedMessages, redaction) = new SecretScanner().RedactMessages(messages);

        Assert.Single(redactedMessages);
        Assert.NotSame(message, redactedMessages[0]);
        // Original message must remain intact.
        Assert.Equal(originalRaw, message.Content!.Value.Raw.GetRawText());
        Assert.Equal($"here is the key {secret}", message.Content!.Value.ExtractText());

        var redactedContent = redactedMessages[0].Content!.Value.Raw;
        Assert.Equal(JsonValueKind.Array, redactedContent.ValueKind);
        var parts = redactedContent.EnumerateArray().ToArray();
        Assert.Equal(2, parts.Length);

        Assert.Equal("text", parts[0].GetProperty("type").GetString());
        Assert.Equal("here is the key __SECRET_01__", parts[0].GetProperty("text").GetString());

        Assert.Equal(
            contentJson.EnumerateArray().ElementAt(1).GetRawText(),
            parts[1].GetRawText());
        Assert.Equal(JsonValueKind.Object, parts[1].ValueKind);
        Assert.Equal("image_url", parts[1].GetProperty("type").GetString());

        Assert.Equal(secret, redaction.Placeholders["__SECRET_01__"]);
        Assert.DoesNotContain(secret, redactedMessages[0].Content!.Value.Raw.GetRawText());
    }

    [Fact]
    public void RedactMessages_RedactsStringContent()
    {
        const string secret = "AKIAIOSFODNN7EXAMPLE";
        var message = new ChatMessage
        {
            Role = "assistant",
            Content = MessageContent.FromJson(JsonSerializer.SerializeToElement($"key {secret}"))
        };

        var (redacted, redaction) = new SecretScanner().RedactMessages(new List<ChatMessage> { message });

        Assert.Equal("key __SECRET_01__", redacted[0].Content!.Value.ExtractText());
        Assert.Equal(JsonValueKind.String, redacted[0].Content!.Value.Raw.ValueKind);
        Assert.Equal(secret, redaction.Placeholders["__SECRET_01__"]);
        Assert.Equal($"key {secret}", message.Content!.Value.ExtractText());
    }

    [Fact]
    public void RedactMessages_RedactsSecretsInsideToolCallArgumentsJson()
    {
        const string secret = "sk-proj-AbCdEfGhIjKlMnOpQrStUvWxYz0123456789";
        var arguments = JsonSerializer.Serialize(new
        {
            path = "src/appsettings.json",
            apiKey = secret,
            nested = new { token = secret }
        });
        var toolCall = new ChatToolCall
        {
            Id = "call_1",
            Type = "function",
            Function = new ChatToolCallFunction { Name = "write_file", Arguments = arguments }
        };
        var message = new ChatMessage
        {
            Role = "assistant",
            ToolCalls = new List<ChatToolCall> { toolCall }
        };

        var (redacted, redaction) = new SecretScanner().RedactMessages(new List<ChatMessage> { message });

        var redactedArguments = redacted[0].ToolCalls![0].Function.Arguments;
        Assert.DoesNotContain(secret, redactedArguments);
        Assert.Contains("__SECRET_01__", redactedArguments);
        using var doc = JsonDocument.Parse(redactedArguments);
        Assert.Equal("__SECRET_01__", doc.RootElement.GetProperty("apiKey").GetString());
        Assert.Equal("__SECRET_01__", doc.RootElement.GetProperty("nested").GetProperty("token").GetString());
        Assert.Equal("src/appsettings.json", doc.RootElement.GetProperty("path").GetString());

        // Caller's original tool call arguments are untouched.
        Assert.Contains(secret, toolCall.Function.Arguments);
        Assert.Equal(secret, redaction.Placeholders["__SECRET_01__"]);
    }

    [Fact]
    public void RedactMessages_MultipleMessages_ShareFirstSeenOrdering()
    {
        const string aws = "AKIAIOSFODNN7EXAMPLE";
        const string jwt = "eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxIn0.signature123";
        var messages = new List<ChatMessage>
        {
            new() { Role = "user", Content = MessageContent.FromJson(JsonSerializer.SerializeToElement($"a {aws}")) },
            new() { Role = "tool", Content = MessageContent.FromJson(JsonSerializer.SerializeToElement($"b {jwt} c {aws}")) }
        };

        var (redacted, redaction) = new SecretScanner().RedactMessages(messages);

        Assert.Equal("a __SECRET_01__", redacted[0].Content!.Value.ExtractText());
        Assert.Equal("b __SECRET_02__ c __SECRET_01__", redacted[1].Content!.Value.ExtractText());
        Assert.Equal(aws, redaction.Placeholders["__SECRET_01__"]);
        Assert.Equal(jwt, redaction.Placeholders["__SECRET_02__"]);
    }
}
