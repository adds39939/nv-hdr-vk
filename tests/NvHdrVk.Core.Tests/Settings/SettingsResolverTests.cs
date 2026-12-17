using NvHdrVk.Core.Settings;
using NvVkCommon.Core.Settings;

namespace NvHdrVk.Core.Tests.Settings;

public class SettingsResolverTests
{
    private static EnvironmentOverrides Env(params (string Name, string Value)[] variables) =>
        EnvironmentOverrides.Parse(name => variables.FirstOrDefault(v => v.Name == name).Value);

    /// <summary>The display's peak is the weakest thing that says a peak: above the built-in default, below everything else.</summary>
    [Fact]
    public void The_displays_peak_stands_in_for_the_default_and_is_overruled_by_anything_stated()
    {
        var file = new SettingsFile();
        Assert.Equal(HdrSettings.Default, SettingsResolver.ResolveHdr(file, GameIdentity.None, EnvironmentOverrides.None, null, null));
        Assert.Equal(HdrSettings.Default with { PeakNits = 460 }, SettingsResolver.ResolveHdr(file, GameIdentity.None, EnvironmentOverrides.None, null, null, new DesktopMatch(460, null, null)));
        Assert.Equal(460, SettingsResolver.Resolve(file, GameIdentity.None, EnvironmentOverrides.None, null, null, new DesktopMatch(460, null, null)).Hdr.PeakNits);

        // Out of range is clamped as any peak is, with its sentence.
        var notes = new List<string>();
        Assert.Equal(HdrLimits.MaxPeakNits, SettingsResolver.ResolveHdr(file, GameIdentity.None, EnvironmentOverrides.None, null, notes, new DesktopMatch(9000, null, null)).PeakNits);
        Assert.Single(notes);

        file.Hdr.PeakNits = 1200;
        Assert.Equal(1200, SettingsResolver.ResolveHdr(file, GameIdentity.None, EnvironmentOverrides.None, null, null, new DesktopMatch(460, null, null)).PeakNits);
        file.Hdr.PeakNits = null;
        Assert.Equal(900, SettingsResolver.ResolveHdr(file, GameIdentity.None, EnvironmentOverrides.None, new HdrOverrides { PeakNits = 900 }, null, new DesktopMatch(460, null, null)).PeakNits);
    }

    /// <summary>
    /// What the desktop makes of middle grey and paper white (a Proton game on a desktop whose SDR white is brighter)
    /// stands in for their defaults as the display's peak does for the peak's, and is overruled by anything stated.
    /// </summary>
    [Fact]
    public void The_desktops_middle_grey_and_paper_white_stand_in_for_the_defaults()
    {
        var file = new SettingsFile();
        var desktop = new DesktopMatch(800, 100, 500f);
        Assert.Equal(HdrSettings.Default with { PeakNits = 800, MiddleGrey = 100, PaperWhiteNits = 500f }, SettingsResolver.ResolveHdr(file, GameIdentity.None, EnvironmentOverrides.None, null, null, desktop));
        Assert.Equal(HdrSettings.Default with { MiddleGrey = 100 }, SettingsResolver.ResolveHdr(file, GameIdentity.None, EnvironmentOverrides.None, null, null, new DesktopMatch(null, 100, null)));

        file.Hdr.MiddleGrey = 60;
        file.Games["Game.exe"] = new HdrOverrides { PaperWhiteNits = 250f };
        var game = new GameIdentity("Game.exe", null);
        var resolved = SettingsResolver.ResolveHdr(file, game, Env(("NV_HDR_VK_PEAK_NITS", "1200")), null, null, desktop);
        Assert.Equal((1200, 60, 250f), (resolved.PeakNits, resolved.MiddleGrey, resolved.PaperWhiteNits));
    }

    [Fact]
    public void Nothing_stated_gives_the_defaults()
    {
        var resolved = SettingsResolver.Resolve(new SettingsFile(), GameIdentity.None, EnvironmentOverrides.None, null, null);
        Assert.Equal(HdrSettings.Default, resolved.Hdr);
        Assert.Equal(new KeyChord(KeyModifiers.Shift, 64), resolved.MenuKey); // KEY_F6
        Assert.Equal(new KeyChord(KeyModifiers.Shift, 65), resolved.ToggleKey); // KEY_F7
        Assert.Equal(new OverlayOptions(1f, OverlayPosition.TopLeft, 0f, 0.9f), resolved.Overlay);
        Assert.Null(resolved.SdkPath);
        Assert.Equal(resolved, ResolvedSettings.Default);
    }

    /// <summary>Each source is laid over the ones before it, value by value: file, profile by name, profile by app id, environment, live.</summary>
    [Fact]
    public void Sources_are_laid_over_each_other_weakest_first()
    {
        var file = new SettingsFile
        {
            Hdr = new HdrOverrides { PeakNits = 600, Contrast = 10, Saturation = 10, MiddleGrey = 40, SdrTransfer = SdrTransfer.Gamma22, Debanding = true },
        };
        file.Games["Game.exe"] = new HdrOverrides { PeakNits = 700, Contrast = 20, Saturation = 20, MiddleGrey = 45 };
        file.Games["steam:42"] = new HdrOverrides { PeakNits = 800, Contrast = 30, Saturation = 30 };
        var env = Env(("NV_HDR_VK_PEAK_NITS", "900"), ("NV_HDR_VK_CONTRAST", "40"));
        var live = new HdrOverrides { PeakNits = 1000 };
        var game = new GameIdentity("Game.exe", "42");

        var all = SettingsResolver.ResolveHdr(file, game, env, live, null);
        Assert.Equal(1000, all.PeakNits); // live
        Assert.Equal(40, all.Contrast); // environment
        Assert.Equal(30, all.Saturation); // profile by app id
        Assert.Equal(45, all.MiddleGrey); // profile by name
        Assert.Equal(SdrTransfer.Gamma22, all.SdrTransfer); // file
        Assert.True(all.Debanding); // file
        Assert.Equal(HdrSettings.Default.PaperWhiteNits, all.PaperWhiteNits); // default

        Assert.Equal(900, SettingsResolver.ResolveHdr(file, game, env, null, null).PeakNits);
        Assert.Equal(800, SettingsResolver.ResolveHdr(file, game, EnvironmentOverrides.None, null, null).PeakNits);
        Assert.Equal(700, SettingsResolver.ResolveHdr(file, new GameIdentity("Game.exe", null), EnvironmentOverrides.None, null, null).PeakNits);
        Assert.Equal(800, SettingsResolver.ResolveHdr(file, new GameIdentity("Other.exe", "42"), EnvironmentOverrides.None, null, null).PeakNits);
        Assert.Equal(600, SettingsResolver.ResolveHdr(file, new GameIdentity("Other.exe", "7"), EnvironmentOverrides.None, null, null).PeakNits);
        Assert.Equal(600, SettingsResolver.ResolveHdr(file, GameIdentity.None, EnvironmentOverrides.None, null, null).PeakNits);
    }

    [Fact]
    public void Profile_names_are_matched_exactly()
    {
        var file = new SettingsFile();
        file.Games["Game.exe"] = new HdrOverrides { PeakNits = 700 };
        Assert.Equal(1000, SettingsResolver.ResolveHdr(file, new GameIdentity("game.exe", null), EnvironmentOverrides.None, null, null).PeakNits);
        Assert.Equal(1000, SettingsResolver.ResolveHdr(file, new GameIdentity("Game", null), EnvironmentOverrides.None, null, null).PeakNits);
    }

    [Fact]
    public void The_result_is_always_usable_whatever_the_file_says()
    {
        var notes = new List<string>();
        var file = new SettingsFile
        {
            Hdr = new HdrOverrides { PeakNits = 99999, PaperWhiteNits = float.NaN, Compare = (CompareMode)77 },
            Hotkeys = new HotkeySettings { Menu = "Shift+Banana", Toggle = "F2+F3" },
            Overlay = new OverlaySettings { Scale = 50f, Opacity = float.NaN, BrightnessNits = -3f, Position = (OverlayPosition)99 },
            Sdk = new SdkSettings { Path = "   " },
        };

        var resolved = SettingsResolver.Resolve(file, GameIdentity.None, EnvironmentOverrides.None, null, notes);
        Assert.True(resolved.Hdr.IsValid);
        Assert.Equal(2000, resolved.Hdr.PeakNits);
        Assert.Equal(203f, resolved.Hdr.PaperWhiteNits);
        Assert.Equal(CompareMode.Off, resolved.Hdr.Compare);
        Assert.Equal(ResolvedSettings.Default.MenuKey, resolved.MenuKey);
        Assert.Equal(ResolvedSettings.Default.ToggleKey, resolved.ToggleKey);
        Assert.Equal(new OverlayOptions(3f, OverlayPosition.TopLeft, 0f, 0.9f), resolved.Overlay);
        Assert.Null(resolved.SdkPath);
        Assert.Equal(9, notes.Count);
        Assert.Contains("hotkeys.menu 'Shift+Banana' is not a key; using 'Shift+F6'", notes);
    }

    [Fact]
    public void An_empty_hotkey_is_unbound_and_null_is_the_default()
    {
        var file = new SettingsFile { Hotkeys = new HotkeySettings { Menu = "", Toggle = null } };
        var notes = new List<string>();
        var resolved = SettingsResolver.Resolve(file, GameIdentity.None, EnvironmentOverrides.None, null, notes);
        Assert.False(resolved.MenuKey.IsBound);
        Assert.Equal("Shift+F7", resolved.ToggleKey.ToString());

        file.Hotkeys.Toggle = "ctrl+b";
        Assert.Equal("Ctrl+B", SettingsResolver.Resolve(file, GameIdentity.None, EnvironmentOverrides.None, null, notes).ToggleKey.ToString());
        Assert.Empty(notes);
    }

    [Fact]
    public void Overlay_brightness_is_zero_or_a_luminance_in_range()
    {
        static float Brightness(float value) => SettingsResolver
            .Resolve(new SettingsFile { Overlay = new OverlaySettings { BrightnessNits = value } }, GameIdentity.None, EnvironmentOverrides.None, null, null)
            .Overlay.BrightnessNits;

        Assert.Equal(0f, Brightness(0f));
        Assert.Equal(300f, Brightness(300f));
        Assert.Equal(80f, Brightness(10f));
        Assert.Equal(500f, Brightness(4000f));
    }

    [Fact]
    public void The_environment_names_the_sdk_before_the_file_does()
    {
        var file = new SettingsFile { Sdk = new SdkSettings { Path = "/from/file" } };
        Assert.Equal("/from/file", SettingsResolver.Resolve(file, GameIdentity.None, EnvironmentOverrides.None, null, null).SdkPath);
        Assert.Equal("/from/env", SettingsResolver.Resolve(file, GameIdentity.None, Env(("NV_HDR_VK_SDK", "/from/env")), null, null).SdkPath);
    }

    [Fact]
    public void A_live_change_is_clamped_like_everything_else()
    {
        var changed = ResolvedSettings.Default.WithHdr(HdrSettings.Default with { PeakNits = 5000, Contrast = 50 });
        Assert.Equal(2000, changed.Hdr.PeakNits);
        Assert.Equal(50, changed.Hdr.Contrast);
        Assert.Equal(ResolvedSettings.Default.MenuKey, changed.MenuKey);
        Assert.NotSame(ResolvedSettings.Default, changed);
    }
}
