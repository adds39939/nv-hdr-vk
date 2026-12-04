using NvHdrVk.Core.Sdk;
using NvHdrVk.Vfx.Interop;

namespace NvHdrVk.Vfx;

/// <summary>
/// The NVIDIA VFX SDK in this process: loaded once from where <see cref="SdkLocator"/> found it (see
/// <see cref="VfxLibraries"/> for how, without <c>LD_LIBRARY_PATH</c>). A machine without the SDK simply reports it
/// unavailable with a reason; nothing here throws for that except <see cref="EnsureLoaded"/>.
/// </summary>
public static class VfxSdk
{
    /// <summary>True once the SDK has been loaded in this process.</summary>
    public static bool IsLoaded => VfxLibraries.IsLoaded;

    /// <summary>Where the SDK was loaded from (or the attempt that failed); null before any attempt that got that far.</summary>
    public static SdkLocation? Location => VfxLibraries.Location;

    /// <summary>The SDK version, e.g. "1.3.0", once loaded.</summary>
    public static string? Version
    {
        get
        {
            if (!IsLoaded)
            {
                return null;
            }

            var v = VfxLibraries.RawVersion;
            return $"{v >> 24}.{(v >> 16) & 0xFF}.{(v >> 8) & 0xFF}";
        }
    }

    /// <summary>The libraries loaded, in order, by absolute path (or by soname when taken from the system).</summary>
    public static IReadOnlyList<string> LoadedLibraries => VfxLibraries.LoadedFiles;

    /// <summary>The SDK's latest log messages (warnings and errors), oldest first.</summary>
    public static IReadOnlyList<string> RecentLogMessages => VfxLog.Recent(16);

    /// <summary>
    /// Finds the SDK as <see cref="SdkLocator"/> does on this machine (the <c>NV_HDR_VK_SDK</c> variable, the
    /// <c>sdk.path</c> setting, the installed copy, a development checkout's <c>lib/</c>, NVIDIA's installer location)
    /// and loads it. False with a one-line reason when it is nowhere or cannot be loaded.
    /// </summary>
    /// <param name="reason">Why it was not loaded; null when it was.</param>
    /// <param name="sdkPathSetting">The value of the <c>sdk.path</c> setting (<c>SettingsFile.Sdk.Path</c>), not the settings file's path.</param>
    /// <param name="installedDirectory">Where <c>nvhdr install</c> puts its copy (<c>SettingsPaths.InstalledSdkDirectory</c>).</param>
    public static bool TryLoad(out string? reason, string? sdkPathSetting = null, string? installedDirectory = null)
    {
        var search = SdkLocator.Find(
            Environment.GetEnvironmentVariable("NV_HDR_VK_SDK"), sdkPathSetting, installedDirectory, AppContext.BaseDirectory, File.Exists);
        if (search.Location is null)
        {
            reason = Describe(search);
            return false;
        }

        return TryLoad(search.Location, out reason);
    }

    /// <summary>Why a search found nothing, in one line: the place the user named first, else a hint.</summary>
    public static string Describe(SdkSearch search)
    {
        ArgumentNullException.ThrowIfNull(search);
        foreach (var candidate in search.Tried)
        {
            if (candidate.Stated)
            {
                return $"the NVIDIA VFX SDK is not usable at {candidate.Directory} ({SdkLocator.Describe(candidate.Source)}): {candidate.Missing}";
            }
        }

        return "the NVIDIA VFX SDK with the TrueHDR feature was not found: 'nvhdr install' from a release installs it, or run nvhdr settings set sdk.path <the directory that holds VideoFX and nvvfxtruehdr>, or set NV_HDR_VK_SDK to it";
    }

    /// <summary>
    /// Loads the SDK at <paramref name="location"/>, once per process. A directory missing the SDK's files is refused
    /// without loading anything (another may be tried). Once loading has started the outcome is final for the
    /// process: a later call returns the same result, and a different directory is refused while one is loaded.
    /// </summary>
    public static bool TryLoad(SdkLocation location, out string? reason)
    {
        ArgumentNullException.ThrowIfNull(location);
        return VfxLibraries.TryLoad(location, out reason);
    }

    /// <summary>Files of <paramref name="location"/> that are missing (nothing is loaded); empty when it looks complete.</summary>
    public static IReadOnlyList<string> MissingFiles(SdkLocation location)
    {
        ArgumentNullException.ThrowIfNull(location);
        return VfxLibraries.MissingFiles(location);
    }

    /// <summary>Throws <see cref="VfxUnavailableException"/> unless the SDK has been loaded.</summary>
    public static void EnsureLoaded()
    {
        if (!IsLoaded)
        {
            throw new VfxUnavailableException("The NVIDIA VFX SDK has not been loaded: call VfxSdk.TryLoad first.");
        }
    }
}
