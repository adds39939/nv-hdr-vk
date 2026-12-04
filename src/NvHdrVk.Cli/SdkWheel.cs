using System.IO.Compression;
using System.Security.Cryptography;
using NvHdrVk.Core.Sdk;

namespace NvHdrVk.Cli;

/// <summary>
/// NVIDIA's <c>nvidia-vfx</c> Python wheel, which NVIDIA publishes on its own package index for anyone to download
/// without an account. The VFX SDK's run-time libraries, the TrueHDR feature and NVIDIA's licence terms are in it: the
/// same SDK 1.3.0.0 as NGC's download, eight of the libraries byte for byte, four relinked by the wheel's builder
/// against its renamed CUDA runtime, and that runtime CUDA 12.9's where NGC's is 12.8's. A picture converted with
/// either comes out the same, bit for bit.
/// <c>nvhdr install</c> and <c>nvhdr fetch-sdk</c> take what TrueHDR loads out of it, laid out as NGC's archives
/// unpack. Nothing of it is part of this project or of its releases: each user's machine downloads it from NVIDIA.
/// </summary>
internal static class SdkWheel
{
    /// <summary>A wheel to download: where it is, the SHA-256 and size it must have, and what it is, for messages.</summary>
    internal sealed record Pin(string Url, string Sha256, long Size, string Description);

    /// <summary>The wheel this build was written against and is tested with.</summary>
    public static Pin Pinned { get; } = new(
        "https://pypi.nvidia.com/nvidia-vfx/nvidia_vfx-0.2.0.0-cp312-abi3-manylinux_2_27_x86_64.manylinux_2_28_x86_64.whl",
        "0252866a7b798a6f92c8543443d88f716e8c5bbc6a7ddd77a2754728dada9fa8",
        443_100_523,
        "nvidia-vfx 0.2.0.0 (the VFX SDK 1.3.0.0, with TrueHDR)");

    private const string CoreName = "VideoFX";
    private const string FeatureLibrary = "libnvVFXTrueHDR.so";
    private const string FeatureNgxLibrary = "libnvidia-ngx-truehdr.so";
    private const string CudaRuntime = "libcudart.so.12";

    /// <summary>
    /// Where an entry of the wheel goes, relative to the unpacked SDK; null for one that is not taken. The core's
    /// libraries go in <c>VideoFX/lib</c>, the CUDA runtime, NPP and cuDNN in <c>VideoFX/external/cuda/lib</c>, and the
    /// feature beside the core, with NVIDIA's licence terms in its <c>license</c>: as NGC's archives unpack, which is
    /// what <see cref="SdkLocator"/> accepts.
    /// </summary>
    internal static string? WantedOf(string entry)
    {
        switch (FetchSdkCommand.Parts(entry))
        {
            case ["nvvfx", "libs", var name] when SdkSubset.CoreLibraries.Contains(name):
                return Path.Combine(CoreName, "lib", name);
            case ["nvvfx", "libs", var name] when SdkSubset.RuntimeLibraries.Contains(name):
                return Path.Combine(CoreName, "external", "cuda", "lib", name);
            case ["nvvfx", "libs", var name] when name == FeatureLibrary || name == FeatureNgxLibrary || name.StartsWith(FeatureNgxLibrary + ".", StringComparison.Ordinal):
                return Path.Combine(SdkLocator.FeatureName, "lib", name);

            // The wheel's builder (auditwheel) renamed the CUDA runtime (libcudart-256e6409.so.12.9.79) and relinked
            // the libraries that need it against that name. It goes where the SDK's own CUDA runtime goes, under the
            // name it is loaded by there: it is loaded first, by its path, and the others then find it by the name it
            // carries inside, which is the one they were relinked against.
            case ["nvidia_vfx.libs", var name] when name.StartsWith("libcudart-", StringComparison.Ordinal) && name.Contains(".so.12", StringComparison.Ordinal):
                return Path.Combine(CoreName, "external", "cuda", "lib", CudaRuntime);
            case [var info, "licenses", .., var file] when info.EndsWith(".dist-info", StringComparison.Ordinal):
                return Path.Combine(SdkLocator.FeatureName, "license", file);
            default:
                return null;
        }
    }

    /// <summary>
    /// Writes the entries of the wheel at <paramref name="wheel"/> that <see cref="WantedOf"/> gives a place to, under
    /// <paramref name="into"/>, and returns how many. A wheel is a zip file; nothing else of it is written.
    /// </summary>
    internal static int Extract(string wheel, string into)
    {
        var count = 0;
        using var archive = ZipFile.OpenRead(wheel);
        foreach (var entry in archive.Entries)
        {
            if (entry.FullName.EndsWith('/') || WantedOf(entry.FullName) is not { } relative)
            {
                continue;
            }

            var target = Path.Combine(into, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            entry.ExtractToFile(target, overwrite: true);
            count++;
        }

        return count;
    }

    /// <summary>The SHA-256 of a file, as lower-case hexadecimal.</summary>
    internal static string Sha256Of(string file)
    {
        using var stream = File.OpenRead(file);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }
}
