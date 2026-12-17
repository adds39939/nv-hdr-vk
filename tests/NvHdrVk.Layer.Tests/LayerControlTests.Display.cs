using NvHdrVk.Core.Settings;
using NvHdrVk.Overlay;
using NvHdrVk.Vulkan.Tests.Support;
using NvVkCommon.Core.Color;
using NvVkCommon.Overlay;

namespace NvHdrVk.Layer.Tests;

/// <summary>
/// What the desktop says of the display, as a keyboard's listener hands it to the layer: the peak follows it where
/// nothing states one, and the calibration page's peak pattern is stated to the display while it shows.
/// </summary>
public sealed unsafe partial class LayerControlTests
{
    [Fact]
    public void The_peak_follows_the_display_a_keyboard_hears_of_and_a_keyboard_that_has_heard_nothing_changes_nothing()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "the control socket is a Linux one");
        var swapchain = Create();
        var socket = LayerControl.SocketPath!;
        LayerControl.Attach(_keyboard);
        Present(swapchain, 0);
        Assert.False(LayerControl.Display.IsKnown);
        Assert.Equal(HdrSettings.Default.PeakNits, InForce.PeakNits);
        Assert.Contains("display=unknown", Ask(swapchain, socket, "status").Lines);

        // A television: 800 nits at the most, a picture's 203 shown at 500.
        FakeVulkan.HdrMetadata.Clear();
        _keyboard.Shown = new DisplayLuminance(800, 500);
        Present(swapchain, 1);
        Assert.Equal(new DisplayLuminance(800, 500), LayerControl.Display);
        Assert.Equal(400, InForce.PeakNits);
        Present(swapchain, 2);

        // No table here: the picture is SDR inside HDR, which goes up to the paper white whatever the peak.
        Assert.Empty(FakeVulkan.HdrMetadata);
        var status = Ask(swapchain, socket, "status").Lines;
        Assert.Contains("display=max 800 reference 500 picture_reference 203 peak_here 325 matching_peak_nits 400", status);
        Assert.Contains("live=none", status);

        // The window is made again and its new listener has heard nothing yet: what was known stays, and nothing
        // is published for it.
        var version = LayerRuntime.Settings.Current.Version;
        _keyboard.Shown = default;
        Present(swapchain, 0);
        Present(swapchain, 1);
        Assert.Equal(new DisplayLuminance(800, 500), LayerControl.Display);
        Assert.Equal(400, InForce.PeakNits);
        Assert.Equal(version, LayerRuntime.Settings.Current.Version);

        // Another display, or the same set otherwise.
        _keyboard.Shown = new DisplayLuminance(1600, 300);
        Present(swapchain, 2);
        Assert.Equal(1080, InForce.PeakNits);

        // A stated peak stays whatever the display says, and taking it back follows the display as it is by then.
        Assert.True(Ask(swapchain, socket, "set hdr.peakNits 1500").Succeeded);
        _keyboard.Shown = new DisplayLuminance(1000, 203);
        Present(swapchain, 0);
        Assert.Equal(1500, InForce.PeakNits);
        Assert.True(Ask(swapchain, socket, "unset hdr.peakNits").Succeeded);
        Assert.Equal(1000, InForce.PeakNits);
        Assert.Contains("display=max 1000 reference 203 picture_reference 203 peak_here 1000 matching_peak_nits 1000", Ask(swapchain, socket, "status").Lines);
        Assert.Empty(FakeVulkan.Errors);
    }

    /// <summary>
    /// The peak pattern's field is brighter than the picture otherwise goes: while it is drawn the display is told so,
    /// and told what the picture goes up to again when it is gone, which with no table here is the paper white.
    /// </summary>
    [Fact]
    public void While_the_peak_pattern_shows_the_display_is_told_the_patterns_brightness()
    {
        NeedMenu();
        var swapchain = Create();
        LayerControl.Attach(_keyboard);
        FakeVulkan.HdrMetadata.Clear();
        Assert.True(LayerMenu.Instance.Set(true).Succeeded);
        Present(swapchain, 0);
        Present(swapchain, 1);
        Assert.Empty(FakeVulkan.HdrMetadata);

        // The calibration page's first control, with nothing known of the display, is the pattern.
        var model = LayerMenu.Instance.Model!;
        var shown = Device.Swapchains.Values()[0];
        TurnTo(swapchain, "Calibrate");
        Assert.Equal(CalibrationPattern.None, LayerMenu.Instance.PatternOn(shown));
        Assert.Empty(FakeVulkan.HdrMetadata);

        // The frame that draws the pattern says so; the present after it tells the display.
        Tap(swapchain, Right);
        Present(swapchain, 2);
        Assert.Equal(CalibrationPattern.Peak, model.Pattern);
        Assert.Equal(CalibrationPattern.Peak, LayerMenu.Instance.PatternOn(shown));
        Assert.Equal([HdrMenu.PatternFieldNits], FakeVulkan.HdrMetadata);

        // The other pattern is no brighter than the picture is: the paper white again.
        var white = HdrSettings.Default.PaperWhiteNits;
        Tap(swapchain, Right);
        Present(swapchain, 2);
        Assert.Equal(CalibrationPattern.Brightness, LayerMenu.Instance.PatternOn(shown));
        Assert.Equal([HdrMenu.PatternFieldNits, white], FakeVulkan.HdrMetadata);
        Tap(swapchain, Left);
        Present(swapchain, 2);
        Assert.Equal([HdrMenu.PatternFieldNits, white, HdrMenu.PatternFieldNits], FakeVulkan.HdrMetadata);

        // Another page: the pattern is gone, and so is its brightness. Back on its page it is there again.
        Tap(swapchain, Tab);
        Present(swapchain, 2);
        Assert.Equal("Picture", model.Page.Name);
        Assert.Equal(CalibrationPattern.None, LayerMenu.Instance.PatternOn(shown));
        Assert.Equal([HdrMenu.PatternFieldNits, white, HdrMenu.PatternFieldNits, white], FakeVulkan.HdrMetadata);
        Tap(swapchain, Tab);
        Tap(swapchain, Tab);
        Tap(swapchain, Tab);
        Present(swapchain, 2);
        Assert.Equal([HdrMenu.PatternFieldNits, white, HdrMenu.PatternFieldNits, white, HdrMenu.PatternFieldNits], FakeVulkan.HdrMetadata);

        // The menu closed while the pattern shows: the picture is the game's again, and said to be.
        Assert.True(LayerMenu.Instance.Set(false).Succeeded);
        Assert.Equal(CalibrationPattern.None, LayerMenu.Instance.PatternOn(shown));
        Present(swapchain, 0);
        Assert.Equal([HdrMenu.PatternFieldNits, white, HdrMenu.PatternFieldNits, white, HdrMenu.PatternFieldNits, white], FakeVulkan.HdrMetadata);
        Assert.Empty(FakeVulkan.Errors);
    }
}
