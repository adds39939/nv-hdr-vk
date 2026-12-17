using NvHdrVk.Core.Settings;
using NvVkCommon.Core.Color;
using NvVkCommon.Core.Settings;
using NvVkCommon.Overlay;

namespace NvHdrVk.Overlay.Tests;

/// <summary>What nv-hdr-vk's menu holds. How controls and pages work in any menu is nv-vk-common's to test.</summary>
public sealed class HdrMenuTests
{
    [Fact]
    public void The_pages_are_the_picture_the_status_the_menu_and_the_calibration()
    {
        var menu = new HdrMenu();
        Assert.Equal([menu.Picture, menu.Details, menu.MenuSettings, menu.Calibrate], menu.Pages.ToArray());
        Assert.Equal(["Picture", "Status", "Menu", "Calibrate"], menu.Pages.ToArray().Select(p => p.Name));
        Assert.Same(menu.Picture, menu.Page);
        Assert.True("nv-hdr-vk"u8.SequenceEqual(menu.Title));
        Assert.Equal([true, false, true, true], menu.Pages.ToArray().Select(p => p.HasControls));
    }

    [Fact]
    public void The_controls_have_the_limits_of_the_settings_they_change()
    {
        var menu = new HdrMenu();
        Assert.Equal((HdrLimits.MinPeakNits, HdrLimits.MaxPeakNits), Limits(menu.PeakNits));
        Assert.Equal((HdrLimits.MinMiddleGrey, HdrLimits.MaxMiddleGrey), Limits(menu.MiddleGrey));
        Assert.Equal((HdrLimits.MinContrast, HdrLimits.MaxContrast), Limits(menu.Contrast));
        Assert.Equal((HdrLimits.MinSaturation, HdrLimits.MaxSaturation), Limits(menu.Saturation));
        Assert.Equal(Enum.GetValues<CompareMode>().Length, menu.Compare.ChoiceCount);
        Assert.Equal(Enum.GetValues<CalibrationPattern>().Length, menu.PatternChoice.ChoiceCount);

        static (float, float) Limits(MenuControl control) => (control.Minimum, control.Maximum);
    }

    [Fact]
    public void Every_control_reads_as_the_settings_have_it()
    {
        var menu = new HdrMenu
        {
            Hdr = new HdrSettings(false, 1500, 40, 20, -20, true, 250f, SdrTransfer.Gamma22, CompareMode.Split),
            Overlay = new OverlayOptions(1.5f, OverlayPosition.BottomRight, 300f, 0.5f, 1.45f),
            Pattern = CalibrationPattern.Brightness,
            Recording = Hotkey.Toggle,
        };
        Assert.Equal([0f, 1500f, 40f, 20f, -20f, 1f, 1f], Values(menu.Picture));
        Assert.Equal([1.5f, 3f, 0f, 300f, 0.5f, 1.45f, 0f, 1f], Values(menu.MenuSettings));
        Assert.Equal([2f, 1500f, 40f], Values(menu.Calibrate));

        static float[] Values(MenuPage page) => [.. page.Controls.ToArray().Select(c => c.Value)];
    }

    /// <summary>The pattern is the menu's own, kept nowhere: chosen like a setting, and drawn only on its page over an HDR picture.</summary>
    [Fact]
    public void The_pattern_is_chosen_like_a_setting_and_shows_only_on_its_page_over_an_hdr_picture()
    {
        var menu = new HdrMenu();
        var (hdr, overlay) = (menu.Hdr, menu.Overlay);
        Assert.Equal(CalibrationPattern.None, menu.Pattern);
        Assert.True(menu.PatternChoice.Set((int)CalibrationPattern.Peak));
        Assert.False(menu.PatternChoice.Set((int)CalibrationPattern.Peak));
        Assert.Equal(CalibrationPattern.Peak, menu.Pattern);
        Assert.Equal((hdr, overlay), (menu.Hdr, menu.Overlay));

        // Out of range: the nearest there is.
        Assert.True(menu.PatternChoice.Set(17));
        Assert.Equal(CalibrationPattern.Brightness, menu.Pattern);
        Assert.True(menu.PatternChoice.Set(-3));
        Assert.Equal(CalibrationPattern.None, menu.Pattern);

        menu.Pattern = CalibrationPattern.Peak;
        Assert.Equal(CalibrationPattern.None, menu.Showing); // another page, and nothing converted
        menu.Page = menu.Calibrate;
        Assert.Equal(CalibrationPattern.None, menu.Showing); // an SDR picture
        menu.Status = new MenuStatus { Converting = true };
        Assert.Equal(CalibrationPattern.Peak, menu.Showing);
        menu.Page = menu.Picture;
        Assert.Equal(CalibrationPattern.None, menu.Showing);

        Assert.Equal(HdrLimits.MaxPeakNits, HdrMenu.PatternFieldNits);
        Assert.InRange(TransferFunctions.SrgbDecode(0.5) - HdrMenu.MiddleGreyOfWhite, -1e-6, 1e-6);
    }

    [Fact]
    public void A_value_that_is_set_is_read_back_and_is_in_the_settings()
    {
        var menu = new HdrMenu();
        Assert.True(menu.Enabled.Set(0));
        Assert.True(menu.PeakNits.Set(1500));
        Assert.True(menu.MiddleGrey.Set(40));
        Assert.True(menu.Contrast.Set(20));
        Assert.True(menu.Saturation.Set(-20));
        Assert.True(menu.Debanding.Set(1));
        Assert.True(menu.Compare.Set((int)CompareMode.SideBySide));
        Assert.Equal(new HdrSettings(false, 1500, 40, 20, -20, true, 203f, SdrTransfer.Srgb, CompareMode.SideBySide), menu.Hdr);
        Assert.True(menu.Hdr.IsValid);

        // Set again to what it is: nothing changed.
        Assert.False(menu.PeakNits.Set(1500));
        Assert.Equal(ResolvedSettings.Default.Overlay, menu.Overlay);
    }

    [Theory]
    [InlineData("Peak brightness", 5000f, 2000f)]
    [InlineData("Peak brightness", -1f, 400f)]
    [InlineData("Peak brightness", 1004f, 1000f)]
    [InlineData("Peak brightness", 1006f, 1010f)]
    [InlineData("Contrast", 20.4f, 20f)]
    [InlineData("Contrast", -20.6f, -21f)]
    [InlineData("Saturation", -150f, -100f)]
    [InlineData("Middle grey", 9f, 10f)]
    [InlineData("Compare", 9f, 2f)]
    [InlineData("Compare", 0.6f, 1f)]
    [InlineData("Enable", 0.2f, 0f)]
    public void A_value_is_held_to_its_controls_limits_and_steps(string control, float asked, float expected)
    {
        var menu = new HdrMenu();
        var changed = menu.Picture.Controls.ToArray().Single(c => c.Name == control);
        changed.Set(asked);
        Assert.Equal(expected, changed.Value, 4);
        Assert.True(menu.Hdr.IsValid);
    }

    /// <summary>There is one converter, TrueHDR, so the picture page is its settings, there to set whether it is switched on or not.</summary>
    [Fact]
    public void The_picture_page_is_TrueHDRs_settings_whether_it_is_on_or_off()
    {
        var menu = new HdrMenu();
        MenuControl[] expected = [menu.Enabled, menu.PeakNits, menu.MiddleGrey, menu.Contrast, menu.Saturation, menu.Debanding, menu.Compare];
        foreach (var enabled in new[] { 1, 0 })
        {
            menu.Enabled.Set(enabled);
            Assert.Equal(expected, menu.Picture.Controls.ToArray().Where(c => c.IsShown));
        }
    }

    [Fact]
    public void The_menus_brightness_follows_the_paper_white_until_it_is_given_one_of_its_own()
    {
        var menu = new HdrMenu();
        var own = menu.MenuSettings;
        Assert.Equal("As bright as paper white", own.StandardWhite.Name);
        menu.Hdr = menu.Hdr with { PaperWhiteNits = 250 };
        Assert.Equal((0f, 1f, 250f), (menu.Overlay.BrightnessNits, own.StandardWhite.Value, menu.WhiteNits));
        Assert.False(own.Brightness.IsShown);

        // Let go of it: the menu stays as bright as it was, and has a slider.
        Assert.True(own.StandardWhite.Set(0));
        Assert.Equal((250f, 0f, 250f), (menu.Overlay.BrightnessNits, own.StandardWhite.Value, menu.WhiteNits));
        Assert.True(own.Brightness.IsShown);
        menu.Hdr = menu.Hdr with { PaperWhiteNits = 100 };
        Assert.Equal(250f, menu.WhiteNits);
        own.Brightness.Set(400);
        Assert.Equal(400f, menu.WhiteNits);

        Assert.True(own.StandardWhite.Set(1));
        Assert.Equal((0f, 100f), (menu.Overlay.BrightnessNits, menu.WhiteNits));
    }
}
