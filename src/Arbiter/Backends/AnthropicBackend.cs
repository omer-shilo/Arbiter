using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Arbiter.Config;
using Arbiter.Protocol;

namespace Arbiter.Backends;

public sealed partial class AnthropicBackend : IChatBackend
{
    private const string AnthropicName = "cloud-anthropic";
    private const string AnthropicVersion = "2023-06-01";
    private const int DefaultMaxTokens = 8192;
    private const int ErrorBodyLimit = 4096;

    private readonly string _name;
    private readonly string _baseUrl;
    private readonly string _apiKey;
    private readonly bool _cachePrompt;
    private readonly HttpClient _http;

    public AnthropicBackend(GatewayCloudAnthropicOptions options, HttpClient http)
        : this(AnthropicName, options.BaseUrl, options.ApiKey, options.CachePrompt, http)
    {
    }

    public AnthropicBackend(string baseUrl, string apiKey, bool cachePrompt, HttpClient http)
        : this(AnthropicName, baseUrl, apiKey, cachePrompt, http)
    {
    }

    public AnthropicBackend(string baseUrl, string apiKey, HttpClient http)
        : this(AnthropicName, baseUrl, apiKey, true, http)
    {
    }

    public AnthropicBackend(
        string name, string baseUrl, string apiKey, bool cachePrompt, HttpClient http)
    {
        _name = name;
        _baseUrl = baseUrl;
        _apiKey = apiKey;
        _cachePrompt = cachePrompt;
        _http = http;
    }

    public string Name => _name;

    /// <summary>
    /// Resolves the Anthropic Messages endpoint for a configured base URL. Base URLs ending in
    /// "/v1" get "/messages" appended; root URLs get "/v1/messages".
    /// </summary>
    public static string ResolveMessagesPath(string baseUrl)
    {
        var trimmed = baseUrl.TrimEnd('/');
        return trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
            ? trimmed + "/messages"
            : trimmed + "/v1/messages";
    }

    public async Task<ChatCompletion> CompleteAsync(
        ChatCompletionRequest request, string model, CancellationToken ct)
    {
        EnsureConfigured();
        using var httpRequest = BuildHttpRequest(request, model, stream: false);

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
            throw new BackendException(_name, 502, Truncate($"Transport error: {ex.Message}"), ex);
        }
        catch (OperationCanceledException ex)
        {
            throw new BackendException(_name, 504, Truncate($"Request timed out: {ex.Message}"), ex);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var preview = await ReadBoundedBodyAsync(response.Content, ErrorBodyLimit, ct);
                throw new BackendException(_name, (int)response.StatusCode, preview);
            }

            var json = await response.Content.ReadAsStringAsync(ct);
            try
            {
                return TranslateResponse(json, string.IsNullOrWhiteSpace(model) ? request.Model : model);
            }
            catch (JsonException ex)
            {
                throw new BackendException(_name, 502, Truncate(json), ex);
            }
        }
    }

    private void EnsureConfigured()
    {
        if (string.IsNullOrWhiteSpace(_apiKey))
        {
            throw new BackendNotConfiguredException(
                _name, $"Backend '{_name}' is not configured: Anthropic API key is missing.");
        }

        if (string.IsNullOrWhiteSpace(_baseUrl))
        {
            throw new BackendNotConfiguredException(
                _name, $"Backend '{_name}' is not configured: Anthropic base URL is empty.");
        }
    }

    private HttpRequestMessage BuildHttpRequest(
        ChatCompletionRequest request, string model, bool stream)
    {
        EnsureConfigured();

        var body = BuildAnthropicBody(request, model, stream);
        var json = body.ToJsonString();

        var content = new StringContent(json, Encoding.UTF8);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

        var message = new HttpRequestMessage(HttpMethod.Post, ResolveMessagesPath(_baseUrl))
        {
            Content = content
        };
        message.Headers.TryAddWithoutValidation("x-api-key", _apiKey);
        message.Headers.TryAddWithoutValidation("anthropic-version", AnthropicVersion);
        return message;
    }

    private JsonObject BuildAnthropicBody(
        ChatCompletionRequest request, string model, bool stream)
    {
        var body = new JsonObject
        {
            ["model"] = string.IsNullOrWhiteSpace(model) ? request.Model : model,
            ["max_tokens"] = request.MaxTokens ?? DefaultMaxTokens,
            ["stream"] = stream
        };

        if (request.Temperature.HasValue)
        {
            body["temperature"] = request.Temperature.Value;
        }

        var systemTexts = new List<string>();
        var messages = new JsonArray();
        JsonObject? pendingToolResultMessage = null;

        foreach (var message in request.Messages ?? [])
        {
            var role = message.Role?.ToLowerInvariant() ?? string.Empty;

            if (role is "system" or "developer")
            {
                pendingToolResultMessage = null;
                var text = message.Content?.ExtractText() ?? string.Empty;
                if (text.Length > 0)
                {
                    systemTexts.Add(text);
                }

                continue;
            }

            if (role == "tool")
            {
                // Anthropic requires all tool_result blocks for a tool-call turn to be in a
                // single user message, so consecutive tool messages are merged here.
                var toolResultBlock = new JsonObject
                {
                    ["type"] = "tool_result",
                    ["tool_use_id"] = message.ToolCallId ?? string.Empty,
                    ["content"] = message.Content?.ExtractText() ?? string.Empty,
                    ["is_error"] = false
                };

                if (pendingToolResultMessage is not null &&
                    pendingToolResultMessage["content"] is JsonArray existingResults)
                {
                    existingResults.Add(toolResultBlock);
                }
                else
                {
                    pendingToolResultMessage = new JsonObject
                    {
                        ["role"] = "user",
                        ["content"] = new JsonArray(toolResultBlock)
                    };
                    messages.Add(pendingToolResultMessage);
                }

                continue;
            }

            pendingToolResultMessage = null;

            switch (role)
            {
                case "user":
                    messages.Add(new JsonObject
                    {
                        ["role"] = "user",
                        ["content"] = TranslateTextOrParts(message.Content)
                    });
                    break;

                case "assistant":
                    messages.Add(new JsonObject
                    {
                        ["role"] = "assistant",
                        ["content"] = TranslateAssistantContent(message)
                    });
                    break;
            }
        }

        var systemText = string.Join("\n\n", systemTexts);
        if (systemText.Length > 0)
        {
            body["system"] = systemText;
        }

        body["messages"] = messages;

        if (request.Tools is { Count: > 0 })
        {
            var tools = new JsonArray();
            foreach (var tool in request.Tools)
            {
                var function = tool.Function;
                var toolObject = new JsonObject
                {
                    ["name"] = function?.Name ?? string.Empty
                };

                if (!string.IsNullOrEmpty(function?.Description))
                {
                    toolObject["description"] = function.Description;
                }

                toolObject["input_schema"] = function?.Parameters is { } parameters
                    ? JsonNode.Parse(parameters.GetRawText()) ?? EmptyObjectSchema()
                    : EmptyObjectSchema();
                tools.Add(toolObject);
            }

            body["tools"] = tools;
        }

        if (request.ToolChoice is not null)
        {
            var translatedChoice = TranslateToolChoice(request.ToolChoice);
            if (translatedChoice is not null)
            {
                body["tool_choice"] = translatedChoice;
            }
        }

        MarkCacheBreakpoints(body);
        return body;
    }

    private static JsonObject EmptyObjectSchema() => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject()
    };

    private static JsonObject? TranslateToolChoice(object? toolChoice)
    {
        if (toolChoice is JsonElement element)
        {
            if (element.ValueKind == JsonValueKind.String)
            {
                return element.GetString() switch
                {
                    "auto" => new JsonObject { ["type"] = "auto" },
                    "required" => new JsonObject { ["type"] = "any" },
                    "none" => null,
                    _ => null
                };
            }

            if (element.ValueKind == JsonValueKind.Object &&
                element.TryGetProperty("type", out var typeElement) &&
                typeElement.GetString() == "function" &&
                element.TryGetProperty("function", out var functionElement) &&
                functionElement.TryGetProperty("name", out var nameElement))
            {
                return new JsonObject
                {
                    ["type"] = "tool",
                    ["name"] = nameElement.GetString() ?? string.Empty
                };
            }
        }

        return null;
    }

    private static JsonNode TranslateTextOrParts(MessageContent? content)
    {
        if (content is null || content.Value.IsNull)
        {
            return JsonValue.Create(string.Empty)!;
        }

        var raw = content.Value.Raw;
        if (raw.ValueKind == JsonValueKind.String)
        {
            return JsonValue.Create(raw.GetString() ?? string.Empty)!;
        }

        if (raw.ValueKind != JsonValueKind.Array)
        {
            return JsonValue.Create(content.Value.ExtractText())!;
        }

        var blocks = new JsonArray();
        foreach (var part in raw.EnumerateArray())
        {
            if (part.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var type = GetString(part, "type");
            if (type == "text")
            {
                blocks.Add(new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = GetString(part, "text") ?? string.Empty
                });
            }
            else if (type == "image_url")
            {
                var imageNode = TranslateImagePart(part);
                if (imageNode is not null)
                {
                    blocks.Add(imageNode);
                }
            }
        }

        if (blocks.Count == 0)
        {
            return JsonValue.Create(content.Value.ExtractText())!;
        }

        return blocks;
    }

    private static JsonObject? TranslateImagePart(JsonElement part)
    {
        if (!part.TryGetProperty("image_url", out var imageUrl))
        {
            return null;
        }

        string? url = null;
        if (imageUrl.ValueKind == JsonValueKind.String)
        {
            url = imageUrl.GetString();
        }
        else if (imageUrl.ValueKind == JsonValueKind.Object)
        {
            url = GetString(imageUrl, "url");
        }

        if (string.IsNullOrEmpty(url))
        {
            return null;
        }

        if (url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            var marker = url.IndexOf(";base64,", StringComparison.OrdinalIgnoreCase);
            if (marker > 5)
            {
                var mediaType = url[5..marker];
                var data = url[(marker + ";base64,".Length)..];
                return new JsonObject
                {
                    ["type"] = "image",
                    ["source"] = new JsonObject
                    {
                        ["type"] = "base64",
                        ["media_type"] = mediaType,
                        ["data"] = data
                    }
                };
            }
        }

        return new JsonObject
        {
            ["type"] = "image",
            ["source"] = new JsonObject
            {
                ["type"] = "url",
                ["url"] = url
            }
        };
    }

    private static JsonNode TranslateAssistantContent(ChatMessage message)
    {
        if (message.ToolCalls is null || message.ToolCalls.Count == 0)
        {
            return TranslateTextOrParts(message.Content);
        }

        var blocks = new JsonArray();
        var text = message.Content?.ExtractText() ?? string.Empty;
        if (text.Length > 0)
        {
            blocks.Add(new JsonObject
            {
                ["type"] = "text",
                ["text"] = text
            });
        }

        foreach (var toolCall in message.ToolCalls)
        {
            blocks.Add(new JsonObject
            {
                ["type"] = "tool_use",
                ["id"] = toolCall.Id ?? string.Empty,
                ["name"] = toolCall.Function?.Name ?? string.Empty,
                ["input"] = ParseToolInput(toolCall.Function?.Arguments)
            });
        }

        return blocks;
    }

    private static JsonNode ParseToolInput(string? arguments)
    {
        var raw = arguments ?? string.Empty;
        try
        {
            var parsed = JsonNode.Parse(raw);
            return parsed ?? JsonValue.Create(raw)!;
        }
        catch (JsonException)
        {
            // Invalid client tool arguments: pass the raw string through and let the provider decide.
            return JsonValue.Create(raw)!;
        }
    }

    /// <summary>
    /// Single place that attaches Anthropic prompt-cache markers: the system block and the last
    /// content block of the last message when prompt caching is enabled.
    /// </summary>
    private void MarkCacheBreakpoints(JsonObject body)
    {
        if (!_cachePrompt)
        {
            return;
        }

        if (body.TryGetPropertyValue("system", out var systemNode) && systemNode is not null)
        {
            if (systemNode is JsonValue systemValue &&
                systemValue.TryGetValue<string>(out var systemText))
            {
                body["system"] = new JsonArray(new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = systemText,
                    ["cache_control"] = CacheControl()
                });
            }
            else if (systemNode is JsonArray systemArray &&
                     systemArray.Count > 0 &&
                     systemArray[^1] is JsonObject lastSystemBlock)
            {
                lastSystemBlock["cache_control"] = CacheControl();
            }
        }

        if (body["messages"] is not JsonArray messages ||
            messages.Count == 0 ||
            messages[^1] is not JsonObject lastMessage)
        {
            return;
        }

        if (!lastMessage.TryGetPropertyValue("content", out var contentNode) || contentNode is null)
        {
            lastMessage["content"] = new JsonArray(new JsonObject
            {
                ["type"] = "text",
                ["text"] = string.Empty,
                ["cache_control"] = CacheControl()
            });
        }
        else if (contentNode is JsonValue contentValue &&
                 contentValue.TryGetValue<string>(out var contentText))
        {
            lastMessage["content"] = new JsonArray(new JsonObject
            {
                ["type"] = "text",
                ["text"] = contentText,
                ["cache_control"] = CacheControl()
            });
        }
        else if (contentNode is JsonArray contentArray &&
                 contentArray.Count > 0 &&
                 contentArray[^1] is JsonObject lastBlock)
        {
            lastBlock["cache_control"] = CacheControl();
        }
    }

    private static JsonObject CacheControl() => new()
    {
        ["type"] = "ephemeral"
    };

    private static ChatCompletion TranslateResponse(string json, string fallbackModel)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        var text = new StringBuilder();
        var hasTextBlock = false;
        var toolCalls = new List<ChatToolCall>();

        if (root.TryGetProperty("content", out var contentArray) &&
            contentArray.ValueKind == JsonValueKind.Array)
        {
            foreach (var block in contentArray.EnumerateArray())
            {
                if (block.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var type = GetString(block, "type");
                if (type == "text")
                {
                    hasTextBlock = true;
                    text.Append(GetString(block, "text") ?? string.Empty);
                }
                else if (type == "tool_use")
                {
                    var arguments = block.TryGetProperty("input", out var input)
                        ? input.GetRawText()
                        : "{}";

                    toolCalls.Add(new ChatToolCall
                    {
                        Id = GetString(block, "id"),
                        Type = "function",
                        Function = new ChatToolCallFunction
                        {
                            Name = GetString(block, "name"),
                            Arguments = arguments
                        }
                    });
                }
            }
        }

        MessageContent? content = null;
        if (hasTextBlock)
        {
            content = MessageContent.FromJson(JsonSerializer.SerializeToElement(text.ToString()));
        }

        Usage? usage = null;
        if (root.TryGetProperty("usage", out var usageElement) &&
            usageElement.ValueKind == JsonValueKind.Object)
        {
            var inputTokens = GetInt(usageElement, "input_tokens");
            var outputTokens = GetInt(usageElement, "output_tokens");
            usage = new Usage
            {
                PromptTokens = inputTokens,
                CompletionTokens = outputTokens,
                TotalTokens = inputTokens + outputTokens
            };

            if (usageElement.TryGetProperty("cache_read_input_tokens", out var cachedElement) &&
                cachedElement.ValueKind == JsonValueKind.Number &&
                cachedElement.TryGetInt32(out var cachedTokens))
            {
                usage.PromptTokensDetails = new PromptTokensDetails
                {
                    CachedTokens = cachedTokens
                };
            }
        }

        var message = new ChatMessage
        {
            Role = "assistant",
            Content = content,
            ToolCalls = toolCalls.Count > 0 ? toolCalls : null
        };

        return new ChatCompletion
        {
            Id = GetString(root, "id") ?? NewCompletionId(),
            Created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            Model = GetString(root, "model") ?? fallbackModel,
            Choices =
            [
                new ChatChoice
                {
                    Index = 0,
                    Message = message,
                    FinishReason = MapStopReason(GetString(root, "stop_reason"))
                }
            ],
            Usage = usage
        };
    }

    private static string NewCompletionId() =>
        "chatcmpl-" + Guid.NewGuid().ToString("N")[..12];

    private static string? MapStopReason(string? stopReason) => stopReason switch
    {
        null => null,
        "end_turn" => "stop",
        "stop_sequence" => "stop",
        "tool_use" => "tool_calls",
        "max_tokens" => "length",
        "refusal" => "content_filter",
        _ => "stop"
    };

    private static string? GetString(JsonElement element, string propertyName)
    {
        return element.ValueKind == JsonValueKind.Object &&
               element.TryGetProperty(propertyName, out var value) &&
               value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static int GetInt(JsonElement element, string propertyName, int defaultValue = 0)
    {
        return element.ValueKind == JsonValueKind.Object &&
               element.TryGetProperty(propertyName, out var value) &&
               value.ValueKind == JsonValueKind.Number &&
               value.TryGetInt32(out var result)
            ? result
            : defaultValue;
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

    public async IAsyncEnumerable<ChatCompletionChunk> StreamAsync(
        ChatCompletionRequest request,
        string model,
        [EnumeratorCancellation] CancellationToken ct)
    {
        EnsureConfigured();
        using var httpRequest = BuildHttpRequest(request, model, stream: true);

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
            throw new BackendException(_name, 502, Truncate($"Transport error: {ex.Message}"), ex);
        }
        catch (OperationCanceledException ex)
        {
            throw new BackendException(_name, 504, Truncate($"Request timed out: {ex.Message}"), ex);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var preview = await ReadBoundedBodyAsync(response.Content, ErrorBodyLimit, ct);
                throw new BackendException(_name, (int)response.StatusCode, preview);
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
                throw new BackendException(_name, 502, Truncate($"Stream error: {ex.Message}"), ex);
            }

            await using (stream)
            {
                using var reader = new StreamReader(stream, Encoding.UTF8);
                var state = new AnthropicStreamState(
                    string.IsNullOrWhiteSpace(model) ? request.Model : model,
                    DateTimeOffset.UtcNow.ToUnixTimeSeconds());

                string? eventName = null;
                var data = new StringBuilder();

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
                        throw new BackendException(
                            _name, 502, Truncate($"Stream disconnected: {ex.Message}"), ex);
                    }

                    if (line is null)
                    {
                        if (data.Length > 0)
                        {
                            var pending = data.ToString();
                            data.Clear();
                            var chunks = state.Process(eventName, pending, _name);
                            foreach (var chunk in chunks)
                            {
                                yield return chunk;
                            }
                        }

                        break;
                    }

                    if (line.Length == 0)
                    {
                        if (data.Length > 0)
                        {
                            var payload = data.ToString();
                            data.Clear();
                            var currentEvent = eventName;
                            eventName = null;

                            var chunks = state.Process(currentEvent, payload, _name);
                            foreach (var chunk in chunks)
                            {
                                yield return chunk;
                            }

                            if (state.ReceivedMessageStop)
                            {
                                yield break;
                            }
                        }
                        else
                        {
                            eventName = null;
                        }

                        continue;
                    }

                    if (line[0] == ':')
                    {
                        continue;
                    }

                    if (line.StartsWith("event:", StringComparison.Ordinal))
                    {
                        eventName = line["event:".Length..].Trim();
                        continue;
                    }

                    if (line.StartsWith("data:", StringComparison.Ordinal))
                    {
                        var value = line["data:".Length..];
                        if (value.StartsWith(' '))
                        {
                            value = value[1..];
                        }

                        if (data.Length > 0)
                        {
                            data.Append('\n');
                        }

                        data.Append(value);
                    }
                }

                if (!state.ReceivedMessageStop)
                {
                    throw new BackendException(
                        _name, 502, "Anthropic stream ended before message_stop.");
                }
            }
        }
    }

    private sealed class AnthropicStreamState
    {
        private string _id;
        private string _model;
        private readonly long _created;
        private int _inputTokens;
        private int _outputTokens;
        private int? _cachedTokens;
        private int _nextToolIndex;
        private readonly Dictionary<int, int> _toolIndexByBlock = new();
        private string? _finishReason;
        private bool _finishEmitted;
        private bool _roleEmitted;

        public AnthropicStreamState(string model, long created)
        {
            _model = model;
            _created = created;
            _id = NewCompletionId();
        }

        public bool ReceivedMessageStop { get; private set; }

        public List<ChatCompletionChunk> Process(string? eventName, string data, string backendName)
        {
            var chunks = new List<ChatCompletionChunk>();

            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(data);
            }
            catch (JsonException ex)
            {
                throw new BackendException(backendName, 502, Truncate(data), ex);
            }

            using (document)
            {
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    return chunks;
                }

                var type = !string.IsNullOrWhiteSpace(eventName)
                    ? eventName
                    : GetString(root, "type");

                switch (type)
                {
                    case "message_start":
                        HandleMessageStart(root);
                        break;

                    case "content_block_start":
                        HandleContentBlockStart(root, chunks);
                        break;

                    case "content_block_delta":
                        HandleContentBlockDelta(root, chunks);
                        break;

                    case "content_block_stop":
                        // Nothing to flush: argument fragments are streamed as they arrive.
                        break;

                    case "message_delta":
                        HandleMessageDelta(root, chunks);
                        break;

                    case "message_stop":
                        HandleMessageStop(chunks);
                        break;

                    case "error":
                        HandleError(root, data, backendName);
                        break;

                    default:
                        // ping and unknown event types are ignored.
                        break;
                }
            }

            if (!_roleEmitted)
            {
                foreach (var chunk in chunks)
                {
                    var choice = chunk.Choices?.FirstOrDefault();
                    if (choice is not null)
                    {
                        choice.Delta.Role = "assistant";
                        _roleEmitted = true;
                        break;
                    }
                }
            }

            return chunks;
        }

        private void HandleMessageStart(JsonElement root)
        {
            if (!root.TryGetProperty("message", out var message) ||
                message.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            var id = GetString(message, "id");
            if (!string.IsNullOrEmpty(id))
            {
                _id = id;
            }

            var model = GetString(message, "model");
            if (!string.IsNullOrEmpty(model))
            {
                _model = model;
            }

            if (message.TryGetProperty("usage", out var usage) &&
                usage.ValueKind == JsonValueKind.Object)
            {
                if (usage.TryGetProperty("input_tokens", out var inputElement) &&
                    inputElement.ValueKind == JsonValueKind.Number &&
                    inputElement.TryGetInt32(out var inputTokens))
                {
                    _inputTokens = inputTokens;
                }

                if (usage.TryGetProperty("cache_read_input_tokens", out var cachedElement) &&
                    cachedElement.ValueKind == JsonValueKind.Number &&
                    cachedElement.TryGetInt32(out var cachedTokens))
                {
                    _cachedTokens = cachedTokens;
                }
            }
        }

        private void HandleContentBlockStart(JsonElement root, List<ChatCompletionChunk> chunks)
        {
            var blockIndex = GetInt(root, "index");
            if (!root.TryGetProperty("content_block", out var block) ||
                block.ValueKind != JsonValueKind.Object ||
                GetString(block, "type") != "tool_use")
            {
                return;
            }

            var toolIndex = _nextToolIndex++;
            _toolIndexByBlock[blockIndex] = toolIndex;

            var toolDelta = new ChatToolCallDelta
            {
                Index = toolIndex,
                Id = GetString(block, "id") ?? string.Empty,
                Type = "function",
                Function = new ChatToolCallDeltaFunction
                {
                    Name = GetString(block, "name") ?? string.Empty,
                    Arguments = string.Empty
                }
            };

            chunks.Add(NewChunk(new List<ChatChoiceDelta>
            {
                new()
                {
                    Delta = new ChatDelta
                    {
                        ToolCalls = new List<ChatToolCallDelta> { toolDelta }
                    }
                }
            }));
        }

        private void HandleContentBlockDelta(JsonElement root, List<ChatCompletionChunk> chunks)
        {
            var blockIndex = GetInt(root, "index");
            if (!root.TryGetProperty("delta", out var delta) ||
                delta.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            var deltaType = GetString(delta, "type");
            if (deltaType == "text_delta")
            {
                var text = GetString(delta, "text");
                if (text is not null)
                {
                    chunks.Add(NewChunk(new List<ChatChoiceDelta>
                    {
                        new()
                        {
                            Delta = new ChatDelta
                            {
                                Content = MessageContent.FromJson(
                                    JsonSerializer.SerializeToElement(text))
                            }
                        }
                    }));
                }
            }
            else if (deltaType == "input_json_delta")
            {
                var partialJson = GetString(delta, "partial_json");
                if (partialJson is null)
                {
                    return;
                }

                if (!_toolIndexByBlock.TryGetValue(blockIndex, out var toolIndex))
                {
                    toolIndex = _nextToolIndex++;
                    _toolIndexByBlock[blockIndex] = toolIndex;
                }

                var toolDelta = new ChatToolCallDelta
                {
                    Index = toolIndex,
                    Function = new ChatToolCallDeltaFunction
                    {
                        Arguments = partialJson
                    }
                };

                chunks.Add(NewChunk(new List<ChatChoiceDelta>
                {
                    new()
                    {
                        Delta = new ChatDelta
                        {
                            ToolCalls = new List<ChatToolCallDelta> { toolDelta }
                        }
                    }
                }));
            }
        }

        private void HandleMessageDelta(JsonElement root, List<ChatCompletionChunk> chunks)
        {
            if (root.TryGetProperty("delta", out var delta) &&
                delta.ValueKind == JsonValueKind.Object)
            {
                var stopReason = GetString(delta, "stop_reason");
                if (stopReason is not null)
                {
                    _finishReason = MapStopReason(stopReason);
                }
            }

            if (root.TryGetProperty("usage", out var usage) &&
                usage.ValueKind == JsonValueKind.Object &&
                usage.TryGetProperty("output_tokens", out var outputElement) &&
                outputElement.ValueKind == JsonValueKind.Number &&
                outputElement.TryGetInt32(out var outputTokens))
            {
                _outputTokens = outputTokens;
            }

            if (_finishReason is not null && !_finishEmitted)
            {
                _finishEmitted = true;
                chunks.Add(NewChunk(new List<ChatChoiceDelta>
                {
                    new()
                    {
                        Delta = new ChatDelta(),
                        FinishReason = _finishReason
                    }
                }));
            }
        }

        private void HandleMessageStop(List<ChatCompletionChunk> chunks)
        {
            ReceivedMessageStop = true;

            if (!_finishEmitted)
            {
                _finishEmitted = true;
                chunks.Add(NewChunk(new List<ChatChoiceDelta>
                {
                    new()
                    {
                        Delta = new ChatDelta(),
                        FinishReason = _finishReason ?? "stop"
                    }
                }));
            }

            var usage = new Usage
            {
                PromptTokens = _inputTokens,
                CompletionTokens = _outputTokens,
                TotalTokens = _inputTokens + _outputTokens
            };

            if (_cachedTokens.HasValue)
            {
                usage.PromptTokensDetails = new PromptTokensDetails
                {
                    CachedTokens = _cachedTokens
                };
            }

            chunks.Add(NewChunk(new List<ChatChoiceDelta>(), usage));
        }

        private static void HandleError(JsonElement root, string data, string backendName)
        {
            var message = data;
            if (root.TryGetProperty("error", out var error) &&
                error.ValueKind == JsonValueKind.Object)
            {
                var errorMessage = GetString(error, "message");
                if (!string.IsNullOrEmpty(errorMessage))
                {
                    message = errorMessage;
                }
            }

            throw new BackendException(backendName, 502, Truncate(message));
        }

        private ChatCompletionChunk NewChunk(
            List<ChatChoiceDelta>? choices, Usage? usage = null)
        {
            return new ChatCompletionChunk
            {
                Id = _id,
                Created = _created,
                Model = _model,
                Choices = choices,
                Usage = usage
            };
        }
    }
}
