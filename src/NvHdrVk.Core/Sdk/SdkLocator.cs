namespace NvHdrVk.Core.Sdk;

/// <summary>The places the SDK is looked for, in the order they are tried.</summary>
public enum SdkSource
{
    /// <summary>The <c>NV_HDR_VK_SDK</c> environment variable.</summary>
    Environment,

    /// <summary><c>sdk.path</c> in the settings file.</summary>
    Settings,

    /// <summary>The copy under the data directory that <c>nvhdr install</c> makes.</summary>
    Installed,

    /// <summary><c>lib/</c> of a development checkout above the running binary.</summary>
    Checkout,

    /// <summary>Where NVIDIA's own installer puts it.</summary>
    System,
}

/// <summary>Where a usable NVIDIA VFX SDK with the TrueHDR feature is.</summary>
/// <param name="CoreDirectory">The SDK core: the directory NVIDIA calls <c>VideoFX</c>, holding <c>lib/</c> and <c>external/</c>. Absolute.</param>
/// <param name="FeatureDirectory">The TrueHDR feature: <c>nvvfxtruehdr</c>, holding <c>lib/</c>. Absolute.</param>
/// <param name="Source">Which of the places looked in it came from.</param>
public sealed record SdkLocation(string CoreDirectory, string FeatureDirectory, SdkSource Source)
{
    /// <summary><c>libVideoFX.so</c>, <c>libVideoFXLocal.so</c>, <c>libNVCVImage.so</c>, <c>libnvngxruntime.so</c>.</summary>
    public string CoreLibraryDirectory => Path.Combine(CoreDirectory, "lib");

    /// <summary>The CUDA 12 runtime and NPP libraries the SDK brings with it.</summary>
    public string CudaLibraryDirectory => Path.Combine(CoreDirectory, "external", "cuda", "lib");

    /// <summary><c>libnvVFXTrueHDR.so</c> and the NGX feature library.</summary>
    public string FeatureLibraryDirectory => Path.Combine(FeatureDirectory, "lib");

    /// <summary><c>libnvVFXTrueHDR.so</c>: the file a TrueHDR table is stamped with (<c>NvHdrVk.Core.TrueHdr.TableSdkStamp</c>).</summary>
    public string FeatureLibrary => Path.Combine(FeatureLibraryDirectory, SdkLocator.FeatureLibraryName);

    /// <summary>The feature's C header, when the full SDK (not the installed run-time subset) is there.</summary>
    public string FeatureHeader => Path.Combine(FeatureDirectory, "include", "nvVFXTrueHDR.h");
}

/// <summary>One place the SDK was looked for, and what was missing there (null: it was complete).</summary>
/// <param name="Source">Which place.</param>
/// <param name="Directory">The directory looked in.</param>
/// <param name="Missing">What was not there, or null when the SDK there is complete.</param>
public readonly record struct SdkCandidate(SdkSource Source, string Directory, string? Missing)
{
    /// <summary>The user named this directory (environment or settings), so its being unusable is worth telling them.</summary>
    public bool Stated => Source is SdkSource.Environment or SdkSource.Settings;
}

/// <summary>The outcome of a search: where the SDK is, if anywhere, and every place that was tried, in order.</summary>
public sealed record SdkSearch(SdkLocation? Location, IReadOnlyList<SdkCandidate> Tried);

/// <summary>
/// Finds the SDK. Looked for, in order: the <c>NV_HDR_VK_SDK</c> environment variable, the settings file's
/// <c>sdk.path</c>, the copy <c>nvhdr install</c> makes under the data directory, <c>lib/</c> of a development checkout above the
/// running binary, then NVIDIA's own installer location. The first complete one wins; an incomplete one is skipped,
/// not an error. Only absolute paths are used: the SDK is loaded by absolute path, and inside a game the working
/// directory is the game's.
/// <para>
/// A directory is accepted in either of two shapes: the parent that holds <c>VideoFX/</c> and <c>nvvfxtruehdr/</c> side
/// by side (how <c>scripts/fetch-sdk.sh</c> and <c>nvhdr install</c> lay it out), or the <c>VideoFX</c> directory itself
/// with the feature under <c>features/nvvfxtruehdr</c> (NVIDIA's installer layout).
/// </para>
/// Pure path logic: the file system is reached only through <c>fileExists</c>.
/// </summary>
public static class SdkLocator
{
    /// <summary>Where NVIDIA's installer puts the SDK on Linux.</summary>
    public const string SystemDirectory = "/usr/local/VideoFX";

    /// <summary>False where <see cref="SystemDirectory"/> is not a path at all (Windows): it is not looked in there.</summary>
    public static bool HasSystemDirectory => Path.IsPathFullyQualified(SystemDirectory);
    public const string FeatureName = "nvvfxtruehdr";

    /// <summary>The TrueHDR feature's own library, in the feature's <c>lib/</c>.</summary>
    public const string FeatureLibraryName = "libnvVFXTrueHDR.so";

    /// <summary>The file that marks the root of a checkout of this project.</summary>
    public const string CheckoutMarker = "NvHdrVk.slnx";

    private const string CoreName = "VideoFX";
    private const int MaxLevelsUp = 8;

    private static readonly string[] CoreLibraries = ["libVideoFX.so", "libVideoFXLocal.so", "libNVCVImage.so", "libnvngxruntime.so"];
    private static readonly string[] FeatureLibraries = [FeatureLibraryName];

    /// <summary>
    /// The first place, in order of precedence, that holds a usable SDK: <paramref name="environmentPath"/> (the
    /// <c>NV_HDR_VK_SDK</c> variable), <paramref name="sdkPathSetting"/> (the <c>sdk.path</c> setting's value, not the
    /// settings file's path), <paramref name="installedDirectory"/>, a checkout's <c>lib/</c> above
    /// <paramref name="baseDirectory"/>, then NVIDIA's installer location. Every place tried is in the result.
    /// </summary>
    public static SdkSearch Find(string? environmentPath, string? sdkPathSetting, string? installedDirectory, string? baseDirectory, Func<string, bool> fileExists)
    {
        ArgumentNullException.ThrowIfNull(fileExists);
        var tried = new List<SdkCandidate>();

        var location = Try(SdkSource.Environment, environmentPath, fileExists, tried)
            ?? Try(SdkSource.Settings, sdkPathSetting, fileExists, tried)
            ?? Try(SdkSource.Installed, installedDirectory, fileExists, tried)
            ?? TryCheckout(baseDirectory, fileExists, tried)
            ?? (HasSystemDirectory ? Try(SdkSource.System, SystemDirectory, fileExists, tried) : null);
        return new SdkSearch(location, tried);
    }

    /// <summary>
    /// The SDK at <paramref name="directory"/>, a place somebody named (in either shape); null with what is
    /// <paramref name="missing"/> when it is not a usable one. Nowhere else is looked in.
    /// </summary>
    public static SdkLocation? At(string directory, Func<string, bool> fileExists, out string? missing)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentNullException.ThrowIfNull(fileExists);
        var tried = new List<SdkCandidate>();
        var location = Try(SdkSource.Environment, directory, fileExists, tried);
        missing = location is null ? tried.Count > 0 ? tried[^1].Missing : "it is not there" : null;
        return location;
    }

    /// <summary>A place as words for a sentence: "found through ...", "from ...".</summary>
    public static string Describe(SdkSource source) => source switch
    {
        SdkSource.Environment => "the NV_HDR_VK_SDK environment variable",
        SdkSource.Settings => "sdk.path in the settings file",
        SdkSource.Installed => "the installed copy",
        SdkSource.Checkout => "a development checkout's lib/",
        SdkSource.System => "NVIDIA's installer location",
        _ => "an unknown place",
    };

    /// <summary>
    /// The version in the feature's header, from the line <c>#define NVVFXTRUEHDR_VERSION "1.3.0.0"</c>, or null. Only
    /// that definition counts: not the name in a comment, nor a longer name that starts the same.
    /// </summary>
    public static string? ReadFeatureVersion(string? headerText)
    {
        const string Name = "NVVFXTRUEHDR_VERSION";
        if (headerText is null)
        {
            return null;
        }

        foreach (var whole in headerText.AsSpan().EnumerateLines())
        {
            var line = whole.TrimStart();
            if (!line.StartsWith('#'))
            {
                continue;
            }

            line = line[1..].TrimStart();
            if (!line.StartsWith("define", StringComparison.Ordinal))
            {
                continue;
            }

            var afterDefine = line["define".Length..];
            line = afterDefine.TrimStart();
            if (line.Length == afterDefine.Length || !line.StartsWith(Name, StringComparison.Ordinal))
            {
                continue;
            }

            var afterName = line[Name.Length..];
            line = afterName.TrimStart();
            if (line.Length == afterName.Length || !line.StartsWith('"'))
            {
                continue;
            }

            var close = line[1..].IndexOf('"');
            if (close > 0)
            {
                return line.Slice(1, close).ToString();
            }
        }

        return null;
    }

    private static SdkLocation? Try(SdkSource source, string? directory, Func<string, bool> fileExists, List<SdkCandidate> tried)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return null;
        }

        if (!Path.IsPathFullyQualified(directory))
        {
            tried.Add(new SdkCandidate(source, directory, "it is not an absolute path"));
            return null;
        }

        string core;
        string[] features;
        if (fileExists(Path.Combine(directory, CoreName, "lib", CoreLibraries[0])))
        {
            core = Path.Combine(directory, CoreName);
            features = [Path.Combine(directory, FeatureName), Path.Combine(core, "features", FeatureName)];
        }
        else if (fileExists(Path.Combine(directory, "lib", CoreLibraries[0])))
        {
            core = Path.TrimEndingDirectorySeparator(directory);
            var parent = Path.GetDirectoryName(core);
            features = parent is null
                ? [Path.Combine(core, "features", FeatureName)]
                : [Path.Combine(core, "features", FeatureName), Path.Combine(parent, FeatureName)];
        }
        else
        {
            tried.Add(new SdkCandidate(source, directory, $"no {CoreName}/lib/{CoreLibraries[0]} or lib/{CoreLibraries[0]}"));
            return null;
        }

        foreach (var library in CoreLibraries)
        {
            if (!fileExists(Path.Combine(core, "lib", library)))
            {
                tried.Add(new SdkCandidate(source, directory, $"the SDK core is incomplete: no lib/{library}"));
                return null;
            }
        }

        foreach (var feature in features)
        {
            var complete = true;
            foreach (var library in FeatureLibraries)
            {
                complete &= fileExists(Path.Combine(feature, "lib", library));
            }

            if (complete)
            {
                tried.Add(new SdkCandidate(source, directory, null));
                return new SdkLocation(core, feature, source);
            }
        }

        tried.Add(new SdkCandidate(source, directory, $"the SDK core is there but the TrueHDR feature is not: no {FeatureName}/lib/{FeatureLibraries[0]}"));
        return null;
    }

    private static SdkLocation? TryCheckout(string? baseDirectory, Func<string, bool> fileExists, List<SdkCandidate> tried)
    {
        if (string.IsNullOrWhiteSpace(baseDirectory) || !Path.IsPathFullyQualified(baseDirectory))
        {
            return null;
        }

        // Walk up from the binary (artifacts/bin/..., or the repository root itself) to the root of a checkout of this
        // project. A lib/ directory that merely happens to be above the binary is not looked in.
        var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(baseDirectory));
        for (var level = 0; level <= MaxLevelsUp && directory is not null; level++)
        {
            if (fileExists(Path.Combine(directory, CheckoutMarker)))
            {
                return Try(SdkSource.Checkout, Path.Combine(directory, "lib"), fileExists, tried);
            }

            directory = Path.GetDirectoryName(directory);
        }

        return null;
    }
}
