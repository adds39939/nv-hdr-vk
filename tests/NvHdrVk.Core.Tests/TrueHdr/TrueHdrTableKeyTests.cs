using System.Globalization;
using System.Text.RegularExpressions;
using NvHdrVk.Core.Settings;
using NvHdrVk.Core.TrueHdr;

namespace NvHdrVk.Core.Tests.TrueHdr;

public class TrueHdrTableKeyTests
{
    [Fact]
    public void The_key_of_the_default_settings_is_truehdrs_four_values_and_names_its_file()
    {
        var key = TrueHdrTableKey.Of(HdrSettings.Default);
        Assert.Equal(new TrueHdrTableKey(1000, 50, 0, 0), key);
        Assert.Equal((100, 100), (key.TrueHdrContrast, key.TrueHdrSaturation));
        Assert.Equal(key, TrueHdrTableKey.FromTrueHdr(1000, 50, 100, 100));
        Assert.Equal("truehdr-p1000-m50-c100-s100.tbl", key.FileName);
        Assert.Equal("peak 1000, middle grey 50, contrast 0, saturation 0", key.ToString());
        Assert.True(key.IsValid);
    }

    [Fact]
    public void Each_of_the_four_values_changes_the_key_and_the_file_name()
    {
        var d = HdrSettings.Default;
        HdrSettings[] others = [d with { PeakNits = 650 }, d with { MiddleGrey = 30 }, d with { Contrast = 40 }, d with { Saturation = -100 }];
        var keys = others.Select(s => TrueHdrTableKey.Of(s)).Append(TrueHdrTableKey.Of(d)).ToArray();
        Assert.Equal(keys.Length, keys.Distinct().Count());
        Assert.Equal(keys.Length, keys.Select(k => k.FileName).Distinct().Count());
        Assert.Equal("truehdr-p650-m50-c100-s100.tbl", keys[0].FileName);
        Assert.Equal("truehdr-p1000-m30-c100-s100.tbl", keys[1].FileName);
        Assert.Equal("truehdr-p1000-m50-c140-s100.tbl", keys[2].FileName);
        Assert.Equal("truehdr-p1000-m50-c100-s0.tbl", keys[3].FileName);
    }

    /// <summary>The table is the same table whatever else the settings say: debanding changes no pixel, and the rest is for what is not converted.</summary>
    [Fact]
    public void Nothing_else_in_the_settings_is_part_of_the_key()
    {
        var other = HdrSettings.Default with
        {
            Enabled = false,
            Debanding = true,
            PaperWhiteNits = 100,
            SdrTransfer = SdrTransfer.Gamma22,
            Compare = CompareMode.Split,
        };
        Assert.Equal(TrueHdrTableKey.Of(HdrSettings.Default), TrueHdrTableKey.Of(other));
    }

    /// <summary>TrueHDR refuses a value outside its range, so the key is of the values it will really be given.</summary>
    [Fact]
    public void Values_outside_truehdrs_ranges_are_brought_inside_as_the_settings_are()
    {
        var wild = HdrSettings.Default with { PeakNits = -3, MiddleGrey = -5, Contrast = 101, Saturation = int.MinValue };
        var key = TrueHdrTableKey.Of(wild);
        Assert.Equal(new TrueHdrTableKey(HdrLimits.MinPeakNits, HdrLimits.MinMiddleGrey, HdrLimits.MaxContrast, HdrLimits.MinSaturation), key);
        Assert.Equal(
            new TrueHdrTableKey(HdrLimits.MaxPeakNits, HdrLimits.MaxMiddleGrey, 0, 0),
            TrueHdrTableKey.Of(HdrSettings.Default with { PeakNits = 100_000, MiddleGrey = 1000 }));
        Assert.Equal(TrueHdrTableKey.Of(wild.Clamped(null)), key);
        Assert.True(key.IsValid);

        // A key made by hand can hold anything, and says so.
        Assert.False(new TrueHdrTableKey(399, 50, 0, 0).IsValid);
        Assert.False(new TrueHdrTableKey(1000, 101, 0, 0).IsValid);
        Assert.False(new TrueHdrTableKey(1000, 50, -101, 0).IsValid);
        Assert.False(new TrueHdrTableKey(1000, 50, 0, 101).IsValid);
        Assert.True(new TrueHdrTableKey(400, 10, -100, -100).IsValid);
        Assert.True(new TrueHdrTableKey(2000, 100, 100, 100).IsValid);
    }

    /// <summary>
    /// Above the 1,000 nits TrueHDR writes, its middle grey moves in steps: settings that come to the same picture
    /// have the same key, so the one table is built once, and the key says the middle grey the picture has.
    /// </summary>
    [Fact]
    public void Settings_that_give_the_same_picture_above_truehdrs_peak_share_a_key()
    {
        var d = HdrSettings.Default with { PeakNits = 2000 };
        Assert.Equal(new TrueHdrTableKey(2000, 50, 0, 0), TrueHdrTableKey.Of(d with { MiddleGrey = 50 }));
        Assert.Equal(TrueHdrTableKey.Of(d with { MiddleGrey = 50 }), TrueHdrTableKey.Of(d with { MiddleGrey = 49 }));
        Assert.NotEqual(TrueHdrTableKey.Of(d with { MiddleGrey = 50 }), TrueHdrTableKey.Of(d with { MiddleGrey = 51 }));
        Assert.Equal(new TrueHdrTableKey(2000, 20, 0, 0), TrueHdrTableKey.Of(d with { MiddleGrey = 10 }));

        // The key's own settings are a table's builder's: they come back to the key.
        var key = TrueHdrTableKey.Of(d with { MiddleGrey = 10 });
        Assert.Equal(key, TrueHdrTableKey.Of(key.ApplyTo(HdrSettings.Default)));
        Assert.True(key.IsValid);
    }

    /// <summary>A name that is the same everywhere: digits and signs as ASCII whatever the culture, nothing a file system minds.</summary>
    [Fact]
    public void A_file_name_is_lower_case_letters_digits_dots_and_dashes_in_every_culture()
    {
        // The build knows no culture but the invariant one, so one is made up that writes numbers its own way.
        var odd = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        odd.NumberFormat.NegativeSign = "~";
        odd.NumberFormat.NumberGroupSeparator = "_";
        var before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = odd;
            Assert.Equal("~5", (-5).ToString(CultureInfo.CurrentCulture));
            TrueHdrTableKey[] keys = [new(2000, 100, 100, 100), new(400, 10, -100, -100), new(-1, int.MinValue, -150, -100), TrueHdrTableKey.Of(HdrSettings.Default)];
            foreach (var key in keys)
            {
                Assert.Matches(new Regex(@"^[a-z0-9.-]+\.tbl$"), key.FileName);
                Assert.Matches(new Regex("^peak -?[0-9]+, middle grey -?[0-9]+, contrast -?[0-9]+, saturation -?[0-9]+$"), key.ToString());
            }

            Assert.Equal("truehdr-p2000-m100-c200-s200.tbl", keys[0].FileName);
            Assert.Equal("truehdr-p-1-m-2147483648-c-50-s0.tbl", keys[2].FileName);
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    [Fact]
    public void A_key_gives_its_four_values_to_settings_and_leaves_the_rest()
    {
        var key = new TrueHdrTableKey(650, 30, 40, 60);
        var settings = key.ApplyTo(HdrSettings.Default with { Debanding = true });
        Assert.Equal(HdrSettings.Default with { Debanding = true, PeakNits = 650, MiddleGrey = 30, Contrast = 40, Saturation = 60 }, settings);
        Assert.Equal(key, TrueHdrTableKey.Of(settings));
    }
}
