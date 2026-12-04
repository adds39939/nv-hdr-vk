using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace NvHdrVk.Core.Settings;

/// <summary>
/// Strict reading: a misspelt or misplaced property, a property given twice, or <see langword="null"/> for a section is
/// an error rather than silently ignored or a crash later.
/// </summary>
[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true,
    NumberHandling = JsonNumberHandling.Strict,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    RespectNullableAnnotations = true,
    AllowDuplicateProperties = false)]
[JsonSerializable(typeof(SettingsFile))]
internal sealed partial class SettingsJsonContext : JsonSerializerContext;

/// <summary>As <see cref="SettingsJsonContext"/>, except that unknown properties are skipped (and reported by the caller).</summary>
[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true,
    NumberHandling = JsonNumberHandling.Strict,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip,
    RespectNullableAnnotations = true,
    AllowDuplicateProperties = false)]
[JsonSerializable(typeof(SettingsFile))]
internal sealed partial class SettingsLenientJsonContext : JsonSerializerContext;

/// <summary>Reflection-free (source-generated) JSON for <see cref="SettingsFile"/>; safe under NativeAOT.</summary>
public static class SettingsSerializer
{
    private static readonly JsonWriterOptions WriterOptions = new() { Indented = true, NewLine = "\n", Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string Serialize(SettingsFile settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        // The writer, not the context, decides escaping: the default escapes '+' ("Shift\u002BF2") and every non-ASCII
        // character, which is right for JSON inside HTML and wrong for a file a person edits.
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            JsonSerializer.Serialize(writer, settings, SettingsJsonContext.Default.SettingsFile);
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>
    /// Parses settings; whatever is missing keeps its default. Throws <see cref="JsonException"/>, and nothing else,
    /// for malformed JSON, unknown or duplicate properties, a null section or profile, a wrong type, a number too large
    /// to hold, and enum values that are not a single defined name. Number ranges are not checked here:
    /// <see cref="SettingsResolver"/> clamps them.
    /// </summary>
    public static SettingsFile Deserialize(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        return Read(json, SettingsJsonContext.Default.SettingsFile);
    }

    /// <summary>
    /// Whether JSON that parses has comments in it. Saving writes the file afresh, which would lose them, so a caller
    /// about to save asks first.
    /// </summary>
    public static bool HasComments(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(json), new JsonReaderOptions { CommentHandling = JsonCommentHandling.Allow, AllowTrailingCommas = true });
        try
        {
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.Comment)
                {
                    return true;
                }
            }
        }
        catch (JsonException)
        {
            // Not JSON at all: there is nothing of the user's that a parser could tell apart as a comment.
        }

        return false;
    }

    /// <summary>
    /// Parses a user's settings file as <see cref="Deserialize"/> does, except that a property this build does not know
    /// is skipped and its dotted name (<c>hdr.peekNits</c>) added to <paramref name="unknown"/> instead of failing: a
    /// file written for a newer version must not switch the layer off.
    /// </summary>
    public static SettingsFile DeserializeLenient(string json, ICollection<string> unknown)
    {
        ArgumentNullException.ThrowIfNull(json);
        ArgumentNullException.ThrowIfNull(unknown);
        var settings = Read(json, SettingsLenientJsonContext.Default.SettingsFile);
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        Walk(document.RootElement, SettingsJsonContext.Default.SettingsFile, "", unknown);
        return settings;
    }

    /// <summary>The names of the JSON properties of one section type, as written in the file (<c>peakNits</c> ...).</summary>
    internal static IReadOnlyList<string> PropertyNames(Type section)
    {
        var names = new List<string>();
        foreach (var property in SettingsJsonContext.Default.GetTypeInfo(section)!.Properties)
        {
            names.Add(property.Name);
        }

        return names;
    }

    private static SettingsFile Read(string json, JsonTypeInfo<SettingsFile> type)
    {
        SettingsFile? settings;
        try
        {
            settings = JsonSerializer.Deserialize(json, type);
        }
        catch (Exception e) when (e is InvalidOperationException or NotSupportedException or ArgumentException or FormatException)
        {
            // System.Text.Json reports some bad input with these instead ("games": null for the populated dictionary
            // is an InvalidOperationException). To a caller they are all the same thing: a file that cannot be used.
            throw new JsonException("A section of the file is null or of the wrong kind.", e);
        }

        if (settings is null)
        {
            throw new JsonException("The settings document is null.");
        }

        Finite(settings.Hdr, "hdr");

        // RespectNullableAnnotations covers properties, not the values of a dictionary.
        foreach (var (name, profile) in settings.Games)
        {
            if (profile is null)
            {
                throw new JsonException($"The profile games.{name} is null.");
            }

            Finite(profile, "games." + name);
        }

        Finite(settings.Overlay.Scale, "overlay.scale");
        Finite(settings.Overlay.BrightnessNits, "overlay.brightnessNits");
        Finite(settings.Overlay.Opacity, "overlay.opacity");
        Finite(settings.Overlay.PointerScale, "overlay.pointerScale");
        return settings;
    }

    private static void Finite(HdrOverrides overrides, string section)
    {
        Finite(overrides.PaperWhiteNits, section + ".paperWhiteNits");
    }

    // A number beyond a float's range (1e40) is read as infinity, which cannot be written back.
    private static void Finite(float? value, string name)
    {
        if (value is { } number && !float.IsFinite(number))
        {
            throw new JsonException($"{name} is too large to be a number here.");
        }
    }

    private static void Walk(JsonElement element, JsonTypeInfo type, string prefix, ICollection<string> unknown)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if (type.Kind == JsonTypeInfoKind.Dictionary)
        {
            // Any name is a valid key; its value is a section of the dictionary's element type.
            var value = type.ElementType is null ? null : SettingsJsonContext.Default.GetTypeInfo(type.ElementType);
            foreach (var member in element.EnumerateObject())
            {
                if (value is { Kind: JsonTypeInfoKind.Object })
                {
                    Walk(member.Value, value, prefix + member.Name + ".", unknown);
                }
            }

            return;
        }

        foreach (var member in element.EnumerateObject())
        {
            JsonPropertyInfo? match = null;
            foreach (var property in type.Properties)
            {
                if (string.Equals(property.Name, member.Name, StringComparison.Ordinal))
                {
                    match = property;
                    break;
                }
            }

            var name = prefix + member.Name;
            if (match is null)
            {
                unknown.Add(name);
                continue;
            }

            var section = SettingsJsonContext.Default.GetTypeInfo(match.PropertyType);
            if (section is { Kind: JsonTypeInfoKind.Object or JsonTypeInfoKind.Dictionary })
            {
                Walk(member.Value, section, name + ".", unknown);
            }
        }
    }
}
