namespace Arbiter.Routing;

/// <summary>Shared chars/4 token heuristic (ceil, minimum 1).</summary>
public static class TokenEstimator
{
    public static int Estimate(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 1;
        }

        return Math.Max(1, (int)Math.Ceiling(text.Length / 4.0));
    }
}
