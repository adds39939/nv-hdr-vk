using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using NvHdrVk.Core.Color;
using NvHdrVk.Core.Settings;
using NvHdrVk.Tests.Shared;

namespace NvHdrVk.Layer.Tests;

/// <summary>
/// The test host through the real loader with the layer converting: an SDR game on a surface that offers HDR10. These
/// need what <see cref="TestHostTests"/> needs and a desktop with HDR on; where the surface does not offer HDR10 the
/// tests that need a conversion are skipped and say so.
/// <para>
/// What the layer wrote to the swapchain is read through its frame dump (<c>NV_HDR_VK_DUMP_FRAME</c>): the game's picture
/// as it was stored and the HDR10 picture made from it, each compared pixel by pixel with the CPU reference.
/// </para>
/// </summary>
[Trait("Category", "Gpu")]
[Trait("Category", "Display")]
[Collection(LayerSerialDefinition.Name)]
public partial class ConvertedSwapchainTests
{
    [GeneratedRegex(@"d(\d+)-s(\d+)-f(\d+)-(\d+)x(\d+)\.r10$")]
    private static partial Regex DumpName();

    /// <param name="BlueFirst">Blue is in the low bits of a stored pixel, not red.</param>
    /// <param name="TenBit">The game's pixels are packed words of ten bits a channel, not four bytes.</param>
    private sealed record Dump(int Swapchain, int Present, int Width, int Height, bool BlueFirst, uint[] Source, uint[] Target, bool TenBit = false)
    {
        /// <summary>The reference's HDR10 pixel for a pixel as the game stored it.</summary>
        public uint Reference(uint stored, in ShaderTransferParameters parameters)
        {
            if (TenBit)
            {
                int low = (int)(stored & 0x3FF), middle = (int)((stored >> 10) & 0x3FF), high = (int)((stored >> 20) & 0x3FF);
                return BlueFirst ? ShaderReference.ConvertPixel10(high, middle, low, parameters) : ShaderReference.ConvertPixel10(low, middle, high, parameters);
            }

            byte first = (byte)stored, green = (byte)(stored >> 8), third = (byte)(stored >> 16);
            return BlueFirst ? ShaderReference.ConvertPixel(third, green, first, parameters) : ShaderReference.ConvertPixel(first, green, third, parameters);
        }

        /// <summary>The index of a stored pixel's entry in a table of every 8-bit colour: for ten bits, the nearest.</summary>
        public int TableIndex(uint stored)
        {
            uint low, middle, high;
            if (TenBit)
            {
                (low, middle, high) = (ShaderReference.TableIndexOf10((int)(stored & 0x3FF)), ShaderReference.TableIndexOf10((int)((stored >> 10) & 0x3FF)), ShaderReference.TableIndexOf10((int)((stored >> 20) & 0x3FF)));
            }
            else
            {
                (low, middle, high) = ((byte)stored, (byte)(stored >> 8), (byte)(stored >> 16));
            }

            return (int)(BlueFirst ? high | (middle << 8) | (low << 16) : low | (middle << 8) | (high << 16));
        }
    }

    private static Dictionary<string, string?> With(params ReadOnlySpan<(string Name, string? Value)> variables)
    {
        var result = new Dictionary<string, string?>();
        foreach (var (name, value) in variables)
        {
            result[name] = value;
        }

        return result;
    }

    /// <summary>Runs the host with the layer and skips the test when this desktop gave the layer nothing to convert to.</summary>
    private static ProgramResult RunConverting(string[] arguments, Dictionary<string, string?>? extra = null, int timeoutSeconds = 120, string? underWineAs = null)
    {
        Assert.SkipWhen(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")), "WAYLAND_DISPLAY is not set: HDR surfaces are Wayland's");
        var result = TestHostTests.RunHost(layer: true, [.. arguments, "--video-driver", "wayland"], extra, timeoutSeconds, underWineAs);
        var lines = TestHostTests.LayerLines(result);
        Assert.SkipWhen(
            lines.Any(l => l.Contains("reason=no-hdr-format", StringComparison.Ordinal) || l.Contains("reason=no-colorspace-extension", StringComparison.Ordinal)),
            "this desktop's surfaces do not offer HDR10: HDR is off, or the driver has no VK_EXT_swapchain_colorspace");
        return result;
    }

    /// <summary>What validation said about the Vulkan calls: the loader's remarks about other layers on the machine are not that.</summary>
    private static string[] OwnValidationMessages(ProgramResult result) =>
        [.. TestHostTests.ValidationMessages(result).Where(m => !m.Contains("Loader Message", StringComparison.Ordinal))];

    private static Dictionary<string, string> LayerValues(ProgramResult result) =>
        ProgramResult.Values(string.Join('\n', TestHostTests.LayerLines(result)));

    private static string DumpDirectory()
    {
        var directory = Path.Combine(IsolatedSettings.Directory, "dumps-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static List<Dump> ReadDumps(string directory)
    {
        var dumps = new List<Dump>();
        foreach (var file in Directory.GetFiles(directory, "*.r10").Order(StringComparer.Ordinal))
        {
            var match = DumpName().Match(file);
            Assert.True(match.Success, file);
            int Group(int index) => int.Parse(match.Groups[index].Value, CultureInfo.InvariantCulture);
            var stem = file[..^4];
            var extension = Assert.Single((string[])[".bgra", ".rgba", ".bgr10", ".rgb10"], e => File.Exists(stem + e));
            var (blueFirst, tenBit) = (extension is ".bgra" or ".bgr10", extension is ".bgr10" or ".rgb10");
            var source = MemoryMarshal.Cast<byte, uint>(File.ReadAllBytes(stem + extension)).ToArray();
            var target = MemoryMarshal.Cast<byte, uint>(File.ReadAllBytes(file)).ToArray();
            Assert.Equal(Group(4) * Group(5), source.Length);
            Assert.Equal(source.Length, target.Length);
            dumps.Add(new Dump(Group(2), Group(3), Group(4), Group(5), blueFirst, source, target, tenBit));
        }

        return dumps;
    }

    /// <summary>
    /// Every pixel of the HDR10 picture against the reference for the pixel the game stored: none further than one
    /// 10-bit code on any channel, few that far, and alpha opaque. Returns how many distinct colours the game drew, so
    /// that a test can say the picture was a picture.
    /// </summary>
    private static int AssertConverted(Dump dump, in HdrSettings settings)
    {
        var parameters = ShaderTransferParameters.From(settings);
        var expected = new Dictionary<uint, uint>();
        long offByOne = 0;
        for (var i = 0; i < dump.Source.Length; i++)
        {
            var stored = dump.Source[i] & (dump.TenBit ? 0x3FFFFFFFu : 0x00FFFFFFu);
            if (!expected.TryGetValue(stored, out var want))
            {
                want = dump.Reference(stored, parameters);
                expected[stored] = want;
            }

            var got = dump.Target[i];
            if (got == want)
            {
                continue;
            }

            Rgb10A2.Unpack(got, out var r, out var g, out var b, out var a);
            Rgb10A2.Unpack(want, out var wr, out var wg, out var wb, out _);
            var worst = Math.Max(Math.Abs((int)r - (int)wr), Math.Max(Math.Abs((int)g - (int)wg), Math.Abs((int)b - (int)wb)));
            Assert.True(
                worst <= 1 && a == Rgb10A2.OpaqueAlpha,
                $"swapchain {dump.Swapchain} present {dump.Present}, pixel {i % dump.Width},{i / dump.Width}: stored 0x{dump.Source[i]:X8}, converted to {r},{g},{b} alpha {a}, the reference says {wr},{wg},{wb}");
            offByOne++;
        }

        Assert.True(offByOne <= dump.Source.Length / 50, $"{offByOne} of {dump.Source.Length} pixels are one code from the reference");
        return expected.Count;
    }

    [Theory]
    [InlineData("bgra8-srgb", true)]
    [InlineData("bgra8-unorm", true)]
    [InlineData("rgba8-srgb", false)]
    [InlineData("rgba8-unorm", false)]
    [InlineData("rgb10", false)] // Ten bits of SDR, which DXVK takes for a game that asked for a 10-bit back buffer.
    [InlineData("bgr10", true)]
    public void An_sdr_swapchain_of_each_format_reaches_the_display_as_the_reference_says(string format, bool blueFirst)
    {
        var directory = DumpDirectory();
        var result = RunConverting(
            ["--frames", "40", "--format", format, "--size", "640x360", "--validate"],
            With(("NV_HDR_VK_DUMP_FRAME", Path.Combine(directory, "x-")), ("NV_HDR_VK_DUMP_FRAME_AT", "3,30")));
        var lines = TestHostTests.LayerLines(result);
        Assert.Contains(lines, l => l.Contains("converted to HDR10 (", StringComparison.Ordinal) && l.Contains("Wayland surface", StringComparison.Ordinal));

        var dumps = ReadDumps(directory);
        Assert.Equal([3, 30], dumps.Select(d => d.Present));
        foreach (var dump in dumps)
        {
            Assert.Equal((blueFirst, format is "rgb10" or "bgr10"), (dump.BlueFirst, dump.TenBit));
            var colours = AssertConverted(dump, HdrSettings.Default);
            Assert.True(colours > 200, $"the host drew {colours} colours: not much of a picture");
        }

        // The white square moves: two presents are two pictures, each converted from its own frame.
        Assert.False(dumps[0].Source.AsSpan().SequenceEqual(dumps[1].Source));
        Assert.Empty(OwnValidationMessages(result));
        Assert.Equal(40, ProgramResult.Number(LayerValues(result), "converted_presents"));
        Directory.Delete(directory, recursive: true);
    }

    /// <summary>The settings a game is started with reach the picture: a launch option is all it takes.</summary>
    [Theory]
    [InlineData("gamma22", "1600", "240", true)] // not 250: there cyan's red is 512.496 codes, and a bar is a twelfth of the picture
    [InlineData("srgb", "1000", "203", true)]
    [InlineData("srgb", "400", "100", true)]
    [InlineData("gamma22", "1000", "203", false)]
    public void The_settings_in_the_environment_are_the_ones_the_picture_is_made_with(string transfer, string peak, string paperWhite, bool enabled)
    {
        var directory = DumpDirectory();
        var result = RunConverting(
            ["--frames", "12", "--size", "640x360"],
            With(
                ("NV_HDR_VK_DUMP_FRAME", Path.Combine(directory, "x-")), ("NV_HDR_VK_DUMP_FRAME_AT", "10"),
                ("NV_HDR_VK_SDR_TRANSFER", transfer), ("NV_HDR_VK_PEAK_NITS", peak), ("NV_HDR_VK_PAPER_WHITE_NITS", paperWhite),
                ("NV_HDR_VK_ENABLED", enabled ? "1" : "0")));

        var settings = HdrSettings.Default with
        {
            Enabled = enabled,
            SdrTransfer = transfer == "srgb" ? SdrTransfer.Srgb : SdrTransfer.Gamma22,
            PeakNits = int.Parse(peak, CultureInfo.InvariantCulture),
            PaperWhiteNits = float.Parse(paperWhite, CultureInfo.InvariantCulture),
        };
        AssertConverted(Assert.Single(ReadDumps(directory)), settings);

        // No table: SDR inside HDR, which the display is told goes up to the paper white, whatever the peak.
        Assert.Contains(TestHostTests.LayerLines(result), l => l.Contains($"metadata for {paperWhite} nits", StringComparison.Ordinal));
        Directory.Delete(directory, recursive: true);
    }

    /// <summary>The hot path: a converted present allocates nothing, waits for nothing and leaves validation silent.</summary>
    [Fact]
    public void Converted_presents_allocate_nothing_wait_for_nothing_and_say_nothing_to_validation()
    {
        string[] arguments = ["--frames", "3000", "--present-mode", "immediate", "--validate"];
        var without = TestHostTests.RunHost(layer: false, [.. arguments, "--video-driver", "wayland"]);
        var with = RunConverting(arguments);
        var host = ProgramResult.Values(with.Output);
        var layer = LayerValues(with);

        Assert.Equal(3000, ProgramResult.Number(host, "frames"));
        Assert.Equal(3000, ProgramResult.Number(layer, "presents"));
        Assert.Equal(3000, ProgramResult.Number(layer, "converted_presents"));
        Assert.Equal(3000 - PresentStats.WarmUpPresents, ProgramResult.Number(layer, "converted_measured"));
        Assert.Equal(1, ProgramResult.Number(layer, "swapchains_converted"));

        Assert.Equal(0, ProgramResult.Number(layer, "allocated_bytes"));
        Assert.Equal(0, ProgramResult.Number(layer, "collections"));
        Assert.Equal(0, ProgramResult.Number(layer, "fence_waits"));
        Assert.Equal(0, ProgramResult.Number(layer, "swapchains_leaked"));

        // What the layer adds to a present on the game's thread: one submission. Far below a millisecond.
        Assert.InRange(ProgramResult.Number(layer, "converted_ns_p50"), 1, 200_000);

        Assert.Empty(TestHostTests.ValidationMessages(with).Except(TestHostTests.ValidationMessages(without)));
        Assert.DoesNotContain(TestHostTests.LayerLines(with), TestHostTests.IsComplaint);
        Assert.Contains(TestHostTests.LayerLines(with), l => l.Contains("instance 1 destroyed (0 live)", StringComparison.Ordinal));
    }

    /// <summary>A game that makes views of both the sRGB and the UNORM form of its swapchain's images, as DXVK does.</summary>
    [Theory]
    [InlineData("bgra8-srgb")]
    [InlineData("bgra8-unorm")]
    public void A_swapchain_with_a_mutable_format_is_converted(string format)
    {
        var directory = DumpDirectory();
        var result = RunConverting(
            ["--frames", "200", "--format", format, "--mutable", "--size", "640x360", "--recreate-every", "60", "--validate"],
            With(("NV_HDR_VK_DUMP_FRAME", Path.Combine(directory, "x-")), ("NV_HDR_VK_DUMP_FRAME_AT", "20")));
        var layer = LayerValues(result);
        Assert.Equal(ProgramResult.Number(layer, "swapchains"), ProgramResult.Number(layer, "swapchains_converted"));
        Assert.True(ProgramResult.Number(layer, "swapchains") >= 4, string.Join('\n', TestHostTests.LayerLines(result)));
        var dumps = ReadDumps(directory);
        Assert.True(dumps.Count >= 4, $"{dumps.Count} dumps");
        Assert.All(dumps, dump => AssertConverted(dump, HdrSettings.Default));
        Assert.Empty(OwnValidationMessages(result));
        Directory.Delete(directory, recursive: true);
    }

    /// <summary>Two windows presented with one call, as an editor or a launcher with a preview does.</summary>
    [Fact]
    public void Two_swapchains_presented_together_are_both_converted()
    {
        var directory = DumpDirectory();
        var result = RunConverting(
            ["--frames", "300", "--twin", "--size", "640x360", "--present-mode", "immediate", "--validate"],
            With(("NV_HDR_VK_DUMP_FRAME", Path.Combine(directory, "x-")), ("NV_HDR_VK_DUMP_FRAME_AT", "50")));
        var layer = LayerValues(result);
        Assert.Equal(2, ProgramResult.Number(layer, "swapchains_converted"));
        Assert.Equal(300, ProgramResult.Number(layer, "presents"));
        Assert.Equal(300, ProgramResult.Number(layer, "converted_presents"));
        Assert.Equal(0, ProgramResult.Number(layer, "fence_waits"));

        var dumps = ReadDumps(directory);
        Assert.Equal([1, 2], dumps.Select(d => d.Swapchain));
        Assert.All(dumps, dump => AssertConverted(dump, HdrSettings.Default));
        Assert.Empty(OwnValidationMessages(result));
        Directory.Delete(directory, recursive: true);
    }

    /// <summary>A window dragged by its corner and a game changing its settings: swapchain after swapchain, each one converted, none left behind.</summary>
    [Fact]
    public void A_storm_of_resizes_and_recreations_loses_no_frame_and_leaves_nothing_behind()
    {
        var result = RunConverting(["--frames", "2400", "--present-mode", "immediate", "--resize-every", "23", "--recreate-every", "17", "--validate"], timeoutSeconds: 300);
        var host = ProgramResult.Values(result.Output);
        var layer = LayerValues(result);
        var swapchains = ProgramResult.Number(host, "swapchains");
        Assert.True(swapchains > 150, result.Output);
        Assert.Equal(swapchains, ProgramResult.Number(layer, "swapchains"));
        Assert.Equal(swapchains, ProgramResult.Number(layer, "swapchains_converted"));
        Assert.Equal(swapchains - 4, ProgramResult.Number(layer, "swapchains_not_logged"));
        Assert.Equal(0, ProgramResult.Number(layer, "swapchains_leaked"));
        Assert.Equal(ProgramResult.Number(host, "frames"), ProgramResult.Number(layer, "presents"));
        Assert.Equal(ProgramResult.Number(host, "frames"), ProgramResult.Number(layer, "converted_presents"));
        Assert.Equal(0, ProgramResult.Number(layer, "allocated_bytes"));
        Assert.Empty(OwnValidationMessages(result));
        Assert.DoesNotContain(TestHostTests.LayerLines(result), TestHostTests.IsComplaint);
    }

    /// <summary>
    /// A game that replaces its swapchain the moment its own last frame is drawn, without waiting for the device: the
    /// layer's conversion of that frame is finished by then or nearly, the present that waits on the layer's semaphore
    /// perhaps not. Validation objects to the game destroying a swapchain that early whether the layer is there or not
    /// (the message this test lets through); it must have nothing to say about what the layer destroys.
    /// </summary>
    [Fact]
    public void A_game_that_replaces_its_swapchain_without_waiting_for_the_device_gets_no_complaint_about_the_layer()
    {
        const string GamesOwn = "VUID-vkDestroySwapchainKHR-swapchain-01282";
        var result = RunConverting(["--frames", "3000", "--present-mode", "mailbox", "--no-idle", "--recreate-every", "7", "--resize-every", "31", "--validate"], timeoutSeconds: 300);
        var host = ProgramResult.Values(result.Output);
        var layer = LayerValues(result);
        var swapchains = ProgramResult.Number(host, "swapchains");
        Assert.True(swapchains > 400, result.Output);
        Assert.Equal(swapchains, ProgramResult.Number(layer, "swapchains_converted"));
        Assert.Equal(0, ProgramResult.Number(layer, "swapchains_leaked"));
        Assert.Equal(ProgramResult.Number(host, "frames"), ProgramResult.Number(layer, "converted_presents"));
        Assert.Equal(0, ProgramResult.Number(layer, "allocated_bytes"));
        Assert.DoesNotContain(OwnValidationMessages(result), m => !m.Contains(GamesOwn, StringComparison.Ordinal));
        Assert.DoesNotContain(TestHostTests.LayerLines(result), TestHostTests.IsComplaint);
    }

    /// <summary>
    /// The long run: ten minutes of converted presents under the validation layer, with a resize now and then.
    /// No validation message, no collection, nothing allocated, no conversion waited for. Only with
    /// <c>NV_HDR_VK_TEST_LONG=1</c>.
    /// </summary>
    [Fact]
    [Trait("Category", "Long")]
    public void Ten_minutes_of_converted_frames_without_a_collection_or_a_word_from_validation()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("NV_HDR_VK_TEST_LONG") == "1", "a ten-minute run: set NV_HDR_VK_TEST_LONG=1 to include it");
        var result = RunConverting(["--seconds", "600", "--present-mode", "mailbox", "--resize-every", "20000", "--validate"], timeoutSeconds: 700);
        var host = ProgramResult.Values(result.Output);
        var layer = LayerValues(result);
        Assert.Equal(ProgramResult.Number(host, "frames"), ProgramResult.Number(layer, "converted_presents"));
        Assert.Equal(ProgramResult.Number(layer, "swapchains"), ProgramResult.Number(layer, "swapchains_converted"));
        Assert.Equal(0, ProgramResult.Number(layer, "collections"));
        Assert.Equal(0, ProgramResult.Number(layer, "allocated_bytes"));
        Assert.Equal(0, ProgramResult.Number(layer, "fence_waits"));
        Assert.Equal(0, ProgramResult.Number(layer, "swapchains_leaked"));
        Assert.Empty(OwnValidationMessages(result));
        Assert.DoesNotContain(TestHostTests.LayerLines(result), TestHostTests.IsComplaint);
    }

    /// <summary>What the layer leaves alone it says so about, once, with the reason; the frames go through untouched.</summary>
    [Theory]
    [InlineData("wayland", "hdr10", null, "game-is-hdr")]
    [InlineData("x11", "bgra8-unorm", null, "no-hdr-format")]
    [InlineData("wayland", "bgra8-srgb", "1", "pass-through")]
    public void A_swapchain_that_is_not_converted_is_left_exactly_as_the_game_asked(string driver, string format, string? passThrough, string reason)
    {
        var variable = driver == "wayland" ? "WAYLAND_DISPLAY" : "DISPLAY";
        Assert.SkipWhen(string.IsNullOrEmpty(Environment.GetEnvironmentVariable(variable)), $"{variable} is not set: no {driver} session here");
        string[] arguments = ["--frames", "300", "--present-mode", "immediate", "--video-driver", driver, "--format", format, "--validate"];
        var without = TestHostTests.RunHost(layer: false, arguments);
        var with = TestHostTests.RunHost(layer: true, arguments, With(("NV_HDR_VK_PASS_THROUGH", passThrough)));
        var lines = TestHostTests.LayerLines(with);
        Assert.Contains(lines, l => l.Contains($"left as it is, reason={reason}: ", StringComparison.Ordinal));
        var layer = LayerValues(with);
        Assert.Equal(0, ProgramResult.Number(layer, "swapchains_converted"));
        Assert.Equal(0, ProgramResult.Number(layer, "converted_presents"));
        Assert.Equal(300, ProgramResult.Number(layer, "presents"));
        Assert.Equal(0, ProgramResult.Number(layer, "allocated_bytes"));

        // The game's own picture of the surface is what it is without the layer.
        Assert.Equal(ProgramResult.Number(ProgramResult.Values(without.Output), "surface_formats"), ProgramResult.Number(ProgramResult.Values(with.Output), "surface_formats"));
        Assert.Empty(TestHostTests.ValidationMessages(with).Except(TestHostTests.ValidationMessages(without)));
    }
}
