using System.Buffers;
using System.Text.Json;

namespace MMCA.Common.AI.Guardrails.Rewriting;

/// <summary>
/// Reads and rewrites the string VALUES of a JSON document, the shape Microsoft.Extensions.AI's
/// function-invoking client marshals a tool's return value and the model's arguments into. Shared by
/// <see cref="PiiRedactionGuardrail"/> and <see cref="ContentPolicyGuardrail"/> so the two cannot drift.
/// <para>
/// Property names, numbers, booleans and nulls are never matched or rewritten: running a pattern over
/// the raw JSON text would turn a bare 10-digit number (a Unix timestamp) into a phone placeholder,
/// or a property name into a redaction marker, and break the document.
/// </para>
/// </summary>
internal static class JsonStringValues
{
    /// <summary>Every string value in the document, depth first, in document order.</summary>
    /// <param name="element">The JSON value to read.</param>
    /// <returns>The string values, without their property names.</returns>
    internal static IEnumerable<string> Enumerate(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            return element.EnumerateObject().SelectMany(property => Enumerate(property.Value));
        }

        if (element.ValueKind == JsonValueKind.Array)
        {
            return element.EnumerateArray().SelectMany(Enumerate);
        }

        return element.ValueKind == JsonValueKind.String ? [element.GetString()!] : [];
    }

    /// <summary>Rebuilds a JSON value with every string value passed through <paramref name="rewrite"/>.</summary>
    /// <param name="element">The JSON value to rebuild.</param>
    /// <param name="rewrite">The rewrite applied to each string value.</param>
    /// <returns>A detached copy of the rebuilt value.</returns>
    internal static JsonElement Rewrite(JsonElement element, Func<string, string> rewrite)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            WriteRewritten(writer, element, rewrite);
        }

        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }

    private static void WriteRewritten(Utf8JsonWriter writer, JsonElement element, Func<string, string> rewrite)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            writer.WriteStartObject();
            foreach (var property in element.EnumerateObject())
            {
                writer.WritePropertyName(property.Name);
                WriteRewritten(writer, property.Value, rewrite);
            }

            writer.WriteEndObject();
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            writer.WriteStartArray();
            foreach (var item in element.EnumerateArray())
            {
                WriteRewritten(writer, item, rewrite);
            }

            writer.WriteEndArray();
        }
        else if (element.ValueKind == JsonValueKind.String)
        {
            writer.WriteStringValue(rewrite(element.GetString()!));
        }
        else
        {
            // Numbers, booleans and nulls are copied verbatim.
            element.WriteTo(writer);
        }
    }
}
