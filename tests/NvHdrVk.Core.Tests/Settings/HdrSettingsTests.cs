using NvHdrVk.Core.Settings;
using NvVkCommon.Core.Settings;

namespace NvHdrVk.Core.Tests.Settings;

public class HdrSettingsTests
{
    [Fact]
    public void Defaults_are_valid_and_match_the_plan()
    {
        var d = HdrSettings.Default;
        Assert.True(d.IsValid);
        Assert.True(d.Enabled);
        Assert.Equal(1000, d.PeakNits);
        Assert.Equal(50, d.MiddleGrey);
        Assert.Equal(0, d.Contrast);
        Assert.Equal(0, d.Saturation);
        Assert.False(d.Debanding);
        Assert.Equal(203f, d.PaperWhiteNits);
        Assert.Equal(SdrTransfer.Srgb, d.SdrTransfer);
        Assert.Equal(CompareMode.Off, d.Compare);
    }

    /// <summary>
    /// The SDK refuses a value outside its range instead of clamping it, so the limits must be the SDK's own: contrast
    /// and saturation as the NVIDIA app shows them, -100% to 100%, which are the SDK's 0 to 200 less its neutral 100.
    /// </summary>
    [Fact]
    public void Limits_are_the_sdks()
    {
        Assert.Equal((400, 2000), (HdrLimits.MinPeakNits, HdrLimits.MaxPeakNits));
        Assert.Equal((10, 100), (HdrLimits.MinMiddleGrey, HdrLimits.MaxMiddleGrey));
        Assert.Equal((-100, 100), (HdrLimits.MinContrast, HdrLimits.MaxContrast));
        Assert.Equal((-100, 100), (HdrLimits.MinSaturation, HdrLimits.MaxSaturation));
        Assert.Equal(100, HdrLimits.TrueHdrNeutral);
        Assert.Equal((0, 200), (HdrLimits.MinContrast + HdrLimits.TrueHdrNeutral, HdrLimits.MaxContrast + HdrLimits.TrueHdrNeutral));
    }

    [Fact]
    public void Clamping_pulls_every_number_into_range_and_says_so()
    {
        var notes = new List<string>();
        var clamped = (HdrSettings.Default with
        {
            PeakNits = 2500,
            MiddleGrey = 5,
            Contrast = -101,
            Saturation = 101,
            PaperWhiteNits = 1000f,
        }).Clamped(notes);

        Assert.Equal(2000, clamped.PeakNits);
        Assert.Equal(10, clamped.MiddleGrey);
        Assert.Equal(-100, clamped.Contrast);
        Assert.Equal(100, clamped.Saturation);
        Assert.Equal(500f, clamped.PaperWhiteNits);
        Assert.True(clamped.IsValid);
        Assert.Equal(5, notes.Count);
        Assert.Contains("hdr.peakNits 2500 is outside 400 to 2000; using 2000", notes);
        Assert.Contains("hdr.paperWhiteNits 1000 is outside 80 to 500; using 500", notes);
    }

    [Fact]
    public void Clamping_replaces_what_is_not_a_number_or_not_a_known_name()
    {
        var notes = new List<string>();
        var clamped = (HdrSettings.Default with
        {
            PaperWhiteNits = float.NaN,
            SdrTransfer = (SdrTransfer)(-1),
            Compare = (CompareMode)9,
        }).Clamped(notes);

        Assert.Equal(HdrSettings.Default, clamped);
        Assert.Equal(3, notes.Count);
        Assert.Contains("hdr.compare is not a known value; using off", notes);
    }

    [Fact]
    public void Valid_settings_pass_through_untouched_and_silently()
    {
        var notes = new List<string>();
        var settings = HdrSettings.Default with { PeakNits = 400, MiddleGrey = 100, Contrast = -100, Saturation = 100, PaperWhiteNits = 80f };
        Assert.Equal(settings, settings.Clamped(notes));
        Assert.Empty(notes);
        Assert.True(settings.IsValid);
        Assert.False((settings with { PeakNits = 399 }).IsValid);
    }

    [Fact]
    public void Overrides_change_only_what_they_state()
    {
        var overrides = new HdrOverrides { PeakNits = 800, Debanding = true };
        var applied = overrides.ApplyTo(HdrSettings.Default);
        Assert.Equal(HdrSettings.Default with { PeakNits = 800, Debanding = true }, applied);
        Assert.False(overrides.IsEmpty());
        Assert.True(new HdrOverrides().IsEmpty());
        Assert.Equal(HdrSettings.Default, new HdrOverrides().ApplyTo(HdrSettings.Default));
    }

    [Fact]
    public void Overrides_from_a_snapshot_state_everything()
    {
        var settings = new HdrSettings(false, 650, 40, 20, -20, false, 250f, SdrTransfer.Gamma22, CompareMode.Split);
        var overrides = HdrOverrides.From(settings);
        Assert.Equal(settings, overrides.ApplyTo(HdrSettings.Default));

        var clone = overrides.Clone();
        clone.PeakNits = 1234;
        Assert.Equal(650, overrides.PeakNits);
    }

    /// <summary>Every property of the snapshot has an override, so nothing can be saved or laid over by accident of omission.</summary>
    [Fact]
    public void Every_setting_has_an_override()
    {
        var settings = typeof(HdrSettings).GetProperties()
            .Where(p => p.CanWrite || p.GetMethod!.IsDefined(typeof(System.Runtime.CompilerServices.CompilerGeneratedAttribute), false))
            .Select(p => p.Name)
            .Except([nameof(HdrSettings.IsValid), nameof(HdrSettings.Default)])
            .Order();
        var overrides = typeof(HdrOverrides).GetProperties().Select(p => p.Name).Order();
        Assert.Equal(settings, overrides);
        Assert.Equal(9, overrides.Count());
    }

    [Theory]
    [InlineData("sideBySide", CompareMode.SideBySide)]
    [InlineData("SIDEBYSIDE", CompareMode.SideBySide)]
    [InlineData("split", CompareMode.Split)]
    [InlineData("off", CompareMode.Off)]
    public void Enum_names_parse_in_any_case(string text, CompareMode expected)
    {
        Assert.True(EnumNames.TryParse<CompareMode>(text, out var value));
        Assert.Equal(expected, value);
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("1")]
    [InlineData("-1")]
    [InlineData("split,off")]
    [InlineData("auto")]
    [InlineData(" split")]
    public void Enum_names_refuse_numbers_lists_and_unknown_names(string? text) =>
        Assert.False(EnumNames.TryParse<CompareMode>(text, out _));

    [Fact]
    public void Enum_names_are_camel_case()
    {
        Assert.Equal("gamma22", EnumNames.Of(SdrTransfer.Gamma22));
        Assert.Equal("sideBySide", EnumNames.Of(CompareMode.SideBySide));
        Assert.Equal("off, split, sideBySide", EnumNames.Choices<CompareMode>());
    }
}
