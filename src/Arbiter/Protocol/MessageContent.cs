using System.Text.Json;
using System.Text.Json.Serialization;

namespace Arbiter.Protocol;

public readonly struct MessageContent
{
    public bool IsNull { get; }
    public JsonElement Raw { get; }
    public IReadOnlyList<JsonElement> TextParts { get; }

    private MessageContent(bool isNull, JsonElement raw, IReadOnlyList<JsonElement> textParts)
    {
        IsNull = isNull;
        Raw = raw;
        TextParts = textParts;
    }

    public string ExtractText()
    {
        if (IsNull)
            return string.Empty;

        if (Raw.ValueKind == JsonValueKind.String)
        {
            return Raw.GetString() ?? string.Empty;
        }

        if (Raw.ValueKind == JsonValueKind.Array)
        {
            var text = new System.Text.StringBuilder();
            foreach (var element in Raw.EnumerateArray())
            {
                if (element.ValueKind == JsonValueKind.Object &&
                    element.TryGetProperty("type", out var typeElement) &&
                    typeElement.ValueKind == JsonValueKind.String &&
                    typeElement.GetString() == "text" &&
                    element.TryGetProperty("text", out var textElement) &&
                    textElement.ValueKind == JsonValueKind.String)
                {
                    text.Append(textElement.GetString());
                }
            }
            return text.ToString();
        }

        return string.Empty;
    }

    public static MessageContent FromText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return FromJson(JsonSerializer.SerializeToElement(text));
    }

    public static MessageContent FromJson(JsonElement element)
    {
        // Clone the JsonElement to ensure it's not tied to a disposed JsonDocument.
        // All derived parts must come from the clone as well, never from the caller's element.
        var clonedElement = element.Clone();

        var textParts = new List<JsonElement>();

        if (clonedElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in clonedElement.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object &&
                    item.TryGetProperty("type", out var typeElement) &&
                    typeElement.ValueKind == JsonValueKind.String &&
                    typeElement.GetString() == "text")
                {
                    textParts.Add(item);
                }
            }
        }
        else if (clonedElement.ValueKind == JsonValueKind.String)
        {
            // For string content, we still want to track it as a text part
            textParts.Add(clonedElement);
        }

        return new MessageContent(
            clonedElement.ValueKind == JsonValueKind.Null,
            clonedElement,
            textParts.AsReadOnly()
        );
    }
}

public class MessageContentConverter : JsonConverter<MessageContent>
{
    public override MessageContent Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var doc = JsonDocument.ParseValue(ref reader);
        return MessageContent.FromJson(doc.RootElement);
    }

    public override void Write(Utf8JsonWriter writer, MessageContent value, JsonSerializerOptions options)
    {
        if (value.IsNull)
        {
            writer.WriteNullValue();
        }
        else
        {
            // Re-serialize the original JSON as-is to preserve structure (strings stay quoted)
            value.Raw.WriteTo(writer);
        }
    }
}