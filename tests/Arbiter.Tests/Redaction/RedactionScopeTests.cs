using System.Collections.Concurrent;
using Arbiter.Redaction;

namespace Arbiter.Tests.Redaction;

public class RedactionScopeTests
{
    private const string AwsKey = "AKIAIOSFODNN7EXAMPLE";
    private const string AnthropicKey = "sk-ant-api03-AbCdEfGhIjKlMnOpQrStUvWxYz0123456789";

    [Fact]
    public void LaterTurn_RehydratesSecretsFromEarlierTurns()
    {
        var scope = new RedactionScope();
        var scanner = new SecretScanner();

        var turn1 = scope.Add("session-1", scanner.Redact($"first {AwsKey}"));
        var turn2 = scope.Add("session-1", scanner.Redact($"second {AnthropicKey}"));

        Assert.Equal("first __SECRET_01__", turn1.Redacted);
        Assert.Equal("second __SECRET_02__", turn2.Redacted);
        Assert.Equal(AwsKey, turn1.Placeholders["__SECRET_01__"]);
        Assert.Equal(AnthropicKey, turn2.Placeholders["__SECRET_02__"]);

        Assert.Equal(
            $"first {AwsKey} and second {AnthropicKey}",
            scope.Rehydrate("session-1", "first __SECRET_01__ and second __SECRET_02__"));
    }

    [Fact]
    public void SameSecretAcrossTurns_ReusesPlaceholder()
    {
        var scope = new RedactionScope();
        var scanner = new SecretScanner();

        scope.Add("s", scanner.Redact($"a {AwsKey}"));
        var second = scope.Add("s", scanner.Redact($"b {AwsKey}"));

        Assert.Equal("b __SECRET_01__", second.Redacted);
        Assert.Single(second.Placeholders);
        Assert.Equal(AwsKey, second.Placeholders["__SECRET_01__"]);
    }

    [Fact]
    public void PlaceholderCollisionAcrossTurns_IsRenumberedWithoutBreakingEarlierTurn()
    {
        var scope = new RedactionScope();
        var scanner = new SecretScanner();

        var turn1 = scope.Add("s", scanner.Redact(AwsKey));
        var turn2 = scope.Add("s", scanner.Redact(AnthropicKey));

        Assert.Equal("__SECRET_01__", turn1.Redacted);
        // Scanner numbered the new secret 01 locally; scope moves it to 02.
        Assert.Equal("__SECRET_02__", turn2.Redacted);
        Assert.Equal(AnthropicKey, turn2.Placeholders["__SECRET_02__"]);

        Assert.Equal(AwsKey, scope.Rehydrate("s", "__SECRET_01__"));
        Assert.Equal(AnthropicKey, scope.Rehydrate("s", "__SECRET_02__"));
        Assert.Equal($"1={AwsKey},2={AnthropicKey}", scope.Rehydrate("s", "1=__SECRET_01__,2=__SECRET_02__"));
    }

    [Fact]
    public void SessionsAreIsolated()
    {
        var scope = new RedactionScope();
        var scanner = new SecretScanner();

        scope.Add("a", scanner.Redact(AwsKey));
        scope.Add("b", scanner.Redact(AnthropicKey));

        Assert.Equal(AwsKey, scope.Rehydrate("a", "__SECRET_01__"));
        Assert.Equal(AnthropicKey, scope.Rehydrate("b", "__SECRET_01__"));
        Assert.Empty(scope.GetPlaceholders("unknown"));
        Assert.Equal("__SECRET_01__", scope.Rehydrate("unknown", "__SECRET_01__"));
    }

    [Fact]
    public void CreateStreamRehydrator_UsesAccumulatedSecretsFromAllTurns()
    {
        var scope = new RedactionScope();
        var scanner = new SecretScanner();
        scope.Add("s", scanner.Redact(AwsKey));
        scope.Add("s", scanner.Redact($"x {AnthropicKey}"));

        var stream = scope.CreateStreamRehydrator("s");
        var output =
            stream.Append("one __SEC") +
            stream.Append("RET_01__ two __SECRET_") +
            stream.Append("02__ end") +
            stream.Flush();

        Assert.Equal($"one {AwsKey} two {AnthropicKey} end", output);
    }

    [Fact]
    public void ConcurrentAdds_DoNotLoseSecrets()
    {
        var scope = new RedactionScope();
        var secretFor = Enumerable.Range(0, 20)
            .Select(i => $"AKIA{i:D12}" + new string((char)('A' + i), 4))
            .ToArray();

        Parallel.ForEach(secretFor, secret =>
        {
            var scanner = new SecretScanner();
            scope.Add("shared", scanner.Redact(secret));
        });

        var placeholders = scope.GetPlaceholders("shared");
        Assert.Equal(secretFor.Length, placeholders.Count);
        foreach (var secret in secretFor)
        {
            Assert.Contains(placeholders.Values, value => value == secret);
        }
    }
}
