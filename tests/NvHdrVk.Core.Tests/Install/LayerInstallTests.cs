using System.Text.Json;
using NvHdrVk.Core.Install;
using NvHdrVk.Core.Settings;

namespace NvHdrVk.Core.Tests.Install;

public class LayerInstallTests
{
    private const string Template = """{ "layer": { "name": "VK_LAYER_NVHDRVK_sdr_to_hdr", "library_path": "@LIBRARY_PATH@", "api_version": "1.4.0", "enable_environment": { "NV_HDR_VK": "1" } } }""";

    private static string Root(params string[] parts) => Path.Combine([OperatingSystem.IsWindows() ? @"C:\" : "/", .. parts]);

    [Fact]
    public void The_manifest_names_the_library_by_its_absolute_path()
    {
        var library = Root("home", "someone", ".local", "share", "nv-hdr-vk", LayerInstall.LibraryFileName);
        var manifest = LayerInstall.ReadManifest(LayerInstall.RenderManifest(Template, library));
        Assert.Null(manifest.Error);
        Assert.Equal(library, manifest.LibraryPath);
        Assert.Equal("1.4.0", manifest.ApiVersion);
    }

    /// <summary>A home directory can have anything in its name; the manifest must still be JSON that says the same path.</summary>
    [Theory]
    [InlineData("with space")]
    [InlineData("quote\"d")]
    [InlineData("back\\slash")]
    [InlineData("ünïcödé")]
    [InlineData("tab\there")]
    [InlineData("@LIBRARY_PATH@")]
    public void A_path_is_escaped_as_json_needs(string directory)
    {
        var library = Root("home", directory, LayerInstall.LibraryFileName);
        var json = LayerInstall.RenderManifest(Template, library);
        using var document = JsonDocument.Parse(json);
        Assert.Equal(library, document.RootElement.GetProperty("layer").GetProperty("library_path").GetString());
    }

    [Fact]
    public void A_relative_path_or_a_template_without_the_placeholder_is_refused()
    {
        Assert.Throws<ArgumentException>(() => LayerInstall.RenderManifest(Template, "lib/libVkLayer_nvhdrvk.so"));
        Assert.Throws<ArgumentException>(() => LayerInstall.RenderManifest(Template, ""));
        Assert.Throws<ArgumentException>(() => LayerInstall.RenderManifest("{}", Root("x.so")));
    }

    [Theory]
    [InlineData("", "it is not valid JSON")]
    [InlineData("nonsense", "it is not valid JSON")]
    [InlineData("[]", "it has no \"layer\" object")]
    [InlineData("{}", "it has no \"layer\" object")]
    [InlineData("""{ "layer": [] }""", "it has no \"layer\" object")]
    [InlineData("""{ "layer": {} }""", "it describes no layer, not VK_LAYER_NVHDRVK_sdr_to_hdr")]
    [InlineData("""{ "layer": { "name": "VK_LAYER_x", "library_path": "/x.so" } }""", "it describes VK_LAYER_x, not VK_LAYER_NVHDRVK_sdr_to_hdr")]
    [InlineData("""{ "layer": { "name": "VK_LAYER_NVHDRVK_sdr_to_hdr" } }""", "it has no library_path")]
    [InlineData("""{ "layer": { "name": "VK_LAYER_NVHDRVK_sdr_to_hdr", "library_path": "" } }""", "it has no library_path")]
    [InlineData("""{ "layer": { "name": "VK_LAYER_NVHDRVK_sdr_to_hdr", "library_path": 3 } }""", "it has no library_path")]
    [InlineData("""{ "layer": { "name": "VK_LAYER_NVHDRVK_sdr_to_hdr", "library_path": "/x.so" } }""", "it is not turned on by NV_HDR_VK=1")]
    [InlineData("""{ "layer": { "name": "VK_LAYER_NVHDRVK_sdr_to_hdr", "library_path": "/x.so", "enable_environment": { "NVHDR": "1" } } }""", "it is not turned on by NV_HDR_VK=1")]
    [InlineData("""{ "layer": { "name": "VK_LAYER_NVHDRVK_sdr_to_hdr", "library_path": "/x.so", "enable_environment": { "NV_HDR_VK": "0" } } }""", "it is not turned on by NV_HDR_VK=1")]
    public void A_manifest_that_cannot_be_used_says_why(string json, string why)
    {
        var manifest = LayerInstall.ReadManifest(json);
        Assert.NotNull(manifest.Error);
        Assert.StartsWith(why, manifest.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void A_manifest_may_have_comments_and_other_members()
    {
        var manifest = LayerInstall.ReadManifest(
            """
            {
              // written by hand
              "file_format_version": "1.2.1",
              "layer": { "name": "VK_LAYER_NVHDRVK_sdr_to_hdr", "library_path": "/x/y.so", "enable_environment": { "NV_HDR_VK": "1" }, "extra": [1, 2], },
            }
            """);
        Assert.Null(manifest.Error);
        Assert.Equal("/x/y.so", manifest.LibraryPath);
        Assert.Null(manifest.ApiVersion);
    }

    [Fact]
    public void The_install_paths_follow_the_data_home()
    {
        var home = Root("home", "someone");
        var paths = SettingsPaths.From(name => name == "HOME" ? home : null, windows: false);
        Assert.Equal(Path.Combine(home, ".local", "share", "nv-hdr-vk", "libVkLayer_nvhdrvk.so"), paths.InstalledLayerLibrary);
        Assert.Equal(Path.Combine(home, ".local", "share", "vulkan", "implicit_layer.d", "nvhdrvk.x86_64.json"), paths.InstalledLayerManifest);

        var data = Root("data");
        paths = SettingsPaths.From(name => name == "XDG_DATA_HOME" ? data : name == "HOME" ? home : null, windows: false);
        Assert.Equal(Path.Combine(data, "nv-hdr-vk", "libVkLayer_nvhdrvk.so"), paths.InstalledLayerLibrary);
        Assert.Equal(Path.Combine(data, "vulkan", "implicit_layer.d", "nvhdrvk.x86_64.json"), paths.InstalledLayerManifest);

        paths = SettingsPaths.From(_ => null, windows: false);
        Assert.Null(paths.InstalledLayerLibrary);
        Assert.Null(paths.InstalledLayerManifest);
        Assert.Null(paths.ImplicitLayerDirectory);
    }
}
