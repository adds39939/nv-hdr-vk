using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using NvHdrVk.Core.Settings;

namespace NvHdrVk.Overlay.Tests;

public sealed class MenuModelTests
{
    [Fact]
    public void There_is_one_control_for_every_setting_at_its_number()
    {
        var settings = Enum.GetValues<MenuSetting>();
        Assert.Equal(settings.Length, MenuModel.Controls.Length);
        foreach (var setting in settings)
        {
            Assert.Equal(setting, MenuModel.Controls[(int)setting].Setting);
            Assert.Same(MenuModel.Controls[(int)setting], MenuModel.ControlOf(setting));
        }
    }

    [Fact]
    public void The_controls_have_the_limits_of_the_settings_they_change()
    {
        Assert.Equal((HdrLimits.MinPeakNits, HdrLimits.MaxPeakNits), Limits(MenuSetting.PeakNits));
        Assert.Equal((HdrLimits.MinMiddleGrey, HdrLimits.MaxMiddleGrey), Limits(MenuSetting.MiddleGrey));
        Assert.Equal((HdrLimits.MinContrast, HdrLimits.MaxContrast), Limits(MenuSetting.Contrast));
        Assert.Equal((HdrLimits.MinSaturation, HdrLimits.MaxSaturation), Limits(MenuSetting.Saturation));
        Assert.Equal((OverlaySettings.MinScale, OverlaySettings.MaxScale), Limits(MenuSetting.MenuScale));
        Assert.Equal((OverlaySettings.MinBrightnessNits, OverlaySettings.MaxBrightnessNits), Limits(MenuSetting.MenuBrightnessNits));
        Assert.Equal((OverlaySettings.MinOpacity, OverlaySettings.MaxOpacity), Limits(MenuSetting.MenuOpacity));
        Assert.Equal((OverlaySettings.MinPointerScale, OverlaySettings.MaxPointerScale), Limits(MenuSetting.MenuPointerScale));

        static (float, float) Limits(MenuSetting setting) => (MenuModel.ControlOf(setting).Minimum, MenuModel.ControlOf(setting).Maximum);
    }

    [Fact]
    public void A_choice_has_a_name_for_every_value_of_its_setting()
    {
        Assert.Equal(Enum.GetValues<CompareMode>().Length, MenuModel.ControlOf(MenuSetting.Compare).ChoiceCount);
        Assert.Equal(Enum.GetValues<OverlayPosition>().Length, MenuModel.ControlOf(MenuSetting.MenuPosition).ChoiceCount);
        foreach (var control in MenuModel.Controls)
        {
            Assert.Equal(control.Kind == MenuControlKind.Choice, control.ChoiceCount > 0);
            if (control.Kind != MenuControlKind.Slider)
            {
                Assert.Equal((0f, Math.Max(control.ChoiceCount - 1, 1), 1f), (control.Minimum, control.Maximum, control.Step));
            }
        }
    }

    [Fact]
    public void Every_text_is_utf8_with_a_zero_after_it()
    {
        foreach (var control in MenuModel.Controls)
        {
            Assert.Equal(control.Name, Encoding.UTF8.GetString(control.Label));
            AssertTerminated(control.Label);
            AssertTerminated(control.Unit);
            for (var i = 0; i < control.ChoiceCount; i++)
            {
                Assert.False(control.Choice(i).IsEmpty);
                AssertTerminated(control.Choice(i));
            }
        }

        static void AssertTerminated(ReadOnlySpan<byte> text)
        {
            // Not "fixed": that gives no address at all for a span of no bytes, and a unit may be just that.
            Assert.Equal(0, Unsafe.Add(ref MemoryMarshal.GetReference(text), text.Length));
            Assert.Equal(-1, text.IndexOf((byte)0));
        }
    }

    [Fact]
    public void Every_setting_reads_as_the_settings_have_it()
    {
        var hdr = new HdrSettings(false, 1500, 40, 20, -20, true, 250f, SdrTransfer.Gamma22, CompareMode.Split);
        var overlay = new OverlayOptions(1.5f, OverlayPosition.BottomRight, 300f, 0.5f, 1.45f);
        var model = new MenuModel { Hdr = hdr, Overlay = overlay, Pattern = CalibrationPattern.Brightness, Recording = MenuSetting.ToggleKey };
        Assert.Equal(
            [0f, 1500f, 40f, 20f, -20f, 1f, 1f, 1.5f, 3f, 0f, 300f, 0.5f, 1.45f, 0f, 1f, 2f],
            Enum.GetValues<MenuSetting>().Select(model.Get));
    }

    /// <summary>
    /// A key control is pressed to listen for a key and pressed again to stop: one key is listened for at a time, and
    /// listening changes no setting. What is heard is the host's to take and keep.
    /// </summary>
    [Fact]
    public void A_key_control_listens_for_a_key_and_only_one_listens_at_a_time()
    {
        var model = new MenuModel();
        foreach (var setting in new[] { MenuSetting.MenuKey, MenuSetting.ToggleKey })
        {
            var control = MenuModel.ControlOf(setting);
            Assert.Equal((MenuControlKind.Key, MenuPage.Menu), (control.Kind, control.Page));
            Assert.True(model.IsShown(control));
        }

        Assert.Null(model.Recording);
        Assert.True(model.Set(MenuSetting.MenuKey, 1));
        Assert.Equal(MenuSetting.MenuKey, model.Recording);
        Assert.Equal((1f, 0f), (model.Get(MenuSetting.MenuKey), model.Get(MenuSetting.ToggleKey)));
        Assert.False(model.Set(MenuSetting.MenuKey, 1));

        // The other key's control takes over, and stopping the one that is not listening changes nothing.
        Assert.True(model.Set(MenuSetting.ToggleKey, 1));
        Assert.Equal(MenuSetting.ToggleKey, model.Recording);
        Assert.False(model.Set(MenuSetting.MenuKey, 0));
        Assert.True(model.Set(MenuSetting.ToggleKey, 0));
        Assert.Null(model.Recording);

        Assert.Equal(HdrSettings.Default, model.Hdr);
        Assert.Equal(ResolvedSettings.Default.Overlay, model.Overlay);
        Assert.Same(model.MenuKeyName, model.KeyName(MenuSetting.MenuKey));
        Assert.Same(model.ToggleKeyName, model.KeyName(MenuSetting.ToggleKey));
    }

    /// <summary>The pattern is the model's own, kept nowhere: chosen like a setting, and drawn only on its page over an HDR picture.</summary>
    [Fact]
    public void The_pattern_is_chosen_like_a_setting_and_shows_only_on_its_page_over_an_hdr_picture()
    {
        var model = new MenuModel();
        var (hdr, overlay) = (model.Hdr, model.Overlay);
        Assert.Equal(CalibrationPattern.None, model.Pattern);
        Assert.True(model.Set(MenuSetting.Pattern, (int)CalibrationPattern.Peak));
        Assert.False(model.Set(MenuSetting.Pattern, (int)CalibrationPattern.Peak));
        Assert.Equal(CalibrationPattern.Peak, model.Pattern);
        Assert.Equal((hdr, overlay), (model.Hdr, model.Overlay));

        // Out of range: the nearest there is.
        Assert.True(model.Set(MenuSetting.Pattern, 17));
        Assert.Equal(CalibrationPattern.Brightness, model.Pattern);
        Assert.True(model.Set(MenuSetting.Pattern, -3));
        Assert.Equal(CalibrationPattern.None, model.Pattern);

        model.Pattern = CalibrationPattern.Peak;
        Assert.Equal(CalibrationPattern.None, model.Showing); // another page, and nothing converted
        model.Page = MenuPage.Calibrate;
        Assert.Equal(CalibrationPattern.None, model.Showing); // an SDR picture
        model.Status = new MenuStatus { Converting = true };
        Assert.Equal(CalibrationPattern.Peak, model.Showing);
        model.Page = MenuPage.Picture;
        Assert.Equal(CalibrationPattern.None, model.Showing);

        var control = MenuModel.ControlOf(MenuSetting.Pattern);
        Assert.Equal((MenuPage.Calibrate, MenuControlKind.Choice, 3), (control.Page, control.Kind, control.ChoiceCount));
        Assert.True(model.IsShown(control));
        Assert.Equal(HdrLimits.MaxPeakNits, MenuModel.PatternFieldNits);
        Assert.InRange(NvHdrVk.Core.Color.TransferFunctions.SrgbDecode(0.5) - MenuModel.MiddleGreyOfWhite, -1e-6, 1e-6);
    }

    [Fact]
    public void A_value_that_is_set_is_read_back_and_is_in_the_settings()
    {
        var model = new MenuModel();
        Assert.True(model.Set(MenuSetting.Enabled, 0));
        Assert.True(model.Set(MenuSetting.PeakNits, 1500));
        Assert.True(model.Set(MenuSetting.MiddleGrey, 40));
        Assert.True(model.Set(MenuSetting.Contrast, 20));
        Assert.True(model.Set(MenuSetting.Saturation, -20));
        Assert.True(model.Set(MenuSetting.Debanding, 1));
        Assert.True(model.Set(MenuSetting.Compare, (int)CompareMode.SideBySide));
        Assert.Equal(new HdrSettings(false, 1500, 40, 20, -20, true, 203f, SdrTransfer.Srgb, CompareMode.SideBySide), model.Hdr);
        Assert.True(model.Hdr.IsValid);

        Assert.True(model.Set(MenuSetting.MenuScale, 2f));
        Assert.True(model.Set(MenuSetting.MenuPosition, (int)OverlayPosition.Center));
        Assert.True(model.Set(MenuSetting.MenuBrightnessNits, 400f));
        Assert.True(model.Set(MenuSetting.MenuOpacity, 0.5f));
        Assert.True(model.Set(MenuSetting.MenuPointerScale, 1.45f));
        Assert.Equal(new OverlayOptions(2f, OverlayPosition.Center, 400f, 0.5f, 1.45f), model.Overlay);

        // Set again to what it is: nothing changed.
        Assert.False(model.Set(MenuSetting.PeakNits, 1500));
        Assert.False(model.Set(MenuSetting.MenuOpacity, 0.5f));
    }

    [Theory]
    [InlineData(MenuSetting.PeakNits, 5000f, 2000f)]
    [InlineData(MenuSetting.PeakNits, -1f, 400f)]
    [InlineData(MenuSetting.PeakNits, 1004f, 1000f)]
    [InlineData(MenuSetting.PeakNits, 1006f, 1010f)]
    [InlineData(MenuSetting.Contrast, 20.4f, 20f)]
    [InlineData(MenuSetting.Contrast, -20.6f, -21f)]
    [InlineData(MenuSetting.Saturation, -150f, -100f)]
    [InlineData(MenuSetting.MiddleGrey, 9f, 10f)]
    [InlineData(MenuSetting.Compare, 9f, 2f)]
    [InlineData(MenuSetting.Compare, 0.6f, 1f)]
    [InlineData(MenuSetting.Enabled, 0.2f, 0f)]
    [InlineData(MenuSetting.MenuScale, 0.1f, 0.5f)]
    [InlineData(MenuSetting.MenuScale, 1.33f, 1.35f)]
    [InlineData(MenuSetting.MenuOpacity, 2f, 1f)]
    [InlineData(MenuSetting.MenuPointerScale, 1.44f, 1.45f)]
    [InlineData(MenuSetting.MenuPointerScale, 9f, 4f)]
    [InlineData(MenuSetting.MenuPointerScale, 0f, 0.25f)]
    public void A_value_is_held_to_its_controls_limits_and_steps(MenuSetting setting, float asked, float expected)
    {
        var model = new MenuModel();
        model.Set(setting, asked);
        Assert.Equal(expected, model.Get(setting), 4);
        Assert.True(model.Hdr.IsValid);
    }

    [Fact]
    public void What_is_not_a_number_or_not_a_setting_changes_nothing()
    {
        var model = new MenuModel();
        var (hdr, overlay) = (model.Hdr, model.Overlay);
        foreach (var setting in Enum.GetValues<MenuSetting>())
        {
            Assert.False(model.Set(setting, float.NaN));
            Assert.False(model.Set(setting, float.PositiveInfinity));
        }

        Assert.False(model.Set((MenuSetting)99, 1f));
        Assert.False(model.Set((MenuSetting)(-1), 1f));
        Assert.Equal(0f, model.Get((MenuSetting)99));
        Assert.Equal((hdr, overlay), (model.Hdr, model.Overlay));
    }

    /// <summary>There is one converter, TrueHDR, so the picture page is its settings, there to set whether it is switched on or not.</summary>
    [Fact]
    public void The_picture_page_is_TrueHDRs_settings_whether_it_is_on_or_off()
    {
        MenuSetting[] expected = [MenuSetting.Enabled, MenuSetting.PeakNits, MenuSetting.MiddleGrey, MenuSetting.Contrast, MenuSetting.Saturation, MenuSetting.Debanding, MenuSetting.Compare];
        Assert.Equal(expected, Shown(true));
        Assert.Equal(expected, Shown(false));

        static MenuSetting[] Shown(bool enabled)
        {
            var model = new MenuModel();
            model.Set(MenuSetting.Enabled, enabled ? 1 : 0);
            return MenuModel.Controls.ToArray().Where(c => c.Page == MenuPage.Picture && model.IsShown(c)).Select(c => c.Setting).ToArray();
        }
    }

    [Fact]
    public void The_menus_brightness_follows_the_paper_white_until_it_is_given_one_of_its_own()
    {
        var model = new MenuModel();
        model.Hdr = model.Hdr with { PaperWhiteNits = 250 };
        Assert.Equal((0f, 1f, 250f), (model.Overlay.BrightnessNits, model.Get(MenuSetting.MenuBrightnessAsPaperWhite), model.WhiteNits));
        Assert.False(model.IsShown(MenuModel.ControlOf(MenuSetting.MenuBrightnessNits)));

        // Let go of it: the menu stays as bright as it was, and has a slider.
        Assert.True(model.Set(MenuSetting.MenuBrightnessAsPaperWhite, 0));
        Assert.Equal((250f, 0f, 250f), (model.Overlay.BrightnessNits, model.Get(MenuSetting.MenuBrightnessAsPaperWhite), model.WhiteNits));
        Assert.True(model.IsShown(MenuModel.ControlOf(MenuSetting.MenuBrightnessNits)));
        model.Hdr = model.Hdr with { PaperWhiteNits = 100 };
        Assert.Equal(250f, model.WhiteNits);
        model.Set(MenuSetting.MenuBrightnessNits, 400);
        Assert.Equal(400f, model.WhiteNits);

        Assert.True(model.Set(MenuSetting.MenuBrightnessAsPaperWhite, 1));
        Assert.Equal((0f, 100f), (model.Overlay.BrightnessNits, model.WhiteNits));
    }

    [Fact]
    public void A_line_holds_what_fits_of_its_text_and_never_half_a_character()
    {
        var line = new MenuLine();
        Assert.True(line.IsEmpty);
        line.Set("Saved for Game.exe");
        Assert.Equal("Saved for Game.exe", Encoding.UTF8.GetString(line.Text));

        // Two bytes a letter: 255 bytes hold 127 of them.
        line.Set(new string('é', 200));
        Assert.Equal(254, line.Text.Length);
        Assert.Equal(new string('é', 127), Encoding.UTF8.GetString(line.Text));

        line.Clear();
        Assert.True(line.IsEmpty);
    }

    [Fact]
    public void Changing_values_and_lines_allocates_nothing()
    {
        var model = new MenuModel();
        var name = "Game.exe";
        long Run()
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 1000; i++)
            {
                foreach (var control in MenuModel.Controls)
                {
                    model.Set(control.Setting, control.Minimum + (i % 7 * control.Step));
                    _ = model.Get(control.Setting);
                    _ = model.IsShown(control);
                }

                model.Game.Set(name);
                model.Requests |= MenuRequests.Reset;
            }

            return GC.GetAllocatedBytesForCurrentThread() - before;
        }

        Run();
        Assert.Equal(0, Run());
    }
}
