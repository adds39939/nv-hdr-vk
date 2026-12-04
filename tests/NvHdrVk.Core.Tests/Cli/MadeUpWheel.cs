using System.IO.Compression;
using System.Text;
using NvHdrVk.Cli;
using NvHdrVk.Core.Sdk;

namespace NvHdrVk.Core.Tests.Cli;

/// <summary>
/// A wheel made here in the shape of NVIDIA's <c>nvidia-vfx</c>: the libraries flat in <c>nvvfx/libs</c>, the CUDA
/// runtime renamed in <c>nvidia_vfx.libs</c>, the licence terms in the dist-info, a great deal that is not wanted, and
/// names no wheel should hold.
/// </summary>
internal static class MadeUpWheel
{
    /// <summary>How many files of a made-up wheel are installed: the libraries TrueHDR loads and the two licence files.</summary>
    public static int Installed => SdkSubset.CoreLibraries.Count + SdkSubset.RuntimeLibraries.Count + 2 + 2;

    public static string Write(string path, bool withFeature = true)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        void Add(string name, string content)
        {
            using var stream = zip.CreateEntry(name).Open();
            stream.Write(Encoding.UTF8.GetBytes(content));
        }

        foreach (var library in SdkSubset.CoreLibraries)
        {
            Add($"nvvfx/libs/{library}", "wheel core " + library);
        }

        foreach (var library in SdkSubset.RuntimeLibraries.Where(l => l != "libcudart.so.12"))
        {
            Add($"nvvfx/libs/{library}", "wheel runtime " + library);
        }

        Add("nvidia_vfx.libs/libcudart-256e6409.so.12.9.79", "wheel cuda runtime");
        if (withFeature)
        {
            Add("nvvfx/libs/libnvVFXTrueHDR.so", "wheel feature");
            Add("nvvfx/libs/libnvidia-ngx-truehdr.so.1.2.3", "wheel ngx's part");
        }

        Add("nvidia_vfx-9.9.9.dist-info/licenses/packaging/NVIDIA-Software-License-Agreement.pdf", "NVIDIA's terms");
        Add("nvidia_vfx-9.9.9.dist-info/licenses/packaging/THIRD_PARTY.md", "third parties");

        // What is not wanted.
        Add("nvvfx/libs/libnvVFXVideoFrameGeneration.so", "another effect");
        Add("nvvfx/libs/libnppif.so.12", "not loaded");
        Add("nvvfx/_ext.abi3.so", "python");
        Add("nvvfx/__init__.py", "python");
        Add("nvidia_vfx-9.9.9.dist-info/METADATA", "metadata");

        // What no wheel should hold.
        Add("../evil-wheel-up", "evil");
        Add("/tmp/evil-absolute-nvhdr-wheel-test", "evil");
        Add("nvvfx/libs/../../evil-wheel-dotdot", "evil");
        Add("nvidia_vfx-9.9.9.dist-info/licenses/../../../evil-wheel-licence", "evil");
        return path;
    }

    /// <summary>The made-up wheel at <paramref name="path"/> as the one a machine's nvhdr downloads.</summary>
    public static SdkWheel.Pin PinFor(string path) =>
        new("https://pypi.example.invalid/nvidia-vfx/nvidia_vfx-9.9.9-made-up.whl", SdkWheel.Sha256Of(path), new FileInfo(path).Length, "made-up wheel");

    /// <summary>Has <paramref name="machine"/> download the made-up wheel at <paramref name="path"/> as NVIDIA's.</summary>
    public static void Serve(FakeMachine machine, string path)
    {
        machine.Wheel = PinFor(path);
        machine.Downloader = (url, to) =>
        {
            File.Copy(path, to);
            return null;
        };
    }
}
