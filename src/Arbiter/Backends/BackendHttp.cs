using System.Text;

namespace Arbiter.Backends;

/// <summary>
/// Shared HTTP plumbing for chat backends: endpoint URL resolution, transport/timeout
/// error translation to <see cref="BackendException"/>, bounded error-body capture, and
/// guarded stream reads.
/// </summary>
internal static class BackendHttp
{
    public const int ErrorBodyLimit = 4096;

    /// <summary>
    /// Resolves an API resource against a base URL that may or may not already end in "/v1".
    /// </summary>
    public static string ResolveApiPath(string baseUrl, string resourcePath)
    {
        var trimmed = (baseUrl ?? string.Empty).TrimEnd('/');
        var resource = resourcePath.TrimStart('/');
        return trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
            ? trimmed + "/" + resource
            : trimmed + "/v1/" + resource;
    }

    public static async Task<HttpResponseMessage> SendAsync(
        HttpClient http, HttpRequestMessage request, string backendName, CancellationToken ct)
    {
        try
        {
            return await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            throw new BackendException(backendName, 502, Truncate($"Transport error: {ex.Message}"), ex);
        }
        catch (OperationCanceledException ex)
        {
            throw new BackendException(backendName, 504, Truncate($"Request timed out: {ex.Message}"), ex);
        }
    }

    public static async Task EnsureSuccessAsync(
        HttpResponseMessage response, string backendName, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var preview = await ReadBoundedBodyAsync(response.Content, ErrorBodyLimit, ct);
        throw new BackendException(backendName, (int)response.StatusCode, preview);
    }

    public static async Task<Stream> OpenResponseStreamAsync(
        HttpResponseMessage response, string backendName, CancellationToken ct)
    {
        try
        {
            return await response.Content.ReadAsStreamAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException)
        {
            throw new BackendException(backendName, 502, Truncate($"Stream error: {ex.Message}"), ex);
        }
    }

    public static async Task<string?> ReadLineAsync(
        StreamReader reader, string backendName, CancellationToken ct)
    {
        try
        {
            return await reader.ReadLineAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException)
        {
            throw new BackendException(backendName, 502, Truncate($"Stream disconnected: {ex.Message}"), ex);
        }
    }

    public static async Task<string> ReadBoundedBodyAsync(
        HttpContent content, int maxChars, CancellationToken ct)
    {
        try
        {
            await using var stream = await content.ReadAsStreamAsync(ct);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var buffer = new char[Math.Min(1024, maxChars)];
            var builder = new StringBuilder();

            while (builder.Length < maxChars)
            {
                var toRead = Math.Min(buffer.Length, maxChars - builder.Length);
                var read = await reader.ReadAsync(buffer.AsMemory(0, toRead), ct);
                if (read == 0)
                {
                    break;
                }

                builder.Append(buffer, 0, read);
            }

            return builder.ToString();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException)
        {
            return string.Empty;
        }
    }

    public static string Truncate(string text) =>
        text.Length <= ErrorBodyLimit ? text : text[..ErrorBodyLimit];
}
