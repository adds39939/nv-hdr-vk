using System.Text.Json;
using System.Text.Json.Serialization;

namespace NvHdrVk.Core.Settings;

/// <summary>Enum values as the settings file, the environment and the command line spell them: camelCase names.</summary>
public static class EnumNames
{
    /// <summary><c>CompareMode.SideBySide</c> is <c>sideBySide</c>.</summary>
    public static string Of<TEnum>(TEnum value)
        where TEnum : struct, Enum => JsonNamingPolicy.CamelCase.ConvertName(value.ToString());

    /// <summary>Exactly one defined name, in any letter case. Numbers and comma lists are refused.</summary>
    public static bool TryParse<TEnum>(string? text, out TEnum value)
        where TEnum : struct, Enum
    {
        value = default;
        return text is { Length: > 0 }
            && char.IsLetter(text[0])
            && !text.Contains(',', StringComparison.Ordinal)
            && Enum.TryParse(text, ignoreCase: true, out value)
            && Enum.IsDefined(value);
    }

    /// <summary><c>off, split, sideBySide</c>.</summary>
    public static string Choices<TEnum>()
        where TEnum : struct, Enum
    {
        var values = Enum.GetValues<TEnum>();
        var names = new string[values.Length];
        for (var i = 0; i < values.Length; i++)
        {
            names[i] = Of(values[i]);
        }

        return string.Join(", ", names);
    }
}

/// <summary>
/// Reads an enum from exactly one of its defined names (case-insensitive) and writes it as a camelCase name. Unlike the
/// default string enum converter it rejects numbers (<c>"compare": 7</c> would otherwise be cast to an undefined value)
/// and comma lists. Generic and reflection-free, so NativeAOT-safe.
/// </summary>
internal sealed class EnumNameConverter<TEnum> : JsonConverter<TEnum>
    where TEnum : struct, Enum
{
    public override TEnum Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String && EnumNames.TryParse<TEnum>(reader.GetString(), out var value))
        {
            return value;
        }

        throw new JsonException($"Expected one of {EnumNames.Choices<TEnum>()} as a string.");
    }

    public override void Write(Utf8JsonWriter writer, TEnum value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        if (!Enum.IsDefined(value))
        {
            // Its name would be a number, which Read refuses: better to fail here than to write a file that cannot be read.
            throw new JsonException($"{value} is not one of {EnumNames.Choices<TEnum>()}.");
        }

        writer.WriteStringValue(EnumNames.Of(value));
    }
}
