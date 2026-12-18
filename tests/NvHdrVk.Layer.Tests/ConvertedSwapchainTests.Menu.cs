using System.Globalization;
using NvHdrVk.Core.Color;
using NvHdrVk.Core.Settings;
using NvHdrVk.Tests.Shared;
using NvVkCommon.Core.Color;

namespace NvHdrVk.Layer.Tests;

/// <summary>
/// The menu in a game that is running, through the loader and the published layer on a real device: opened and
/// closed from outside with the published <c>nvhdr ctl</c> (nothing is typed at the desktop these tests run on),
/// and looked at in the frames the game presents.
/// </summary>
public partial class ConvertedSwapchainTests
{
    /// <summary>
    /// The pixels of a frame that are not the game's picture converted: the menu's. Their number, the box they are
    /// in, and how many of them are the menu's white (<paramref name="white"/>, a 10-bit code, or just under it).
    /// No pixel of the menu may be brighter on any channel than that white or than the picture under it: the menu is
    /// blended over the picture, and whatever it does it adds no light.
    /// </summary>
    private static (int Count, int Left, int Top, int Right, int Bottom, int White) MenuPixels(Dump dump, in HdrSettings settings, int white)
    {
        var parameters = ShaderTransferParameters.From(settings);
        var expected = new Dictionary<uint, uint>();
        var (count, left, top, right, bottom, whites) = (0, int.MaxValue, int.MaxValue, -1, -1, 0);
        for (var i = 0; i < dump.Source.Length; i++)
        {
            var stored = dump.Source[i] & 0x00FFFFFF;
            if (!expected.TryGetValue(stored, out var want))
            {
                want = dump.Reference(stored, parameters);
                expected[stored] = want;
            }

            Rgb10A2.Unpack(dump.Target[i], out var r, out var g, out var b, out var a);
            Rgb10A2.Unpack(want, out var wr, out var wg, out var wb, out _);

            // The menu is drawn into the colours and leaves the picture's alpha as the conversion wrote it.
            Assert.Equal(Rgb10A2.OpaqueAlpha, a);
            if (Math.Max(Math.Abs((int)r - (int)wr), Math.Max(Math.Abs((int)g - (int)wg), Math.Abs((int)b - (int)wb))) <= 1)
            {
                continue;
            }

            var (x, y) = (i % dump.Width, i / dump.Width);
            count++;
            (left, top, right, bottom) = (Math.Min(left, x), Math.Min(top, y), Math.Max(right, x), Math.Max(bottom, y));
            Assert.True(
                r <= Math.Max(white, (int)wr) + 2 && g <= Math.Max(white, (int)wg) + 2 && b <= Math.Max(white, (int)wb) + 2,
                $"pixel {x},{y} is {r},{g},{b}: brighter than the menu's white ({white}) and than the picture under it ({wr},{wg},{wb})");
            if (Math.Min(r, Math.Min(g, b)) >= white - 12 && Math.Max(r, Math.Max(g, b)) <= white + 2)
            {
                whites++;
            }
        }

        return (count, left, top, right, bottom, whites);
    }

    /// <summary>
    /// The phase's picture through the whole chain: a frame before the menu is opened is the game's picture
    /// converted; with the menu open the frame has the menu in its corner, its white at the paper white and no
    /// brighter, and the rest of the picture as it was; closed again, nothing of it is left.
    /// </summary>
    [Fact]
    public void The_menu_opened_from_outside_is_in_the_frames_the_game_presents_until_it_is_closed()
    {
        Artifacts.NeedCli();
        var directory = DumpDirectory();
        var game = RunningGame.Start(["--seconds", "8", "--format", "bgra8-srgb", "--size", "640x360", "--validate"]);
        var socket = game.Socket();
        var tool = game.ToolEnvironment();
        ProgramResult Ctl(params string[] arguments) => Artifacts.Run(Artifacts.Cli, ["ctl", .. arguments], tool, 30);
        long Frames()
        {
            var status = Ctl("status");
            Assert.True(status.ExitCode == 0, status.Output + status.Error);
            return ProgramResult.Number(ProgramResult.Values(status.Output), "menu_frames");
        }

        Assert.Contains("menu=closed", Ctl("status").Output, StringComparison.Ordinal);
        Assert.Equal(0, Ctl("dump-frame", Path.Combine(directory, "a-")).ExitCode);
        Assert.Equal(0, Frames());

        var opened = Ctl("menu", "open");
        Assert.True(opened.ExitCode == 0, opened.Output + opened.Error);
        Assert.Equal("open\n", opened.Output);
        while (Frames() < 4)
        {
            Assert.False(game.HasEnded, "the game ended before the menu had been drawn four times");
        }

        Assert.Contains("menu=open", Ctl("status").Output, StringComparison.Ordinal);
        Assert.Equal(0, Ctl("dump-frame", Path.Combine(directory, "b-")).ExitCode);

        Assert.Equal("closed\n", Ctl("menu").Output);
        var drawn = Frames();
        Assert.Equal(0, Ctl("dump-frame", Path.Combine(directory, "c-")).ExitCode);
        Assert.Equal(drawn, Frames());

        var result = game.Result();
        var lines = TestHostTests.LayerLines(result);
        var dumps = ReadDumps(directory);
        Assert.Equal(3, dumps.Count);
        AssertConverted(dumps[0], HdrSettings.Default);
        AssertConverted(dumps[2], HdrSettings.Default);

        // The menu's white is the paper white, 203 nits, and nothing of it is brighter: no letter glares on an HDR
        // display. Its letters are that white.
        var white = (int)Math.Round(TransferFunctions.PqEncode(HdrSettings.Default.PaperWhiteNits) * 1023);
        var menu = MenuPixels(dumps[1], HdrSettings.Default, white);
        var (width, height) = (dumps[1].Width, dumps[1].Height);
        TestContext.Current.TestOutputHelper?.WriteLine($"{width}x{height}: the menu is {menu.Count} pixels in {menu.Left},{menu.Top}..{menu.Right},{menu.Bottom}; {menu.White} of them are its white, 10-bit code {white}");
        Assert.InRange(menu.White, 200, menu.Count / 2);

        // In the corner the settings put it in, a sensible share of the picture, and all of it inside the picture.
        Assert.InRange(menu.Count, width * height / 50, width * height * 4 / 5);
        Assert.InRange(menu.Left, 4, width / 8);
        Assert.InRange(menu.Top, 4, height / 6);
        Assert.InRange(menu.Right, menu.Left + (width / 8), width - 1);
        Assert.InRange(menu.Bottom, menu.Top + (height / 8), height - 1);

        var layer = LayerValues(result);
        Assert.Equal(1, ProgramResult.Number(layer, "menu_opened"));
        Assert.Equal(drawn, ProgramResult.Number(layer, "menu_frames"));
        Assert.InRange(ProgramResult.Number(layer, "menu_recorded"), drawn - 1, drawn);
        Assert.Equal(0, ProgramResult.Number(layer, "menu_changes"));
        Assert.Equal(0, ProgramResult.Number(layer, "menu_failures"));
        Assert.Equal(0, ProgramResult.Number(layer, "allocated_bytes"));
        Assert.Contains(lines, l => l.Contains("menu: Dear ImGui ", StringComparison.Ordinal) && l.Contains("cimgui.so", StringComparison.Ordinal));
        Assert.Empty(OwnValidationMessages(result));
        Assert.DoesNotContain(lines, TestHostTests.IsComplaint);
        Directory.Delete(directory, recursive: true);
    }

    /// <summary>
    /// The phase's gate for the present itself: with the menu open in every frame of a game that presents as fast
    /// as it can, a converted present allocates nothing, nothing is collected, and no present is late.
    /// </summary>
    [Fact]
    public void An_open_menu_allocates_nothing_in_a_present_and_makes_none_late()
    {
        var game = RunningGame.Start(["--seconds", "6", "--present-mode", "mailbox", "--size", "640x360", "--validate"]);
        using (var connection = new Connection(game.Socket()))
        {
            connection.Send("menu open\n");
            Assert.Equal("ok open", connection.Final());
        }

        var result = game.Result();
        var lines = TestHostTests.LayerLines(result);
        var layer = LayerValues(result);
        var presents = ProgramResult.Number(layer, "converted_presents");
        var frames = ProgramResult.Number(layer, "menu_frames");
        Assert.InRange(frames, 200, presents);
        Assert.InRange(ProgramResult.Number(layer, "menu_recorded"), frames - 1, frames);
        Assert.Equal(0, ProgramResult.Number(layer, "menu_failures"));

        Assert.Equal(0, ProgramResult.Number(layer, "allocated_bytes"));
        Assert.Equal(0, ProgramResult.Number(layer, "collections"));
        Assert.Equal(0, ProgramResult.Number(layer, "fence_waits"));

        // What the menu itself allocated is what draws it and the words of its status page, made once.
        Assert.InRange(ProgramResult.Number(layer, "menu_allocated_bytes"), 0, 64 * 1024);

        // The presents with the menu in them are timed apart from the conversion's own.
        Assert.InRange(ProgramResult.Number(layer, "menu_presents"), frames, presents);
        Assert.InRange(ProgramResult.Number(layer, "menu_ns_p99"), 1, 1_000_000);
        TestContext.Current.TestOutputHelper?.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"{frames} frames of the menu in {presents} converted presents: p50 {ProgramResult.Number(layer, "menu_ns_p50")} ns, p99 {ProgramResult.Number(layer, "menu_ns_p99")} ns, mean {ProgramResult.Number(layer, "menu_ns_mean")} ns, max {ProgramResult.Number(layer, "menu_ns_max")} ns; the menu allocated {ProgramResult.Number(layer, "menu_allocated_bytes")} bytes"));

        Assert.Empty(OwnValidationMessages(result));
        Assert.DoesNotContain(lines, TestHostTests.IsComplaint);
    }

    /// <summary>
    /// Without Dear ImGui's library there is no menu and everything else: opening it is refused with the reason,
    /// said once in the log, and the game is converted as before.
    /// </summary>
    [Fact]
    public void Without_its_library_the_menu_is_refused_with_the_reason_and_the_game_goes_on()
    {
        var directory = DumpDirectory();
        var missing = Path.Combine(directory, "nowhere", "cimgui.so");
        var game = RunningGame.Start(["--seconds", "4", "--format", "bgra8-srgb", "--size", "640x360", "--validate"], With(("NV_HDR_VK_MENU_LIBRARY", missing)));
        using (var connection = new Connection(game.Socket()))
        {
            for (var i = 0; i < 2; i++)
            {
                connection.Send("menu open\n");
                var refused = connection.Final();
                Assert.StartsWith("error ", refused, StringComparison.Ordinal);
                Assert.Contains($"NV_HDR_VK_MENU_LIBRARY names {missing}, which is not there", refused, StringComparison.Ordinal);
            }

            var status = new List<string>();
            connection.Send("status\n");
            Assert.Equal("ok", connection.Final(status));
            Assert.Contains("menu=unavailable", status);
            Assert.Contains(status, l => l.StartsWith("menu_problem=", StringComparison.Ordinal));

            connection.Send($"dump-frame {Path.Combine(directory, "a-")}\n");
            Assert.StartsWith("ok ", connection.Final(), StringComparison.Ordinal);
        }

        var result = game.Result();
        var lines = TestHostTests.LayerLines(result);
        AssertConverted(Assert.Single(ReadDumps(directory)), HdrSettings.Default);
        Assert.Single(lines, l => l.Contains(" warn ", StringComparison.Ordinal) && l.Contains("menu: none: ", StringComparison.Ordinal));
        Assert.Equal(0, ProgramResult.Number(LayerValues(result), "menu_frames"));
        Assert.Empty(OwnValidationMessages(result));
        Directory.Delete(directory, recursive: true);
    }

    /// <summary>
    /// The menu on a swapchain the layer left as the game asked, on a real device: in the game's own HDR10 and scRGB,
    /// and in both kinds of SDR format. The game is asked why it is not converted and says; the menu is drawn into every
    /// frame it presents, in a submission of the layer's own before each present, and validation, which sees the
    /// layer's render pass on the game's images and its semaphores in the game's presents, has nothing to say. The
    /// presents allocate nothing.
    /// </summary>
    [Theory]
    [InlineData("wayland", "hdr10", "game-is-hdr")]
    [InlineData("wayland", "scrgb", "game-is-hdr")]
    [InlineData("x11", "bgra8-unorm", "no-hdr-format")]
    [InlineData("x11", "bgra8-srgb", "no-hdr-format")]
    public void On_a_swapchain_left_as_the_game_asked_the_menu_is_drawn_into_the_games_own_frames(string driver, string format, string reason)
    {
        var variable = driver == "wayland" ? "WAYLAND_DISPLAY" : "DISPLAY";
        Assert.SkipWhen(string.IsNullOrEmpty(Environment.GetEnvironmentVariable(variable)), $"{variable} is not set: no {driver} session here");
        var game = RunningGame.Start(["--seconds", "5", "--present-mode", "immediate", "--format", format, "--size", "640x360", "--validate"], leftAloneOn: driver);
        using (var connection = new Connection(game.Socket()))
        {
            var status = new List<string>();
            connection.Send("status\n");
            Assert.Equal("ok", connection.Final(status));
            Assert.Contains("converted_swapchains=0", status);
            Assert.Contains(status, l => l.StartsWith("left_alone=d1-s1 ", StringComparison.Ordinal) && l.EndsWith($" reason={reason}", StringComparison.Ordinal));

            // And in words, with what to do about it where there is something: whole, however long.
            Assert.Contains($"why=d1-s1 {NvHdrVk.Core.Conversion.ConversionRefusals.Describe(NvHdrVk.Core.Conversion.ConversionRefusals.FromCode(reason)!.Value)}", status);

            connection.Send("menu open\n");
            Assert.Equal("ok open", connection.Final());
        }

        var result = game.Result();
        var lines = TestHostTests.LayerLines(result);
        var layer = LayerValues(result);
        Assert.Contains(lines, l => l.Contains($"left as it is, reason={reason}: ", StringComparison.Ordinal));
        Assert.Equal(0, ProgramResult.Number(layer, "swapchains_converted"));
        Assert.Equal(0, ProgramResult.Number(layer, "converted_presents"));

        var presents = ProgramResult.Number(layer, "presents");
        var frames = ProgramResult.Number(layer, "menu_frames");
        Assert.InRange(frames, 100, presents);
        Assert.InRange(ProgramResult.Number(layer, "menu_recorded"), frames - 1, frames);
        Assert.Equal(0, ProgramResult.Number(layer, "menu_failures"));
        Assert.Equal(0, ProgramResult.Number(layer, "allocated_bytes"));
        Assert.Equal(0, ProgramResult.Number(layer, "collections"));
        Assert.Equal(0, ProgramResult.Number(layer, "swapchains_leaked"));
        Assert.InRange(ProgramResult.Number(layer, "menu_presents"), frames, presents);
        Assert.InRange(ProgramResult.Number(layer, "menu_ns_p99"), 1, 2_000_000);
        TestContext.Current.TestOutputHelper?.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"{driver} {format}: {frames} frames of the menu in {presents} presents left as they are: p50 {ProgramResult.Number(layer, "menu_ns_p50")} ns, p99 {ProgramResult.Number(layer, "menu_ns_p99")} ns, mean {ProgramResult.Number(layer, "menu_ns_mean")} ns, max {ProgramResult.Number(layer, "menu_ns_max")} ns added to a present"));

        Assert.Empty(OwnValidationMessages(result));
        Assert.DoesNotContain(lines, TestHostTests.IsComplaint);
    }
}
