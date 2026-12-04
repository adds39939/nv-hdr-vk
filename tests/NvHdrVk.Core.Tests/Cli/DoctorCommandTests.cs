using NvHdrVk.Cli;
using NvHdrVk.Core.Conversion;
using NvHdrVk.Core.Diagnostics;
using NvHdrVk.Core.TrueHdr;

namespace NvHdrVk.Core.Tests.Cli;

public class DoctorCommandTests
{
    private static string[] Lines(string output, string mark) =>
        [.. output.Split('\n').Where(l => l.StartsWith("  " + mark, StringComparison.Ordinal)).Select(l => l[11..])];

    [Fact]
    public void A_healthy_machine_has_no_problems()
    {
        var machine = FakeMachine.Healthy();
        var (exit, output, error) = machine.Invoke("doctor");
        Assert.Equal(0, exit);
        Assert.Equal("", error);
        Assert.Empty(Lines(output, "problem"));
        Assert.EndsWith("\nNo problems found.\n", output, StringComparison.Ordinal);

        var ok = Lines(output, "ok");
        Assert.Contains("NVIDIA driver 620.70.06", ok);
        Assert.Contains("NVIDIA GeForce RTX 5090 (0000:01:00.0)", ok);
        Assert.Contains("libcuda.so.1 loads", ok);
        Assert.Contains("libnvidia-ngx.so.1 loads", ok);
        Assert.Contains(ok, l => l.StartsWith("core in ", StringComparison.Ordinal) && l.EndsWith("(found through the NV_HDR_VK_SDK environment variable)", StringComparison.Ordinal));
        Assert.Contains(ok, l => l.StartsWith("TrueHDR feature 1.3.0.0 in ", StringComparison.Ordinal));
        Assert.Contains("TrueHDR runs: SDK 1.3.0 on NVIDIA GeForce RTX 5090: mid grey converted to 51 nits in 0.05 ms", ok);
        Assert.Contains("Wayland session (wayland-1), desktop KDE", ok);
        Assert.Contains("HDMI-A-1 3840x2160: HDR on, wide colour gamut on, SDR content shown at 500 nits", ok);
        Assert.Contains(ok, l => l.EndsWith("settings.json does not exist yet: the defaults apply", StringComparison.Ordinal));
        Assert.Contains("in force: on, peak 1000 nits, middle grey 50, contrast 0%, saturation 0%, paper white 203 nits, menu key Shift+F6", ok);

        // One output has HDR off: worth saying, not a failure while another has it on. The disabled output is not listed.
        var notes = Lines(output, "note");
        Assert.Contains(notes, l => l.StartsWith("DP-3 2560x1440: HDR off.", StringComparison.Ordinal));
        Assert.DoesNotContain("DP-1", output, StringComparison.Ordinal);

        Assert.Equal(["GPU and driver", "NVIDIA VFX SDK", "Vulkan layer", "Session", "Outputs", "Settings", "TrueHDR tables", "A game started with NV_HDR_VK=1"], output.Split('\n').Where(l => l.Length > 0 && l[0] != ' ' && !l.Contains("problem", StringComparison.Ordinal)));

        // What TrueHDR in a game needs besides: the program that builds its tables, and somewhere to keep them.
        Assert.Contains($"table builder installed: {machine.InstalledBuilder}", ok);
        Assert.Contains($"{machine.TableDirectory}: no table yet. One is built, in a moment, the first time a game needs it", ok);
    }

    /// <summary>A layer installed by a version before the menu, or copied without the library beside it: it converts, and its menu does not open.</summary>
    [Fact]
    public void A_layer_without_the_menus_library_is_a_problem()
    {
        var machine = FakeMachine.Healthy();
        Assert.Contains($"menu library installed: {machine.InstalledMenuLibrary}", Lines(machine.Invoke("doctor").Out, "ok"));

        machine.Files.Remove(machine.InstalledMenuLibrary);
        var (exit, output, _) = machine.Invoke("doctor");
        Assert.Equal(1, exit);
        Assert.Equal(
            [$"the library that draws the menu is not installed ({machine.InstalledMenuLibrary} is not there), so the menu does not open: run 'nvhdr install' again, with the layer as it was published"],
            Lines(output, "problem"));

        // Beside a library the manifest names somewhere else is where the layer looks first.
        var elsewhere = Path.Combine(machine.Scratch, "elsewhere", "libVkLayer_nvhdrvk.so");
        machine.Files[elsewhere] = "";
        machine.Files[Path.Combine(machine.Scratch, "elsewhere", "cimgui.so")] = "";
        machine.Files[machine.InstalledManifest] = NvHdrVk.Core.Install.LayerInstall.RenderManifest(InstallCommand.ManifestTemplate(), elsewhere);
        (exit, output, _) = machine.Invoke("doctor");
        Assert.Equal(0, exit);
        Assert.Contains($"menu library installed: {Path.Combine(machine.Scratch, "elsewhere", "cimgui.so")}", Lines(output, "ok"));
    }

    /// <summary>A layer installed by a version before the tables, or from a development build: it converts, but not with TrueHDR.</summary>
    [Fact]
    public void A_layer_without_the_table_builder_is_a_problem()
    {
        var machine = FakeMachine.Healthy();
        machine.Files.Remove(machine.InstalledBuilder);
        var (exit, output, _) = machine.Invoke("doctor");
        Assert.Equal(1, exit);
        Assert.Equal(
            [$"the table builder is not installed ({machine.InstalledBuilder} is not there), so games are shown as SDR and not converted by TrueHDR: run 'nvhdr install' again, from the published nvhdr"],
            Lines(output, "problem"));
        Assert.Contains($"installed: {machine.InstalledLibrary}", Lines(output, "ok"));

        // Where the layer looks for it, which is the data directory whatever library the manifest names: a builder
        // beside a library somewhere else is not one the layer would find.
        var elsewhere = Path.Combine(machine.Scratch, "elsewhere", "libVkLayer_nvhdrvk.so");
        machine.Files[elsewhere] = "";
        machine.Files[Path.Combine(machine.Scratch, "elsewhere", "nvhdr")] = "";
        machine.Files[machine.InstalledManifest] = NvHdrVk.Core.Install.LayerInstall.RenderManifest(InstallCommand.ManifestTemplate(), elsewhere);
        (exit, output, _) = machine.Invoke("doctor");
        Assert.Equal(1, exit);
        Assert.Contains(Lines(output, "problem"), l => l.StartsWith($"the table builder is not installed ({machine.InstalledBuilder} is not there)", StringComparison.Ordinal));
        machine.Files[machine.InstalledBuilder] = "";
        (exit, output, _) = machine.Invoke("doctor");
        Assert.Equal(0, exit);
        Assert.Contains($"table builder installed: {machine.InstalledBuilder}", Lines(output, "ok"));
    }

    /// <summary>A file in the made-up machine's cache with a table's header and length and nothing behind it: doctor reads no more.</summary>
    private static string MakeTable(FakeMachine machine, TrueHdrTableKey key, TableSdkStamp stamp, double minutesAgo, string? name = null)
    {
        Directory.CreateDirectory(machine.TableDirectory);
        var path = Path.Combine(machine.TableDirectory, name ?? key.FileName);
        var header = new byte[TrueHdrTableFile.HeaderBytes];
        TrueHdrTableFile.FormatHeader(header, key, stamp, 0);
        using (var file = new FileStream(path, FileMode.Create, FileAccess.Write))
        {
            file.Write(header);
            file.SetLength(TrueHdrTableFile.HeaderBytes + (long)TrueHdrTableFile.DataBytes);
        }

        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-minutesAgo));
        return path;
    }

    private static string MakeLibrary(FakeMachine machine, string name)
    {
        var path = Path.Combine(machine.Scratch, name);
        Directory.CreateDirectory(machine.Scratch);
        File.WriteAllText(path, "not really a library");
        return path;
    }

    [Fact]
    public void The_cache_of_tables_is_listed_with_what_each_is_and_whether_it_is_current()
    {
        var machine = FakeMachine.Healthy();
        var current = TableSdkStamp.Of(MakeLibrary(machine, "current.so"), "1.3.0")!.Value;
        var changed = MakeLibrary(machine, "changed.so");
        var stale = TableSdkStamp.Of(changed, "1.2.9")!.Value;
        File.AppendAllText(changed, "an update");

        var inForce = new TrueHdrTableKey(1000, 50, 0, 0);
        MakeTable(machine, inForce, current, minutesAgo: 3);
        MakeTable(machine, new TrueHdrTableKey(650, 30, 40, 60), current with { Version = "" }, minutesAgo: 2);
        MakeTable(machine, new TrueHdrTableKey(800, 50, 0, 0), stale, minutesAgo: 1);
        File.WriteAllText(Path.Combine(machine.TableDirectory, "truehdr-p400-m50-c100-s100.tbl"), "half a table");
        File.SetLastWriteTimeUtc(Path.Combine(machine.TableDirectory, "truehdr-p400-m50-c100-s100.tbl"), DateTime.UtcNow.AddMinutes(-4));

        // Not tables: neither counted nor listed.
        File.WriteAllText(Path.Combine(machine.TableDirectory, "truehdr-p1000-m50-c100-s100.tbl.lock"), "1");
        File.WriteAllText(Path.Combine(machine.TableDirectory, "truehdr-p900-m50-c100-s100.tbl.1-1.tmp"), "");
        File.WriteAllText(Path.Combine(machine.TableDirectory, "truehdr-p900-m50-c100-s100.tbl.failed"), "not the table in force");

        var (exit, output, error) = machine.Invoke("doctor");
        Assert.Equal(0, exit);
        Assert.Equal("", error);
        var section = output[output.IndexOf("TrueHDR tables\n", StringComparison.Ordinal)..output.IndexOf("A game started with", StringComparison.Ordinal)].Split('\n');
        Assert.Equal(
            [
                "TrueHDR tables",
                $"  ok       {machine.TableDirectory}: 4 tables, 192 MiB",
                $"  note     peak 800, middle grey 50, contrast 0, saturation 0: stale, the SDK library it was built with ({changed}) has changed or is gone. It is built again when a game needs it",
                "  ok       peak 650, middle grey 30, contrast 40, saturation 60: current, built with SDK of an unknown version",
                "  ok       peak 1000, middle grey 50, contrast 0, saturation 0 (the settings in force): current, built with SDK 1.3.0",
                "  note     truehdr-p400-m50-c100-s100.tbl: not usable, it does not begin as a table file does. It is built again when a game needs it",
                "",
                "",
            ],
            section);
    }

    [Fact]
    public void A_failed_build_of_the_table_for_the_settings_in_force_is_shown_with_its_reason()
    {
        var machine = FakeMachine.Healthy();
        Directory.CreateDirectory(Path.GetDirectoryName(machine.SettingsFile)!);
        File.WriteAllText(machine.SettingsFile, """{ "hdr": { "peakNits": 800, "contrast": 20 } }""");
        var key = new TrueHdrTableKey(800, 50, 20, 0);
        var path = Path.Combine(machine.TableDirectory, key.FileName);

        // The default settings' table failing is not this user's concern: theirs are others.
        TrueHdrTableFile.WriteFailure(Path.Combine(machine.TableDirectory, "truehdr-p1000-m50-c100-s100.tbl"), "not theirs");
        var (exit, output, _) = machine.Invoke("doctor");
        Assert.Equal(0, exit);
        Assert.DoesNotContain("not theirs", output, StringComparison.Ordinal);

        TrueHdrTableFile.WriteFailure(path, "cannot load the VFX SDK from /opt/sdk: libnvVFXTrueHDR.so: wrong ELF class");
        (exit, output, _) = machine.Invoke("doctor");
        Assert.Equal(1, exit);
        Assert.Equal(
            ["the last build of the table for the settings in force (peak 800, middle grey 50, contrast 20, saturation 0) failed: cannot load the VFX SDK from /opt/sdk: libnvVFXTrueHDR.so: wrong ELF class. Games are shown as SDR until it can be built; a game tries again the next time it is started"],
            Lines(output, "problem"));

        Assert.EndsWith("Games are shown as SDR until it can be built; a game tries again the next time it is started", Lines(output, "problem")[0], StringComparison.Ordinal);

        // With conversion switched off no table is wanted, and an old failure is worth a line and no more.
        machine.Environment["NV_HDR_VK_ENABLED"] = "0";
        (exit, output, _) = machine.Invoke("doctor");
        Assert.Equal(0, exit);
        Assert.Contains(Lines(output, "note"), l => l.EndsWith("libnvVFXTrueHDR.so: wrong ELF class", StringComparison.Ordinal));
        machine.Environment.Remove("NV_HDR_VK_ENABLED");

        // A variable for one launch changes which table that is.
        machine.Environment["NV_HDR_VK_PEAK_NITS"] = "900";
        (exit, output, _) = machine.Invoke("doctor");
        Assert.Equal(0, exit);
        Assert.DoesNotContain("wrong ELF class", output, StringComparison.Ordinal);
        machine.Environment.Remove("NV_HDR_VK_PEAK_NITS");

        // With a good table there all the same (the record is of a later attempt), it is worth a line and no more.
        MakeTable(machine, key, TableSdkStamp.Of(MakeLibrary(machine, "lib.so"), "1.3.0")!.Value, minutesAgo: 1);
        (exit, output, _) = machine.Invoke("doctor");
        Assert.Equal(0, exit);
        Assert.Contains("the last build of the table for the settings in force (peak 800, middle grey 50, contrast 20, saturation 0) failed: cannot load the VFX SDK from /opt/sdk: libnvVFXTrueHDR.so: wrong ELF class", Lines(output, "note"));

        // A table under that name that is for other values is not that table.
        MakeTable(machine, new TrueHdrTableKey(801, 50, 20, 0), TableSdkStamp.Of(MakeLibrary(machine, "lib.so"), "1.3.0")!.Value, minutesAgo: 1, name: key.FileName);
        (exit, output, _) = machine.Invoke("doctor");
        Assert.Equal(1, exit);
        Assert.Contains($"{key.FileName}: not usable, it holds the table for peak 801, middle grey 50, contrast 20, saturation 0 and not the one it is named for. It is built again when a game needs it", Lines(output, "note"));
        Assert.DoesNotContain(Lines(output, "ok"), l => l.Contains("peak 801", StringComparison.Ordinal));
    }

    [Fact]
    public void Only_the_newest_eight_tables_are_listed_and_the_rest_are_counted()
    {
        var machine = FakeMachine.Healthy();
        var stamp = TableSdkStamp.Of(MakeLibrary(machine, "lib.so"), "1.3.0")!.Value;
        for (var i = 0; i < 11; i++)
        {
            MakeTable(machine, new TrueHdrTableKey(400 + i, 50, 0, 0), stamp, minutesAgo: i);
        }

        var (exit, output, _) = machine.Invoke("doctor");
        Assert.Equal(0, exit);
        var ok = Lines(output, "ok");
        Assert.Contains($"{machine.TableDirectory}: 11 tables, 704 MiB", ok);
        Assert.Equal(8, ok.Count(l => l.EndsWith(": current, built with SDK 1.3.0", StringComparison.Ordinal)));
        Assert.Contains(ok, l => l.StartsWith("peak 400,", StringComparison.Ordinal));
        Assert.Contains(ok, l => l.StartsWith("peak 407,", StringComparison.Ordinal));
        Assert.DoesNotContain(ok, l => l.StartsWith("peak 408,", StringComparison.Ordinal));
        Assert.Contains("and 3 more, not listed", Lines(output, "note"));
    }

    [Fact]
    public void Without_a_home_there_is_no_cache_and_that_is_said()
    {
        var machine = FakeMachine.Healthy();
        machine.Environment.Remove("XDG_CACHE_HOME");
        machine.Environment.Remove("HOME");
        var (_, output, _) = machine.Invoke("doctor");
        Assert.Contains("no cache directory: neither XDG_CACHE_HOME nor HOME is set, so a table cannot be kept and TrueHDR cannot be used by a game", Lines(output, "note"));

        // With a home and no XDG_CACHE_HOME it is ~/.cache.
        machine.Environment["HOME"] = Path.Combine(machine.Scratch, "home");
        (_, output, _) = machine.Invoke("doctor");
        Assert.Contains(Lines(output, "ok"), l => l.StartsWith($"{Path.Combine(machine.Scratch, "home", ".cache", "nv-hdr-vk", "tables")}: no table yet.", StringComparison.Ordinal));
    }

    /// <summary>What CI's runner looks like: no GPU, no SDK, no display. Doctor must say so and exit 1, not crash.</summary>
    [Fact]
    public void An_empty_machine_reports_each_missing_thing_and_exits_1()
    {
        var machine = new FakeMachine();
        var (exit, output, error) = machine.Invoke("doctor");
        Assert.Equal(1, exit);
        Assert.Equal("", error);
        var problems = Lines(output, "problem");
        Assert.Equal(6, problems.Length);
        Assert.Contains(problems, l => l.StartsWith("the layer is not installed (", StringComparison.Ordinal) && l.EndsWith("run 'nvhdr install'", StringComparison.Ordinal));
        Assert.Contains(problems, l => l.StartsWith("no NVIDIA driver is loaded", StringComparison.Ordinal));
        Assert.Contains(problems, l => l.StartsWith("libcuda.so.1 does not load", StringComparison.Ordinal));
        Assert.Contains(problems, l => l.StartsWith("libnvidia-ngx.so.1 does not load", StringComparison.Ordinal));
        Assert.Contains(problems, l => l.StartsWith("the SDK with the TrueHDR feature was not found", StringComparison.Ordinal));
        Assert.Contains(problems, l => l.StartsWith("not a Wayland session (XDG_SESSION_TYPE=unset", StringComparison.Ordinal));
        Assert.Contains(Lines(output, "note"), l => l.StartsWith("kscreen-doctor did not run", StringComparison.Ordinal));
        Assert.EndsWith("\n6 problems found.\n", output, StringComparison.Ordinal);
    }

    /// <summary>The layer's log is where a game's "why is this not HDR" is answered: doctor reads the last game's lines back.</summary>
    [Fact]
    public void What_the_layer_did_with_the_last_games_swapchains_is_read_from_its_log()
    {
        var machine = FakeMachine.Healthy();
        var state = Path.Combine(machine.Scratch, "state");
        machine.Environment["XDG_STATE_HOME"] = state;
        var log = Path.Combine(state, "nv-hdr-vk", "layer.log");

        // No log, an empty one, one with no swapchain in it: nothing to say, and nothing wrong.
        foreach (var text in new string?[] { null, "", "nvhdr[7] [1.000000] info  nv-hdr-vk 0.1.0 in vkcube (no Steam app id), 2026-12-03 02:18:47 UTC\n" })
        {
            machine.Files.Remove(log);
            if (text is not null)
            {
                machine.Files[log] = text;
            }

            var (code, said, _) = machine.Invoke("doctor");
            Assert.Equal(0, code);
            Assert.DoesNotContain("last game", said, StringComparison.Ordinal);
        }

        machine.Files[log] = string.Join('\n',
            "nvhdr[100] [1.000000] info  nv-hdr-vk 0.1.0 in old.exe (steam:1), 2026-12-01 10:00:00 UTC",
            "nvhdr[100] [1.100000] info  device 1 swapchain 1: 1920x1080 B8G8R8A8Unorm SrgbNonLinear converted to HDR10 (3 images, Wayland surface, metadata for 1000 nits)",
            "nvhdr[200] [5.000000] info  nv-hdr-vk 0.1.0 in Game (x64).exe (steam:570), 2026-12-03 02:18:47 UTC",
            "nvhdr[200] [5.000100] info  settings: enabled=on peak_nits=1000 middle_grey=50 contrast=0 saturation=0 paper_white_nits=203 sdr_transfer=srgb compare=off",
            "nvhdr[200] [5.100000] info  device 1 swapchain 1: 2560x1440 B8G8R8A8Srgb SrgbNonLinear left as it is, reason=no-hdr-format: The surface does not offer HDR10. (X11 (xcb) surface)",
            "nvhdr[200] [5.200000] info  device 1 swapchain 2: 2560x1440 B8G8R8A8Srgb SrgbNonLinear left as it is, reason=no-hdr-format: The surface does not offer HDR10. (X11 (xcb) surface)",
            "nvhdr[200] [6.000000] info  device 1 swapchain 9: 3840x2160 B8G8R8A8Srgb SrgbNonLinear converted to HDR10 (3 images, Wayland surface, metadata for 1000 nits)",
            "nvhdr[200] [7.000000] info  device 1 swapchain 10: 3840x2160 A2B10G10R10UnormPack32 Hdr10St2084EXT left as it is, reason=made-up-later: Something newer.",
            "nvhdr[200] [9.000000] info  device 1 destroyed: swapchains=10 swapchains_converted=1 swapchains_not_logged=6 swapchains_leaked=0",
            "not a line of the layer's",
            "nvhdr[x] [9.000000] info  device 1 swapchain 1: nothing",
            "");
        var (exit, output, error) = machine.Invoke("doctor");
        Assert.Equal(0, exit);
        Assert.Equal("", error);
        Assert.DoesNotContain("old.exe", output, StringComparison.Ordinal);
        Assert.Contains("last game through the layer (Game (x64).exe, process 200), 3840x2160 B8G8R8A8Srgb SrgbNonLinear: converted to HDR10", Lines(output, "ok"));
        var notes = Lines(output, "note").Where(l => l.StartsWith("last game", StringComparison.Ordinal)).ToArray();
        Assert.Equal(2, notes.Length);
        Assert.Equal(
            $"last game through the layer (Game (x64).exe, process 200), 2560x1440 B8G8R8A8Srgb SrgbNonLinear: not converted (no-hdr-format). {ConversionRefusal.NoHdrFormat.Describe()} More in {log}",
            notes[0]);
        Assert.StartsWith("last game through the layer (Game (x64).exe, process 200), 3840x2160 A2B10G10R10UnormPack32 Hdr10St2084EXT: not converted (made-up-later). A reason this version of nvhdr does not know", notes[1], StringComparison.Ordinal);

        // Every reason the layer can write is one doctor can read back.
        foreach (var refusal in ConversionRefusals.All.ToArray().Where(r => r != ConversionRefusal.None))
        {
            var decisions = LayerLogReport.LastGame($"nvhdr[5] [1.0] info  device 1 swapchain 1: 640x480 R8G8B8A8Unorm SrgbNonLinear left as it is, reason={refusal.Code()}: {refusal.Describe()} (detail)");
            Assert.Equal([new LoggedDecision(5, "?", "640x480 R8G8B8A8Unorm SrgbNonLinear", refusal, refusal.Code())], decisions);
        }
    }

    [Fact]
    public void The_installed_layer_is_checked_through_its_manifest()
    {
        var machine = FakeMachine.Healthy();
        var (exit, output, _) = machine.Invoke("doctor");
        Assert.Equal(0, exit);
        Assert.Contains($"installed: {machine.InstalledLibrary}", Lines(output, "ok"));
        Assert.Contains("a game uses it when started with NV_HDR_VK=1 (Steam launch options: NV_HDR_VK=1 %command%)", Lines(output, "note"));

        // The manifest is there but the library it names has gone.
        machine.Files.Remove(machine.InstalledLibrary);
        (exit, output, _) = machine.Invoke("doctor");
        Assert.Equal(1, exit);
        Assert.Contains($"{machine.InstalledManifest} names {machine.InstalledLibrary}, which is not there: run 'nvhdr install' again", Lines(output, "problem"));

        // Something else's manifest under this name, and text that is not a manifest at all.
        machine.Files[machine.InstalledManifest] = """{ "file_format_version": "1.0.0", "layer": { "name": "VK_LAYER_other", "library_path": "/x.so" } }""";
        (exit, output, _) = machine.Invoke("doctor");
        Assert.Equal(1, exit);
        Assert.Contains($"{machine.InstalledManifest} cannot be used: it describes VK_LAYER_other, not VK_LAYER_NVHDRVK_sdr_to_hdr. Run 'nvhdr install' again", Lines(output, "problem"));

        // An older version's install, turned on by a variable this version no longer reads.
        machine.AddInstalledLayer();
        machine.Files[machine.InstalledManifest] = machine.Files[machine.InstalledManifest].Replace("\"NV_HDR_VK\"", "\"NVHDR\"", StringComparison.Ordinal);
        (exit, output, _) = machine.Invoke("doctor");
        Assert.Equal(1, exit);
        Assert.Contains($"{machine.InstalledManifest} cannot be used: it is not turned on by NV_HDR_VK=1, so an older version wrote it. Run 'nvhdr install' again", Lines(output, "problem"));

        foreach (var text in new[] { "", "not json", "[]", "{}", """{ "layer": 3 }""", """{ "layer": { "name": "VK_LAYER_NVHDRVK_sdr_to_hdr" } }""", """{ "layer": { "name": "VK_LAYER_NVHDRVK_sdr_to_hdr", "library_path": 7 } }""" })
        {
            machine.Files[machine.InstalledManifest] = text;
            (exit, output, var error) = machine.Invoke("doctor");
            Assert.Equal(1, exit);
            Assert.Equal("", error);
            Assert.Contains(Lines(output, "problem"), l => l.StartsWith($"{machine.InstalledManifest} cannot be used: ", StringComparison.Ordinal));
        }

        // DISABLE_NV_HDR_VK in the environment doctor is run from is worth a line.
        machine.AddInstalledLayer();
        machine.Environment["DISABLE_NV_HDR_VK"] = "1";
        (exit, output, _) = machine.Invoke("doctor");
        Assert.Equal(0, exit);
        Assert.Contains("DISABLE_NV_HDR_VK is set in this environment: the layer stays off for anything started from it, whatever its value", Lines(output, "note"));

        // The loader only asks whether the variable exists: 0 and an empty value switch the layer off as well.
        foreach (var value in new[] { "0", "" })
        {
            machine.Environment["DISABLE_NV_HDR_VK"] = value;
            (exit, output, _) = machine.Invoke("doctor");
            Assert.Equal(0, exit);
            Assert.Contains(Lines(output, "note"), l => l.StartsWith("DISABLE_NV_HDR_VK is set in this environment", StringComparison.Ordinal));
        }
    }

    /// <summary>
    /// A relative XDG_DATA_HOME: this program ignores it (as the XDG specification says to) and installs under the
    /// home directory, but the Vulkan loader takes it as it is and never looks there.
    /// </summary>
    [Fact]
    public void A_relative_data_home_is_a_problem_the_loader_would_not_find_the_layer()
    {
        var machine = FakeMachine.Healthy();
        machine.Environment["XDG_DATA_HOME"] = "share";
        var home = machine.Environment["HOME"];
        var library = Path.Combine(home, ".local", "share", "nv-hdr-vk", NvHdrVk.Core.Install.LayerInstall.LibraryFileName);
        machine.Files[library] = "";
        machine.Files[Path.Combine(home, ".local", "share", "vulkan", "implicit_layer.d", NvHdrVk.Core.Install.LayerInstall.ManifestFileName)] =
            NvHdrVk.Core.Install.LayerInstall.RenderManifest(InstallCommand.ManifestTemplate(), library);

        var (exit, output, _) = machine.Invoke("doctor");
        Assert.Equal(1, exit);
        Assert.Contains($"installed: {library}", Lines(output, "ok"));
        Assert.Contains(Lines(output, "problem"), l => l.StartsWith("XDG_DATA_HOME is 'share', a relative path: the Vulkan loader looks for layers under it as it is", StringComparison.Ordinal));
    }

    [Fact]
    public void One_problem_is_counted_in_the_singular()
    {
        var machine = FakeMachine.Healthy();
        machine.Libraries.Remove("libcuda.so.1");
        var (exit, output, _) = machine.Invoke("doctor");
        Assert.Equal(1, exit);
        Assert.EndsWith("\n1 problem found.\n", output, StringComparison.Ordinal);
    }

    [Fact]
    public void No_output_with_hdr_on_is_a_problem()
    {
        var machine = FakeMachine.Healthy();
        machine.Programs["kscreen-doctor"] = new ProcessResult(0, """{ "outputs": [ { "name": "DP-3", "enabled": true, "connected": true, "hdr": false } ] }""");
        var (exit, output, _) = machine.Invoke("doctor");
        Assert.Equal(1, exit);
        Assert.Contains("no output has HDR switched on, so there is nothing to convert for", Lines(output, "problem"));
        Assert.Contains(Lines(output, "note"), l => l.StartsWith("DP-3: HDR off. Turn it on", StringComparison.Ordinal) && l.EndsWith("kscreen-doctor output.DP-3.hdr.enable", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("""{ "outputs": 3 }""")]
    [InlineData("""{ "outputs": [ 1, "x", null, { "enabled": "yes" } ] }""")]
    [InlineData("""{ "outputs": [] }""")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("3")]
    [InlineData("\"text\"")]
    public void An_answer_from_kscreen_doctor_that_is_not_understood_is_a_note_not_a_crash(string answer)
    {
        var machine = FakeMachine.Healthy();
        machine.Programs["kscreen-doctor"] = new ProcessResult(0, answer);
        var (exit, output, error) = machine.Invoke("doctor");
        Assert.Equal(0, exit);
        Assert.Equal("", error);
        Assert.Contains(Lines(output, "note"), l => l.StartsWith("kscreen-doctor", StringComparison.Ordinal));
    }

    /// <summary>
    /// A Wayland pointer is told in the desktop's units: on a scaled desktop the menu needs to know the scale, and
    /// doctor says what to set, until it is set.
    /// </summary>
    [Fact]
    public void On_a_scaled_desktop_doctor_says_what_the_menus_pointer_needs()
    {
        var machine = FakeMachine.Healthy();
        machine.Programs["kscreen-doctor"] = new ProcessResult(0,
            """
            { "outputs": [
              { "name": "HDMI-A-1", "enabled": true, "hdr": true, "scale": 1.25, "size": { "width": 3840, "height": 2160 } },
              { "name": "DP-3", "enabled": true, "hdr": false, "scale": 1.45 },
              { "name": "DP-4", "enabled": true, "hdr": true, "scale": 400 },
              { "name": "DP-5", "enabled": false, "hdr": true, "scale": 3 }
            ] }
            """);
        var (exit, output, error) = machine.Invoke("doctor");
        Assert.Equal(0, exit);
        Assert.Equal("", error);
        Assert.Contains("HDMI-A-1 3840x2160: HDR on, scale 1.25", Lines(output, "ok"));
        Assert.Contains("DP-4: HDR on", Lines(output, "ok"));
        Assert.Contains(Lines(output, "note"), l => l.StartsWith("DP-3: HDR off, scale 1.45. Turn it on", StringComparison.Ordinal));
        Assert.Contains(Lines(output, "note"), l => l.StartsWith("the largest display scale is 1.45 and overlay.pointerScale is 1:", StringComparison.Ordinal)
            && l.EndsWith("Set it: nvhdr settings set overlay.pointerScale 1.45", StringComparison.Ordinal));

        // Set, doctor has no more to say of it.
        Assert.Equal(0, machine.Invoke("settings", "set", "overlay.pointerScale", "1.45").Exit);
        (exit, output, _) = machine.Invoke("doctor");
        Assert.Equal(0, exit);
        Assert.DoesNotContain(Lines(output, "note"), l => l.Contains("overlay.pointerScale", StringComparison.Ordinal));
    }

    /// <summary>Values of an unexpected kind are left out of the line; the output is still reported.</summary>
    [Fact]
    public void Values_of_the_wrong_kind_in_kscreen_doctors_answer_are_left_out()
    {
        var machine = FakeMachine.Healthy();
        machine.Programs["kscreen-doctor"] = new ProcessResult(0,
            """
            { "outputs": [
              { "name": "A", "enabled": true, "hdr": true, "wcg": "yes", "sdr-brightness": "203", "size": { "width": "3840", "height": 2160 } },
              { "name": 7, "enabled": true, "hdr": true, "sdr-brightness": 1e999, "size": [3840, 2160] },
              { "name": "C", "enabled": true, "hdr": true, "sdr-brightness": 250.4, "size": { "width": 3840.0, "height": 2160 } }
            ] }
            """);
        var (exit, output, error) = machine.Invoke("doctor");
        Assert.Equal(0, exit);
        Assert.Equal("", error);
        var ok = Lines(output, "ok");
        Assert.Contains("A: HDR on", ok);
        Assert.Contains("?: HDR on", ok);
        Assert.Contains("C 3840x2160: HDR on, SDR content shown at 250 nits", ok);
    }

    [Fact]
    public void A_failing_kscreen_doctor_is_a_note()
    {
        var machine = FakeMachine.Healthy();
        machine.Programs["kscreen-doctor"] = new ProcessResult(1, "");
        var (exit, output, _) = machine.Invoke("doctor");
        Assert.Equal(0, exit);
        Assert.Contains(Lines(output, "note"), l => l.StartsWith("kscreen-doctor did not run", StringComparison.Ordinal));
    }

    [Fact]
    public void A_machine_with_no_rtx_gpu_has_a_problem()
    {
        var machine = FakeMachine.Healthy();
        machine.Files["/proc/driver/nvidia/gpus/0000:01:00.0/information"] = "Model: \t NVIDIA GeForce GTX 1080\n";
        var (exit, output, _) = machine.Invoke("doctor");
        Assert.Equal(1, exit);
        Assert.Contains("NVIDIA GeForce GTX 1080 (0000:01:00.0) is not an RTX GPU: TrueHDR will not load on it", Lines(output, "note"));
        Assert.Contains(Lines(output, "problem"), l => l.StartsWith("no RTX GPU", StringComparison.Ordinal));

        // With an RTX GPU beside it, the other one is only worth a note.
        machine.Files["/proc/driver/nvidia/gpus/0000:02:00.0/information"] = "Model: \t NVIDIA GeForce RTX 5090\n";
        (exit, output, _) = machine.Invoke("doctor");
        Assert.Equal(0, exit);
        Assert.Contains("NVIDIA GeForce RTX 5090 (0000:02:00.0)", Lines(output, "ok"));
    }

    [Fact]
    public void A_driver_with_no_gpu_listed_is_a_problem()
    {
        var machine = FakeMachine.Healthy();
        machine.Files.Remove("/proc/driver/nvidia/gpus/0000:01:00.0/information");
        var (exit, output, _) = machine.Invoke("doctor");
        Assert.Equal(1, exit);
        Assert.Contains(Lines(output, "problem"), l => l.StartsWith("the driver lists no GPU", StringComparison.Ordinal));
    }

    [Fact]
    public void An_sdk_path_that_was_stated_but_is_wrong_is_always_mentioned()
    {
        var machine = FakeMachine.Healthy();
        var good = machine.Environment["NV_HDR_VK_SDK"];
        var wrong = Path.Combine(machine.Scratch, "wrong", "place");
        machine.Environment["NV_HDR_VK_SDK"] = wrong;
        NvHdrVk.Core.Settings.SettingsStore.Save(machine.SettingsFile, new NvHdrVk.Core.Settings.SettingsFile { Sdk = new NvHdrVk.Core.Settings.SdkSettings { Path = good } });

        var (exit, output, _) = machine.Invoke("doctor");
        Assert.Equal(0, exit);
        Assert.Contains($"{wrong} (from the NV_HDR_VK_SDK environment variable) is not a usable SDK: no VideoFX/lib/libVideoFX.so or lib/libVideoFX.so", Lines(output, "note"));

        machine.Environment["NV_HDR_VK_SDK"] = "relative/sdk";
        (exit, output, _) = machine.Invoke("doctor");
        Assert.Equal(0, exit);
        Assert.Contains("relative/sdk (from the NV_HDR_VK_SDK environment variable) is not a usable SDK: it is not an absolute path", Lines(output, "note"));
        Assert.Contains(Lines(output, "ok"), l => l.EndsWith("(found through sdk.path in the settings file)", StringComparison.Ordinal));
    }

    /// <summary>The files being there is not the SDK working: doctor has it run, and says what came of it.</summary>
    [Fact]
    public void An_sdk_that_is_there_but_does_not_run_is_a_problem()
    {
        var machine = FakeMachine.Healthy();
        machine.TrueHdr = new TrueHdrCheck(false, "the process loading the SDK was killed by signal 11");
        var (exit, output, _) = machine.Invoke("doctor");
        Assert.Equal(1, exit);
        Assert.Equal(["TrueHDR does not run: the process loading the SDK was killed by signal 11"], Lines(output, "problem"));

        // It was asked to load the SDK doctor found, not to search again.
        Assert.Equal(machine.Environment["NV_HDR_VK_SDK"], Path.GetDirectoryName(machine.TrueHdrCheckedAt!.CoreDirectory));
    }

    [Fact]
    public void Where_truehdr_cannot_be_run_to_check_it_that_is_a_note()
    {
        var machine = FakeMachine.Healthy();
        machine.TrueHdr = null;
        var (exit, output, _) = machine.Invoke("doctor");
        Assert.Equal(0, exit);
        Assert.Contains("TrueHDR was not run to check it (that needs the published nvhdr on Linux)", Lines(output, "note"));
    }

    [Fact]
    public void An_sdk_without_its_cuda_runtime_is_a_problem()
    {
        var machine = FakeMachine.Healthy();
        machine.Files.Remove(Path.Combine(machine.Environment["NV_HDR_VK_SDK"], "VideoFX", "external", "cuda", "lib", "libcudart.so.12"));
        var (exit, output, _) = machine.Invoke("doctor");
        Assert.Equal(1, exit);
        Assert.Contains(Lines(output, "problem"), l => l.StartsWith("the SDK's CUDA runtime is missing", StringComparison.Ordinal));
    }

    [Fact]
    public void X11_gamescope_and_container_are_noted()
    {
        var machine = FakeMachine.Healthy();
        machine.Environment["DISPLAY"] = ":0";
        machine.Environment["GAMESCOPE_WAYLAND_DISPLAY"] = "gamescope-0";
        machine.Files["/run/host/container-manager"] = "pressure-vessel\n";
        var (exit, output, _) = machine.Invoke("doctor");
        Assert.Equal(0, exit);
        var notes = Lines(output, "note");
        Assert.Contains(notes, l => l.StartsWith("X11 is available too", StringComparison.Ordinal));
        Assert.Contains(notes, l => l.StartsWith("running inside gamescope", StringComparison.Ordinal));
        Assert.Contains(notes, l => l.StartsWith("running inside a container", StringComparison.Ordinal));
    }

    [Fact]
    public void An_x11_only_session_is_a_problem()
    {
        var machine = FakeMachine.Healthy();
        machine.Environment.Remove("WAYLAND_DISPLAY");
        machine.Environment["XDG_SESSION_TYPE"] = "x11";
        machine.Environment["DISPLAY"] = ":0";
        var (exit, output, _) = machine.Invoke("doctor");
        Assert.Equal(1, exit);
        Assert.Contains(Lines(output, "problem"), l => l.StartsWith("not a Wayland session (XDG_SESSION_TYPE=x11", StringComparison.Ordinal));
    }

    [Fact]
    public void Settings_problems_and_notes_are_reported()
    {
        var machine = FakeMachine.Healthy();
        Directory.CreateDirectory(Path.GetDirectoryName(machine.SettingsFile)!);
        File.WriteAllText(machine.SettingsFile, """{ "hdr": { "peakNits": 9000, "enabled": false, "sdrTransfer": "gamma22" }, "hotkeys": { "menu": "" }, "future": 1 }""");
        machine.Environment["NV_HDR_VK_CONTRAST"] = "banana";

        var (exit, output, _) = machine.Invoke("doctor");
        Assert.Equal(0, exit);
        var notes = Lines(output, "note");
        Assert.Contains("future is not a setting this version knows; it is ignored", notes);
        Assert.Contains("NV_HDR_VK_CONTRAST=banana ignored: expected -100 to 100", notes);
        Assert.Contains("hdr.peakNits 9000 is outside 400 to 2000; using 2000", notes);
        Assert.Contains("in force: off, peak 2000 nits, middle grey 50, contrast 0%, saturation 0%, paper white 203 nits, menu key none", Lines(output, "ok"));

        File.WriteAllText(machine.SettingsFile, "{ broken");
        (exit, output, _) = machine.Invoke("doctor");
        Assert.Equal(1, exit);
        Assert.Contains(Lines(output, "problem"), l => l.Contains("is not usable, so the defaults apply", StringComparison.Ordinal));

        (exit, _, _) = machine.Invoke("doctor", "--settings", Path.Combine(machine.ConfigHome, "other.json"));
        Assert.Equal(0, exit);
    }

    [Theory]
    [InlineData("NVRM version: NVIDIA UNIX Open Kernel Module for x86_64  620.70.06  Release Build  (root@)  \nGCC version:  gcc version 16.2.1\n", "620.70.06")]
    [InlineData("NVRM version: NVIDIA UNIX x86_64 Kernel Module  550.120  Fri Sep 13 10:10:01 UTC 2024\n", "550.120")]
    [InlineData("GCC version:  gcc version 16.2.1\n", null)]
    [InlineData("NVRM version: unknown\n", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Driver_version_is_read_from_the_nvrm_line(string? text, string? version) =>
        Assert.Equal(version, DoctorCommand.ParseDriverVersion(text));

    [Theory]
    [InlineData("Model: \t\t NVIDIA GeForce RTX 5090\nIRQ:   \t\t 174\n", "NVIDIA GeForce RTX 5090")]
    [InlineData("IRQ: 1\nModel:NVIDIA RTX A4000\n", "NVIDIA RTX A4000")]
    [InlineData("Model:\n", null)]
    [InlineData("IRQ: 1\n", null)]
    [InlineData(null, null)]
    public void Gpu_model_is_read_from_its_information_file(string? text, string? model) =>
        Assert.Equal(model, DoctorCommand.ParseGpuModel(text));

    /// <summary>
    /// A program is given a fixed time, and so is its output: something it started and left behind can hold the pipes
    /// open long after the program has exited, and must not hold doctor up with it.
    /// </summary>
    [Fact]
    public void A_program_that_hangs_or_leaves_its_pipes_open_is_given_up_on()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var probe = new RealSystemProbe(TimeSpan.FromMilliseconds(300));
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        Assert.Null(probe.Run("/bin/sh", "-c", "sleep 3"));
        Assert.Null(probe.Run("/bin/sh", "-c", "sleep 3 & echo started")); // the sleep outlives the shell, briefly
        Assert.InRange(System.Diagnostics.Stopwatch.GetElapsedTime(started), TimeSpan.Zero, TimeSpan.FromSeconds(10));
    }

    /// <summary>The real probe against this machine: nothing it is asked may throw, whatever is installed.</summary>
    [Fact]
    public void The_real_probe_answers_without_throwing()
    {
        var probe = new RealSystemProbe();
        Assert.False(probe.FileExists(Path.Combine(Path.GetTempPath(), "nvhdr-no-such-file")));
        Assert.Null(probe.ReadText(Path.Combine(Path.GetTempPath(), "nvhdr-no-such-file")));
        Assert.Empty(probe.ListDirectories(Path.Combine(Path.GetTempPath(), "nvhdr-no-such-directory")));
        Assert.False(probe.CanLoadLibrary("libnvhdr-no-such-library.so.9"));
        Assert.Null(probe.Run("nvhdr-no-such-program", "-j"));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(new ProcessResult(0, "hello\n"), probe.Run("/bin/sh", "-c", "echo hello; echo quiet >&2"));
            Assert.Equal(3, probe.Run("/bin/sh", "-c", "exit 3")?.ExitCode);
        }

        var real = new FakeMachine();
        var host = CliHost.Real(real.Out, real.Error);
        Assert.InRange(CommandDispatcher.Run(["doctor", "--settings", real.SettingsFile], host), 0, 1);
        Assert.Contains("GPU and driver", real.Out.ToString(), StringComparison.Ordinal);
        Assert.Equal("", real.Error.ToString());
    }
}
