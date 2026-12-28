using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Arbiter.Protocol;

namespace Arbiter.Backends;

public sealed class OpenAiCompatibleBackend(string name, string baseUrl, string? apiKey, HttpClient http) : IChatBackend
{
    private const int ErrorBodyLimit = 4096;

    private static readonly JsonSerializerOptions RequestJsonOptions = new(ProtocolJson.Options)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly string _baseUrl = baseUrl;
    private readonly string? _apiKey = apiKey;
    private readonly HttpClient _http = http;

    public OpenAiCompatibleBackend(string name, string baseUrl, HttpClient http)
        : this(name, baseUrl, null, http)
    {
    }

    public string Name { get; } = name;

    /// <summary>
    /// Resolves the chat-completions URL for a configured base URL. Base URLs with a trailing
    /// "/v1" get "/chat/completions" appended; root URLs get "/v1/chat/completions".
    /// </summary>
    public static string ResolveChatCompletionsPath(string baseUrl)
    {
        var trimmed = baseUrl.TrimEnd('/');
        return trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
            ? trimmed + "/chat/completions"
            : trimmed + "/v1/chat/completions";
    }

    public async Task<ChatCompletion> CompleteAsync(
        ChatCompletionRequest request, string model, CancellationToken ct)
    {
        using var httpRequest = BuildHttpRequest(request, model, stream: false, injectUsage: false);

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(httpRequest, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            throw new BackendException(Name, 502, Truncate($"Transport error: {ex.Message}"), ex);
        }
        catch (OperationCanceledException ex)
        {
            throw new BackendException(Name, 504, Truncate($"Request timed out: {ex.Message}"), ex);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var preview = await ReadBoundedBodyAsync(response.Content, ErrorBodyLimit, ct);
                throw new BackendException(Name, (int)response.StatusCode, preview);
            }

            var body = await response.Content.ReadAsStringAsync(ct);
            try
            {
                var completion = JsonSerializer.Deserialize<ChatCompletion>(body, ProtocolJson.Options);
                if (completion is null)
                {
                    throw new BackendException(Name, 502, "Upstream returned an empty completion body.");
                }

                return completion;
            }
            catch (JsonException ex)
            {
                throw new BackendException(Name, 502, Truncate(body), ex);
            }
        }
    }

    public async IAsyncEnumerable<ChatCompletionChunk> StreamAsync(
        ChatCompletionRequest request,
        string model,
        [EnumeratorCancellation] CancellationToken ct)
    {
        using var httpRequest = BuildHttpRequest(request, model, stream: true, injectUsage: true);

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(httpRequest, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            throw new BackendException(Name, 502, Truncate($"Transport error: {ex.Message}"), ex);
        }
        catch (OperationCanceledException ex)
        {
            throw new BackendException(Name, 504, Truncate($"Request timed out: {ex.Message}"), ex);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var preview = await ReadBoundedBodyAsync(response.Content, ErrorBodyLimit, ct);
                throw new BackendException(Name, (int)response.StatusCode, preview);
            }

            Stream stream;
            try
            {
                stream = await response.Content.ReadAsStreamAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException)
            {
                throw new BackendException(Name, 502, Truncate($"Stream error: {ex.Message}"), ex);
            }

            await using (stream)
            {
                using var reader = new StreamReader(stream, Encoding.UTF8);

                while (true)
                {
                    string? line;
                    try
                    {
                        line = await reader.ReadLineAsync(ct);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException)
                    {
                        throw new BackendException(Name, 502, Truncate($"Stream disconnected: {ex.Message}"), ex);
                    }

                    if (line is null)
                    {
                        yield break;
                    }

                    if (!line.StartsWith("data:", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    var payload = line["data:".Length..].Trim();
                    if (payload.Length == 0)
                    {
                        continue;
                    }

                    if (payload == "[DONE]")
                    {
                        yield break;
                    }

                    ChatCompletionChunk? chunk;
                    try
                    {
                        chunk = JsonSerializer.Deserialize<ChatCompletionChunk>(payload, ProtocolJson.Options);
                    }
                    catch (JsonException ex)
                    {
                        throw new BackendException(Name, 502, Truncate(payload), ex);
                    }

                    if (chunk is not null)
                    {
                        yield return chunk;
                    }
                }
            }
        }
    }

    private HttpRequestMessage BuildHttpRequest(
        ChatCompletionRequest request, string model, bool stream, bool injectUsage)
    {
        if (string.IsNullOrWhiteSpace(_baseUrl))
        {
            throw new BackendNotConfiguredException(
                Name, $"Backend '{Name}' is not configured: base URL is empty.");
        }

        var upstream = CreateUpstreamRequest(request, model, stream, injectUsage);
        var json = JsonSerializer.Serialize(upstream, RequestJsonOptions);

        var content = new StringContent(json, Encoding.UTF8);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

        var message = new HttpRequestMessage(HttpMethod.Post, ResolveChatCompletionsPath(_baseUrl))
        {
            Content = content
        };

        if (!string.IsNullOrWhiteSpace(_apiKey))
        {
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
        }

        return message;
    }

    private static ChatCompletionRequest CreateUpstreamRequest(
        ChatCompletionRequest request, string model, bool stream, bool injectUsage)
    {
        var extra = new Dictionary<string, JsonElement>(
            request.Extra ?? new Dictionary<string, JsonElement>());

        // Typed properties are authoritative; strip any conflicting extension-data keys.
        extra.Remove("stream");
        extra.Remove("stream_options");

        StreamOptions? streamOptions;
        if (stream)
        {
            if (request.StreamOptions is not null)
            {
                // Preserve a client-supplied stream_options as-is.
                streamOptions = request.StreamOptions;
            }
            else if (injectUsage)
            {
                streamOptions = new StreamOptions { IncludeUsage = true };
            }
            else
            {
                streamOptions = null;
            }
        }
        else
        {
            streamOptions = request.StreamOptions;
        }

        return new ChatCompletionRequest
        {
            Model = string.IsNullOrWhiteSpace(model) ? request.Model : model,
            Messages = request.Messages,
            Tools = request.Tools,
            ToolChoice = request.ToolChoice,
            Stream = stream,
            StreamOptions = streamOptions,
            MaxTokens = request.MaxTokens,
            Temperature = request.Temperature,
            User = request.User,
            Extra = extra
        };
    }

    private static async Task<string> ReadBoundedBodyAsync(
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

    private static string Truncate(string text) =>
        text.Length <= ErrorBodyLimit ? text : text[..ErrorBodyLimit];
}
