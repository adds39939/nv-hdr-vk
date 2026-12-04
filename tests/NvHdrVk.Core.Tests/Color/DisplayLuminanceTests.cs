using NvHdrVk.Core.Color;
using NvHdrVk.Core.Settings;
using Xunit;

namespace NvHdrVk.Core.Tests.Color;

/// <summary>What a desktop says of a display, and what that makes of a picture's nits.</summary>
public class DisplayLuminanceTests
{
    [Fact]
    public void Nothing_said_is_nothing_known()
    {
        var nothing = default(DisplayLuminance);
        Assert.False(nothing.IsKnown);
        Assert.Equal(1f, nothing.Scale);
        Assert.Equal(0f, nothing.PeakInPictureNits);
        Assert.Null(nothing.PeakSetting);

        Assert.False(new DisplayLuminance(800, 0).IsKnown);
        Assert.False(new DisplayLuminance(0, 500).IsKnown);
        Assert.False(new DisplayLuminance(-1, 500).IsKnown);
        Assert.False(new DisplayLuminance(float.NaN, 500).IsKnown);
        Assert.False(new DisplayLuminance(800, float.PositiveInfinity).IsKnown);
        Assert.Null(new DisplayLuminance(float.PositiveInfinity, 500).PeakSetting);
    }

    /// <summary>
    /// 203 nits of the picture are shown at the display's reference, and the rest in proportion: the display's peak
    /// is reached at its most times 203 over its reference, and the setting is that to the nearest ten, in range.
    /// </summary>
    [Theory]
    [InlineData(800, 500, 324.8, 400)]      // a television: below the least the peak can be
    [InlineData(1000, 440, 461.4, 460)]     // and monitor
    [InlineData(1000, 203, 1000, 1000)]     // a desktop that shows the picture's nits as they are
    [InlineData(600, 203, 600, 600)]
    [InlineData(1015, 203, 1015, 1020)]
    [InlineData(1600, 300, 1082.7, 1080)]
    [InlineData(4000, 100, 8120, 2000)]     // above the most
    [InlineData(250, 250, 203, 400)]        // an SDR-like display: its peak is its reference
    public void The_displays_peak_in_the_pictures_nits(float max, float reference, float peak, int setting)
    {
        var display = new DisplayLuminance(max, reference);
        Assert.True(display.IsKnown);
        Assert.Equal(reference / 203f, display.Scale, 4);
        Assert.Equal(peak, display.PeakInPictureNits, 1);
        Assert.Equal(setting, display.PeakSetting);
        Assert.InRange(display.PeakSetting!.Value, HdrLimits.MinPeakNits, HdrLimits.MaxPeakNits);
        Assert.Equal(0, display.PeakSetting.Value % 10);
    }

    /// <summary>
    /// KWin's numbers for a Proton game (kwinrc's Windows_HDR, which KDE's HDR calibration sets to the display's): its
    /// reference white is shown at the display's reference, so with the two equal the picture's nits are the display's.
    /// </summary>
    [Theory]
    [InlineData(800, 500, 500, 800, 800)]
    [InlineData(1000, 440, 500, 1136.4, 1140)]
    [InlineData(800, 500, 203, 324.8, 400)]
    [InlineData(800, 500, 0, 324.8, 400)]          // 0 is the standard's 203
    public void A_picture_reference_other_than_bt2408s_moves_the_displays_peak(float max, float reference, float pictureReference, float peak, int setting)
    {
        var display = new DisplayLuminance(max, reference, pictureReference);
        Assert.Equal(pictureReference > 0 ? pictureReference : 203f, display.PictureReference);
        Assert.Equal(reference / display.PictureReference, display.Scale, 4);
        Assert.Equal(peak, display.PeakInPictureNits, 1);
        Assert.Equal(setting, display.PeakSetting);
        Assert.Equal(203f, default(DisplayLuminance).PictureReference);
        Assert.Equal(203f, new DisplayLuminance(800, 500).PictureReferenceNits);
    }

    /// <summary>
    /// Where the desktop takes the picture's peak to be more than the display shows, as it scales the picture, it fits
    /// that peak to the display's: the peak that matches the display is then that peak, not the display's own.
    /// </summary>
    [Theory]
    [InlineData(1000, 440, 203, 1000, true, 1000)]   // kwinrc unset, a desktop brighter than 203: KWin's 1000 is beyond
    [InlineData(800, 500, 203, 1000, true, 1000)]
    [InlineData(800, 500, 500, 800, false, 800)]     // calibrated: nothing to fit
    [InlineData(1000, 440, 500, 800, false, 1140)]   // the same numbers on a display with room above them
    [InlineData(800, 500, 500, 2400, true, 2000)]    // as near as the setting goes
    [InlineData(800, 500, 203, 0, false, 400)]       // a picture whose own metadata is heeded
    public void A_picture_peak_the_desktop_fits_to_the_display_is_the_matching_peak(float max, float reference, float pictureReference, float pictureMax, bool compressed, int setting)
    {
        var display = new DisplayLuminance(max, reference, pictureReference, pictureMax);
        Assert.Equal(compressed, display.Compressed);
        Assert.Equal(setting, display.PeakSetting);
        Assert.False(new DisplayLuminance(0, 0, 500, 2400).Compressed);
    }
}
