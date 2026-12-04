using NvHdrVk.Core.Sdk;

namespace NvHdrVk.Core.Tests.Sdk;

public class SdkLocatorTests
{
    private static readonly string[] Core = ["libVideoFX.so", "libVideoFXLocal.so", "libNVCVImage.so", "libnvngxruntime.so"];

    private static string P(params string[] parts) => Path.Combine(parts);

    private static readonly string Root = OperatingSystem.IsWindows() ? @"C:\" : "/";

    /// <summary>The files of a side-by-side layout (VideoFX/ and nvvfxtruehdr/ in one directory), as fetch-sdk.sh makes.</summary>
    private static HashSet<string> SideBySide(string directory)
    {
        var files = Core.Select(l => P(directory, "VideoFX", "lib", l)).ToHashSet(StringComparer.Ordinal);
        files.Add(P(directory, "nvvfxtruehdr", "lib", "libnvVFXTrueHDR.so"));
        return files;
    }

    /// <summary>NVIDIA's installer layout: the feature under the core's features/ directory.</summary>
    private static HashSet<string> Installer(string videoFx)
    {
        var files = Core.Select(l => P(videoFx, "lib", l)).ToHashSet(StringComparer.Ordinal);
        files.Add(P(videoFx, "features", "nvvfxtruehdr", "lib", "libnvVFXTrueHDR.so"));
        return files;
    }

    [Fact]
    public void Finds_a_side_by_side_layout()
    {
        var sdk = P(Root, "opt", "sdk");
        var search = SdkLocator.Find(sdk, null, null, null, SideBySide(sdk).Contains);
        Assert.NotNull(search.Location);
        Assert.Equal(P(sdk, "VideoFX"), search.Location.CoreDirectory);
        Assert.Equal(P(sdk, "nvvfxtruehdr"), search.Location.FeatureDirectory);
        Assert.Equal(P(sdk, "VideoFX", "lib"), search.Location.CoreLibraryDirectory);
        Assert.Equal(P(sdk, "VideoFX", "external", "cuda", "lib"), search.Location.CudaLibraryDirectory);
        Assert.Equal(P(sdk, "nvvfxtruehdr", "lib"), search.Location.FeatureLibraryDirectory);
        Assert.Equal(P(sdk, "nvvfxtruehdr", "include", "nvVFXTrueHDR.h"), search.Location.FeatureHeader);
        Assert.Equal(SdkSource.Environment, search.Location.Source);
        Assert.Equal([new SdkCandidate(SdkSource.Environment, sdk, null)], search.Tried);
    }

    [Fact]
    public void Finds_the_installer_layout_given_the_videofx_directory()
    {
        var videoFx = P(Root, "usr", "local", "VideoFX");
        var search = SdkLocator.Find(null, videoFx, null, null, Installer(videoFx).Contains);
        Assert.NotNull(search.Location);
        Assert.Equal(videoFx, search.Location.CoreDirectory);
        Assert.Equal(P(videoFx, "features", "nvvfxtruehdr"), search.Location.FeatureDirectory);
        Assert.Equal(SdkSource.Settings, search.Location.Source);
    }

    [Fact]
    public void Given_the_videofx_directory_of_a_side_by_side_layout_the_feature_is_found_beside_it()
    {
        var sdk = P(Root, "opt", "sdk");
        foreach (var given in new[] { P(sdk, "VideoFX"), P(sdk, "VideoFX") + Path.DirectorySeparatorChar })
        {
            var search = SdkLocator.Find(given, null, null, null, SideBySide(sdk).Contains);
            Assert.NotNull(search.Location);
            Assert.Equal(P(sdk, "nvvfxtruehdr"), search.Location.FeatureDirectory);
        }
    }

    [Fact]
    public void Looks_in_order_and_the_first_complete_one_wins()
    {
        var env = P(Root, "env");
        var settings = P(Root, "settings");
        var installed = P(Root, "home", "u", ".local", "share", "nv-hdr-vk", "sdk");
        var files = SideBySide(env);
        files.UnionWith(SideBySide(settings));
        files.UnionWith(SideBySide(installed));
        files.UnionWith(Installer(SdkLocator.SystemDirectory));

        Assert.Equal(P(env, "VideoFX"), SdkLocator.Find(env, settings, installed, null, files.Contains).Location!.CoreDirectory);
        Assert.Equal(P(settings, "VideoFX"), SdkLocator.Find(null, settings, installed, null, files.Contains).Location!.CoreDirectory);
        Assert.Equal(P(installed, "VideoFX"), SdkLocator.Find("", " ", installed, null, files.Contains).Location!.CoreDirectory);
        var system = SdkLocator.Find(null, null, null, null, files.Contains).Location;
        if (!SdkLocator.HasSystemDirectory)
        {
            Assert.Null(system); // Windows: there is no such place
            return;
        }

        Assert.Equal(SdkLocator.SystemDirectory, system!.CoreDirectory);
        Assert.Equal(SdkSource.System, system.Source);
    }

    [Fact]
    public void An_incomplete_candidate_is_skipped_with_the_reason_and_the_search_goes_on()
    {
        var env = P(Root, "env");
        var settings = P(Root, "settings");
        var installed = P(Root, "installed");
        var files = SideBySide(installed);

        // env: nothing there. settings: the core without the feature.
        files.UnionWith(Core.Select(l => P(settings, "VideoFX", "lib", l)));

        var search = SdkLocator.Find(env, settings, installed, null, files.Contains);
        Assert.Equal(P(installed, "VideoFX"), search.Location!.CoreDirectory);
        Assert.Equal(3, search.Tried.Count);
        Assert.Equal(new SdkCandidate(SdkSource.Environment, env, "no VideoFX/lib/libVideoFX.so or lib/libVideoFX.so"), search.Tried[0]);
        Assert.Equal(SdkSource.Settings, search.Tried[1].Source);
        Assert.StartsWith("the SDK core is there but the TrueHDR feature is not", search.Tried[1].Missing, StringComparison.Ordinal);
        Assert.True(search.Tried[1].Stated);
        Assert.Equal(new SdkCandidate(SdkSource.Installed, installed, null), search.Tried[2]);
    }

    [Fact]
    public void A_core_with_a_library_missing_is_incomplete()
    {
        var sdk = P(Root, "opt", "sdk");
        var files = SideBySide(sdk);
        files.Remove(P(sdk, "VideoFX", "lib", "libnvngxruntime.so"));
        var search = SdkLocator.Find(sdk, null, null, null, files.Contains);
        Assert.Null(search.Location);
        Assert.Equal("the SDK core is incomplete: no lib/libnvngxruntime.so", search.Tried[0].Missing);
    }

    [Fact]
    public void Nothing_anywhere_finds_nothing_and_lists_what_was_tried()
    {
        var search = SdkLocator.Find(null, null, P(Root, "installed"), P(Root, "repo", "artifacts", "bin"), _ => false);
        Assert.Null(search.Location);
        Assert.Equal(SdkLocator.HasSystemDirectory ? [SdkSource.Installed, SdkSource.System] : [SdkSource.Installed], search.Tried.Select(t => t.Source));
        Assert.All(search.Tried, t => Assert.NotNull(t.Missing));
        Assert.All(search.Tried, t => Assert.False(t.Stated));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(8)]
    public void A_development_checkout_is_found_by_walking_up_from_the_binary(int levels)
    {
        var repo = P(Root, "src", "nv-hdr-vk");
        var files = SideBySide(P(repo, "lib"));
        files.Add(P(repo, SdkLocator.CheckoutMarker));
        var from = repo;
        for (var i = 0; i < levels; i++)
        {
            from = P(from, $"d{i}");
        }

        var search = SdkLocator.Find(null, null, null, from + Path.DirectorySeparatorChar, files.Contains);
        Assert.NotNull(search.Location);
        Assert.Equal(P(repo, "lib", "VideoFX"), search.Location.CoreDirectory);
        Assert.Equal(P(repo, "lib", "nvvfxtruehdr"), search.Location.FeatureDirectory);
        Assert.Equal(SdkSource.Checkout, search.Location.Source);
    }

    [Fact]
    public void The_walk_up_gives_up_after_a_few_levels()
    {
        var repo = P(Root, "src", "nv-hdr-vk");
        var from = repo;
        for (var i = 0; i < 9; i++)
        {
            from = P(from, $"d{i}");
        }

        var files = SideBySide(P(repo, "lib"));
        files.Add(P(repo, SdkLocator.CheckoutMarker));
        Assert.Null(SdkLocator.Find(null, null, null, from, files.Contains).Location);
    }

    /// <summary>A lib/VideoFX above the binary is only a checkout's when the directory is a checkout of this project.</summary>
    [Fact]
    public void A_lib_directory_that_is_not_in_a_checkout_is_not_looked_in()
    {
        var elsewhere = P(Root, "opt", "something");
        var search = SdkLocator.Find(null, null, null, P(elsewhere, "bin"), SideBySide(P(elsewhere, "lib")).Contains);
        Assert.Null(search.Location);
        Assert.DoesNotContain(search.Tried, t => t.Source == SdkSource.Checkout);
    }

    /// <summary>The SDK is loaded by absolute path, and inside a game the working directory is the game's.</summary>
    [Theory]
    [InlineData("lib")]
    [InlineData("./sdk")]
    [InlineData("../sdk")]
    public void A_relative_path_is_never_used(string relative)
    {
        // Every file "exists", so the only thing that can stop a place being used is its path.
        var search = SdkLocator.Find(relative, relative, relative, relative, _ => true);
        Assert.Equal(SdkLocator.HasSystemDirectory ? SdkSource.System : null, search.Location?.Source);
        Assert.Equal(
            [(SdkSource.Environment, "it is not an absolute path"), (SdkSource.Settings, "it is not an absolute path"), (SdkSource.Installed, "it is not an absolute path")],
            search.Tried.Take(3).Select(t => (t.Source, t.Missing)));
        Assert.Equal(SdkLocator.HasSystemDirectory ? 4 : 3, search.Tried.Count);
        Assert.True(search.Tried[0].Stated);
        Assert.False(search.Tried[2].Stated);
    }

    [Fact]
    public void Every_place_has_words_for_it()
    {
        var words = Enum.GetValues<SdkSource>().Select(SdkLocator.Describe).ToArray();
        Assert.Equal(words.Length, words.Distinct().Count());
        Assert.DoesNotContain("an unknown place", words);
        Assert.Equal("the NV_HDR_VK_SDK environment variable", SdkLocator.Describe(SdkSource.Environment));
    }

    [Theory]
    [InlineData("#define NVVFXTRUEHDR_VERSION \"1.3.0.0\"\n", "1.3.0.0")]
    [InlineData("/* x */\r\n#define  NVVFXTRUEHDR_VERSION   \"2.0.1\"  // comment\r\nint x;", "2.0.1")]
    [InlineData("// NVVFXTRUEHDR_VERSION is defined below\n#define NVVFXTRUEHDR_VERSION \"1.3.0.0\"\n", "1.3.0.0")]
    [InlineData("// see \"nvVFX.h\" for NVVFXTRUEHDR_VERSION \"0.0\"\n#define NVVFXTRUEHDR_VERSION \"1.3.0.0\"\n", "1.3.0.0")]
    [InlineData("#define NVVFXTRUEHDR_VERSION_STRING \"zzz\"\n#define NVVFXTRUEHDR_VERSION \"1.3.0.0\"\n", "1.3.0.0")]
    [InlineData("  #  define\tNVVFXTRUEHDR_VERSION\t\"1.4\"\n", "1.4")]
    [InlineData("#define NVVFXTRUEHDR_VERSION_STRING \"zzz\"\n", null)]
    [InlineData("#defineNVVFXTRUEHDR_VERSION \"1.0\"\n", null)]
    [InlineData("#define NVVFXTRUEHDR_VERSION\"1.0\"\n", null)]
    [InlineData("#undef NVVFXTRUEHDR_VERSION \"1.0\"\n", null)]
    [InlineData("#define NVVFXTRUEHDR_VERSION 13\n", null)]
    [InlineData("#define NVVFXTRUEHDR_VERSION \"\"\n", null)]
    [InlineData("#define OTHER \"1.0\"\n", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Reads_the_feature_version_from_its_header(string? header, string? version) =>
        Assert.Equal(version, SdkLocator.ReadFeatureVersion(header));

    /// <summary>The real SDK, when this checkout has it (scripts/fetch-sdk.sh). Skipped on a machine without it, such as CI.</summary>
    [Fact]
    public void Finds_the_sdk_in_this_checkout_when_it_is_there()
    {
        var search = SdkLocator.Find(null, null, null, AppContext.BaseDirectory, File.Exists);
        if (search.Location is null)
        {
            Assert.Skip("no SDK in this checkout's lib/ (run scripts/fetch-sdk.sh)");
        }

        Assert.True(File.Exists(Path.Combine(search.Location.CudaLibraryDirectory, "libcudart.so.12")));
        Assert.True(File.Exists(Path.Combine(search.Location.FeatureLibraryDirectory, "libnvVFXTrueHDR.so")));
        Assert.Matches(@"^\d+\.\d+\.\d+\.\d+$", SdkLocator.ReadFeatureVersion(File.ReadAllText(search.Location.FeatureHeader)));
    }
}
