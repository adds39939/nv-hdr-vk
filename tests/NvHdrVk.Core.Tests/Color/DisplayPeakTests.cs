using NvHdrVk.Core.Color;
using NvHdrVk.Core.Settings;
using NvVkCommon.Core.Color;
using Xunit;

namespace NvHdrVk.Core.Tests.Color;

/// <summary>The peak setting that what a desktop says of a display asks for.</summary>
public class DisplayPeakTests
{
    [Fact]
    public void Nothing_said_asks_for_nothing()
    {
        Assert.Null(default(DisplayLuminance).PeakSetting);
        Assert.Null(new DisplayLuminance(float.PositiveInfinity, 500).PeakSetting);
    }

    /// <summary>The display's peak in the picture's nits, to the nearest ten and in the setting's range.</summary>
    [Theory]
    [InlineData(800, 500, 400)]      // a television: below the least the peak can be
    [InlineData(1000, 440, 460)]     // and monitor
    [InlineData(1000, 203, 1000)]    // a desktop that shows the picture's nits as they are
    [InlineData(600, 203, 600)]
    [InlineData(1015, 203, 1020)]
    [InlineData(1600, 300, 1080)]
    [InlineData(4000, 100, 2000)]    // above the most
    [InlineData(250, 250, 400)]      // an SDR-like display: its peak is its reference
    public void The_setting_is_the_displays_peak_in_the_pictures_nits(float max, float reference, int setting)
    {
        var peak = new DisplayLuminance(max, reference).PeakSetting;
        Assert.Equal(setting, peak);
        Assert.InRange(setting, HdrLimits.MinPeakNits, HdrLimits.MaxPeakNits);
        Assert.Equal(0, setting % 10);
    }

    /// <summary>
    /// KWin's numbers for a Proton game (kwinrc's Windows_HDR, which KDE's HDR calibration sets to the display's): its
    /// reference white is shown at the display's reference, so with the two equal the picture's nits are the display's.
    /// </summary>
    [Theory]
    [InlineData(800, 500, 500, 800)]
    [InlineData(1000, 440, 500, 1140)]
    [InlineData(800, 500, 203, 400)]
    [InlineData(800, 500, 0, 400)]          // 0 is the standard's 203
    public void A_picture_reference_other_than_bt2408s_moves_the_setting(float max, float reference, float pictureReference, int setting) =>
        Assert.Equal(setting, new DisplayLuminance(max, reference, pictureReference).PeakSetting);

    /// <summary>
    /// Where the desktop takes the picture's peak to be more than the display shows, as it scales the picture, it fits
    /// that peak to the display's: the peak that matches the display is then that peak, not the display's own.
    /// </summary>
    [Theory]
    [InlineData(1000, 440, 203, 1000, 1000)]   // kwinrc unset, a desktop brighter than 203: KWin's 1000 is beyond
    [InlineData(800, 500, 203, 1000, 1000)]
    [InlineData(800, 500, 500, 800, 800)]      // calibrated: nothing to fit
    [InlineData(1000, 440, 500, 800, 1140)]    // the same numbers on a display with room above them
    [InlineData(800, 500, 500, 2400, 2000)]    // as near as the setting goes
    [InlineData(800, 500, 203, 0, 400)]        // a picture whose own metadata is heeded
    public void A_picture_peak_the_desktop_fits_to_the_display_is_the_matching_peak(float max, float reference, float pictureReference, float pictureMax, int setting) =>
        Assert.Equal(setting, new DisplayLuminance(max, reference, pictureReference, pictureMax).PeakSetting);
}
