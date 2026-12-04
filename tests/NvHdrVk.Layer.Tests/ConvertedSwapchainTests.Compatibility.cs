using NvHdrVk.Core.Settings;
using NvHdrVk.Tests.Shared;

namespace NvHdrVk.Layer.Tests;

/// <summary>
/// The layer beside the other things a game runs with: gamescope, MangoHud on either side of it, NVIDIA's
/// presentation layer generating frames. Each needs the thing installed and is skipped where it is not.
/// </summary>
public partial class ConvertedSwapchainTests
{
    private const string MangoHudManifest = "/usr/share/vulkan/implicit_layer.d/MangoHud.x86_64.json";
    private const string NvidiaLayersManifest = "/usr/share/vulkan/implicit_layer.d/nvidia_layers.json";

    /// <summary>The layer's lines from the test host's own process: inside gamescope the layer may be in gamescope too.</summary>
    private static string[] HostLines(ProgramResult result)
    {
        var lines = TestHostTests.LayerLines(result);
        var first = lines.FirstOrDefault(l => l.Contains(" in nvhdr-testhost ", StringComparison.Ordinal));
        Assert.True(first is not null, $"the layer said nothing in the test host:\n{result.Error}");
        var process = first![..(first.IndexOf(']', StringComparison.Ordinal) + 1)];
        string[] own = [.. lines.Where(l => l.StartsWith(process, StringComparison.Ordinal))];

        // The host ended as a game should, whatever became of what it ran inside.
        Assert.True(own[^1].EndsWith("instance 1 destroyed (0 live)", StringComparison.Ordinal), $"the test host did not end cleanly:\n{result.Output}\n{result.Error}");
        return own;
    }

    /// <summary>The layer's warnings and errors, but for those that only say a test's setting is in force.</summary>
    private static string[] Complaints(IEnumerable<string> lines) =>
        [.. lines.Where(l => TestHostTests.IsComplaint(l) && !l.Contains(" warn  NV_HDR_VK_DUMP_FRAME", StringComparison.Ordinal))];

    private static string[] Gamescope(bool hdr, bool layerInGamescopeToo)
    {
        Assert.SkipWhen(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")), "WAYLAND_DISPLAY is not set: gamescope gets its HDR from a Wayland desktop");
        var gamescope = Artifacts.Tool("gamescope");
        var env = Artifacts.Tool("env");
        return [gamescope, .. hdr ? ["--hdr-enabled"] : Array.Empty<string>(), "-W", "960", "-H", "540", "--", .. layerInGamescopeToo ? [] : new[] { env, "NV_HDR_VK=1" }];
    }

    /// <summary>
    /// A game inside gamescope is on X11, where the desktop offers no HDR; gamescope's own layer, below this one,
    /// offers HDR10 on that surface when gamescope was started with <c>--hdr-enabled</c>. Either way of saying NV_HDR_VK=1
    /// works: for the game alone, or for gamescope and everything in it (a Steam launch option does the second).
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Inside_gamescope_with_hdr_on_a_game_on_x11_is_converted(bool layerInGamescopeToo)
    {
        var result = TestHostTests.RunHost(
            layer: layerInGamescopeToo,
            ["--frames", "400", "--size", "960x540", "--video-driver", "x11"],
            inside: Gamescope(hdr: true, layerInGamescopeToo));
        var lines = HostLines(result);
        Assert.SkipWhen(lines.Any(l => l.Contains("reason=no-hdr-format", StringComparison.Ordinal)), "gamescope offers no HDR here: the desktop's HDR is off");
        Assert.Contains(lines, l => l.Contains("SrgbNonLinear converted to HDR10 (", StringComparison.Ordinal) && l.Contains("X11", StringComparison.Ordinal));

        var layer = ProgramResult.Values(string.Join('\n', lines));
        Assert.Equal(400, ProgramResult.Number(layer, "converted_presents"));
        Assert.Equal(400, ProgramResult.Number(ProgramResult.Values(result.Output), "frames"));
        Assert.Empty(Complaints(lines));
    }

    /// <summary>Without <c>--hdr-enabled</c> there is nothing to convert to, and the log says what to do about it, on a line that is not cut short.</summary>
    [Fact]
    public void Inside_gamescope_without_hdr_the_game_is_left_alone_and_the_log_says_what_to_start_gamescope_with()
    {
        var result = TestHostTests.RunHost(
            layer: false,
            ["--frames", "200", "--size", "960x540", "--video-driver", "x11"],
            inside: Gamescope(hdr: false, layerInGamescopeToo: false));
        var lines = HostLines(result);
        var refused = Array.FindIndex(lines, l => l.Contains("left as it is, reason=no-hdr-format: ", StringComparison.Ordinal));
        Assert.True(refused >= 0, string.Join('\n', lines));
        Assert.EndsWith("the game is on X11 or XWayland, or HDR is off on the desktop.", lines[refused], StringComparison.Ordinal);
        Assert.EndsWith(
            "device 1 swapchain 1: Turn HDR on for the display, and run the game on native Wayland (a Proton game: a build with Wine's Wayland driver, such as GE-Proton, and PROTON_ENABLE_WAYLAND=1) or inside gamescope --hdr-enabled.",
            lines[refused + 1],
            StringComparison.Ordinal);

        var layer = ProgramResult.Values(string.Join('\n', lines));
        Assert.Equal((200L, 0L), (ProgramResult.Number(layer, "presents"), ProgramResult.Number(layer, "converted_presents")));
    }

    /// <summary>
    /// MangoHud is an implicit layer from the system's directory, which the loader puts below this one: it draws on
    /// the HDR10 image, after the conversion, and the game's picture reaches this layer without it. With its manifest
    /// where the loader looks first it is above: its text is in the picture this layer is given and is converted with
    /// it. Both work; what each looks like is in the write-up.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void With_mangohud_below_its_text_is_not_in_the_games_picture_and_above_it_is_converted_with_it(bool above)
    {
        Assert.SkipUnless(File.Exists(MangoHudManifest), "MangoHud is not installed here");
        var directory = DumpDirectory();
        var extra = With(("MANGOHUD", "1"), ("VK_LOADER_DEBUG", "layer"), ("NV_HDR_VK_DUMP_FRAME", Path.Combine(directory, "x-")), ("NV_HDR_VK_DUMP_FRAME_AT", "150"));
        if (above)
        {
            extra["XDG_CONFIG_HOME"] = Artifacts.ConfigHomeWithManifest("mangohud-above", MangoHudManifest);
        }

        var result = RunConverting(["--frames", "300", "--size", "960x540", "--pattern", "clear"], extra);
        var lines = TestHostTests.LayerLines(result);
        Assert.Contains(lines, l => l.Contains("converted to HDR10 (", StringComparison.Ordinal));
        Assert.Equal(300, ProgramResult.Number(LayerValues(result), "converted_presents"));
        Assert.Empty(Complaints(lines));

        // MangoHud was in the device's chain, on the side of this layer that was meant: a picture without its text
        // is otherwise also what a MangoHud that never loaded leaves.
        var chain = InsertedInDevice(result);
        var (mangoHud, own) = (Array.IndexOf(chain, "VK_LAYER_MANGOHUD_overlay_x86_64"), Array.IndexOf(chain, NvHdrVk.Core.Install.LayerInstall.LayerName));
        Assert.True(mangoHud >= 0 && own >= 0, $"the device's layers were {string.Join(", ", chain)}");
        Assert.Equal(above, mangoHud > own);

        // The host cleared the whole image to one colour: anything else in what this layer was given is MangoHud's.
        var dump = Assert.Single(ReadDumps(directory));
        var colours = AssertConverted(dump, HdrSettings.Default);
        if (above)
        {
            Assert.True(colours > 4, $"{colours} colours in the picture: MangoHud's text is not in it");
        }
        else
        {
            Assert.Equal(1, colours);
        }

        Directory.Delete(directory, recursive: true);
    }

    /// <summary>
    /// NVIDIA's presentation layer, below this one, makes frames of its own between the game's (Smooth Motion) from
    /// the HDR10 frames this layer presents. Every frame the game presents is converted, and the game ends as it
    /// would without.
    /// </summary>
    [Fact]
    public void With_smooth_motion_below_every_frame_of_the_game_is_converted()
    {
        Assert.SkipUnless(
            File.Exists(NvidiaLayersManifest) && File.ReadAllText(NvidiaLayersManifest).Contains("VK_LAYER_NV_present", StringComparison.Ordinal),
            "NVIDIA's presentation layer is not installed here");
        var result = RunConverting(["--frames", "600", "--size", "960x540"], With(("NVPRESENT_ENABLE_SMOOTH_MOTION", "1"), ("VK_LOADER_DEBUG", "layer")));
        var lines = TestHostTests.LayerLines(result);

        // NVIDIA's layer was in the device's chain, below this one. Whether it made frames of its own there is no
        // telling from here: what it presents is its business with the driver.
        var chain = InsertedInDevice(result);
        var (nvidia, own) = (Array.IndexOf(chain, "VK_LAYER_NV_present"), Array.IndexOf(chain, NvHdrVk.Core.Install.LayerInstall.LayerName));
        Assert.True(nvidia >= 0 && own >= 0, $"the device's layers were {string.Join(", ", chain)}");
        Assert.True(nvidia < own, $"the device's layers were {string.Join(", ", chain)}");
        Assert.Contains(lines, l => l.Contains("converted to HDR10 (", StringComparison.Ordinal));
        var layer = LayerValues(result);
        Assert.Equal(600, ProgramResult.Number(layer, "converted_presents"));
        Assert.Equal(600, ProgramResult.Number(ProgramResult.Values(result.Output), "frames"));
        Assert.Equal(0, ProgramResult.Number(layer, "allocated_bytes"));
        Assert.Empty(Complaints(lines));
    }

    /// <summary>
    /// The layers the loader put in the device's chain, the driver's side first, as it says them when asked
    /// (<c>VK_LOADER_DEBUG=layer</c>): <c>Inserted device layer "VK_LAYER_x" (library)</c>.
    /// </summary>
    private static string[] InsertedInDevice(ProgramResult result)
    {
        const string Said = "Inserted device layer \"";
        var names = new List<string>();
        foreach (var line in (result.Error + "\n" + result.Output).Split('\n'))
        {
            var at = line.IndexOf(Said, StringComparison.Ordinal);
            var end = at < 0 ? -1 : line.IndexOf('"', at + Said.Length);
            if (end > 0)
            {
                names.Add(line[(at + Said.Length)..end]);
            }
        }

        return [.. names];
    }
}
