using NvHdrVk.Tests.Shared;

namespace NvHdrVk.Layer.Tests;

/// <summary>
/// Windows programs under Proton, in the Steam Runtime's container, through the layer: Direct3D 9 and 11 (DXVK) and
/// 12 (VKD3D-Proton), presented by <c>tools/proton-probe</c>. These are the layer's own tests of the Proton
/// cases; real games are played by hand.
/// <para>
/// They need what the converting tests need and, installed by Steam for this user, a Steam Linux Runtime and a Proton
/// build that has Wine's Wayland driver (GE-Proton has; Valve's Proton Experimental and Hotfix of December 2026 have
/// not, and a game on them stays on XWayland). <c>NV_HDR_VK_TEST_PROTON</c> names another Proton directory. Where any of
/// it is missing the tests are skipped. Nothing of the user's is touched: the Wine prefix is made under
/// <c>artifacts/proton</c>, once, which takes most of a minute.
/// </para>
/// </summary>
[Trait("Category", "Gpu")]
[Trait("Category", "Display")]
[Trait("Category", "Proton")]
[Collection(LayerSerialDefinition.Name)]
public class ProtonTests
{
    private static string Probe => Path.Combine(Artifacts.RepositoryRoot, "artifacts", "proton-probe", "d3dprobe.exe");

    private static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    private static string SteamRoot => Path.Combine(Home, ".local", "share", "Steam");

    private static string Runtime()
    {
        foreach (var name in (ReadOnlySpan<string>)["SteamLinuxRuntime_4", "SteamLinuxRuntime_sniper"])
        {
            var run = Path.Combine(SteamRoot, "steamapps", "common", name, "run");
            if (File.Exists(run))
            {
                return run;
            }
        }

        Assert.Skip("no Steam Linux Runtime under ~/.local/share/Steam");
        return "";
    }

    private static string Proton()
    {
        static bool HasWayland(string directory) =>
            File.Exists(Path.Combine(directory, "proton")) && File.Exists(Path.Combine(directory, "files", "lib", "wine", "x86_64-unix", "winewayland.so"));

        if (Environment.GetEnvironmentVariable("NV_HDR_VK_TEST_PROTON") is { Length: > 0 } named)
        {
            Assert.True(HasWayland(named), $"NV_HDR_VK_TEST_PROTON={named} is not a Proton build with Wine's Wayland driver");
            return named;
        }

        var tools = Path.Combine(SteamRoot, "compatibilitytools.d");
        var found = Directory.Exists(tools)
            ? Directory.GetDirectories(tools, "GE-Proton*").Where(HasWayland).OrderDescending(StringComparer.Ordinal).FirstOrDefault()
            : null;
        Assert.SkipWhen(found is null, "no GE-Proton with Wine's Wayland driver under ~/.local/share/Steam/compatibilitytools.d");
        return found!;
    }

    private const string ValidationManifest = "/usr/share/vulkan/explicit_layer.d/VkLayer_khronos_validation.json";

    /// <param name="Validation">What the validation layer, below this one, wrote; null when it wrote nothing.</param>
    private sealed record Played(int ExitCode, string[] Lines, Dictionary<string, string> Values, string Cache, string Everything, string[]? Validation);

    /// <summary>Runs the probe under Proton with the layer and returns what the layer logged in the probe's process.</summary>
    private static Played Play(string[] arguments, params ReadOnlySpan<(string Name, string? Value)> extra)
    {
        Assert.SkipWhen(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")), "WAYLAND_DISPLAY is not set: HDR surfaces are Wayland's");
        Artifacts.NeedLayer();
        Artifacts.Need(Probe, "tools/proton-probe/build.sh", "tools/proton-probe");
        var (runtime, proton) = (Runtime(), Proton());

        var root = Artifacts.RepositoryRoot;
        var prefix = Path.Combine(root, "artifacts", "proton", "compatdata");
        Directory.CreateDirectory(prefix);
        var state = Path.Combine(IsolatedSettings.Directory, "state-" + Guid.NewGuid().ToString("N"));
        var cache = Path.Combine(IsolatedSettings.Directory, "cache-" + Guid.NewGuid().ToString("N"));
        var readOnly = new List<string> { Path.Combine(root, "artifacts", "publish"), Path.Combine(root, "artifacts", "proton-probe") };
        if (Directory.Exists(Path.Combine(root, "lib")))
        {
            readOnly.Add(Path.Combine(root, "lib"));
        }

        var home = Path.Combine(IsolatedSettings.Directory, "home");
        Directory.CreateDirectory(home);
        var environment = new Dictionary<string, string?>
        {
            // Pressure-vessel imports the layers under $HOME/.local/share as well as $XDG_DATA_HOME, and the loader
            // keeps only the first of two layers with one name: an installed nv-hdr-vk would stand in for this build.
            ["HOME"] = home,

            // KWin shows a Proton game by kwinrc's numbers, and the isolated home and configuration have none of the
            // desktop's: off KDE the layer does not look for them, unless a test says otherwise.
            ["XDG_CURRENT_DESKTOP"] = null,
            ["XDG_DATA_HOME"] = Artifacts.DataHomeWithLayer(),
            ["XDG_CONFIG_HOME"] = Artifacts.EmptyConfigHome(),
            ["XDG_STATE_HOME"] = state,
            ["XDG_CACHE_HOME"] = cache,
            ["VK_ADD_IMPLICIT_LAYER_PATH"] = null,
            ["VK_IMPLICIT_LAYER_PATH"] = null,
            ["NV_HDR_VK"] = "1",
            ["DISABLE_NV_HDR_VK"] = null,
            ["NV_HDR_VK_LOG"] = "1",
            ["NV_HDR_VK_MATCH_DISPLAY"] = "0",
            ["NV_HDR_VK_MENU_CAPTURE"] = "0",
            ["NV_HDR_VK_TABLE_BUILDER"] = Path.Combine(IsolatedSettings.Directory, "no-builder"),
            ["NV_HDR_VK_PASS_THROUGH"] = null,
            ["NV_HDR_VK_DUMP_FRAME"] = null,
            ["NV_HDR_VK_TEST_GC_EVERY"] = null,
            ["NV_HDR_VK_TEST_CYCLE_EVERY"] = null,
            ["NV_HDR_VK_TEST_BUILDER_TIMEOUT_MS"] = null,
            ["STEAM_COMPAT_DATA_PATH"] = prefix,
            ["STEAM_COMPAT_CLIENT_INSTALL_PATH"] = SteamRoot,
            ["PROTON_ENABLE_WAYLAND"] = "1",

            // The container shares the home and /tmp; this checkout may be anywhere.
            ["PRESSURE_VESSEL_FILESYSTEMS_RO"] = string.Join(':', readOnly),
            ["PRESSURE_VESSEL_FILESYSTEMS_RW"] = Path.Combine(root, "artifacts", "proton"),

            // The validation layer, which the loader puts below this one: it sees what this layer makes of what DXVK
            // and VKD3D-Proton ask for. It writes to a file, since nothing of a Windows program's output comes back.
            ["VK_INSTANCE_LAYERS"] = "VK_LAYER_KHRONOS_validation",
            ["VK_LAYER_LOG_FILENAME"] = Path.Combine(state, "validation.log"),
            ["VK_LAYER_REPORT_FLAGS"] = "error,warn,info",
        };
        foreach (var (name, value) in extra)
        {
            environment[name] = value;
        }

        Directory.CreateDirectory(state);
        var result = Artifacts.Run(runtime, ["--", Path.Combine(proton, "proton"), "run", Probe, .. arguments], environment, timeoutSeconds: 600);
        var everything = $"exit {result.ExitCode}\n{result.Output}\n{result.Error}";
        var log = Path.Combine(state, "nv-hdr-vk", "layer.log");
        Assert.True(File.Exists(log), $"the layer wrote no log under Proton:\n{everything}");

        // Wine's own processes (explorer.exe, services) load the layer too; the game is the probe.
        var all = File.ReadAllLines(log);
        var first = all.FirstOrDefault(l => l.Contains(" in d3dprobe.exe ", StringComparison.Ordinal));
        Assert.True(first is not null, $"the layer was not in the probe:\n{string.Join('\n', all)}\n{everything}");
        var process = first![..(first.IndexOf(']', StringComparison.Ordinal) + 1)];
        string[] lines = [.. all.Where(l => l.StartsWith(process, StringComparison.Ordinal))];
        var validation = Path.Combine(state, "validation.log");
        return new Played(
            result.ExitCode, lines, ProgramResult.Values(string.Join('\n', lines)), cache, $"{string.Join('\n', lines)}\n{everything}",
            File.Exists(validation) ? File.ReadAllLines(validation) : null);
    }

    private static string[] Complaints(Played played) =>
        [.. played.Lines.Where(TestHostTests.IsComplaint)];

    [Theory]
    [InlineData(9, 1)]
    [InlineData(11, 1)]
    [InlineData(12, 2)] // VKD3D-Proton makes its swapchain twice before the first frame.
    public void A_direct3d_game_on_wines_wayland_driver_is_converted(int api, int swapchains)
    {
        var played = Play([api.ToString(System.Globalization.CultureInfo.InvariantCulture), "300", "960", "540"]);
        Assert.True(played.ExitCode == 0, played.Everything);
        Assert.SkipWhen(played.Lines.Any(l => l.Contains("reason=no-hdr-format", StringComparison.Ordinal)), "this desktop's surfaces do not offer HDR10");
        Assert.Contains(played.Lines, l => l.Contains("960x540", StringComparison.Ordinal) && l.Contains("SrgbNonLinear converted to HDR10 (", StringComparison.Ordinal) && l.Contains("Wayland surface", StringComparison.Ordinal));
        Assert.Equal(300, ProgramResult.Number(played.Values, "converted_presents"));
        Assert.Equal((swapchains, swapchains, 0L), (ProgramResult.Number(played.Values, "swapchains"), ProgramResult.Number(played.Values, "swapchains_converted"), ProgramResult.Number(played.Values, "swapchains_leaked")));
        Assert.Equal(0, ProgramResult.Number(played.Values, "allocated_bytes"));
        Assert.Empty(Complaints(played));

        // DXVK and VKD3D-Proton ask for what current games get: swapchain maintenance, present ids and waits, present
        // timing. All of it goes down through the layer, and the validation layer below has nothing to say about it.
        NothingFromValidation(played);

        // Wine keeps a Vulkan instance of its own to the end; the game's went when the game let go of it.
        Assert.Contains(played.Lines, l => l.Contains(" instance ", StringComparison.Ordinal) && l.Contains(" destroyed (", StringComparison.Ordinal));
    }

    /// <summary>
    /// KWin knows a Proton game by the file its process runs, Wine's loader, and so does the layer inside Steam's
    /// container: with kwinrc's reference white for Windows applications at 500 nits, the game's paper white is 500.
    /// </summary>
    [Fact]
    public void A_proton_games_paper_white_follows_kwinrcs_reference_white_for_windows_applications()
    {
        var config = Path.Combine(IsolatedSettings.Directory, "kwin-config-" + Guid.NewGuid().ToString("N"));
        var system = Path.Combine(config, "system");
        Directory.CreateDirectory(system);
        File.WriteAllText(Path.Combine(config, "kwinrc"), "[Windows_HDR]\nMaxLuminance=800\nReference=500\n");

        // The system's configuration is an empty directory of the test's: the desktop's own is not read.
        var played = Play(["11", "60", "960", "540"], ("XDG_CONFIG_HOME", config), ("XDG_CONFIG_DIRS", system), ("XDG_CURRENT_DESKTOP", "KDE"), ("NV_HDR_VK_MATCH_DISPLAY", null));
        Assert.True(played.ExitCode == 0, played.Everything);
        Assert.Contains(played.Lines, l => l.EndsWith("picture: KWin treats this program as a Windows application, taking its reference white to be 500 nits and its peak 800 (kwinrc [Windows_HDR]): middle grey and paper white follow it", StringComparison.Ordinal));
        Assert.Contains(played.Lines, l => l.Contains("settings: ", StringComparison.Ordinal) && l.Contains(" paper_white_nits=500 ", StringComparison.Ordinal));
        Assert.Empty(Complaints(played));
    }

    /// <summary>
    /// A game that asks Direct3D for a 10-bit back buffer without asking for HDR (Unreal Engine's default, among
    /// others) gets ten bits of SDR from DXVK and VKD3D-Proton where the surface offers them. It is SDR like any
    /// other, and is converted; a game that asks for an sRGB back buffer likewise (DXVK gives that one a UNORM
    /// swapchain, and makes the sRGB views of its images itself).
    /// </summary>
    [Theory]
    [InlineData(11, "10bit", "A2B10G10R10UnormPack32")]
    [InlineData(12, "10bit", "A2B10G10R10UnormPack32")]
    [InlineData(11, "srgb", "R8G8B8A8Unorm")]
    public void A_game_with_a_ten_bit_or_an_srgb_back_buffer_is_converted(int api, string variant, string format)
    {
        var played = Play([api.ToString(System.Globalization.CultureInfo.InvariantCulture), "200", "960", "540", variant]);
        Assert.True(played.ExitCode == 0, played.Everything);
        Assert.SkipWhen(played.Lines.Any(l => l.Contains("reason=no-hdr-format", StringComparison.Ordinal)), "this desktop's surfaces do not offer HDR10");
        Assert.True(
            played.Lines.Any(l => l.Contains("960x540", StringComparison.Ordinal) && l.Contains($"{format} SrgbNonLinear converted to HDR10 (", StringComparison.Ordinal)),
            played.Everything);
        Assert.Equal(200, ProgramResult.Number(played.Values, "converted_presents"));
        Assert.Equal(0, ProgramResult.Number(played.Values, "allocated_bytes"));
        Assert.Empty(Complaints(played));
        NothingFromValidation(played);
    }

    /// <summary>
    /// The validation layer ran below this one and had nothing to say. Where it is installed it must have run: a
    /// log that is not there is a check that was not made, which is not the same as one that passed.
    /// </summary>
    private static void NothingFromValidation(Played played)
    {
        if (!File.Exists(ValidationManifest))
        {
            return;
        }

        Assert.True(played.Validation is not null, "the validation layer is installed and wrote no log:\n" + played.Everything);
        Assert.Contains(played.Validation, l => l.Contains("Current Validation Enabled", StringComparison.Ordinal));
        Assert.DoesNotContain(played.Validation, l => l.Contains("Validation Error", StringComparison.Ordinal) || l.Contains("Validation Warning", StringComparison.Ordinal));
    }

    /// <summary>The default everywhere, and all there is on Valve's own builds: the game's window is XWayland's, which has no HDR.</summary>
    [Fact]
    public void A_game_left_on_xwayland_is_not_converted_and_the_log_says_what_to_set()
    {
        var played = Play(["11", "200", "960", "540"], ("PROTON_ENABLE_WAYLAND", "0"));
        Assert.True(played.ExitCode == 0, played.Everything);
        var refused = Array.FindIndex(played.Lines, l => l.Contains("left as it is, reason=no-hdr-format: ", StringComparison.Ordinal));
        Assert.True(refused >= 0, played.Everything);
        Assert.EndsWith("the game is on X11 or XWayland, or HDR is off on the desktop.", played.Lines[refused], StringComparison.Ordinal);
        Assert.EndsWith("such as GE-Proton, and PROTON_ENABLE_WAYLAND=1) or inside gamescope --hdr-enabled.", played.Lines[refused + 1], StringComparison.Ordinal);
        Assert.Equal((200L, 0L), (ProgramResult.Number(played.Values, "presents"), ProgramResult.Number(played.Values, "converted_presents")));
    }

    /// <summary>
    /// TrueHDR for a Proton game: the layer, inside Wine inside the container, starts the real builder there, where
    /// CUDA's driver library has only its versioned name and NVIDIA's feature asks for the other (see
    /// <c>CudaName</c>); the table comes, and the frames are looked up in it.
    /// </summary>
    [Fact]
    [Trait("Category", "Sdk")]
    public void TrueHdrs_table_is_built_inside_the_container_for_a_direct3d_game()
    {
        Artifacts.NeedCli();
        var sdk = Path.Combine(Artifacts.RepositoryRoot, "lib");
        Assert.SkipUnless(File.Exists(Path.Combine(sdk, "VideoFX", "lib", "libVideoFX.so")), "the TrueHDR SDK is not in lib/ (docs/sdk-setup.md)");

        // Long enough at any refresh rate for the settle time and the builder: the probe presents with vertical sync.
        var played = Play(["11", "900", "960", "540"], ("NV_HDR_VK_TABLE_BUILDER", Artifacts.Cli), ("NV_HDR_VK_SDK", sdk));
        Assert.True(played.ExitCode == 0, played.Everything);
        Assert.SkipWhen(played.Lines.Any(l => l.Contains("reason=no-hdr-format", StringComparison.Ordinal)), "this desktop's surfaces do not offer HDR10");
        Assert.Contains(played.Lines, l => l.Contains("TrueHDR table truehdr-p1000-m50-c100-s100.tbl built in ", StringComparison.Ordinal));
        Assert.Contains(played.Lines, l => l.Contains("swapchain 1: converted by TrueHDR from present ", StringComparison.Ordinal));
        Assert.Equal((1L, 0L), (ProgramResult.Number(played.Values, "truehdr_tables"), ProgramResult.Number(played.Values, "truehdr_failures")));
        Assert.Equal(900, ProgramResult.Number(played.Values, "converted_presents"));
        Assert.Empty(Complaints(played));

        // The name was given by a link in the cache, to the library as the container has it.
        var names = Path.Combine(played.Cache, "nv-hdr-vk", "names");
        var link = Assert.Single(Directory.GetFiles(names, "libcuda.so", SearchOption.AllDirectories));
        Assert.StartsWith("libcuda.so.", Path.GetFileName(new FileInfo(link).LinkTarget), StringComparison.Ordinal);
    }
}
