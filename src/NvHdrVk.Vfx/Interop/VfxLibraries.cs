using System.Reflection;
using System.Runtime.InteropServices;
using NvHdrVk.Core.Sdk;

namespace NvHdrVk.Vfx.Interop;

/// <summary>
/// Loads the VFX SDK and the TrueHDR feature from where <see cref="SdkLocator"/> found them, without
/// <c>LD_LIBRARY_PATH</c>.
/// <para>
/// <b>How the SDK finds its parts</b> (SDK 1.3.0.0, seen with <c>LD_DEBUG=libs</c>): the dispatcher
/// <c>libVideoFX.so</c> opens <c>libVideoFXLocal.so</c> by bare name, and that opens the feature
/// <c>libnvVFXTrueHDR.so</c>, also by bare name: neither looks beside itself. Their dependencies
/// (<c>libcudart.so.12</c>, <c>libnpp*.so.12</c>, <c>libcudnn.so.9</c>, <c>libNVCVImage.so</c>,
/// <c>libnvngxruntime.so</c>) are plain <c>DT_NEEDED</c> sonames with no usable run path. A bare name is satisfied by
/// an object already loaded with that soname, so loading every file by absolute path, dependencies first, makes all
/// those lookups find what is already in the process. <c>LD_LIBRARY_PATH</c> could not be used instead: the loader
/// reads it once, at process start, and inside a game it is the game's.
/// </para>
/// <para>
/// Order: the CUDA 12 runtime, NPP and cuDNN from <c>VideoFX/external/cuda/lib</c> (the copies NVIDIA ships with the
/// SDK; one that is absent there is loaded by soname from the system), then <c>libNVCVImage.so</c>,
/// <c>libnvngxruntime.so</c>, <c>libVideoFXLocal.so</c>, <c>libVideoFX.so</c> and the feature's
/// <c>libnvVFXTrueHDR.so</c>. <c>libcuda.so.1</c> and <c>libnvidia-ngx.so.1</c> come from the driver. The NGX runtime
/// opens the feature's <c>libnvidia-ngx-truehdr.so</c> itself when the effect is loaded.
/// </para>
/// <para>
/// A location whose files are missing is refused before anything is loaded, so another can be tried. Once loading
/// has started the outcome is final for the process: libraries cannot be unloaded safely.
/// </para>
/// </summary>
internal static class VfxLibraries
{
    private static readonly Lock _gate = new();
    private static readonly List<string> _loaded = [];

    // Registered by the type's own initialisation, never under _gate: VfxNative's static constructor calls
    // EnsureResolver, and a load holding _gate calls into VfxNative, so taking _gate there could deadlock two threads.
    private static readonly bool _resolverRegistered = Register();
    private static int _published;
    private static bool _committed;
    private static nint _effects;
    private static nint _image;
    private static nint _local;
    private static string? _failure;
    private static SdkLocation? _location;
    private static uint _version;

    /// <summary>True once the SDK is loaded and fully set up (version read, logger installed): published last.</summary>
    internal static bool IsLoaded => Volatile.Read(ref _published) != 0;

    internal static SdkLocation? Location
    {
        get
        {
            lock (_gate)
            {
                return _location;
            }
        }
    }

    internal static uint RawVersion => _version;

    /// <summary>True when libVideoFXLocal.so was loaded on its own (Linux), so the logger can be configured there.</summary>
    internal static bool HasLocalBackend => _local != 0;

    internal static IReadOnlyList<string> LoadedFiles
    {
        get
        {
            lock (_gate)
            {
                return [.. _loaded];
            }
        }
    }

    /// <summary>The CUDA runtime libraries the SDK needs, in load order (they come with the SDK in external/cuda/lib).</summary>
    internal static readonly string[] RuntimeLibraries = [.. SdkSubset.RuntimeLibraries];

    internal static readonly string[] SdkLibraries = [.. SdkSubset.CoreLibraries];

    internal const string FeatureLibrary = "libnvVFXTrueHDR.so";

    /// <summary>Makes sure the resolver is registered (it is, by the type's initialisation; this only triggers that).</summary>
    internal static void EnsureResolver() => _ = _resolverRegistered;

    private static bool Register()
    {
        NativeLibrary.SetDllImportResolver(typeof(VfxLibraries).Assembly, Resolve);
        return true;
    }

    /// <summary>Files of <paramref name="location"/> that must exist before loading starts; empty when all do.</summary>
    internal static List<string> MissingFiles(SdkLocation location)
    {
        var missing = new List<string>();
        foreach (var path in RequiredFiles(location))
        {
            if (!File.Exists(path))
            {
                missing.Add(path);
            }
        }

        return missing;
    }

    internal static IEnumerable<string> RequiredFiles(SdkLocation location)
    {
        foreach (var name in SdkLibraries)
        {
            yield return Path.Combine(location.CoreLibraryDirectory, name);
        }

        yield return Path.Combine(location.FeatureLibraryDirectory, FeatureLibrary);
    }

    /// <summary>
    /// Loads the SDK from <paramref name="location"/> once per process. True when it is loaded (now or earlier from the
    /// same directory). False with a one-line <paramref name="reason"/> when it is not there or failed to load.
    /// </summary>
    internal static bool TryLoad(SdkLocation location, out string? reason)
    {
        // One spelling for a directory, so that the same place named again (a trailing separator, a relative path)
        // is recognised as the same place.
        location = location with { CoreDirectory = Normalise(location.CoreDirectory), FeatureDirectory = Normalise(location.FeatureDirectory) };
        lock (_gate)
        {
            if (_committed)
            {
                if (IsLoaded)
                {
                    var same = string.Equals(_location!.CoreDirectory, location.CoreDirectory, StringComparison.Ordinal) &&
                               string.Equals(_location.FeatureDirectory, location.FeatureDirectory, StringComparison.Ordinal);
                    reason = same ? null : $"the VFX SDK is already loaded from {_location.CoreDirectory} in this process; it cannot be replaced by {location.CoreDirectory}";
                    return same;
                }

                reason = _failure;
                return false;
            }

            if (!OperatingSystem.IsLinux())
            {
                reason = "TrueHDR is only used on Linux here";
                return false;
            }

            var missing = MissingFiles(location);
            if (missing.Count > 0)
            {
                reason = $"the VFX SDK at {Describe(location)} is incomplete: {string.Join(", ", missing.Select(Path.GetFileName))} not found";
                return false;
            }

            // From here the outcome is final for the process.
            _committed = true;
            _location = location;
            try
            {
                LoadAll(location);
            }
            catch (Exception e)
            {
                // Whatever went wrong, the process has tried: the reason is kept for everyone who asks later.
                _failure = $"cannot load the VFX SDK from {Describe(location)}: {OneLine(e.Message)}";
                _effects = 0;
                _image = 0;
                _local = 0;
                reason = _failure;
                return false;
            }

            reason = null;
            return true;
        }
    }

    private static string Normalise(string directory) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));

    private static unsafe void LoadAll(SdkLocation location)
    {
        foreach (var name in RuntimeLibraries)
        {
            var bundled = Path.Combine(location.CudaLibraryDirectory, name);
            if (File.Exists(bundled))
            {
                _ = Load(bundled);
            }
            else
            {
                // Not shipped beside the SDK (a system-wide CUDA 12 runtime): by soname, from the system's path.
                _ = NativeLibrary.Load(name, typeof(VfxLibraries).Assembly, DllImportSearchPath.SafeDirectories);
                _loaded.Add(name + " (system)");
            }
        }

        var image = Load(Path.Combine(location.CoreLibraryDirectory, "libNVCVImage.so"));
        _ = Load(Path.Combine(location.CoreLibraryDirectory, "libnvngxruntime.so"));
        _local = Load(Path.Combine(location.CoreLibraryDirectory, "libVideoFXLocal.so"));
        var effects = Load(Path.Combine(location.CoreLibraryDirectory, "libVideoFX.so"));
        _ = Load(Path.Combine(location.FeatureLibraryDirectory, FeatureLibrary));

        VfxFrameCalls.Resolve(effects, image);
        _image = image;
        // The resolver hands these out from now on; IsLoaded is published only once everything below has been set up.
        Volatile.Write(ref _effects, effects);

        uint version = 0;
        var status = VfxNative.NvVFX_GetVersion(&version);
        if (status != NvCVStatus.Success)
        {
            throw new InvalidOperationException($"NvVFX_GetVersion failed: {status}");
        }

        _version = version;
        VfxLog.Install();
        Volatile.Write(ref _published, 1);
    }

    private static nint Load(string path)
    {
        var handle = NativeLibrary.Load(path);
        _loaded.Add(path);
        return handle;
    }

    private static nint Resolve(string libraryName, Assembly assembly, DllImportSearchPath? searchPath) => libraryName switch
    {
        VfxNative.Effects => Volatile.Read(ref _effects),
        VfxNative.Image => Volatile.Read(ref _image),
        VfxNative.Local => Volatile.Read(ref _local),
        _ => 0,
    };

    private static string Describe(SdkLocation location) => $"{location.CoreDirectory} ({SdkLocator.Describe(location.Source)})";

    private static string OneLine(string text) => text.ReplaceLineEndings(" ").Trim();
}
