using Arbiter.Routing;

namespace Arbiter.Tests.Routing;

public class TokenEstimatorTests
{
    [Theory]
    [InlineData("", 1)]
    [InlineData("a", 1)]
    [InlineData("abcd", 1)]
    [InlineData("abcde", 2)]
    [InlineData("12345678", 2)]
    [InlineData("123456789", 3)]
    public void Estimate_UsesCeilCharsOverFour_MinimumOne(string text, int expected)
    {
        Assert.Equal(expected, TokenEstimator.Estimate(text));
    }
}
