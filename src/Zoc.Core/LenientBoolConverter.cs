using System;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Zoc.Core;

/// <summary>VK иногда отдаёт bool как 1/0 или строкой — читаем все варианты.</summary>
public sealed class LenientBoolConverter : JsonConverter<bool>
{
    public override bool Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options) =>
        reader.TokenType switch
        {
            JsonTokenType.True => true,
            JsonTokenType.False => false,
            JsonTokenType.Number => reader.TryGetInt64(out var value) && value != 0,
            JsonTokenType.String => bool.TryParse(reader.GetString(), out var parsed)
                ? parsed
                : reader.GetString() is "1",
            JsonTokenType.Null => false,
            _ => false,
        };

    public override void Write(
        Utf8JsonWriter writer,
        bool value,
        JsonSerializerOptions options) =>
        writer.WriteBooleanValue(value);
}
