using System.Globalization;
using NvHdrVk.Core.Color;
using NvHdrVk.Core.Settings;
using NvVkCommon.Core.Color;

namespace NvHdrVk.Layer.Tests;

/// <summary>
/// What the desktop says of the display the game is on: learned from the desktop's own compositor over the game's
/// connection, and the peak brightness following it. Every other test here tells the layer not to follow
/// (<c>NV_HDR_VK_MATCH_DISPLAY=0</c>), so that its pictures do not depend on how bright the desk's display is set.
/// </summary>
public partial class ConvertedSwapchainTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_peak_follows_what_the_desktop_says_of_the_display_unless_told_not_to(bool follows)
    {
        Artifacts.NeedCli();
        var game = RunningGame.Start(["--seconds", "8", "--format", "bgra8-srgb", "--size", "640x360"], With(("NV_HDR_VK_MATCH_DISPLAY", follows ? null : "0")));
        game.Socket();
        var tool = game.ToolEnvironment();
        ProgramResult Ctl(params string[] arguments) => Artifacts.Run(Artifacts.Cli, ["ctl", .. arguments], tool, 30);

        // The desktop answers within moments of the first presents; a desktop without the protocol never does.
        string? said = null;
        for (var tries = 0; tries < 40 && !game.HasEnded; tries++)
        {
            var status = Ctl("status");
            Assert.True(status.ExitCode == 0, status.Output + status.Error);
            said = status.Output.Split('\n').Single(l => l.StartsWith("display=", StringComparison.Ordinal));
            if (said != "display=unknown")
            {
                break;
            }

            Thread.Sleep(100);
        }

        Assert.SkipWhen(said is null or "display=unknown", "this desktop does not say what its displays show (no wp_color_manager_v1)");
        var words = said!["display=".Length..].Split(' ');
        Assert.Equal(["max", "reference", "picture_reference", "peak_here", "matching_peak_nits"], [words[0], words[2], words[4], words[6], words[8]]);
        int Number(int at) => int.Parse(words[at], CultureInfo.InvariantCulture);

        // The test's program is a native one: KWin takes its pictures' reference white to be BT.2408's.
        Assert.Equal(203, Number(5));
        var display = new DisplayLuminance(Number(1), Number(3));
        Assert.True(display.IsKnown, said);
        Assert.Equal((int)MathF.Round(display.PeakInPictureNits), Number(7));
        Assert.Equal(display.PeakSetting, Number(9));
        Assert.InRange(Number(9), HdrLimits.MinPeakNits, HdrLimits.MaxPeakNits);

        // Nothing states a peak: it is the display's, or with the switch off the built-in one.
        var unstated = (follows ? display.PeakSetting!.Value : HdrSettings.Default.PeakNits).ToString(CultureInfo.InvariantCulture) + "\n";
        Assert.Equal(unstated, Ctl("get", "hdr.peakNits").Output);
        Assert.Contains("live=none", Ctl("status").Output, StringComparison.Ordinal);

        // A stated one stays, and taking it back brings the unstated one back.
        Assert.Equal(0, Ctl("set", "hdr.peakNits", "1500").ExitCode);
        Assert.Equal("1500\n", Ctl("get", "hdr.peakNits").Output);
        Assert.Equal(0, Ctl("unset", "hdr.peakNits").ExitCode);
        Assert.Equal(unstated, Ctl("get", "hdr.peakNits").Output);

        var result = game.Result();
        Assert.True(result.ExitCode == 0, result.Output + result.Error);
        var lines = TestHostTests.LayerLines(result);
        Assert.Contains(lines, l => l.Contains($"display: the desktop shows 203 nits of the picture at {Number(3)} and the display's peak is {Number(1)} nits", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.Contains(
            follows ? $"display: hdr.peakNits is {Number(9)}, which matches it" : $"display: hdr.peakNits is 1000 and is not to follow the display (NV_HDR_VK_MATCH_DISPLAY): {Number(9)} would match it",
            StringComparison.Ordinal));
    }
}
