using System.Text.Json;
using NvHdrVk.Core.Settings;
using NvVkCommon.Core.Settings;

namespace NvHdrVk.Core.Tests.Settings;

public class SettingsKeysTests
{
    /// <summary>
    /// The table that names settings in text must cover exactly what the file can hold: a setting added to the file but
    /// not to the table could not be set from the command line or the environment, and the reverse would be a name
    /// that sets nothing.
    /// </summary>
    [Fact]
    public void The_table_names_exactly_what_the_file_holds()
    {
        var full = new SettingsFile
        {
            Hdr = HdrOverrides.From(HdrSettings.Default),
            Hotkeys = new HotkeySettings { Menu = "F1", Toggle = "F2" },
            Overlay = new OverlaySettings { Scale = 1, Position = OverlayPosition.Center, BrightnessNits = 100, Opacity = 1, PointerScale = 1.5f },
            Sdk = new SdkSettings { Path = "/x" },
        };
        using var document = JsonDocument.Parse(SettingsSerializer.Serialize(full));
        var inFile = new List<string>();
        foreach (var section in document.RootElement.EnumerateObject().Where(s => s.Name != "games"))
        {
            inFile.AddRange(section.Value.EnumerateObject().Select(p => $"{section.Name}.{p.Name}"));
        }

        Assert.Equal(inFile, SettingsKeys.Names);
        Assert.Equal(SettingsSerializer.PropertyNames(typeof(HdrOverrides)), SettingsKeys.Hdr.Select(k => k.Name));
        Assert.Equal(17, SettingsKeys.Names.Count);
    }

    [Fact]
    public void Environment_names_follow_the_setting_names_and_are_unique()
    {
        foreach (var key in SettingsKeys.Hdr)
        {
            // peakNits -> NV_HDR_VK_PEAK_NITS
            var expected = "NV_HDR_VK_" + string.Concat(key.Name.Select(c => char.IsUpper(c) ? "_" + c : char.ToUpperInvariant(c).ToString()));
            Assert.Equal(expected, key.EnvironmentName);
        }

        Assert.Equal(SettingsKeys.Hdr.Count, SettingsKeys.Hdr.Select(k => k.EnvironmentName).Distinct().Count());
    }

    [Fact]
    public void Every_setting_can_be_set_read_and_cleared_as_text()
    {
        var samples = new Dictionary<string, string>
        {
            ["enabled"] = "off",
            ["peakNits"] = "800",
            ["middleGrey"] = "40",
            ["contrast"] = "20",
            ["saturation"] = "-20",
            ["debanding"] = "off",
            ["paperWhiteNits"] = "250.5",
            ["sdrTransfer"] = "gamma22",
            ["compare"] = "split",
        };
        foreach (var key in SettingsKeys.Hdr)
        {
            var target = new HdrOverrides();
            Assert.Null(key.Get(target));
            Assert.True(key.TrySet(target, samples[key.Name]), key.Name);
            Assert.Equal(samples[key.Name], key.Get(target));
            Assert.False(target.IsEmpty());
            key.Clear(target);
            Assert.True(target.IsEmpty(), key.Name);
        }
    }

    [Theory]
    [InlineData("peakNits", "399")]
    [InlineData("peakNits", "2001")]
    [InlineData("peakNits", "800.0")]
    [InlineData("peakNits", "bright")]
    [InlineData("peakNits", "")]
    [InlineData("middleGrey", "9")]
    [InlineData("contrast", "-101")]
    [InlineData("saturation", "101")]
    [InlineData("paperWhiteNits", "79.9")]
    [InlineData("paperWhiteNits", "NaN")]
    [InlineData("paperWhiteNits", "1e9")]
    [InlineData("paperWhiteNits", "500.1")]
    [InlineData("paperWhiteNits", "250,5")] // a decimal comma is not accepted in any locale
    [InlineData("enabled", "maybe")]
    [InlineData("enabled", "2")]
    [InlineData("sdrTransfer", "auto")]
    [InlineData("sdrTransfer", "1")]
    [InlineData("compare", "split,off")]
    public void Unusable_text_is_refused_and_changes_nothing(string name, string value)
    {
        var key = SettingsKeys.Hdr.Single(k => k.Name == name);
        var target = new HdrOverrides();
        Assert.False(key.TrySet(target, value));
        Assert.True(target.IsEmpty());
    }

    [Theory]
    [InlineData("1", true)]
    [InlineData("true", true)]
    [InlineData("ON", true)]
    [InlineData("Yes", true)]
    [InlineData(" on ", true)]
    [InlineData("0", false)]
    [InlineData("false", false)]
    [InlineData("off", false)]
    [InlineData("NO", false)]
    public void Booleans_are_read_the_usual_ways(string text, bool expected)
    {
        Assert.True(SettingText.TryBool(text, out var value));
        Assert.Equal(expected, value);
    }

    [Fact]
    public void Numbers_are_read_the_same_in_every_locale()
    {
        // The test host runs without culture data (InvariantGlobalization), so a decimal-comma culture is made by hand.
        var before = System.Globalization.CultureInfo.CurrentCulture;
        var comma = (System.Globalization.CultureInfo)System.Globalization.CultureInfo.InvariantCulture.Clone();
        comma.NumberFormat.NumberDecimalSeparator = ",";
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = comma;
            Assert.Equal("0,5", 0.5.ToString(System.Globalization.CultureInfo.CurrentCulture));
            Assert.True(SettingText.TryFloat("0.25", out var value));
            Assert.Equal(0.25f, value);
            Assert.False(SettingText.TryFloat("0,25", out _));
            var target = new HdrOverrides { PaperWhiteNits = 250.5f };
            Assert.Equal("250.5", SettingsKeys.Hdr.Single(k => k.Name == "paperWhiteNits").Get(target));
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = before;
        }
    }

    [Fact]
    public void Set_and_unset_by_dotted_name()
    {
        var file = new SettingsFile();
        Assert.Null(SettingsKeys.TrySet(file, null, "hdr.peakNits", "800"));
        Assert.Null(SettingsKeys.TrySet(file, null, "hotkeys.menu", "ctrl+shift+f5"));
        Assert.Null(SettingsKeys.TrySet(file, null, "hotkeys.toggle", ""));
        Assert.Null(SettingsKeys.TrySet(file, null, "overlay.scale", "1.5"));
        Assert.Null(SettingsKeys.TrySet(file, null, "overlay.position", "bottomRight"));
        Assert.Null(SettingsKeys.TrySet(file, null, "overlay.brightnessNits", "0"));
        Assert.Null(SettingsKeys.TrySet(file, null, "overlay.opacity", "0.5"));
        var sdk = Path.Combine(Path.GetTempPath(), "opt", "sdk");
        Assert.Null(SettingsKeys.TrySet(file, null, "sdk.path", sdk));

        Assert.Equal(800, file.Hdr.PeakNits);
        Assert.Equal("Ctrl+Shift+F5", file.Hotkeys.Menu); // stored in the canonical spelling
        Assert.Equal("", file.Hotkeys.Toggle);
        Assert.Equal(1.5f, file.Overlay.Scale);
        Assert.Equal(OverlayPosition.BottomRight, file.Overlay.Position);
        Assert.Equal(0f, file.Overlay.BrightnessNits);
        Assert.Equal(0.5f, file.Overlay.Opacity);
        Assert.Equal(sdk, file.Sdk.Path);

        foreach (var name in SettingsKeys.Names)
        {
            Assert.Null(SettingsKeys.TryUnset(file, null, name));
        }

        Assert.Equal(SettingsSerializer.Serialize(new SettingsFile()), SettingsSerializer.Serialize(file));
    }

    [Theory]
    [InlineData("hdr.peakNits", "80", "'80' is not a value for hdr.peakNits: expected 400 to 2000.")]
    [InlineData("hotkeys.menu", "Shift+Banana", "'Shift+Banana' is not a value for hotkeys.menu: expected a key such as Shift+F6, or \"\" for none.")]
    [InlineData("overlay.scale", "9", "'9' is not a value for overlay.scale: expected 0.5 to 3.")]
    [InlineData("overlay.brightnessNits", "20", "'20' is not a value for overlay.brightnessNits: expected 0 (the paper white) or 80 to 500.")]
    [InlineData("overlay.position", "middle", "'middle' is not a value for overlay.position: expected topLeft, topRight, bottomLeft, bottomRight, center.")]
    [InlineData("sdk.path", "", "'' is not a value for sdk.path: expected a directory, as an absolute path.")]
    [InlineData("sdk.path", "lib", "'lib' is not a value for sdk.path: expected a directory, as an absolute path.")]
    public void A_refused_value_says_what_is_expected(string name, string value, string message)
    {
        var file = new SettingsFile();
        Assert.Equal(message, SettingsKeys.TrySet(file, null, name, value));
        Assert.Equal(SettingsSerializer.Serialize(new SettingsFile()), SettingsSerializer.Serialize(file));
    }

    [Fact]
    public void An_unknown_name_lists_the_known_ones()
    {
        var message = SettingsKeys.TrySet(new SettingsFile(), null, "hdr.peekNits", "800");
        Assert.StartsWith("There is no setting 'hdr.peekNits'. Settings: hdr.enabled, hdr.peakNits, hdr.middleGrey", message, StringComparison.Ordinal);
        Assert.NotNull(SettingsKeys.TryUnset(new SettingsFile(), null, "peakNits"));
        Assert.NotNull(SettingsKeys.TrySet(new SettingsFile(), null, "hdr.", "1"));
        Assert.Null(SettingsKeys.Accepts("nope"));
        Assert.Equal("NV_HDR_VK_PEAK_NITS", SettingsKeys.EnvironmentName("hdr.peakNits"));
        Assert.Null(SettingsKeys.EnvironmentName("hotkeys.menu"));
        Assert.Null(SettingsKeys.EnvironmentName("nope"));
        Assert.Equal("400 to 2000", SettingsKeys.Accepts("hdr.peakNits"));
    }

    [Fact]
    public void Per_game_settings_live_in_the_games_profile()
    {
        var file = new SettingsFile();
        Assert.Null(SettingsKeys.TrySet(file, "vkcube", "hdr.sdrTransfer", "gamma22"));
        Assert.Null(SettingsKeys.TrySet(file, "vkcube", "hdr.peakNits", "600"));
        Assert.True(file.Hdr.IsEmpty());
        Assert.Equal(SdrTransfer.Gamma22, file.Games["vkcube"].SdrTransfer);
        Assert.Equal(600, file.Games["vkcube"].PeakNits);

        // A refused value must not leave an empty profile behind.
        Assert.NotNull(SettingsKeys.TrySet(file, "other", "hdr.peakNits", "1"));
        Assert.False(file.Games.ContainsKey("other"));

        Assert.Null(SettingsKeys.TryUnset(file, "vkcube", "hdr.sdrTransfer"));
        Assert.True(file.Games.ContainsKey("vkcube"));
        Assert.Null(SettingsKeys.TryUnset(file, "vkcube", "hdr.peakNits"));
        Assert.False(file.Games.ContainsKey("vkcube")); // the last value gone, the profile goes
        Assert.Null(SettingsKeys.TryUnset(file, "never-there", "hdr.peakNits"));
    }

    [Fact]
    public void Only_conversion_settings_exist_per_game()
    {
        var file = new SettingsFile();
        Assert.Equal("hotkeys.menu cannot be set for one game: only the hdr. settings can.", SettingsKeys.TrySet(file, "vkcube", "hotkeys.menu", "F5"));
        Assert.NotNull(SettingsKeys.TryUnset(file, "vkcube", "sdk.path"));
        Assert.Empty(file.Games);
        Assert.Null(file.Hotkeys.Menu);
    }
}
