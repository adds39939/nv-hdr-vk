using System.Text.Json;

namespace NvHdrVk.Core.Install;

/// <summary>
/// Where the Vulkan layer is installed and what its manifest says. Pure: paths and text only; the files are copied and
/// read by whoever calls this.
/// </summary>
public static class LayerInstall
{
    /// <summary>The layer's name to the Vulkan loader.</summary>
    public const string LayerName = "VK_LAYER_NVHDRVK_sdr_to_hdr";

    /// <summary>nv-vfg-vk's layer, which generates frames between a game's: with both, it goes above this one.</summary>
    public const string FrameGenerationLayerName = "VK_LAYER_NVVFGVK_frame_generation";

    /// <summary>
    /// A game's launch options for nv-vfg-vk's layer and this one at once: frames are generated from the game's, and
    /// this layer converts each of them to HDR. Turned on by their own variables, which of the two is nearer the game
    /// is chance: the loader takes implicit layers in the order the file system lists their manifests, and inside the
    /// Steam Runtime's container every manifest is in one directory. A layer named in <c>VK_INSTANCE_LAYERS</c> goes
    /// below every implicit one, in the order named, so this one named there is always below nv-vfg-vk's; what the
    /// variable held before (layers the user names for every game) follows it.
    /// </summary>
    public const string WithFrameGenerationLaunchOptions = $"NV_VFG_VK=1 VK_INSTANCE_LAYERS={LayerName}:$VK_INSTANCE_LAYERS %command%";

    public const string LibraryFileName = "libVkLayer_nvhdrvk.so";

    /// <summary>
    /// The command-line program as installed beside the library. The layer runs it (<c>nvhdr build-table</c>) to have
    /// TrueHDR's tables built outside the game's process.
    /// </summary>
    public const string BuilderFileName = "nvhdr";

    /// <summary>Dear ImGui's library, which draws the menu: beside the layer where it is built and where it is installed.</summary>
    public const string MenuLibraryFileName = "cimgui.so";

    /// <summary>64-bit only: there is no 32-bit layer, and a 32-bit loader skips a manifest whose <c>library_arch</c> is 64.</summary>
    public const string ManifestFileName = "nvhdrvk.x86_64.json";

    /// <summary>The environment variable that turns the layer on for a game, with the value 1.</summary>
    public const string EnableVariable = "NV_HDR_VK";

    /// <summary>The environment variable that keeps it off whatever else is set, with the value 1.</summary>
    public const string DisableVariable = "DISABLE_NV_HDR_VK";

    /// <summary>What the manifest template has where the library's path goes.</summary>
    public const string LibraryPathPlaceholder = "@LIBRARY_PATH@";

    /// <summary>
    /// The manifest for a library at <paramref name="libraryPath"/>, from the template in <c>native/layer</c>. The path
    /// is absolute: the loader would otherwise look for the library relative to the manifest or on its search path.
    /// </summary>
    public static string RenderManifest(string template, string libraryPath)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentException.ThrowIfNullOrEmpty(libraryPath);
        if (!Path.IsPathFullyQualified(libraryPath))
        {
            throw new ArgumentException("The layer library's path must be absolute.", nameof(libraryPath));
        }

        if (!template.Contains(LibraryPathPlaceholder, StringComparison.Ordinal))
        {
            throw new ArgumentException($"The manifest template has no {LibraryPathPlaceholder}.", nameof(template));
        }

        // The path goes inside a JSON string: quotes, backslashes and anything else that needs it are escaped.
        var escaped = JsonEncodedText.Encode(libraryPath, System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping).ToString();
        return template.Replace(LibraryPathPlaceholder, escaped, StringComparison.Ordinal);
    }

    /// <summary>What an installed manifest says, or why it cannot be used.</summary>
    public static LayerManifest ReadManifest(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("layer", out var layer) || layer.ValueKind != JsonValueKind.Object)
            {
                return new LayerManifest(null, null, null, "it has no \"layer\" object");
            }

            var name = Text(layer, "name");
            var library = Text(layer, "library_path");
            var api = Text(layer, "api_version");
            // A manifest an older version wrote is turned on by another variable: the layer would never load.
            var enabled = layer.TryGetProperty("enable_environment", out var enable) && enable.ValueKind == JsonValueKind.Object
                && Text(enable, EnableVariable) == "1";
            var error = name != LayerName ? $"it describes {name ?? "no layer"}, not {LayerName}"
                : string.IsNullOrEmpty(library) ? "it has no library_path"
                : !enabled ? $"it is not turned on by {EnableVariable}=1, so an older version wrote it"
                : null;
            return new LayerManifest(name, library, api, error);
        }
        catch (JsonException e)
        {
            return new LayerManifest(null, null, null, $"it is not valid JSON: {e.Message}");
        }
    }

    /// <summary>
    /// The names of the layers any layer's manifest describes: one under "layer", or several under "layers". Empty
    /// when the text is not a manifest.
    /// </summary>
    public static IReadOnlyList<string> ManifestLayerNames(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        var names = new List<string>();
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return names;
            }

            if (document.RootElement.TryGetProperty("layer", out var layer) && layer.ValueKind == JsonValueKind.Object && Text(layer, "name") is { Length: > 0 } one)
            {
                names.Add(one);
            }

            if (document.RootElement.TryGetProperty("layers", out var layers) && layers.ValueKind == JsonValueKind.Array)
            {
                foreach (var each in layers.EnumerateArray())
                {
                    if (each.ValueKind == JsonValueKind.Object && Text(each, "name") is { Length: > 0 } name)
                    {
                        names.Add(name);
                    }
                }
            }
        }
        catch (JsonException)
        {
            // Not a manifest: no names.
        }

        return names;
    }

    private static string? Text(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}

/// <summary>The parts of a layer manifest that matter here. <see cref="Error"/> is null when it is this layer's and usable.</summary>
public readonly record struct LayerManifest(string? Name, string? LibraryPath, string? ApiVersion, string? Error);
