using System.Text;
using System.Text.Json;
using Arbiter.Protocol;

namespace Arbiter.Routing.Escalation;

/// <summary>
/// In-flight detector (blueprint §5 Stage 3, trigger 1): flags assistant tool
/// calls whose arguments do not parse as a JSON object, whose tool name is not
/// in the request's tools list, or which omit a field the tool declares
/// required. Pure — no I/O.
/// </summary>
public sealed class MalformedToolCallDetector
{
    /// <summary>
    /// Inspects an assistant message's tool calls against the request's tools
    /// list and returns the first <see cref="EscalationSignalKind.MalformedToolCall"/>
    /// signal, or null when every call is well-formed.
    /// </summary>
    public EscalationSignal? Detect(List<ChatToolCall>? toolCalls, List<ChatTool>? tools)
    {
        if (toolCalls is null)
        {
            return null;
        }

        foreach (var call in toolCalls)
        {
            var signal = DetectCall(call, tools);
            if (signal is not null)
            {
                return signal;
            }
        }

        return null;
    }

    private static EscalationSignal? DetectCall(ChatToolCall call, List<ChatTool>? tools)
    {
        // Check 1 — arguments must parse as a JSON object.
        var arguments = TryParseObject(call.Function?.Arguments);
        if (arguments is null)
        {
            return Signal("arguments is not a valid JSON object");
        }

        // Check 2 — the tool name must exist in the request's tools list.
        var name = call.Function?.Name;
        var tool = tools?.FirstOrDefault(t => t.Function.Name == name);
        if (tool is null)
        {
            return Signal($"unknown tool '{name}'");
        }

        // Check 3 — every field listed in parameters.required must appear.
        foreach (var field in RequiredFieldNames(tool))
        {
            if (!arguments.Value.TryGetProperty(field, out _))
            {
                return Signal($"missing required field '{field}' for tool '{name}'");
            }
        }

        return null;
    }

    /// <summary>
    /// Parses <paramref name="rawArguments"/> as a JSON object. One bounded
    /// repair is attempted only after the initial parse fails, so valid escaped
    /// sequences are never touched. Returns a cloned element, or null on failure.
    /// </summary>
    private static JsonElement? TryParseObject(string? rawArguments)
    {
        if (string.IsNullOrEmpty(rawArguments))
        {
            return null;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(rawArguments);
        }
        catch (JsonException)
        {
            try
            {
                document = JsonDocument.Parse(Repair(rawArguments));
            }
            catch (JsonException)
            {
                return null;
            }
        }

        using (document)
        {
            return document.RootElement.ValueKind == JsonValueKind.Object
                ? document.RootElement.Clone()
                : null;
        }
    }

    /// <summary>
    /// Minimal bounded repair: escapes raw newlines inside strings and drops
    /// trailing commas before '}' or ']'. Never applied to already-valid JSON.
    /// </summary>
    internal static string Repair(string json)
    {
        var builder = new StringBuilder(json.Length);
        var inString = false;
        var escaped = false;
        for (var i = 0; i < json.Length; i++)
        {
            var c = json[i];
            if (escaped)
            {
                builder.Append(c);
                escaped = false;
            }
            else if (inString && c == '\\')
            {
                builder.Append(c);
                escaped = true;
            }
            else if (c == '"')
            {
                inString = !inString;
                builder.Append(c);
            }
            else if (inString && c is '\n' or '\r')
            {
                builder.Append("\\n");
            }
            else if (!inString && c == ',')
            {
                var next = i + 1;
                while (next < json.Length && char.IsWhiteSpace(json[next]))
                {
                    next++;
                }

                if (next < json.Length && json[next] is not ('}' or ']'))
                {
                    builder.Append(c);
                }
            }
            else
            {
                builder.Append(c);
            }
        }

        return builder.ToString();
    }

    private static IEnumerable<string> RequiredFieldNames(ChatTool tool)
    {
        var parameters = tool.Function.Parameters;
        if (parameters is not { ValueKind: JsonValueKind.Object } ||
            !parameters.Value.TryGetProperty("required", out var required) ||
            required.ValueKind != JsonValueKind.Array)
        {
            yield break;
        }

        foreach (var field in required.EnumerateArray())
        {
            if (field.ValueKind == JsonValueKind.String)
            {
                yield return field.GetString()!;
            }
        }
    }

    private static EscalationSignal Signal(string detail) => new()
    {
        Kind = EscalationSignalKind.MalformedToolCall,
        Detail = detail,
        Timing = EscalationSignalTiming.InFlight
    };
}