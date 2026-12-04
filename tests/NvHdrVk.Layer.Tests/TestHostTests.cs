using NvHdrVk.Core.Install;
using NvHdrVk.Tests.Shared;

namespace NvHdrVk.Layer.Tests;

/// <summary>
/// The test host, a stand-in game, run through the real Vulkan loader on a real GPU with the layer on. These need a
/// Vulkan device and a display, and the layer and test host published with NativeAOT; where one is missing the test is
/// skipped and says what is missing. The loader finds the layer in a made-up <c>XDG_DATA_HOME</c>: never installed.
/// </summary>
[Trait("Category", "Gpu")]
[Trait("Category", "Display")]
[Collection(LayerSerialDefinition.Name)]
public class TestHostTests
{
    /// <param name="underWineAs">
    /// Dresses the host as a Windows program under Wine: it runs from a file named <c>wine64-preloader</c>, and its
    /// first argument is this (<c>Z:\games\Game.exe</c>), which is what the kernel shows of such a process.
    /// </param>
    /// <param name="inside">
    /// A program and its arguments that take the host as their command, when the host is to run inside something:
    /// <c>gamescope --hdr-enabled --</c>.
    /// </param>
    internal static ProgramResult RunHost(bool layer, string[] arguments, Dictionary<string, string?>? extra = null, int timeoutSeconds = 120, string? underWineAs = null, string[]? inside = null)
    {
        Artifacts.NeedLayer();
        Artifacts.NeedTestHost();
        var environment = new Dictionary<string, string?>
        {
            // The user's own layers and settings are out of the way with it: the system's are still found.
            ["XDG_DATA_HOME"] = Artifacts.DataHomeWithLayer(),
            ["XDG_CONFIG_HOME"] = Artifacts.EmptyConfigHome(),
            ["VK_ADD_IMPLICIT_LAYER_PATH"] = null,
            ["VK_IMPLICIT_LAYER_PATH"] = null,
            ["NV_HDR_VK"] = layer ? "1" : null,
            ["DISABLE_NV_HDR_VK"] = null,
            ["NV_HDR_VK_LOG"] = "1",

            // What the desktop says of its display does not set the peak: the pictures are the same on every desk.
            ["NV_HDR_VK_MATCH_DISPLAY"] = "0",

            // Its menu never takes the keyboard and the pointer of the desktop the tests run on.
            ["NV_HDR_VK_MENU_CAPTURE"] = "0",
            ["NV_HDR_VK_TEST_GC_EVERY"] = null,
            ["NV_HDR_VK_PASS_THROUGH"] = null,
            ["NV_HDR_VK_DUMP_FRAME"] = null,
            ["NV_HDR_VK_DUMP_FRAME_AT"] = null,
            ["NV_HDR_VK_MENU_LIBRARY"] = null,

            // There is no builder and the cache is empty, so a converted picture is SDR inside HDR unless a test says
            // otherwise: TrueHDR's tests name their table and its cache.
            ["NV_HDR_VK_TABLE_BUILDER"] = Path.Combine(IsolatedSettings.Directory, "no-builder"),
            ["NV_HDR_VK_TEST_CYCLE_EVERY"] = null,
            ["NV_HDR_VK_TEST_BUILDER_TIMEOUT_MS"] = null,
            ["XDG_CACHE_HOME"] = Path.Combine(IsolatedSettings.Directory, "cache-" + Guid.NewGuid().ToString("N")),

            // A log of this run's own, so that what is read below is what this run wrote.
            ["XDG_STATE_HOME"] = Path.Combine(IsolatedSettings.Directory, "state-" + Guid.NewGuid().ToString("N")),
        };
        foreach (var (name, value) in extra ?? [])
        {
            environment[name] = value;
        }

        ProgramResult result;
        if (inside is not null)
        {
            result = Artifacts.Run(inside[0], [.. inside.AsSpan(1), Artifacts.TestHost, .. arguments], environment, timeoutSeconds);
        }
        else if (underWineAs is null)
        {
            result = Artifacts.Run(Artifacts.TestHost, arguments, environment, timeoutSeconds);
        }
        else
        {
            const string Bash = "/bin/bash";
            Assert.SkipUnless(File.Exists(Bash), "no /bin/bash to start a program under another name with");
            var loader = Path.Combine(IsolatedSettings.Directory, "wine-" + Guid.NewGuid().ToString("N")[..8], "wine64-preloader");
            Directory.CreateDirectory(Path.GetDirectoryName(loader)!);
            File.Copy(Artifacts.TestHost, loader);
            try
            {
                result = Artifacts.Run(Bash, ["-c", "exec -a \"$0\" \"$@\"", underWineAs, loader, .. arguments], environment, timeoutSeconds);
            }
            finally
            {
                Directory.Delete(Path.GetDirectoryName(loader)!, recursive: true);
            }
        }

        if (inside is not null)
        {
            // What the host is inside ends as it likes (gamescope 3.17 crashes on its way out one time in three, with
            // this layer or without): the host's own last line, and the layer's, are what the caller judges by.
            return result;
        }

        if (result.ExitCode == 3)
        {
            Assert.Skip($"the test host cannot run here: {result.Error.Trim()}");
        }

        Assert.True(result.ExitCode == 0, $"the test host exited {result.ExitCode}:\n{result.Output}\n{result.Error}");
        return result;
    }

    /// <summary>
    /// A warning or an error of the layer's, but for the two lines that say TrueHDR has no table here. Unless a test is
    /// about TrueHDR, the layer has no builder and an empty cache, so a converted picture is SDR inside HDR, and the
    /// layer says why, as it should.
    /// </summary>
    internal static bool IsComplaint(string line) =>
        (line.Contains(" warn ", StringComparison.Ordinal) || line.Contains(" error ", StringComparison.Ordinal))
        && !line.Contains(": no TrueHDR table for ", StringComparison.Ordinal)
        && !line.Contains(" and no nvhdr is beside the layer to build it", StringComparison.Ordinal);

    internal static string[] LayerLines(ProgramResult result) =>
        [.. result.Error.Split('\n').Where(l => l.StartsWith("nvhdr[", StringComparison.Ordinal))];

    /// <summary>The validation layer's messages with the numbers that differ from run to run (handles, addresses) taken out.</summary>
    internal static string[] ValidationMessages(ProgramResult result) =>
        [.. result.Output.Split('\n')
            .Where(l => l.StartsWith("validation:", StringComparison.Ordinal))
            .Select(l => System.Text.RegularExpressions.Regex.Replace(l, "0x[0-9a-fA-F]+", "0x"))
            .Distinct()
            .Order(StringComparer.Ordinal)];

    [Fact]
    public void Frames_pass_through_unchanged_in_number_with_nothing_allocated_and_nothing_new_from_validation()
    {
        // With conversion switched off for the process: the layer is there and does nothing, as it does
        // for every swapchain it leaves alone. ConvertedSwapchainTests has the converted ones.
        string[] arguments = ["--frames", "3000", "--present-mode", "immediate", "--validate"];
        var without = RunHost(layer: false, arguments);
        var with = RunHost(layer: true, arguments, new() { ["NV_HDR_VK_PASS_THROUGH"] = "1" });
        Assert.Empty(LayerLines(without));
        Assert.Contains(LayerLines(with), l => l.Contains("left as it is, reason=pass-through", StringComparison.Ordinal));

        var host = ProgramResult.Values(with.Output);
        var layer = ProgramResult.Values(string.Join('\n', LayerLines(with)));
        Assert.Equal(3000, ProgramResult.Number(host, "frames"));
        Assert.Equal(3000, ProgramResult.Number(layer, "presents"));
        Assert.Equal(3000 - PresentStats.WarmUpPresents, ProgramResult.Number(layer, "measured"));

        // The hot path: nothing allocated after the warm-up, so no collection, and well under the 5 µs limit.
        Assert.Equal(0, ProgramResult.Number(layer, "allocated_bytes"));
        Assert.Equal(0, ProgramResult.Number(layer, "collections"));
        Assert.InRange(ProgramResult.Number(layer, "overhead_ns_p99"), 1, 5_000);

        // Whatever validation says with the layer, it said without it.
        Assert.Empty(ValidationMessages(with).Except(ValidationMessages(without)));
        Assert.Contains(LayerLines(with), l => l.Contains("instance 1 destroyed (0 live)", StringComparison.Ordinal));
        Assert.DoesNotContain(LayerLines(with), l => l.Contains(" warn ", StringComparison.Ordinal) || l.Contains(" error ", StringComparison.Ordinal));
    }

    [Fact]
    public void Swapchains_recreated_and_windows_resized_do_not_lose_a_frame()
    {
        var result = RunHost(layer: true, ["--frames", "1200", "--present-mode", "immediate", "--resize-every", "150", "--recreate-every", "97", "--validate"]);
        var host = ProgramResult.Values(result.Output);
        var layer = ProgramResult.Values(string.Join('\n', LayerLines(result)));
        Assert.True(ProgramResult.Number(host, "swapchains") > 10, result.Output);
        Assert.Equal(ProgramResult.Number(host, "frames"), ProgramResult.Number(layer, "presents"));
        Assert.Equal(0, ProgramResult.Number(layer, "allocated_bytes"));
        Assert.Equal(0, ProgramResult.Number(layer, "collections"));
    }

    [Theory]
    [InlineData("wayland", "bars")]
    [InlineData("x11", "clear")]
    public void Both_window_systems_work(string driver, string pattern)
    {
        var variable = driver == "wayland" ? "WAYLAND_DISPLAY" : "DISPLAY";
        Assert.SkipWhen(string.IsNullOrEmpty(Environment.GetEnvironmentVariable(variable)), $"{variable} is not set: no {driver} session here");
        var result = RunHost(layer: true, ["--frames", "600", "--present-mode", "immediate", "--video-driver", driver, "--pattern", pattern, "--load", "2"]);
        Assert.Contains($", {driver}, ", result.Output, StringComparison.Ordinal);
        var layer = ProgramResult.Values(string.Join('\n', LayerLines(result)));
        Assert.Equal(600, ProgramResult.Number(layer, "presents"));
        Assert.Equal(0, ProgramResult.Number(layer, "allocated_bytes"));
    }

    /// <summary>What launchers and translation layers do first: instances and devices made only to be looked at.</summary>
    [Fact]
    public void Probing_instances_and_devices_come_and_go_cleanly()
    {
        var result = RunHost(layer: true, ["--cycles", "200", "--no-window"], timeoutSeconds: 300);
        Assert.Equal(200, ProgramResult.Number(ProgramResult.Values(result.Output), "cycles"));
        var lines = LayerLines(result);
        Assert.Contains(lines, l => l.Contains("instance 8 created", StringComparison.Ordinal) && l.Contains("later instances are not logged", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, l => l.Contains("instance 9 ", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.Contains("instance 8 destroyed (0 live)", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, l => l.Contains(" warn ", StringComparison.Ordinal));
    }

    /// <summary>
    /// Another layer above this one that fetches the next link's <c>vkCreateDevice</c> with a null instance, as
    /// vkBasalt, RTSS and layers built on the Khronos sample do. It says which library the function it got is in.
    /// </summary>
    [Fact]
    public void A_layer_above_that_looks_vkCreateDevice_up_without_an_instance_gets_its_device()
    {
        Artifacts.NeedLayer();
        var result = RunHost(layer: true, ["--cycles", "3", "--no-window"], new() { ["XDG_CONFIG_HOME"] = Artifacts.ConfigHomeWithLayerAbove(), [Artifacts.LayerAboveVariable] = "1" });
        Assert.Equal(3, ProgramResult.Number(ProgramResult.Values(result.Output), "cycles"));
        var above = result.Error.Split('\n').Where(l => l.StartsWith("above: ", StringComparison.Ordinal)).ToArray();
        Assert.Equal(3, above.Length);
        Assert.All(above, l => Assert.Equal($"above: the next link's vkCreateDevice without an instance is in {LayerInstall.LibraryFileName}", l));
        Assert.Contains(LayerLines(result), l => l.Contains("device 3 created", StringComparison.Ordinal));
        Assert.Contains(LayerLines(result), l => l.Contains("instance 3 destroyed (0 live)", StringComparison.Ordinal));
    }

    [Fact]
    public void A_forced_collection_every_few_frames_disturbs_nothing()
    {
        var result = RunHost(layer: true, ["--frames", "3000", "--present-mode", "immediate"], new() { ["NV_HDR_VK_TEST_GC_EVERY"] = "25" });
        var layer = ProgramResult.Values(string.Join('\n', LayerLines(result)));
        Assert.Equal(3000, ProgramResult.Number(layer, "presents"));
        Assert.Equal(120, ProgramResult.Number(layer, "collections"));
        Assert.Equal(0, ProgramResult.Number(layer, "allocated_bytes"));
    }

    /// <summary>
    /// A game with a managed runtime of its own: the test host is a NativeAOT program, so two runtimes share the
    /// process, each with its own handlers for the same signals and each stopping threads for its own collections.
    /// </summary>
    [Fact]
    public void Two_runtimes_in_one_process_each_collect_without_disturbing_the_other()
    {
        var result = RunHost(layer: true, ["--frames", "3000", "--present-mode", "immediate", "--collect-every", "7"], new() { ["NV_HDR_VK_TEST_GC_EVERY"] = "10" });
        var host = ProgramResult.Values(result.Output);
        var layer = ProgramResult.Values(string.Join('\n', LayerLines(result)));
        Assert.Equal(3000, ProgramResult.Number(host, "frames"));
        Assert.Equal(3000 / 7, ProgramResult.Number(host, "host_collections"));
        Assert.Equal(3000, ProgramResult.Number(layer, "presents"));
        Assert.Equal(300, ProgramResult.Number(layer, "collections"));
        Assert.Equal(0, ProgramResult.Number(layer, "allocated_bytes"));
    }

    /// <summary>The two switches every implicit layer must have: off unless asked for, and off when told to be.</summary>
    [Fact]
    public void The_layer_is_off_unless_enabled_and_off_when_disabled()
    {
        string[] arguments = ["--frames", "60", "--present-mode", "immediate"];
        Assert.Empty(LayerLines(RunHost(layer: false, arguments)));
        Assert.NotEmpty(LayerLines(RunHost(layer: true, arguments)));
        Assert.Empty(LayerLines(RunHost(layer: true, arguments, new() { ["DISABLE_NV_HDR_VK"] = "1" })));

        // Without NV_HDR_VK_LOG the game's stderr gets nothing from the layer; the log file still does.
        var state = Path.Combine(IsolatedSettings.Directory, "state-quiet");
        var quiet = RunHost(layer: true, arguments, new() { ["NV_HDR_VK_LOG"] = null, ["XDG_STATE_HOME"] = state });
        Assert.Empty(LayerLines(quiet));
        var log = File.ReadAllText(Path.Combine(state, "nv-hdr-vk", "layer.log"));
        Assert.Contains("presents=60", log, StringComparison.Ordinal);
    }

    /// <summary>
    /// The long run: ten minutes of presenting with no collection, the layer passing frames on untouched. Only
    /// with <c>NV_HDR_VK_TEST_LONG=1</c>.
    /// ConvertedSwapchainTests has the same ten minutes with the layer converting.
    /// </summary>
    [Fact]
    [Trait("Category", "Long")]
    public void Ten_minutes_of_frames_without_a_collection()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("NV_HDR_VK_TEST_LONG") == "1", "a ten-minute run: set NV_HDR_VK_TEST_LONG=1 to include it");
        var result = RunHost(layer: true, ["--seconds", "600", "--present-mode", "mailbox", "--resize-every", "20000"], new() { ["NV_HDR_VK_PASS_THROUGH"] = "1" }, timeoutSeconds: 700);
        var host = ProgramResult.Values(result.Output);
        var layer = ProgramResult.Values(string.Join('\n', LayerLines(result)));
        Assert.Equal(ProgramResult.Number(host, "frames"), ProgramResult.Number(layer, "presents"));
        Assert.Equal(0, ProgramResult.Number(layer, "collections"));
        Assert.Equal(0, ProgramResult.Number(layer, "allocated_bytes"));
        Assert.InRange(ProgramResult.Number(layer, "overhead_ns_p99"), 1, 5_000);
    }
}
