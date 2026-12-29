using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Arbiter.Config;
using Microsoft.Extensions.Logging;

namespace Arbiter.Routing.Stage2;

/// <summary>
/// Stage 2 client for Ollama's /v1/systemone endpoint. On the first failure (HTTP error, timeout,
/// malformed response) it logs once and permanently degrades to the heuristic decision model for
/// this client instance (session scope).
/// </summary>
public sealed class SystemOneClient : IDecisionModel
{
    private static readonly string[] RouteOptions =
    {
        "local_coder",
        "plan_then_local",
        "cloud_frontier",
        "uncertain"
    };

    private static readonly string[] ContainerNames =
    {
        "results",
        "answers",
        "outputs",
        "data"
    };

    private readonly HttpClient _http;
    private readonly GatewayOptions _options;
    private readonly ILogger<SystemOneClient>? _logger;
    private readonly IDecisionModel _fallback;
    private int _fallbackActive;

    public SystemOneClient(
        HttpClient http,
        GatewayOptions options,
        ILogger<SystemOneClient>? logger = null,
        IDecisionModel? fallback = null)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(options);

        _http = http;
        _options = options;
        _logger = logger;
        _fallback = fallback ?? new HeuristicFallbackDecisionModel();
    }

    /// <summary>
    /// Joins the Ollama root base URL and the System One endpoint with exactly one slash.
    /// Never appends an extra /v1 and never produces "//".
    /// </summary>
    public static string BuildEndpointUrl(string baseUrl, string endpoint)
    {
        return (baseUrl ?? string.Empty).TrimEnd('/') + "/" + (endpoint ?? string.Empty).TrimStart('/');
    }

    public async Task<SystemOneDecision> DecideAsync(StateSummary summary, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(summary);

        if (Volatile.Read(ref _fallbackActive) != 0)
        {
            return await _fallback.DecideAsync(summary, ct);
        }

        try
        {
            var responseBody = await SendAsync(summary, ct);
            var threshold = _options.Stage2.ConfidenceThreshold;
            return ParseResponse(responseBody, threshold);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            ActivateFallbackOnce(ex);
            return await _fallback.DecideAsync(summary, ct);
        }
    }

    private async Task<string> SendAsync(StateSummary summary, CancellationToken ct)
    {
        var ollama = _options.Ollama;
        var url = BuildEndpointUrl(ollama.BaseUrl, ollama.SystemOneEndpoint);
        var payload = BuildRequestBody(summary, ollama.SystemOneModel);

        using var content = new StringContent(payload, Encoding.UTF8);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = content
        };

        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(
                $"System One endpoint returned {(int)response.StatusCode} ({response.ReasonPhrase}).");
        }

        return await response.Content.ReadAsStringAsync(ct);
    }

    private static string BuildRequestBody(StateSummary summary, string model)
    {
        var payload = new
        {
            model,
            state = summary,
            questions = new
            {
                route = new
                {
                    type = "choice",
                    options = RouteOptions
                },
                needs_deep_reasoning = new
                {
                    type = "noul"
                },
                safety_gate = new
                {
                    type = "noul"
                }
            }
        };

        return JsonSerializer.Serialize(payload, StateSummary.JsonOptions);
    }

    /// <summary>
    /// Parses the typed System One response and applies the calibration rule: a CloudFrontier
    /// answer is only trusted at or above the configured confidence threshold; otherwise it
    /// degrades to Uncertain.
    /// </summary>
    public static SystemOneDecision ParseResponse(string json, double confidenceThreshold)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement.Clone();
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new FormatException("System One response must be a JSON object.");
        }

        if (!TryFindQuestion(root, "route", out var routeElement))
        {
            throw new FormatException("System One response is missing the 'route' answer.");
        }

        var (route, confidence) = ParseRoute(routeElement);
        if (route == Route.CloudFrontier && confidence < confidenceThreshold)
        {
            route = Route.Uncertain;
        }

        var needsDeepReasoning = TryFindQuestion(root, "needs_deep_reasoning", out var deepElement)
            ? ParseNoul(deepElement)
            : 0.0;
        var safetyGate = TryFindQuestion(root, "safety_gate", out var safetyElement)
            ? ParseNoul(safetyElement)
            : 0.0;
        var mcpDomains = ParseMcpDomains(root);

        return new SystemOneDecision
        {
            Route = route,
            RouteConfidence = confidence,
            NeedsDeepReasoning = needsDeepReasoning,
            McpDomains = mcpDomains,
            SafetyGate = safetyGate,
            Raw = root
        };
    }

    private static (Route Route, double Confidence) ParseRoute(JsonElement routeElement)
    {
        switch (routeElement.ValueKind)
        {
            case JsonValueKind.String:
            {
                var named = ParseRouteName(routeElement.GetString());
                if (named is null)
                {
                    throw new FormatException("Unknown System One route option.");
                }

                return (named.Value, 0.0);
            }

            case JsonValueKind.Object:
            {
                // Preferred: explicit probability map, either as the route object itself or nested.
                if (TryGetMapObject(routeElement, out var map))
                {
                    var parsed = ParseRouteMap(map);
                    if (parsed is not null)
                    {
                        return parsed.Value;
                    }
                }

                // Choice form: { "choice": "cloud_frontier", "confidence": 0.72 }.
                if (TryGetProperty(routeElement, "choice", out var choice) ||
                    TryGetProperty(routeElement, "selected", out choice) ||
                    TryGetProperty(routeElement, "answer", out choice) ||
                    TryGetProperty(routeElement, "label", out choice))
                {
                    if (choice.ValueKind == JsonValueKind.Object &&
                        TryGetMapObject(choice, out var choiceMap))
                    {
                        var parsed = ParseRouteMap(choiceMap);
                        if (parsed is not null)
                        {
                            return parsed.Value;
                        }
                    }

                    if (choice.ValueKind == JsonValueKind.String)
                    {
                        var named = ParseRouteName(choice.GetString());
                        if (named is not null)
                        {
                            var confidence = TryReadNumber(routeElement, out var value) ? value : 0.0;
                            return (named.Value, confidence);
                        }
                    }
                }

                var directMap = ParseRouteMap(routeElement);
                if (directMap is not null)
                {
                    return directMap.Value;
                }

                throw new FormatException("Unable to parse the 'route' answer.");
            }

            case JsonValueKind.Array:
            {
                Route? bestRoute = null;
                var bestConfidence = double.NegativeInfinity;

                foreach (var item in routeElement.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    string? optionName = null;
                    foreach (var key in new[] { "option", "name", "label", "route", "choice" })
                    {
                        if (TryGetProperty(item, key, out var nameElement) &&
                            nameElement.ValueKind == JsonValueKind.String)
                        {
                            optionName = nameElement.GetString();
                            break;
                        }
                    }

                    var named = ParseRouteName(optionName);
                    if (named is null || !TryReadNumber(item, out var probability))
                    {
                        continue;
                    }

                    if (probability > bestConfidence)
                    {
                        bestConfidence = probability;
                        bestRoute = named;
                    }
                }

                if (bestRoute is not null)
                {
                    return (bestRoute.Value, bestConfidence);
                }

                throw new FormatException("Unable to parse the 'route' answer array.");
            }

            default:
                throw new FormatException("Unable to parse the 'route' answer.");
        }
    }

    private static bool TryGetMapObject(JsonElement routeElement, out JsonElement map)
    {
        foreach (var key in new[] { "probabilities", "scores", "options", "values", "distribution" })
        {
            if (TryGetProperty(routeElement, key, out var nested) &&
                nested.ValueKind == JsonValueKind.Object &&
                ContainsRouteOption(nested))
            {
                map = nested;
                return true;
            }
        }

        if (ContainsRouteOption(routeElement))
        {
            map = routeElement;
            return true;
        }

        map = default;
        return false;
    }

    private static bool ContainsRouteOption(JsonElement obj)
    {
        if (obj.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        foreach (var property in obj.EnumerateObject())
        {
            if (ParseRouteName(property.Name) is not null)
            {
                return true;
            }
        }

        return false;
    }

    private static (Route Route, double Confidence)? ParseRouteMap(JsonElement map)
    {
        Route? bestRoute = null;
        var bestConfidence = double.NegativeInfinity;

        foreach (var property in map.EnumerateObject())
        {
            var route = ParseRouteName(property.Name);
            if (route is null)
            {
                continue;
            }

            double probability;
            if (property.Value.ValueKind == JsonValueKind.Number)
            {
                probability = property.Value.GetDouble();
            }
            else if (property.Value.ValueKind == JsonValueKind.Object &&
                     TryReadNumber(property.Value, out var nested))
            {
                probability = nested;
            }
            else
            {
                continue;
            }

            if (bestRoute is null || probability > bestConfidence)
            {
                bestRoute = route;
                bestConfidence = probability;
            }
        }

        return bestRoute is null ? null : (bestRoute.Value, bestConfidence);
    }

    private static double ParseNoul(JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Number:
                return Clamp01(value.GetDouble());
            case JsonValueKind.True:
                return 1.0;
            case JsonValueKind.False:
                return 0.0;
            case JsonValueKind.String:
            {
                var text = value.GetString();
                if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
                {
                    return Clamp01(parsed);
                }

                if (bool.TryParse(text, out var boolean))
                {
                    return boolean ? 1.0 : 0.0;
                }

                throw new FormatException("Unable to parse noul string value.");
            }
            case JsonValueKind.Object:
            {
                foreach (var key in new[] { "probability", "prob", "score", "value", "confidence", "p" })
                {
                    if (TryGetProperty(value, key, out var inner) &&
                        inner.ValueKind == JsonValueKind.Number)
                    {
                        return Clamp01(inner.GetDouble());
                    }
                }

                if (TryGetProperty(value, "probabilities", out var probabilities) &&
                    probabilities.ValueKind == JsonValueKind.Object)
                {
                    return ParseNoul(probabilities);
                }

                if (TryGetProperty(value, "true", out var trueValue))
                {
                    return ParseNoul(trueValue);
                }

                if (TryGetProperty(value, "yes", out var yesValue))
                {
                    return ParseNoul(yesValue);
                }

                if (TryGetProperty(value, "1", out var oneValue))
                {
                    return ParseNoul(oneValue);
                }

                if (TryGetProperty(value, "choice", out var choice) ||
                    TryGetProperty(value, "selected", out choice) ||
                    TryGetProperty(value, "answer", out choice))
                {
                    if (choice.ValueKind == JsonValueKind.True)
                    {
                        return 1.0;
                    }

                    if (choice.ValueKind == JsonValueKind.False)
                    {
                        return 0.0;
                    }

                    if (choice.ValueKind == JsonValueKind.String)
                    {
                        var text = choice.GetString()?.Trim();
                        if (bool.TryParse(text, out var boolean))
                        {
                            return boolean ? 1.0 : 0.0;
                        }

                        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
                        {
                            return Clamp01(parsed);
                        }
                    }
                }

                var properties = value.EnumerateObject().ToList();
                if (properties.Count == 1)
                {
                    return ParseNoul(properties[0].Value);
                }

                throw new FormatException("Unable to parse noul object value.");
            }
            default:
                throw new FormatException("Unable to parse noul value.");
        }
    }

    private static string[] ParseMcpDomains(JsonElement root)
    {
        if (!TryFindQuestion(root, "mcp_domains", out var value))
        {
            return Array.Empty<string>();
        }

        return ParseDomainList(value);
    }

    private static string[] ParseDomainList(JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
            {
                var single = value.GetString();
                return string.IsNullOrWhiteSpace(single)
                    ? Array.Empty<string>()
                    : new[] { single.Trim() };
            }
            case JsonValueKind.Array:
            {
                return value.EnumerateArray()
                    .Where(item => item.ValueKind == JsonValueKind.String)
                    .Select(item => item.GetString())
                    .Where(item => !string.IsNullOrWhiteSpace(item))
                    .Select(item => item!.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
            }
            case JsonValueKind.Object:
            {
                foreach (var key in new[] { "probabilities", "scores", "options", "values", "distribution" })
                {
                    if (TryGetProperty(value, key, out var nested) &&
                        nested.ValueKind == JsonValueKind.Object)
                    {
                        return ParseDomainList(nested);
                    }
                }

                if (TryGetProperty(value, "choice", out var choice) && choice.ValueKind == JsonValueKind.String)
                {
                    return ParseDomainList(choice);
                }

                var result = new List<string>();
                foreach (var property in value.EnumerateObject())
                {
                    if (string.IsNullOrWhiteSpace(property.Name))
                    {
                        continue;
                    }

                    double probability;
                    if (property.Value.ValueKind == JsonValueKind.Number)
                    {
                        probability = property.Value.GetDouble();
                    }
                    else if (property.Value.ValueKind == JsonValueKind.True)
                    {
                        probability = 1.0;
                    }
                    else if (property.Value.ValueKind == JsonValueKind.False)
                    {
                        probability = 0.0;
                    }
                    else if (property.Value.ValueKind == JsonValueKind.Object &&
                             TryReadNumber(property.Value, out var nestedProbability))
                    {
                        probability = nestedProbability;
                    }
                    else
                    {
                        continue;
                    }

                    if (probability >= 0.5)
                    {
                        result.Add(property.Name.Trim());
                    }
                }

                return result
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
            }
            default:
                return Array.Empty<string>();
        }
    }

    private static bool TryReadNumber(JsonElement obj, out double value)
    {
        foreach (var key in new[] { "probability", "confidence", "score", "value", "p" })
        {
            if (TryGetProperty(obj, key, out var element) &&
                element.ValueKind == JsonValueKind.Number)
            {
                value = element.GetDouble();
                return true;
            }
        }

        value = 0;
        return false;
    }

    private static bool TryFindQuestion(JsonElement root, string name, out JsonElement value)
    {
        if (TryGetProperty(root, name, out value))
        {
            return true;
        }

        foreach (var containerName in ContainerNames)
        {
            if (TryGetProperty(root, containerName, out var container) &&
                container.ValueKind == JsonValueKind.Object &&
                TryGetProperty(container, name, out value))
            {
                return true;
            }
        }

        value = default;
        return false;
    }

    private static bool TryGetProperty(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in obj.EnumerateObject())
            {
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    private static Route? ParseRouteName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var normalized = new string(
            name.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();

        return normalized switch
        {
            "localcoder" => Route.LocalCoder,
            "planthenlocal" => Route.PlanThenLocal,
            "cloudfrontier" => Route.CloudFrontier,
            "uncertain" => Route.Uncertain,
            _ => null
        };
    }

    private static double Clamp01(double value)
    {
        if (double.IsNaN(value))
        {
            return 0.0;
        }

        return Math.Clamp(value, 0.0, 1.0);
    }

    private void ActivateFallbackOnce(Exception ex)
    {
        if (Interlocked.CompareExchange(ref _fallbackActive, 1, 0) == 0 && _logger is not null)
        {
            _logger.LogWarning(
                ex,
                "System One decision model unavailable; using heuristic fallback for the rest of this session.");
        }
    }
}
