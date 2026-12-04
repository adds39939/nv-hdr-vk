namespace NvHdrVk.Core.Sdk;

/// <summary>A file of the SDK that TrueHDR needs at run time, and where an installed copy of it goes.</summary>
/// <param name="Source">The file in the SDK as it was downloaded (it may be a link to the file that has the bytes).</param>
/// <param name="Target">Where it goes, relative to the directory the copy is kept in.</param>
public readonly record struct SdkFile(string Source, string Target);

/// <summary>
/// The part of NVIDIA's VFX SDK that TrueHDR loads: about 120 MiB of the whole SDK's 4.3 GB. <c>nvhdr install</c> copies it under the home directory, which is all of the host that the Steam
/// Runtime's container shares, laid out as NVIDIA's installer does, which <see cref="SdkLocator"/> accepts and the
/// SDK itself needs: the feature under the core's <c>features/</c>, where the SDK looks for it by name (a feature
/// that is only beside the core is not found: <c>NVCV_ERR_FEATURENOTFOUND</c>).
/// <para>
/// Each library is copied under the name it is loaded by (<c>libcudart.so.12</c>, not the
/// <c>libcudart.so.12.8.90</c> that name links to), so the copy has no links in it. NVIDIA's licence for the feature
/// goes with it; nothing of the copy leaves the user's machine.
/// </para>
/// </summary>
public static class SdkSubset
{
    /// <summary>The file in a copy that says <c>nvhdr install</c> made it, and so may replace and remove it.</summary>
    public const string MarkerFileName = ".installed-by-nvhdr";

    /// <summary>The SDK's own libraries, in the order they are loaded.</summary>
    public static IReadOnlyList<string> CoreLibraries { get; } = ["libNVCVImage.so", "libnvngxruntime.so", "libVideoFXLocal.so", "libVideoFX.so"];

    /// <summary>The CUDA runtime libraries the SDK needs and brings (<c>external/cuda/lib</c>), in load order.</summary>
    public static IReadOnlyList<string> RuntimeLibraries { get; } =
    [
        "libcudart.so.12", "libnppc.so.12", "libnppial.so.12", "libnppicc.so.12", "libnppidei.so.12", "libnppig.so.12", "libcudnn.so.9",
    ];

    private const string CoreName = "VideoFX";

    /// <summary>Where the feature is in a copy, relative to the copy's directory.</summary>
    public static string FeatureDirectory { get; } = Path.Combine(CoreName, "features", SdkLocator.FeatureName);

    /// <summary>
    /// The files of the SDK at <paramref name="location"/> that a copy holds. The feature's libraries, header and
    /// licence are whatever its directories hold (NGX's part of the feature has its version in its name), which
    /// <paramref name="filesIn"/> lists: a directory's files by full path, none for a directory that is not there.
    /// </summary>
    public static IReadOnlyList<SdkFile> Files(SdkLocation location, Func<string, IEnumerable<string>> filesIn)
    {
        ArgumentNullException.ThrowIfNull(location);
        ArgumentNullException.ThrowIfNull(filesIn);
        var files = new List<SdkFile>();
        foreach (var name in CoreLibraries)
        {
            files.Add(new(Path.Combine(location.CoreLibraryDirectory, name), Path.Combine(CoreName, "lib", name)));
        }

        foreach (var name in RuntimeLibraries)
        {
            files.Add(new(Path.Combine(location.CudaLibraryDirectory, name), Path.Combine(CoreName, "external", "cuda", "lib", name)));
        }

        foreach (var file in filesIn(location.FeatureLibraryDirectory).Order(StringComparer.Ordinal))
        {
            if (Path.GetFileName(file).StartsWith("lib", StringComparison.Ordinal))
            {
                files.Add(new(file, Path.Combine(FeatureDirectory, "lib", Path.GetFileName(file))));
            }
        }

        // The feature's header says its version (nvhdr doctor reads it). NVIDIA's wheel has no headers.
        foreach (var file in filesIn(Path.Combine(location.FeatureDirectory, "include")).Order(StringComparer.Ordinal))
        {
            files.Add(new(file, Path.Combine(FeatureDirectory, "include", Path.GetFileName(file))));
        }

        foreach (var file in filesIn(Path.Combine(location.FeatureDirectory, "license")).Order(StringComparer.Ordinal))
        {
            files.Add(new(file, Path.Combine(FeatureDirectory, "license", Path.GetFileName(file))));
        }

        return files;
    }
}
