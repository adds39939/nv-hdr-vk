using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using NvHdrVk.Cli;
using NvHdrVk.Core.Sdk;

namespace NvHdrVk.Core.Tests.Cli;

/// <summary>
/// <c>nvhdr fetch-sdk</c> with a wheel and archives made here in the shape of NVIDIA's (libraries named through links
/// or renamed, a great deal that is not wanted), and with stand-ins for the network and the NGC CLI: what is taken out
/// of them, what is run or downloaded, and what is said when the download cannot be had.
/// </summary>
public class FetchSdkCommandTests
{
    private static void WriteArchive(string path, params (string Name, string? Content, string? Link)[] entries)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var file = File.Create(path);
        using var gzip = new GZipStream(file, CompressionLevel.Fastest);
        using var tar = new TarWriter(gzip, TarEntryFormat.Pax);
        foreach (var (name, content, link) in entries)
        {
            if (link is not null)
            {
                tar.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, name) { LinkName = link });
            }
            else if (content is null)
            {
                tar.WriteEntry(new PaxTarEntry(TarEntryType.Directory, name));
            }
            else
            {
                tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(content)) });
            }
        }
    }

    private static (string Core, string Feature) MakeArchives(string directory)
    {
        var core = new List<(string, string?, string?)> { ("VideoFX/", null, null), ("VideoFX/lib/", null, null) };
        foreach (var library in SdkSubset.CoreLibraries)
        {
            core.Add(($"VideoFX/lib/{library}.1.3.0", "core " + library, null));
            core.Add(($"VideoFX/lib/{library}.1", null, $"{library}.1.3.0"));
            core.Add(($"VideoFX/lib/{library}", null, $"{library}.1.3.0"));
        }

        foreach (var library in SdkSubset.RuntimeLibraries)
        {
            core.Add(($"VideoFX/external/cuda/lib/{library}", null, $"{library}.8.90"));
            core.Add(($"VideoFX/external/cuda/lib/{library}.8.90", "runtime " + library, null));
        }

        // What is not wanted, and what no archive should hold.
        core.Add(("VideoFX/lib/libVideoFXTriton.so", "not loaded", null));
        core.Add(("VideoFX/lib/libVideoFX.something", "not it", null));
        core.Add(("VideoFX/external/cuda/lib/libcufft.so.11", "not loaded", null));
        core.Add(("VideoFX/share/guide.pdf", "a manual", null));
        core.Add(("../evil-up", "evil", null));
        core.Add(("/tmp/evil-absolute-nvhdr-test", "evil", null));
        core.Add(("VideoFX/lib/../../evil-dotdot", "evil", null));
        core.Add(("VideoFX/lib/libVideoFX.so.9", null, "../../../evil-link"));
        var coreArchive = Path.Combine(directory, "VFXSDK_linux_1.3.0.0.tgz");
        WriteArchive(coreArchive, [.. core]);

        var featureArchive = Path.Combine(directory, "1.3.0.0_lib_linux.tar.gz");
        WriteArchive(
            featureArchive,
            ("./nvvfxtruehdr/lib/libnvVFXTrueHDR.so", "the feature", null),
            ("./nvvfxtruehdr/lib/libnvidia-ngx-truehdr.so.1.2.3", "ngx's part", null),
            ("./nvvfxtruehdr/include/nvVFXTrueHDR.h", "#define NVVFXTRUEHDR_VERSION \"1.3.0.0\"\n", null),
            ("./nvvfxtruehdr/license/licence.txt", "NVIDIA's terms", null),
            ("./elsewhere/libnvVFXTrueHDR.so", "not the feature's", null),
            ("./nvvfxtruehdr/../../evil-feature", "evil", null));
        return (coreArchive, featureArchive);
    }

    private static string InstalledSdk(FakeMachine machine) => Path.Combine(machine.DataHome, "nv-hdr-vk", "sdk");

    private static string[] FilesUnder(string directory) =>
        [.. Directory.GetFiles(directory, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(directory, f)).Order(StringComparer.Ordinal)];

    private static void AssertInstalled(FakeMachine machine)
    {
        var copy = InstalledSdk(machine);
        string[] expected =
        [
            SdkSubset.MarkerFileName,
            .. SdkSubset.RuntimeLibraries.Select(l => Path.Combine("VideoFX", "external", "cuda", "lib", l)),
            .. SdkSubset.CoreLibraries.Select(l => Path.Combine("VideoFX", "lib", l)),
            Path.Combine(SdkSubset.FeatureDirectory, "include", "nvVFXTrueHDR.h"),
            Path.Combine(SdkSubset.FeatureDirectory, "lib", "libnvVFXTrueHDR.so"),
            Path.Combine(SdkSubset.FeatureDirectory, "lib", "libnvidia-ngx-truehdr.so.1.2.3"),
            Path.Combine(SdkSubset.FeatureDirectory, "license", "licence.txt"),
        ];
        Assert.Equal(expected.Order(StringComparer.Ordinal), FilesUnder(copy));
        Assert.Equal("runtime libnppig.so.12", File.ReadAllText(Path.Combine(copy, "VideoFX", "external", "cuda", "lib", "libnppig.so.12")));
        Assert.Equal("core libVideoFX.so", File.ReadAllText(Path.Combine(copy, "VideoFX", "lib", "libVideoFX.so")));
        Assert.Equal(SdkSource.Installed, SdkLocator.Find(null, null, copy, null, File.Exists).Location?.Source);

        // Nothing of the download is left, and nothing was written that the archives had no business holding.
        Assert.Equal([InstalledSdk(machine)], Directory.GetFileSystemEntries(Path.GetDirectoryName(copy)!));
        Assert.False(Directory.Exists(machine.CacheHome) && Directory.GetFileSystemEntries(machine.CacheHome, "sdk-download-*", SearchOption.AllDirectories).Length != 0);
        Assert.Empty(Directory.GetFileSystemEntries(machine.Scratch, "evil*", SearchOption.AllDirectories));
        Assert.False(File.Exists("/tmp/evil-absolute-nvhdr-test"));
    }

    [Fact]
    public void From_two_archives_only_what_truehdr_loads_is_taken_and_installed()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var machine = new FakeMachine();
        var (core, feature) = MakeArchives(Path.Combine(machine.Scratch, "downloads"));
        var (exit, output, error) = machine.Invoke("fetch-sdk", "--core-archive", core, "--feature-archive", feature);
        Assert.Equal((0, ""), (exit, error));
        Assert.Contains($"Installed {InstalledSdk(machine)} (NVIDIA's VFX SDK, the 15 files TrueHDR loads, ", output, StringComparison.Ordinal);
        Assert.Contains("NVIDIA's licence terms apply", output, StringComparison.Ordinal);
        Assert.Empty(machine.Ran);
        AssertInstalled(machine);

        // The archives are the user's and stay.
        Assert.True(File.Exists(core) && File.Exists(feature));
    }

    [Fact]
    public void With_ngc_the_ngc_cli_downloads_both_and_the_download_is_removed_afterwards()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var machine = new FakeMachine();
        machine.Visible = (program, arguments) =>
        {
            // As the NGC CLI does: a directory of its own naming under --dest, the archive in it.
            var into = arguments[^1];
            var (core, feature) = MakeArchives(Path.Combine(machine.Scratch, "made"));
            var isCore = arguments[1] == "resource";
            var directory = Path.Combine(into, isCore ? "vfx_sdk_core_v1.3.0.0_linux" : "nvvfxtruehdr_v1.3.0.0_lib_linux");
            Directory.CreateDirectory(directory);
            File.Copy(isCore ? core : feature, Path.Combine(directory, Path.GetFileName(isCore ? core : feature)));
            if (isCore)
            {
                // And, as NGC's download of the core does, more than the SDK's archive: here a larger archive of
                // something else, a smaller one, and a file that is no archive.
                WriteArchive(Path.Combine(directory, "samples.tar.gz"), ("samples/big.bin", new string('x', 200_000) + Guid.NewGuid(), null), ("VideoFX/share/guide.pdf", "a manual", null));
                WriteArchive(Path.Combine(directory, "notes.tgz"), ("notes/readme.txt", "hello", null));
                File.WriteAllText(Path.Combine(directory, "checksums.txt"), "abc");
            }

            return 0;
        };
        var (exit, output, error) = machine.Invoke("fetch-sdk", "--ngc");
        Assert.Equal((0, ""), (exit, error));
        Assert.Empty(machine.Downloaded);
        Assert.Equal(2, machine.Ran.Count);
        Assert.All(machine.Ran, r => Assert.Equal("ngc", r.Program));
        Assert.Equal(["registry", "resource", "download-version", "nvidia/maxine/vfx_sdk_core:1.3.0.0_linux", "--dest"], machine.Ran[0].Arguments[..^1]);
        Assert.Equal(["registry", "model", "download-version", "nvidia/maxine/nvvfxtruehdr:1.3.0.0_lib_linux", "--dest"], machine.Ran[1].Arguments[..^1]);
        Assert.All(machine.Ran, r => Assert.StartsWith(Path.Combine(machine.CacheHome, "nv-hdr-vk", "sdk-download-"), r.Arguments[^1], StringComparison.Ordinal));
        Assert.Contains("about 2.6 GB", output, StringComparison.Ordinal);
        Directory.Delete(Path.Combine(machine.Scratch, "made"), recursive: true);
        AssertInstalled(machine);

        // Another version is asked for by its number.
        machine.Ran.Clear();
        Assert.Equal(0, machine.Invoke("fetch-sdk", "--ngc", "--version", "1.4.0.0").Exit);
        Assert.Equal("nvidia/maxine/vfx_sdk_core:1.4.0.0_linux", machine.Ran[0].Arguments[3]);
    }

    private static void AssertInstalledFromWheel(FakeMachine machine)
    {
        var copy = InstalledSdk(machine);
        string[] expected =
        [
            SdkSubset.MarkerFileName,
            .. SdkSubset.RuntimeLibraries.Select(l => Path.Combine("VideoFX", "external", "cuda", "lib", l)),
            .. SdkSubset.CoreLibraries.Select(l => Path.Combine("VideoFX", "lib", l)),
            Path.Combine(SdkSubset.FeatureDirectory, "lib", "libnvVFXTrueHDR.so"),
            Path.Combine(SdkSubset.FeatureDirectory, "lib", "libnvidia-ngx-truehdr.so.1.2.3"),
            Path.Combine(SdkSubset.FeatureDirectory, "license", "NVIDIA-Software-License-Agreement.pdf"),
            Path.Combine(SdkSubset.FeatureDirectory, "license", "THIRD_PARTY.md"),
        ];
        Assert.Equal(expected.Order(StringComparer.Ordinal), FilesUnder(copy));

        // The renamed CUDA runtime is where the SDK's own goes, by the name it is loaded by there.
        Assert.Equal("wheel cuda runtime", File.ReadAllText(Path.Combine(copy, "VideoFX", "external", "cuda", "lib", "libcudart.so.12")));
        Assert.Equal("wheel core libVideoFX.so", File.ReadAllText(Path.Combine(copy, "VideoFX", "lib", "libVideoFX.so")));
        Assert.Equal(SdkSource.Installed, SdkLocator.Find(null, null, copy, null, File.Exists).Location?.Source);

        // Nothing of the download is left.
        Assert.Equal([InstalledSdk(machine)], Directory.GetFileSystemEntries(Path.GetDirectoryName(copy)!));
        Assert.Empty(Directory.GetFileSystemEntries(machine.CacheHome, "sdk-download-*", SearchOption.AllDirectories));
    }

    [Fact]
    public void Of_a_wheel_only_the_entries_with_a_place_are_written_and_only_under_where_they_go()
    {
        var machine = new FakeMachine();
        var wheel = MadeUpWheel.Write(Path.Combine(machine.Scratch, "made", "nvidia_vfx.whl"));
        var root = Path.Combine(machine.Scratch, "out");
        var into = Path.Combine(root, "a", "into");
        Assert.Equal(MadeUpWheel.Installed, SdkWheel.Extract(wheel, into));

        // Everything under root is under into: nothing went up, or anywhere an absolute name points.
        string[] expected =
        [
            .. SdkSubset.RuntimeLibraries.Select(l => Path.Combine("a", "into", "VideoFX", "external", "cuda", "lib", l)),
            .. SdkSubset.CoreLibraries.Select(l => Path.Combine("a", "into", "VideoFX", "lib", l)),
            Path.Combine("a", "into", SdkLocator.FeatureName, "lib", "libnvVFXTrueHDR.so"),
            Path.Combine("a", "into", SdkLocator.FeatureName, "lib", "libnvidia-ngx-truehdr.so.1.2.3"),
            Path.Combine("a", "into", SdkLocator.FeatureName, "license", "NVIDIA-Software-License-Agreement.pdf"),
            Path.Combine("a", "into", SdkLocator.FeatureName, "license", "THIRD_PARTY.md"),
        ];
        Assert.Equal(expected.Order(StringComparer.Ordinal), FilesUnder(root));
        Assert.Equal([Path.Combine(machine.Scratch, "made", "nvidia_vfx.whl")], Directory.GetFiles(Path.Combine(machine.Scratch, "made")));
    }

    [Fact]
    public void By_default_nvidias_wheel_is_downloaded_checked_and_only_what_truehdr_loads_is_installed()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var machine = new FakeMachine();
        MadeUpWheel.Serve(machine, MadeUpWheel.Write(Path.Combine(machine.Scratch, "made", "nvidia_vfx.whl")));
        var (exit, output, error) = machine.Invoke("fetch-sdk");
        Assert.Equal((0, ""), (exit, error));
        Assert.Equal([machine.Wheel.Url], machine.Downloaded);
        Assert.Empty(machine.Ran);
        Assert.Contains("Downloading NVIDIA's made-up wheel from pypi.example.invalid", output, StringComparison.Ordinal);
        Assert.Contains($"Installed {InstalledSdk(machine)} (NVIDIA's VFX SDK, the {MadeUpWheel.Installed} files TrueHDR loads, ", output, StringComparison.Ordinal);
        Assert.Contains("NVIDIA's licence terms apply", output, StringComparison.Ordinal);
        Assert.Contains("from NVIDIA's made-up wheel", File.ReadAllText(Path.Combine(InstalledSdk(machine), SdkSubset.MarkerFileName)), StringComparison.Ordinal);
        Directory.Delete(Path.Combine(machine.Scratch, "made"), recursive: true);
        AssertInstalledFromWheel(machine);

        // The real one is the wheel NVIDIA publishes, on NVIDIA's own index.
        Assert.StartsWith("https://pypi.nvidia.com/nvidia-vfx/nvidia_vfx-0.2.0.0-", SdkWheel.Pinned.Url, StringComparison.Ordinal);
        Assert.Matches("^[0-9a-f]{64}$", SdkWheel.Pinned.Sha256);
    }

    [Fact]
    public void A_wheel_that_cannot_be_had_or_is_not_the_one_pinned_installs_nothing_and_says_what_to_do()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var machine = new FakeMachine();
        var (exit, _, error) = machine.Invoke("fetch-sdk");
        Assert.Equal(1, exit);
        Assert.Contains($"could not download {SdkWheel.Pinned.Url}: there is no network on this made-up machine", error, StringComparison.Ordinal);
        Assert.Contains("nvhdr fetch-sdk --wheel <file>", error, StringComparison.Ordinal);
        Assert.Contains("nvhdr fetch-sdk --ngc", error, StringComparison.Ordinal);

        // Downloaded, but not the bytes the pin says: refused before anything is taken out of it.
        var wheel = MadeUpWheel.Write(Path.Combine(machine.Scratch, "made", "nvidia_vfx.whl"));
        MadeUpWheel.Serve(machine, wheel);
        machine.Wheel = machine.Wheel with { Sha256 = new string('0', 64) };
        (exit, _, error) = machine.Invoke("fetch-sdk");
        Assert.Equal(1, exit);
        Assert.Contains("is not the file this nvhdr was made for: its SHA-256 is ", error, StringComparison.Ordinal);
        Assert.Contains("Nothing of it was installed", error, StringComparison.Ordinal);

        Assert.False(Directory.Exists(InstalledSdk(machine)));
        Assert.Empty(Directory.GetFileSystemEntries(machine.CacheHome, "sdk-download-*", SearchOption.AllDirectories));
    }

    [Fact]
    public void A_wheel_downloaded_already_is_named_and_one_without_the_feature_installs_nothing()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // The wheel this nvhdr was made for is taken without a word.
        var machine = new FakeMachine();
        var wheel = MadeUpWheel.Write(Path.Combine(machine.Scratch, "downloads", "nvidia_vfx.whl"));
        machine.Wheel = MadeUpWheel.PinFor(wheel);
        var (exit, output, error) = machine.Invoke("fetch-sdk", "--wheel", wheel);
        Assert.Equal((0, ""), (exit, error));
        Assert.Empty(machine.Downloaded);
        Assert.Contains($"from {wheel})", output, StringComparison.Ordinal);
        AssertInstalledFromWheel(machine);

        // Another is taken as it was named, and said not to be that one.
        machine.Wheel = SdkWheel.Pinned;
        (exit, _, error) = machine.Invoke("fetch-sdk", "--wheel", wheel);
        Assert.Equal(0, exit);
        Assert.Contains($"nvhdr: note: {wheel} is not the wheel this nvhdr was made for ({SdkWheel.Pinned.Url}): its SHA-256 is ", error, StringComparison.Ordinal);

        // The wheel is the user's and stays.
        Assert.True(File.Exists(wheel));

        Directory.Delete(InstalledSdk(machine), recursive: true);
        var without = MadeUpWheel.Write(Path.Combine(machine.Scratch, "downloads", "without.whl"), withFeature: false);
        (exit, _, error) = machine.Invoke("fetch-sdk", "--wheel", without);
        Assert.Equal(1, exit);
        Assert.Contains("did not hold a usable SDK", error, StringComparison.Ordinal);
        Assert.Contains("the TrueHDR feature is not", error, StringComparison.Ordinal);

        (exit, _, error) = machine.Invoke("fetch-sdk", "--wheel", Path.Combine(machine.Scratch, "none.whl"));
        Assert.Equal(1, exit);
        Assert.Contains("is not there", error, StringComparison.Ordinal);
        Assert.False(Directory.Exists(InstalledSdk(machine)));
    }

    [Fact]
    public void A_directory_nvhdr_did_not_make_where_the_sdk_goes_is_said_before_anything_is_downloaded()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var machine = new FakeMachine();
        MadeUpWheel.Serve(machine, MadeUpWheel.Write(Path.Combine(machine.Scratch, "made", "nvidia_vfx.whl")));
        var theirs = Path.Combine(InstalledSdk(machine), "notes.txt");
        Directory.CreateDirectory(InstalledSdk(machine));
        File.WriteAllText(theirs, "mine");
        var (core, feature) = MakeArchives(Path.Combine(machine.Scratch, "downloads"));
        foreach (var args in new[] { new[] { "fetch-sdk" }, ["fetch-sdk", "--ngc"], ["fetch-sdk", "--core-archive", core, "--feature-archive", feature] })
        {
            var (exit, _, error) = machine.Invoke(args);
            Assert.Equal(1, exit);
            Assert.Contains($"nvhdr: {InstalledSdk(machine)} is there and 'nvhdr install' did not make it", error, StringComparison.Ordinal);
        }

        Assert.Empty(machine.Downloaded);
        Assert.Empty(machine.Ran);
        Assert.Equal([theirs], Directory.GetFileSystemEntries(InstalledSdk(machine)));
    }

    [Theory]
    [InlineData("nvvfx/libs/libVideoFX.so", "VideoFX/lib/libVideoFX.so")]
    [InlineData("nvvfx/libs/libnvngxruntime.so", "VideoFX/lib/libnvngxruntime.so")]
    [InlineData("nvvfx/libs/libnppig.so.12", "VideoFX/external/cuda/lib/libnppig.so.12")]
    [InlineData("nvvfx/libs/libcudnn.so.9", "VideoFX/external/cuda/lib/libcudnn.so.9")]
    [InlineData("nvidia_vfx.libs/libcudart-256e6409.so.12.9.79", "VideoFX/external/cuda/lib/libcudart.so.12")]
    [InlineData("nvvfx/libs/libnvVFXTrueHDR.so", "nvvfxtruehdr/lib/libnvVFXTrueHDR.so")]
    [InlineData("nvvfx/libs/libnvidia-ngx-truehdr.so.1.2.3", "nvvfxtruehdr/lib/libnvidia-ngx-truehdr.so.1.2.3")]
    [InlineData("nvidia_vfx-0.2.0.0.dist-info/licenses/packaging/NVIDIA-Software-License-Agreement-2025.05.05.pdf", "nvvfxtruehdr/license/NVIDIA-Software-License-Agreement-2025.05.05.pdf")]
    [InlineData("nvidia_vfx-0.2.0.0.dist-info/licenses/THIRD_PARTY.md", "nvvfxtruehdr/license/THIRD_PARTY.md")]
    [InlineData("nvvfx/libs/libnppif.so.12", null)]
    [InlineData("nvvfx/libs/libnvVFXVideoFrameGeneration.so", null)]
    [InlineData("nvvfx/libs/libnvidia-ngx-vsr.so.1.8.3", null)]
    [InlineData("nvvfx/libs/libVideoFX.so.backup", null)]
    [InlineData("nvvfx/_ext.abi3.so", null)]
    [InlineData("nvidia_vfx.libs/libcudart.so.11.0", null)]
    [InlineData("nvidia_vfx-0.2.0.0.dist-info/METADATA", null)]
    [InlineData("nvidia_vfx-0.2.0.0.dist-info/licenses/", null)]
    [InlineData("nvvfx/libs/../../libVideoFX.so", null)]
    [InlineData("/nvvfx/libs/libVideoFX.so", null)]
    [InlineData("elsewhere/licenses/terms.pdf", null)]
    public void Of_nvidias_wheel_only_what_truehdr_loads_and_the_licence_terms_are_taken(string entry, string? expected) =>
        Assert.Equal(expected?.Replace('/', Path.DirectorySeparatorChar), SdkWheel.WantedOf(entry));

    [Fact]
    public void A_download_from_ngc_that_cannot_be_had_says_what_to_do_and_leaves_nothing_behind()
    {
        var machine = new FakeMachine();
        var (exit, _, error) = machine.Invoke("fetch-sdk", "--ngc");
        Assert.Equal(1, exit);
        Assert.Contains("the NGC CLI (ngc) could not be started", error, StringComparison.Ordinal);
        Assert.Contains("https://org.ngc.nvidia.com/setup/installers/cli", error, StringComparison.Ordinal);
        Assert.Contains("--core-archive", error, StringComparison.Ordinal);
        Assert.Contains("'nvhdr fetch-sdk' alone downloads the SDK from NVIDIA's package index", error, StringComparison.Ordinal);

        machine.Visible = (_, _) => 1;
        (exit, _, error) = machine.Invoke("fetch-sdk", "--ngc");
        Assert.Equal(1, exit);
        Assert.Contains("'ngc registry resource download-version nvidia/maxine/vfx_sdk_core:1.3.0.0_linux' failed (exit code 1)", error, StringComparison.Ordinal);

        // Success claimed and nothing downloaded.
        machine.Visible = (_, _) => 0;
        (exit, _, error) = machine.Invoke("fetch-sdk", "--ngc");
        Assert.Equal(1, exit);
        Assert.Contains("left no archive", error, StringComparison.Ordinal);

        Assert.False(Directory.Exists(InstalledSdk(machine)));
        Assert.False(Directory.Exists(machine.CacheHome) && Directory.GetFileSystemEntries(machine.CacheHome, "sdk-download-*", SearchOption.AllDirectories).Length != 0);
    }

    [Fact]
    public void Archives_that_are_not_the_sdk_install_nothing()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var machine = new FakeMachine();
        var (core, feature) = MakeArchives(Path.Combine(machine.Scratch, "downloads"));

        // The feature twice: no core.
        var (exit, _, error) = machine.Invoke("fetch-sdk", "--core-archive", feature, "--feature-archive", feature);
        Assert.Equal(1, exit);
        Assert.Contains("the archives did not hold a usable SDK", error, StringComparison.Ordinal);

        // Not an archive at all.
        var junk = Path.Combine(machine.Scratch, "junk.tgz");
        File.WriteAllText(junk, "this is not gzip");
        (exit, _, error) = machine.Invoke("fetch-sdk", "--core-archive", junk, "--feature-archive", feature);
        Assert.Equal(1, exit);
        Assert.StartsWith("nvhdr: could not fetch the SDK: ", error, StringComparison.Ordinal);

        (exit, _, error) = machine.Invoke("fetch-sdk", "--core-archive", Path.Combine(machine.Scratch, "none.tgz"), "--feature-archive", feature);
        Assert.Equal((1, $"nvhdr: {Path.Combine(machine.Scratch, "none.tgz")} is not there.\n"), (exit, error));

        Assert.False(Directory.Exists(InstalledSdk(machine)));
        Assert.Equal(2, machine.Invoke("fetch-sdk", "--core-archive", core).Exit);
        Assert.Equal(2, machine.Invoke("fetch-sdk", "--ngc", "--version", "1.3; rm -rf").Exit);

        // One way to the SDK at a time, and a version only for NGC, whose versions can be chosen.
        Assert.Equal(2, machine.Invoke("fetch-sdk", "--version", "1.3.0.0").Exit);
        Assert.Equal(2, machine.Invoke("fetch-sdk", "--ngc", "--wheel", core).Exit);
        Assert.Equal(2, machine.Invoke("fetch-sdk", "--wheel", core, "--core-archive", core, "--feature-archive", feature).Exit);
    }

    [Theory]
    [InlineData("VideoFX/lib/libVideoFX.so", "VideoFX/lib/libVideoFX.so")]
    [InlineData("./VideoFX/lib/libVideoFX.so.1.3.0", "VideoFX/lib/libVideoFX.so.1.3.0")]
    [InlineData("VideoFX/lib/libNVCVImage.so.1", "VideoFX/lib/libNVCVImage.so.1")]
    [InlineData("VideoFX/external/cuda/lib/libcudart.so.12.8.90", "VideoFX/external/cuda/lib/libcudart.so.12.8.90")]
    [InlineData("VideoFX/external/cuda/lib/libcudnn.so.9", "VideoFX/external/cuda/lib/libcudnn.so.9")]
    [InlineData("VideoFX/external/cuda/lib/libcudart.so", null)]
    [InlineData("VideoFX/external/cuda/lib/libcudart.so.11", null)]
    [InlineData("VideoFX/external/cuda/lib/libcudnn_ops.so.9", null)]
    [InlineData("VideoFX/lib/libVideoFXTriton.so", null)]
    [InlineData("VideoFX/lib/models/a.bin", null)]
    [InlineData("VideoFX/lib/", null)]
    [InlineData("/VideoFX/lib/libVideoFX.so", null)]
    [InlineData("../VideoFX/lib/libVideoFX.so", null)]
    [InlineData("VideoFX/lib/../lib/libVideoFX.so", null)]
    [InlineData("other/VideoFX/lib/libVideoFX.so", null)]
    [InlineData("", null)]
    public void Of_the_cores_archive_only_the_libraries_that_are_loaded_are_taken(string entry, string? expected) =>
        Assert.Equal(expected, FetchSdkCommand.WantedOfCore(entry)?.Replace('\\', '/'));

    [Theory]
    [InlineData("nvvfxtruehdr/lib/libnvVFXTrueHDR.so", "nvvfxtruehdr/lib/libnvVFXTrueHDR.so")]
    [InlineData("./nvvfxtruehdr/license/terms.pdf", "nvvfxtruehdr/license/terms.pdf")]
    [InlineData("nvvfxtruehdr/", null)]
    [InlineData("nvvfxtruehdr/../x", null)]
    [InlineData("/nvvfxtruehdr/lib/x", null)]
    [InlineData("VideoFX/lib/libVideoFX.so", null)]
    public void Of_the_features_archive_what_is_under_the_features_name_is_taken(string entry, string? expected) =>
        Assert.Equal(expected, FetchSdkCommand.WantedOfFeature(entry)?.Replace('\\', '/'));
}
