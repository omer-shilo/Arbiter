using System.Text.Json;
using Arbiter.Routing.Escalation;
using Xunit;

namespace Arbiter.Tests.Routing.Escalation;

public class CanonicalJsonTests
{
    [Fact]
    public void KeyOrder_DoesNotChangeOutput()
    {
        var first = CanonicalJson.Canonicalize("""{"b": 1, "a": 2}""");
        var second = CanonicalJson.Canonicalize("""{"a": 2, "b": 1}""");

        Assert.Equal(first, second);
        Assert.Equal("""{"a":2,"b":1}""", first);
    }

    [Fact]
    public void Whitespace_DoesNotChangeOutput()
    {
        var compact = CanonicalJson.Canonicalize("""{"a":1,"b":2}""");
        var spaced = CanonicalJson.Canonicalize("""
            { "a" : 1 ,
              "b" : 2 }
            """);

        Assert.Equal(compact, spaced);
        Assert.Equal("""{"a":1,"b":2}""", compact);
    }

    [Fact]
    public void Nested_ObjectsSortedAndArraysKeepOrder()
    {
        var json = """{"z":{"b":1,"a":[3,1,2]},"a":{"q":true,"p":null}}""";
        var canonical = CanonicalJson.Canonicalize(json);

        Assert.Equal("""{"a":{"p":null,"q":true},"z":{"a":[3,1,2],"b":1}}""", canonical);

        // Stable across re-canonicalization.
        Assert.Equal(canonical, CanonicalJson.Canonicalize(canonical));
    }

    [Fact]
    public void Primitives_ArePreserved()
    {
        var canonical = CanonicalJson.Canonicalize(
            """{"num": 1.5, "int": 42, "yes": true, "no": false, "nil": null, "str": "x"}""");

        Assert.Equal("""{"int":42,"nil":null,"no":false,"num":1.5,"str":"x","yes":true}""", canonical);
    }

    [Fact]
    public void StringEscapeStyles_CanonicalizeIdentically()
    {
        var plain = CanonicalJson.Canonicalize("\"A\"");
        var escaped = CanonicalJson.Canonicalize("\"\\u0041\"");

        Assert.Equal(plain, escaped);
        Assert.Equal("\"A\"", plain);
    }

    [Fact]
    public void EmptyContainers_ArePreserved()
    {
        Assert.Equal("""{"a":[],"b":{}}""", CanonicalJson.Canonicalize("""{"b":{},"a":[]}"""));
    }

    [Fact]
    public void InvalidJson_Throws()
    {
        Assert.ThrowsAny<JsonException>(() => CanonicalJson.Canonicalize("{not json"));
    }

    [Fact]
    public void TryCanonicalize_ValidJson_ReturnsTrueWithCanonicalOutput()
    {
        Assert.True(CanonicalJson.TryCanonicalize("""{"b": 1, "a": 2}""", out var canonical));
        Assert.Equal("""{"a":2,"b":1}""", canonical);
    }

    [Fact]
    public void TryCanonicalize_InvalidJson_ReturnsFalseWithNullOutput()
    {
        Assert.False(CanonicalJson.TryCanonicalize("{not json", out var canonical));
        Assert.Null(canonical);
    }
}