using NvHdrVk.Core.Sdk;
using NvHdrVk.Core.Settings;
using NvHdrVk.Cuda;
using NvHdrVk.Vfx;

namespace NvHdrVk.Cli;

/// <summary>What stands between a command and TrueHDR, by kind: a command that reports through its exit code tells them apart.</summary>
internal enum TrueHdrObstacle
{
    None,

    /// <summary>The SDK's files are not all there, or this is not Linux.</summary>
    Sdk,

    /// <summary>CUDA does not start, there is no CUDA device, or the GPU's context cannot be had.</summary>
    Gpu,

    /// <summary>The SDK's files are there and do not load.</summary>
    Load,
}

/// <summary>
/// TrueHDR for a command: the settings in force, the SDK found as the layer finds it and loaded, and the GPU's CUDA
/// context. When any of that is not to be had, there is no session and a sentence says why.
/// </summary>
internal sealed class TrueHdrSession : IDisposable
{
    private TrueHdrSession(CudaContext context, HdrSettings settings, SdkLocation sdk)
    {
        Context = context;
        Settings = settings;
        Sdk = sdk;
    }

    public CudaContext Context { get; }

    /// <summary>The conversion settings: defaults, the settings file, the game's profile, <c>NV_HDR_VK_*</c> variables.</summary>
    public HdrSettings Settings { get; }

    public SdkLocation Sdk { get; }

    /// <summary>
    /// Where the SDK is, by the same search <c>nvhdr doctor</c> reports. Null with the reason when nowhere. A place
    /// the user named (<c>NV_HDR_VK_SDK</c>, <c>sdk.path</c>) that was passed over for another is added to
    /// <paramref name="notes"/>: they asked for that one and are getting this one.
    /// </summary>
    public static SdkLocation? FindSdk(CliHost host, SettingsFile file, EnvironmentOverrides environment, out string? reason, List<string>? notes = null)
    {
        var search = SdkLocator.Find(environment.SdkPath, file.Sdk.Path, host.Paths.InstalledSdkDirectory, host.BaseDirectory, host.System.FileExists);
        reason = search.Location is null ? VfxSdk.Describe(search) : null;
        if (search.Location is { } found && notes is not null)
        {
            foreach (var candidate in search.Tried)
            {
                if (candidate.Stated && candidate.Missing is not null)
                {
                    notes.Add($"the NVIDIA VFX SDK is not usable at {candidate.Directory} ({SdkLocator.Describe(candidate.Source)}): {candidate.Missing}; using the one found through {SdkLocator.Describe(found.Source)}");
                }
            }
        }

        return search.Location;
    }

    /// <summary>
    /// Loads the SDK at <paramref name="sdk"/> and takes the first GPU's context. Null with the reason when the SDK is
    /// incomplete, there is no CUDA device, or the SDK does not load.
    /// </summary>
    public static TrueHdrSession? TryOpen(SdkLocation sdk, in HdrSettings settings, out string? reason) =>
        TryOpen(sdk, settings, out reason, out _);

    /// <summary>As <see cref="TryOpen(SdkLocation, in HdrSettings, out string?)"/>, also saying what kind of thing was in the way.</summary>
    public static TrueHdrSession? TryOpen(SdkLocation sdk, in HdrSettings settings, out string? reason, out TrueHdrObstacle obstacle)
    {
        obstacle = TrueHdrObstacle.Sdk;
        if (!OperatingSystem.IsLinux())
        {
            reason = "TrueHDR is used on Linux only";
            return null;
        }

        // Before anything is loaded: a directory that only looks like an SDK is reported as that.
        var missing = VfxSdk.MissingFiles(sdk);
        if (missing.Count > 0)
        {
            reason = $"the NVIDIA VFX SDK at {sdk.CoreDirectory} is incomplete: {missing[0]} is missing{(missing.Count > 1 ? $" (and {missing.Count - 1} more)" : "")}";
            return null;
        }

        obstacle = TrueHdrObstacle.Gpu;
        if (!CudaDriver.TryInitialize(out reason))
        {
            reason = $"CUDA is not usable: {reason}";
            return null;
        }

        if (CudaDriver.DeviceCount == 0)
        {
            reason = "there is no CUDA device: TrueHDR needs an NVIDIA RTX GPU";
            return null;
        }

        if (!VfxSdk.TryLoad(sdk, out reason))
        {
            obstacle = TrueHdrObstacle.Load;
            return null;
        }

        try
        {
            var session = new TrueHdrSession(CudaContext.RetainPrimary(), settings, sdk);
            obstacle = TrueHdrObstacle.None;
            return session;
        }
        catch (CudaException e)
        {
            reason = $"the GPU's CUDA context cannot be had: {e.Message}";
            return null;
        }
    }

    /// <summary>
    /// Settings, SDK and GPU for a command that takes <c>--settings</c> and <c>--game</c>. Null after saying why on the
    /// error stream. <paramref name="namedSettings"/> is the file <c>--settings</c> named, null for the user's own.
    /// </summary>
    public static TrueHdrSession? Open(CliHost host, string? namedSettings, string? game)
    {
        var settingsPath = namedSettings ?? host.Paths.SettingsFile;
        var loaded = SettingsStore.Load(settingsPath);
        var notes = new List<string>();
        if (loaded.Error is not null)
        {
            host.Error.WriteLine($"nvhdr: {settingsPath} is not usable, so the defaults apply: {loaded.Error}");
        }
        else if (namedSettings is not null && !loaded.Exists)
        {
            // The user's own file not being there is the ordinary case; a file they named not being there is a mistake.
            notes.Add($"{namedSettings} does not exist, so the defaults apply");
        }

        var environment = EnvironmentOverrides.Parse(host.Environment, notes);
        var settings = SettingsResolver.ResolveHdr(loaded.File, SettingsCommand.Identity(game), environment, null, notes);
        var sdk = FindSdk(host, loaded.File, environment, out var reason, notes);
        foreach (var note in notes)
        {
            host.Error.WriteLine($"nvhdr: note: {note}");
        }

        var session = sdk is null ? null : TryOpen(sdk, settings, out reason);
        if (session is null)
        {
            host.Error.WriteLine($"nvhdr: TrueHDR cannot be used here: {reason}");
        }

        return session;
    }

    public void Dispose() => Context.Dispose();
}
