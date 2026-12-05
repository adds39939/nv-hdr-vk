using NvHdrVk.Cli;
using NvHdrVk.Core.Install;
using NvHdrVk.Core.Settings;
using Xunit;

namespace NvHdrVk.Core.Tests.Cli;

/// <summary>
/// What <c>nvhdr doctor</c> says of the desktop's brightness settings, the Proton builds, the other layers, and
/// what it all comes to for a game.
/// </summary>
public class DoctorDesktopTests
{
    /// <summary>kscreen-doctor -o as KWin 6.8 prints it, colours and all, for an output whose peak the user overrode and one that states its own.</summary>
    private const string Listed =
        "\u001b[01;32mOutput: \u001b[0;0m1 HDMI-A-1 e00bc2fa-dd1a-4720-92e2-febb73091e61\n"
        + "\t\u001b[01;32menabled\u001b[0;0m\n"
        + "\t\u001b[01;33mModes: \u001b[0;0m 1:3840x2160@60.00 \n"
        + "\tHDR: \u001b[01;32menabled\u001b[0;0m\n"
        + "\t\tSDR brightness: 500 nits\n"
        + "\t\tPeak brightness: unknown, overridden with: 800 nits\n"
        + "\t\tMax average brightness: unknown\n"
        + "\u001b[01;32mOutput: \u001b[0;0m2 DP-3 0f6d\n"
        + "\t\tPeak brightness: 1015 nits\n"
        + "\u001b[01;32mOutput: \u001b[0;0m3 DP-1 77aa\n"
        + "\t\tPeak brightness: unknown\n";

    private static string[] Lines(string output, string mark) =>
        [.. output.Split('\n').Where(l => l.StartsWith("  " + mark, StringComparison.Ordinal)).Select(l => l[11..])];

    private static string Summary(string output) => output[output.IndexOf("A game started with NV_HDR_VK=1\n", StringComparison.Ordinal)..];

    [Fact]
    public void Each_outputs_peak_is_read_from_what_kscreen_doctor_prints_for_people()
    {
        var peaks = DoctorCommand.ParseOutputPeaks(Listed);
        Assert.Equal(2, peaks.Count);
        Assert.Equal(800, peaks["HDMI-A-1"]);
        Assert.Equal(1015, peaks["DP-3"]);

        Assert.Empty(DoctorCommand.ParseOutputPeaks(null));
        Assert.Empty(DoctorCommand.ParseOutputPeaks(""));
        Assert.Empty(DoctorCommand.ParseOutputPeaks(FakeMachine.KscreenTwoOutputs));
        Assert.Empty(DoctorCommand.ParseOutputPeaks("Peak brightness: 900 nits\n")); // of no output
        Assert.Empty(DoctorCommand.ParseOutputPeaks("Output: 1 A x\nPeak brightness: -5 nits\nOutput: 2\nPeak brightness: 700 nits\nOutput: 3 B y\nPeak brightness: NaN nits\n\u001b["));
    }

    [Fact]
    public void A_desktop_that_shows_203_nits_as_203_and_a_peak_that_agrees_or_follows_need_no_advice()
    {
        var hdr = HdrSettings.Default;
        Assert.Null(DoctorCommand.BrightnessAdvice("DP-3", 203, 1000, hdr, follows: false));
        Assert.Null(DoctorCommand.BrightnessAdvice("DP-3", 200, 1015, hdr, follows: false));      // within a twentieth
        Assert.Null(DoctorCommand.BrightnessAdvice("DP-3", 203, null, hdr, follows: false));      // nothing known of the peak
        Assert.Null(DoctorCommand.BrightnessAdvice("DP-3", 203, 5000, hdr with { PeakNits = HdrLimits.MaxPeakNits }, follows: false)); // as near as the setting goes
        Assert.Null(DoctorCommand.BrightnessAdvice("DP-3", 0, 1000, hdr, follows: false));
        Assert.Null(DoctorCommand.BrightnessAdvice("DP-3", double.NaN, 1000, hdr, follows: false));

        // A peak nothing states follows the display in a game: whatever the display's peak, there is nothing to set.
        Assert.Null(DoctorCommand.BrightnessAdvice("DP-3", 203, 800, hdr, follows: true));
        Assert.Null(DoctorCommand.BrightnessAdvice("DP-3", 203, 1496, hdr, follows: true));
        Assert.Null(DoctorCommand.BrightnessAdvice("DP-3", 203, null, hdr, follows: true));

        // A stated one that does not agree is said, with both ways to have it agree.
        Assert.Equal(
            "DP-3: the desktop takes the display's peak to be 800 nits and hdr.peakNits is 1000: what is above the display's peak is compressed into it. "
            + "To match the display: nvhdr settings set hdr.peakNits 800, or nvhdr settings unset hdr.peakNits to have it follow the display",
            DoctorCommand.BrightnessAdvice("DP-3", 203, 800, hdr, follows: false));
        Assert.Equal(
            "DP-3: the desktop takes the display's peak to be 1496 nits and hdr.peakNits is 1000: the display's brightest is not used. "
            + "To match the display: nvhdr settings set hdr.peakNits 1500, or nvhdr settings unset hdr.peakNits to have it follow the display",
            DoctorCommand.BrightnessAdvice("DP-3", 203, 1496, hdr, follows: false));
    }

    [Fact]
    public void A_brighter_desktop_is_said_with_what_it_does_to_the_layers_nits_and_what_the_peak_does()
    {
        var hdr = HdrSettings.Default;
        const string Kwin = "KWin shows what a native game presents as 203 nits at the desktop's SDR brightness, ";
        static string Dimmer(string name) => $"For a native game's nits to be the display's: kscreen-doctor output.{name}.sdr-brightness.203 (the desktop's SDR windows get dimmer with it)";

        // A display: SDR at 500 nits, peak 800. 800 * 203 / 500 = 325 of the layer's nits, below the least peak.
        Assert.Equal(
            "HDMI-A-1: " + Kwin + "500 nits here, so everything the layer writes is shown 2.46 times as bright, "
            + "and the display's peak (800 nits) is reached at 325 of the layer's nits. "
            + "hdr.peakNits is not set, so a game's follows the display: 400, the least it can be. " + Dimmer("HDMI-A-1"),
            DoctorCommand.BrightnessAdvice("HDMI-A-1", 500, 800, hdr, follows: true));
        Assert.Equal(
            "HDMI-A-1: " + Kwin + "500 nits here, so everything the layer writes is shown 2.46 times as bright, "
            + "and the display's peak (800 nits) is reached at 325 of the layer's nits. "
            + "hdr.peakNits is 1000: what is above the display's peak is compressed into it. "
            + "To match the display: nvhdr settings set hdr.peakNits 400, or nvhdr settings unset hdr.peakNits to have it follow the display. " + Dimmer("HDMI-A-1"),
            DoctorCommand.BrightnessAdvice("HDMI-A-1", 500, 800, hdr, follows: false));

        // A display with room: 1600 * 203 / 300 = 1083, which the setting can be.
        Assert.Equal(
            "DP-3: " + Kwin + "300 nits here, so everything the layer writes is shown 1.48 times as bright, "
            + "and the display's peak (1600 nits) is reached at 1083 of the layer's nits. "
            + "hdr.peakNits is not set, so a game's follows the display: 1080. " + Dimmer("DP-3"),
            DoctorCommand.BrightnessAdvice("DP-3", 300, 1600, hdr, follows: true));
        Assert.Equal(
            "DP-3: " + Kwin + "300 nits here, so everything the layer writes is shown 1.48 times as bright, "
            + "and the display's peak (1600 nits) is reached at 1083 of the layer's nits. "
            + "hdr.peakNits is 1000: the display's brightest is not used. "
            + "To match the display: nvhdr settings set hdr.peakNits 1080, or nvhdr settings unset hdr.peakNits to have it follow the display. " + Dimmer("DP-3"),
            DoctorCommand.BrightnessAdvice("DP-3", 300, 1600, hdr, follows: false));

        // Stated, and as the display is: only the desktop's side is said.
        Assert.Equal(
            "DP-3: " + Kwin + "300 nits here, so everything the layer writes is shown 1.48 times as bright, "
            + "and the display's peak (1600 nits) is reached at 1083 of the layer's nits. " + Dimmer("DP-3"),
            DoctorCommand.BrightnessAdvice("DP-3", 300, 1600, hdr with { PeakNits = 1080 }, follows: false));

        // Nothing known of the peak.
        Assert.Equal(
            "DP-3: " + Kwin + "440 nits here, so everything the layer writes is shown 2.17 times as bright. " + Dimmer("DP-3"),
            DoctorCommand.BrightnessAdvice("DP-3", 440, null, hdr, follows: true));

        // KDE's HDR calibration has set kwinrc's reference for Windows applications to the SDR brightness: taking that
        // down to 203 dims Proton games too, until the calibration is run again. A reference of 203 is no matter.
        Assert.EndsWith(
            "kscreen-doctor output.HDMI-A-1.sdr-brightness.203 (the desktop's SDR windows get dimmer with it, and so do Proton games, whose 500 nits kwinrc then has shown at 203, until KDE's HDR calibration is run again)",
            DoctorCommand.BrightnessAdvice("HDMI-A-1", 500, 800, hdr, follows: true, windowsReference: 500f));
        Assert.EndsWith(Dimmer("HDMI-A-1"), DoctorCommand.BrightnessAdvice("HDMI-A-1", 500, 800, hdr, follows: true, windowsReference: 203f));
    }

    /// <summary>
    /// KWin shows a Proton game by kwinrc's numbers for Windows applications, which KDE's HDR calibration sets to the
    /// display's: doctor says what a Proton game's settings come to on each output, and where KWin would compress
    /// every picture, how to stop it.
    /// </summary>
    [Fact]
    public void What_kwin_makes_of_a_proton_game_is_said_with_what_its_settings_come_to()
    {
        const string Treats = ": KWin treats a Proton game as a Windows application, whatever the layer's metadata says, and ";
        static HdrSettings Defaults(DesktopMatch desktop) => SettingsResolver.ResolveHdr(new SettingsFile(), GameIdentity.None, EnvironmentOverrides.None, null, null, desktop);

        // A calibrated television: the game's nits are the display's.
        Assert.Equal(
            "HDMI-A-1" + Treats + "takes its pictures' reference white and peak from kwinrc's [Windows_HDR], Reference 500 and MaxLuminance 800: "
            + "what it presents as 500 nits is shown at the SDR brightness, 500 nits here, so its nits are the display's. "
            + "A Proton game's peak comes to 800, its middle grey to 100 and its paper white to 500",
            DoctorCommand.WindowsApplicationAdvice("HDMI-A-1", 500, 800, (500f, 800f), Defaults));

        // The same numbers on a display of another brightness: kwinrc has one set for all of them.
        Assert.Equal(
            "DP-3" + Treats + "takes its pictures' reference white and peak from kwinrc's [Windows_HDR], Reference 500 and MaxLuminance 800: "
            + "what it presents as 500 nits is shown at the SDR brightness, 440 nits here, so it is shown 0.88 times as bright as written. "
            + "A Proton game's peak comes to 1140, its middle grey to 100 and its paper white to 500",
            DoctorCommand.WindowsApplicationAdvice("DP-3", 440, 1000, (500f, 800f), Defaults));

        // Nothing in kwinrc: KWin's 203 and 1000, which a brighter desktop pushes past the display's peak.
        Assert.Equal(
            "DP-3" + Treats + "with nothing in kwinrc's [Windows_HDR] takes its pictures' reference white to be 203 nits and their peak 1000: "
            + "what it presents as 203 nits is shown at the SDR brightness, 440 nits here, so it is shown 2.17 times as bright as written. "
            + "A Proton game's peak comes to 1000, its middle grey to 50 and its paper white to 203. "
            + "KWin compresses its every picture into the display's 1000 nits, mid-tones as well: ticking \"Assume Windows HDR applications are calibrated for this screen\" "
            + "at the end of KDE's HDR calibration (System Settings > Display & Monitor) sets kwinrc to match the display",
            DoctorCommand.WindowsApplicationAdvice("DP-3", 440, 1000, (null, null), Defaults));

        // Nothing known of the peak: the built-in one, and no word of compressing.
        Assert.Equal(
            "DP-3" + Treats + "with nothing in kwinrc's [Windows_HDR] takes its pictures' reference white to be 203 nits and their peak 1000: "
            + "what it presents as 203 nits is shown at the SDR brightness, 203 nits here, so its nits are the display's. "
            + "A Proton game's peak comes to 1000, its middle grey to 50 and its paper white to 203",
            DoctorCommand.WindowsApplicationAdvice("DP-3", 203, null, (null, null), Defaults));

        // What is stated is what a game gets; an SDR brightness that is no number says nothing.
        var stated = new SettingsFile();
        stated.Hdr.MiddleGrey = 60;
        Assert.EndsWith(
            "A Proton game's peak comes to 800, its middle grey to 60 and its paper white to 500",
            DoctorCommand.WindowsApplicationAdvice("HDMI-A-1", 500, 800, (500f, 800f), d => SettingsResolver.ResolveHdr(stated, GameIdentity.None, EnvironmentOverrides.None, null, null, d)));
        Assert.Null(DoctorCommand.WindowsApplicationAdvice("HDMI-A-1", 0, 800, (500f, 800f), Defaults));
        Assert.Null(DoctorCommand.WindowsApplicationAdvice("HDMI-A-1", double.NaN, 800, (500f, 800f), Defaults));
    }

    [Fact]
    public void Doctor_says_the_outputs_peak_and_what_the_desktops_brightness_does()
    {
        var machine = FakeMachine.Healthy();
        machine.Programs["kscreen-doctor -o"] = new ProcessResult(0, Listed);
        var (exit, output, _) = machine.Invoke("doctor");
        Assert.Equal(0, exit);
        Assert.Contains("HDMI-A-1 3840x2160: HDR on, wide colour gamut on, SDR content shown at 500 nits, peak 800 nits", Lines(output, "ok"));
        Assert.Contains(Lines(output, "note"), l => l.StartsWith("HDMI-A-1: KWin shows what a native game presents as 203 nits at the desktop's SDR brightness, 500 nits here", StringComparison.Ordinal)
            && l.Contains("the display's peak (800 nits) is reached at 325 of the layer's nits", StringComparison.Ordinal));
        Assert.Contains(Lines(output, "note"), l => l.StartsWith("HDMI-A-1: KWin treats a Proton game as a Windows application", StringComparison.Ordinal)
            && l.Contains("with nothing in kwinrc's [Windows_HDR]", StringComparison.Ordinal)
            && l.Contains("compresses its every picture into the display's 800 nits", StringComparison.Ordinal));

        // KDE's calibration has set kwinrc for the display: the user's file is read.
        machine.Files[machine.ConfigHome + "/kwinrc"] = "[Windows_HDR]\nMaxLuminance=800\nReference=500\n";
        (_, output, _) = machine.Invoke("doctor");
        Assert.Contains(Lines(output, "note"), l => l.StartsWith("HDMI-A-1: KWin treats a Proton game as a Windows application", StringComparison.Ordinal)
            && l.EndsWith("A Proton game's peak comes to 800, its middle grey to 100 and its paper white to 500", StringComparison.Ordinal));
        machine.Files.Remove(machine.ConfigHome + "/kwinrc");

        // The listing for people failing, or saying nothing that is understood, loses only the peak.
        machine.Programs["kscreen-doctor -o"] = new ProcessResult(1, "");
        (exit, output, _) = machine.Invoke("doctor");
        Assert.Equal(0, exit);
        Assert.Contains("HDMI-A-1 3840x2160: HDR on, wide colour gamut on, SDR content shown at 500 nits", Lines(output, "ok"));
        Assert.Contains(Lines(output, "note"), l => l.StartsWith("HDMI-A-1: KWin shows", StringComparison.Ordinal) && !l.Contains("peak", StringComparison.Ordinal));
    }

    [Fact]
    public void The_proton_builds_that_can_give_a_game_a_wayland_window_are_named()
    {
        var machine = FakeMachine.Healthy();
        var (_, output, _) = machine.Invoke("doctor");
        Assert.DoesNotContain("Proton with", output, StringComparison.Ordinal);
        Assert.DoesNotContain("Proton builds", output, StringComparison.Ordinal);

        var home = machine.Environment["HOME"]!;
        var valve = Path.Combine(home, ".local", "share", "Steam", "steamapps", "common");
        machine.Files[Path.Combine(valve, "Proton - Experimental", "proton")] = "";
        machine.Files[Path.Combine(valve, "Proton - Experimental", "files", "lib", "wine", "x86_64-unix", "winex11.so")] = "";
        machine.Files[Path.Combine(valve, "Proton Hotfix", "proton")] = "";
        machine.Files[Path.Combine(valve, "Some Game", "game.exe")] = "";
        (var exit, output, _) = machine.Invoke("doctor");
        Assert.Equal(0, exit);
        Assert.Contains(Lines(output, "note"), l => l.StartsWith("none of the 2 Proton builds found has Wine's Wayland driver, so a Proton game's window is XWayland's, which has no HDR. GE-Proton and proton-cachyos have it", StringComparison.Ordinal));

        var tools = Path.Combine(home, ".local", "share", "Steam", "compatibilitytools.d");
        machine.Files[Path.Combine(tools, "GE-Proton11-14", "proton")] = "";
        machine.Files[Path.Combine(tools, "GE-Proton11-14", "files", "lib", "wine", "x86_64-unix", "winewayland.so")] = "";
        (exit, output, _) = machine.Invoke("doctor");
        Assert.Equal(0, exit);
        Assert.Contains("Proton with Wine's Wayland driver: GE-Proton11-14. With one of these and PROTON_ENABLE_WAYLAND=1 a Proton game's window is a Wayland one", Lines(output, "ok"));
        Assert.DoesNotContain(Lines(output, "note"), l => l.StartsWith("none of the", StringComparison.Ordinal));
    }

    [Fact]
    public void The_other_implicit_layers_are_named()
    {
        var machine = FakeMachine.Healthy();
        var (_, output, _) = machine.Invoke("doctor");
        Assert.DoesNotContain("other implicit layers", output, StringComparison.Ordinal);

        var own = Path.GetDirectoryName(machine.InstalledManifest)!;
        machine.Files[Path.Combine(own, "steamoverlay_x86_64.json")] = """{ "file_format_version": "1.0.0", "layer": { "name": "VK_LAYER_VALVE_steam_overlay_64" } }""";
        machine.Files[Path.Combine(own, "steamoverlay_i386.json")] = """{ "layer": { "name": "VK_LAYER_VALVE_steam_overlay_32" } }""";
        machine.Files["/usr/share/vulkan/implicit_layer.d/nvidia_layers.json"] = """{ "layers": [ { "name": "VK_LAYER_NV_optimus" }, { "name": "VK_LAYER_NV_present" }, 7, { "name": 3 } ] }""";
        machine.Files["/usr/share/vulkan/implicit_layer.d/MangoHud.x86_64.json"] = """{ "layer": { "name": "VK_LAYER_MANGOHUD_overlay_x86_64" } }""";
        machine.Files["/usr/share/vulkan/implicit_layer.d/MangoHud.x86.json"] = """{ "layer": { "name": "VK_LAYER_MANGOHUD_overlay_x86" } }""";
        machine.Files["/usr/share/vulkan/implicit_layer.d/broken.json"] = "{ not json";
        machine.Files["/usr/share/vulkan/implicit_layer.d/notes.txt"] = """{ "layer": { "name": "VK_LAYER_not_a_manifest" } }""";
        var (exit, said, _) = machine.Invoke("doctor");
        Assert.Equal(0, exit);
        Assert.Contains(
            "other implicit layers here: VK_LAYER_VALVE_steam_overlay_64, VK_LAYER_MANGOHUD_overlay_x86_64, VK_LAYER_NV_optimus, VK_LAYER_NV_present. The loader puts this one above the system's (nearer the game)"
            + "; VK_LAYER_VALVE_steam_overlay_64 is in this one's directory, where the order is the directory's",
            Lines(said, "ok"));

        // One whose manifest the loader finds before this one's is nearer the game than it.
        machine.Files["/etc/vulkan/implicit_layer.d/first.json"] = """{ "layer": { "name": "VK_LAYER_first" } }""";
        machine.Files[Path.Combine(machine.Environment["XDG_CONFIG_HOME"] ?? Path.Combine(machine.Environment["HOME"]!, ".config"), "vulkan", "implicit_layer.d", "mine.json")] = """{ "layer": { "name": "VK_LAYER_mine" } }""";
        (exit, said, _) = machine.Invoke("doctor");
        Assert.Equal(0, exit);
        Assert.Contains(Lines(said, "ok"), l => l.StartsWith("other implicit layers here: VK_LAYER_mine, VK_LAYER_first, VK_LAYER_VALVE_steam_overlay_64, ", StringComparison.Ordinal)
            && l.Contains("The loader puts this one above the system's (nearer the game), and below VK_LAYER_mine, VK_LAYER_first, whose manifests are in a configuration directory; VK_LAYER_VALVE_steam_overlay_64 is in", StringComparison.Ordinal));
    }

    /// <summary>
    /// With nv-vfg-vk installed as well, doctor gives the launch options that have both in the order it recommends:
    /// nv-vfg-vk turned on by its variable, this layer named in <c>VK_INSTANCE_LAYERS</c>, which puts it below. It
    /// says what the other order does, which depends on nv-vfg-vk's version.
    /// </summary>
    [Fact]
    public void With_nv_vfg_vk_installed_too_the_launch_options_for_both_are_given()
    {
        var machine = FakeMachine.Healthy();
        var (_, output, _) = machine.Invoke("doctor");
        Assert.DoesNotContain("nv-vfg-vk is installed too", output, StringComparison.Ordinal);

        machine.Files[Path.Combine(Path.GetDirectoryName(machine.InstalledManifest)!, "nvvfgvk.x86_64.json")] =
            """{ "file_format_version": "1.0.0", "layer": { "name": "VK_LAYER_NVVFGVK_frame_generation" } }""";
        var (exit, said, _) = machine.Invoke("doctor");
        Assert.Equal(0, exit);
        Assert.Contains(
            "nv-vfg-vk is installed too. For both in one game, frames generated first and each of them converted to HDR, its launch options: "
                + "NV_VFG_VK=1 VK_INSTANCE_LAYERS=VK_LAYER_NVHDRVK_sdr_to_hdr:$VK_INSTANCE_LAYERS %command%. "
                + "Turned on by their own variables, which of the two is nearer the game is chance. Above nv-vfg-vk this layer hands it HDR10 pictures, with this layer's menu in them: nv-vfg-vk generates frames from them from 1.2.0, and none before",
            Lines(said, "note"));
    }

    /// <summary>
    /// The Steam Runtime's container hides the user's directory of layers and lists the host's layers in one of its
    /// own, under its own names: there the layer is installed all the same.
    /// </summary>
    [Fact]
    public void Inside_the_steam_runtimes_container_the_layer_is_found_where_the_container_lists_it()
    {
        var machine = FakeMachine.Healthy();
        var manifest = machine.Files[machine.InstalledManifest];
        var overrides = "/usr/lib/pressure-vessel/overrides/share";
        machine.Files.Remove(machine.InstalledManifest);
        machine.Files["/run/host/container-manager"] = "pressure-vessel\n";
        machine.Environment["XDG_DATA_DIRS"] = $"{overrides}:/usr/local/share:/usr/share";
        machine.Files[$"{overrides}/vulkan/implicit_layer.d/00-x86_64-linux-gnu.json"] = manifest;
        machine.Files[$"{overrides}/vulkan/implicit_layer.d/02-x86_64-linux-gnu.json"] = """{ "layer": { "name": "VK_LAYER_MANGOHUD_overlay_x86_64" } }""";
        machine.Files["/usr/share/vulkan/implicit_layer.d/not-the-hosts.json"] = """{ "layer": { "name": "VK_LAYER_of_the_runtime" } }""";

        var (exit, output, _) = machine.Invoke("doctor");
        Assert.Equal(0, exit);
        Assert.Contains($"inside the container the host's layers are listed in {overrides}/vulkan/implicit_layer.d: this one is 00-x86_64-linux-gnu.json there", Lines(output, "note").Select(l => l.Replace('\\', '/')));
        Assert.Contains(Lines(output, "ok"), l => l.StartsWith("installed: ", StringComparison.Ordinal));
        Assert.Contains("other implicit layers here: VK_LAYER_MANGOHUD_overlay_x86_64. They are all in the container's one directory: which side of this one each is on is the directory's order", Lines(output, "ok"));
        Assert.DoesNotContain("VK_LAYER_of_the_runtime", output, StringComparison.Ordinal);
        Assert.DoesNotContain(Lines(output, "problem"), l => l.Contains("not installed", StringComparison.Ordinal));

        // Listed nowhere: the layer is not installed, and installing is for outside the container.
        machine.Files.Remove($"{overrides}/vulkan/implicit_layer.d/00-x86_64-linux-gnu.json");
        (exit, output, _) = machine.Invoke("doctor");
        Assert.Equal(1, exit);
        Assert.Contains($"the layer is not among the layers the container lists, and {machine.InstalledManifest} is not there: run 'nvhdr install' outside the container", Lines(output, "problem"));
    }

    /// <summary>A peak nothing states follows the display in a game, and doctor says so in place of advising one.</summary>
    [Fact]
    public void A_peak_that_nothing_states_is_said_to_follow_the_display()
    {
        const string Follows = "hdr.peakNits is not set: in a game it follows what the desktop says the game's display shows, where the desktop says (NV_HDR_VK_MATCH_DISPLAY=0 stops that)";
        var machine = FakeMachine.Healthy();
        var (_, output, _) = machine.Invoke("doctor");
        Assert.Contains(Follows, Lines(output, "note"));

        machine.Environment["NV_HDR_VK_MATCH_DISPLAY"] = "0";
        (_, output, _) = machine.Invoke("doctor");
        Assert.DoesNotContain(Follows, Lines(output, "note"));
        machine.Environment.Remove("NV_HDR_VK_MATCH_DISPLAY");

        machine.Environment["NV_HDR_VK_PEAK_NITS"] = "900";
        (_, output, _) = machine.Invoke("doctor");
        Assert.DoesNotContain(Follows, Lines(output, "note"));
        machine.Environment.Remove("NV_HDR_VK_PEAK_NITS");

        machine.Invoke("settings", "set", "hdr.peakNits", "1000");
        (_, output, _) = machine.Invoke("doctor");
        Assert.DoesNotContain(Follows, Lines(output, "note"));
    }

    [Fact]
    public void Every_name_in_a_manifest_is_read()
    {
        Assert.Equal(["a"], LayerInstall.ManifestLayerNames("""{ "layer": { "name": "a" } }"""));
        Assert.Equal(["a", "b", "c"], LayerInstall.ManifestLayerNames("""{ "layer": { "name": "a" }, "layers": [ { "name": "b" }, { "name": "c" }, { "name": "" }, {}, null ] } // and a comment"""));
        Assert.Empty(LayerInstall.ManifestLayerNames("[]"));
        Assert.Empty(LayerInstall.ManifestLayerNames("""{ "layer": 5, "layers": {} }"""));
        Assert.Empty(LayerInstall.ManifestLayerNames("{"));
        Assert.Empty(LayerInstall.ManifestLayerNames(""));
    }

    [Fact]
    public void An_sdk_a_game_in_a_container_would_not_find_is_said()
    {
        var machine = FakeMachine.Healthy();
        var (_, output, _) = machine.Invoke("doctor");
        Assert.Contains(Lines(output, "note"), l => l.StartsWith("this SDK was found through the NV_HDR_VK_SDK environment variable, which a game may not have", StringComparison.Ordinal)
            && l.Contains(Path.Combine(machine.DataHome, "nv-hdr-vk", "sdk"), StringComparison.Ordinal));
    }

    [Fact]
    public void What_it_comes_to_for_a_game_is_said_last()
    {
        var machine = FakeMachine.Healthy();
        var (_, output, _) = machine.Invoke("doctor");
        Assert.Equal("is converted by TrueHDR, once the table for its settings is built, which the first time takes a moment: until then it is shown as SDR", Assert.Single(Lines(Summary(output), "ok")));
        Assert.StartsWith("provided its window is a Wayland one and it draws SDR.", Assert.Single(Lines(Summary(output), "note")), StringComparison.Ordinal);

        machine.TrueHdr = null;
        (_, output, _) = machine.Invoke("doctor");
        Assert.Equal("is converted by TrueHDR if TrueHDR runs here, which was not tried; otherwise it is shown inside HDR as SDR", Assert.Single(Lines(Summary(output), "ok")));

        machine.TrueHdr = new TrueHdrCheck(false, "no CUDA device");
        (var exit, output, _) = machine.Invoke("doctor");
        Assert.Equal(1, exit);
        Assert.Empty(Lines(Summary(output), "problem")); // counted once, where it was found
        Assert.EndsWith("\n1 problem found.\n", output, StringComparison.Ordinal);
        Assert.Equal("is shown inside HDR as SDR, unconverted: TrueHDR cannot be had on this machine yet (NVIDIA VFX SDK, above)", Lines(Summary(output), "note")[0]);

        machine.Environment["NV_HDR_VK_ENABLED"] = "0";
        (_, output, _) = machine.Invoke("doctor");
        Assert.StartsWith("is presented in HDR10 as SDR, unconverted: hdr.enabled is off", Lines(Summary(output), "note")[0], StringComparison.Ordinal);
        machine.Environment.Remove("NV_HDR_VK_ENABLED");
        machine.TrueHdr = new TrueHdrCheck(true, "fine");

        machine.Programs["kscreen-doctor"] = new ProcessResult(0, """{ "outputs": [ { "name": "DP-3", "enabled": true, "connected": true, "hdr": false } ] }""");
        (_, output, _) = machine.Invoke("doctor");
        Assert.Equal("is left as it is: no display has HDR switched on", Assert.Single(Lines(Summary(output), "note")));

        // A desktop this does not know how to ask: nothing is concluded from that.
        machine.Programs.Remove("kscreen-doctor");
        (_, output, _) = machine.Invoke("doctor");
        Assert.StartsWith("is converted by TrueHDR,", Assert.Single(Lines(Summary(output), "ok")), StringComparison.Ordinal);

        machine.Environment.Remove("WAYLAND_DISPLAY");
        (_, output, _) = machine.Invoke("doctor");
        Assert.Equal("is left as it is: there is no HDR for it outside a Wayland session (or gamescope --hdr-enabled)", Assert.Single(Lines(Summary(output), "note")));

        machine.Files.Remove(machine.InstalledManifest);
        (_, output, _) = machine.Invoke("doctor");
        Assert.Equal("is not touched: the layer is not installed (above)", Assert.Single(Lines(Summary(output), "note")));
        Assert.Empty(Lines(Summary(output), "ok"));
    }
}
