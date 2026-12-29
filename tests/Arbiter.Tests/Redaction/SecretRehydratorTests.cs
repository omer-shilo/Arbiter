using Arbiter.Redaction;

namespace Arbiter.Tests.Redaction;

public class SecretRehydratorTests
{
    private const string AnthropicKey = "sk-ant-api03-AbCdEfGhIjKlMnOpQrStUvWxYz0123456789";
    private const string AwsKey = "AKIAIOSFODNN7EXAMPLE";

    [Fact]
    public void RoundTrip_RedactThenRehydrate_RestoresMultiSecretText()
    {
        var original = $"Use {AnthropicKey} and {AwsKey}, then {AnthropicKey} again.";
        var scanner = new SecretScanner();

        var redaction = scanner.Redact(original);
        Assert.NotEqual(original, redaction.Redacted);
        Assert.DoesNotContain(AnthropicKey, redaction.Redacted);
        Assert.DoesNotContain(AwsKey, redaction.Redacted);

        var rehydrated = SecretRehydrator.Rehydrate(redaction.Redacted, redaction);

        Assert.Equal(original, rehydrated);
    }

    [Fact]
    public void Rehydrate_UnknownPlaceholder_PassedThroughUnchanged()
    {
        var redaction = new SecretScanner().Redact($"secret {AwsKey}");
        var text = $"{redaction.Redacted} and literal __SECRET_99__ and __SECRET_???__";

        var rehydrated = SecretRehydrator.Rehydrate(text, redaction);

        Assert.Equal($"secret {AwsKey} and literal __SECRET_99__ and __SECRET_???__", rehydrated);
    }

    [Fact]
    public void Rehydrate_EmptyMap_ReturnsTextUnchanged()
    {
        var redaction = new RedactionResult(string.Empty, new Dictionary<string, string>());
        const string text = "nothing __SECRET_01__ to map";

        Assert.Equal(text, SecretRehydrator.Rehydrate(text, redaction));
    }

    [Fact]
    public void Streaming_SplitPlaceholderAcrossChunks_IsFullyRehydrated()
    {
        var redaction = new SecretScanner().Redact($"key={AwsKey} tail");
        var stream = new StreamRehydrator(redaction);
        var chunks = new[] { "key=__SEC", "RET_01__", " tail" };

        var output = string.Concat(chunks.Select(stream.Append)) + stream.Flush();

        Assert.Equal($"key={AwsKey} tail", output);
        Assert.DoesNotContain("__SECRET_01__", output);
    }

    [Fact]
    public void Streaming_PlaceholderSplitAtEveryPossibleBoundary_Rehydrates()
    {
        var redaction = new SecretScanner().Redact($"prefix {AnthropicKey} suffix {AwsKey} end");
        var expected = $"prefix {AnthropicKey} suffix {AwsKey} end";

        for (var split = 1; split < redaction.Redacted.Length; split++)
        {
            var stream = new StreamRehydrator(redaction);
            var chunks = new[]
            {
                redaction.Redacted[..split],
                redaction.Redacted[split..]
            };

            var output = string.Concat(chunks.Select(stream.Append)) + stream.Flush();
            Assert.Equal(expected, output);
        }
    }

    [Fact]
    public void Streaming_CharacterByCharacter_RehydratesWithoutDroppingCharacters()
    {
        var redaction = new SecretScanner().Redact($"x {AwsKey} y {AnthropicKey} z");
        var stream = new StreamRehydrator(redaction);

        var output = string.Concat(redaction.Redacted.Select(c => stream.Append(c.ToString()))) + stream.Flush();

        Assert.Equal($"x {AwsKey} y {AnthropicKey} z", output);
    }

    [Fact]
    public void Streaming_EofFlush_EmitsTrailingPartialPlaceholderVerbatim()
    {
        var redaction = new SecretScanner().Redact($"secret {AwsKey}");
        var stream = new StreamRehydrator(redaction);

        var first = stream.Append("prefix __SECRET_");
        var flushed = stream.Flush();

        Assert.Equal("prefix __SECRET_", first + flushed);
        Assert.Equal(string.Empty, stream.Flush());
    }

    [Fact]
    public void Streaming_CarryOverIsAtLeast24Bytes()
    {
        Assert.True(StreamRehydrator.DefaultCarryOverBytes >= 24);

        var redaction = new SecretScanner().Redact("secret __SECRET_01__");
        Assert.Throws<ArgumentOutOfRangeException>(() => new StreamRehydrator(redaction, 23));
    }

    [Fact]
    public void Streaming_UnknownPlaceholder_SplitsButCharactersArePreserved()
    {
        var redaction = new SecretScanner().Redact($"known {AwsKey}");
        var stream = new StreamRehydrator(redaction);
        // The unknown placeholder is long enough that it spans the carry-over boundary.
        var text = "unknown __SECRET_99__ " + new string('x', 100) + " end";

        var output = string.Concat(
            text.Chunk(7).Select(chunk => stream.Append(new string(chunk)))) + stream.Flush();

        Assert.Equal(text, output);
    }
}
