using NvHdrVk.Core.Color;
using NvHdrVk.Core.Settings;
using NvHdrVk.Core.TrueHdr;
using NvVkCommon.Core.Color;

namespace NvHdrVk.Core.Tests.TrueHdr;

public class TrueHdrScaleTests
{
    private static double Nits(uint code) => TransferFunctions.PqDecode(Rgb10A2.Dequantize(code));

    private static uint Code(double nits) => Rgb10A2.Quantize(TransferFunctions.PqEncode(nits));

    [Theory]
    [InlineData(400, 10)]
    [InlineData(650, 30)]
    [InlineData(1000, 100)]
    public void Up_to_the_peak_the_effect_writes_it_is_given_the_settings_own_numbers(int peak, int grey)
    {
        var scale = TrueHdrScale.Of(HdrSettings.Default with { PeakNits = peak, MiddleGrey = grey });
        Assert.Equal(new TrueHdrScale(peak, grey, 1.0), scale);
        Assert.True(scale.IsIdentity);
        Assert.Equal(grey, scale.MiddleGrey);

        uint[] words = [0, 0xFFFF_FFFFu, Rgb10A2.Pack(769, 453, 17, 1)];
        var before = (uint[])words.Clone();
        scale.Apply(words);
        Assert.Equal(before, words);
    }

    [Theory]
    [InlineData(1010, 50, 50, 1.01)]
    [InlineData(1350, 80, 59, 1.35)]
    [InlineData(1600, 80, 50, 1.6)]
    [InlineData(2000, 100, 50, 2.0)]
    [InlineData(2000, 51, 26, 2.0)]   // a half goes up
    [InlineData(2000, 15, 10, 2.0)]   // no lower than the effect takes
    public void Above_it_the_effect_is_given_its_most_and_a_middle_grey_lower_in_proportion(int peak, int grey, int effectGrey, double gain)
    {
        var scale = TrueHdrScale.Of(HdrSettings.Default with { PeakNits = peak, MiddleGrey = grey });
        Assert.Equal(new TrueHdrScale(TrueHdrScale.EffectMaxPeakNits, effectGrey, gain), scale);
        Assert.False(scale.IsIdentity);
    }

    /// <summary>
    /// Above the peak the effect writes, the middle grey moves in steps and has a floor: what the picture has is the
    /// nearest the effect can be asked for, and asking for that gives the same picture again.
    /// </summary>
    [Fact]
    public void The_middle_grey_the_picture_has_is_one_the_settings_can_name_and_asks_for_the_same_picture()
    {
        Assert.Equal(20, TrueHdrScale.Of(HdrSettings.Default with { PeakNits = 2000, MiddleGrey = 10 }).MiddleGrey);
        Assert.Equal(50, TrueHdrScale.Of(HdrSettings.Default with { PeakNits = 2000, MiddleGrey = 49 }).MiddleGrey);
        Assert.Equal(80, TrueHdrScale.Of(HdrSettings.Default with { PeakNits = 1350, MiddleGrey = 80 }).MiddleGrey);
        Assert.Equal(50, TrueHdrScale.Of(HdrSettings.Default with { PeakNits = 1010, MiddleGrey = 50 }).MiddleGrey);

        // 100 at 1,900: the effect is given 53, which is 100.7; no more than the settings take.
        Assert.Equal(100, TrueHdrScale.Of(HdrSettings.Default with { PeakNits = 1900, MiddleGrey = 100 }).MiddleGrey);

        for (var peak = HdrLimits.MinPeakNits; peak <= HdrLimits.MaxPeakNits; peak++)
        {
            for (var grey = HdrLimits.MinMiddleGrey; grey <= HdrLimits.MaxMiddleGrey; grey++)
            {
                var asked = TrueHdrScale.Of(HdrSettings.Default with { PeakNits = peak, MiddleGrey = grey });
                Assert.InRange(asked.MiddleGrey, HdrLimits.MinMiddleGrey, HdrLimits.MaxMiddleGrey);
                Assert.Equal(asked, TrueHdrScale.Of(HdrSettings.Default with { PeakNits = peak, MiddleGrey = asked.MiddleGrey }));
            }
        }
    }

    [Fact]
    public void Settings_outside_their_ranges_are_brought_inside_first()
    {
        Assert.Equal(new TrueHdrScale(1000, 10, 2.0), TrueHdrScale.Of(HdrSettings.Default with { PeakNits = 1_000_000, MiddleGrey = -5 }));
        Assert.Equal(new TrueHdrScale(400, 100, 1.0), TrueHdrScale.Of(HdrSettings.Default with { PeakNits = 1, MiddleGrey = 1000 }));
    }

    [Fact]
    public void A_picture_is_multiplied_in_linear_light_channel_by_channel_and_keeps_its_alpha()
    {
        var scale = new TrueHdrScale(1000, 25, 2.0);
        uint[] words =
        [
            Rgb10A2.Pack(Code(1000), Code(500), Code(50), 3),
            Rgb10A2.Pack(0, Code(0.5), Code(203), 0),
            Rgb10A2.Pack(Code(100), Code(100), Code(100), 2),
        ];
        scale.Apply(words);

        Rgb10A2.Unpack(words[0], out var r, out var g, out var b, out var a);
        Assert.Equal(3u, a);
        Assert.InRange(Nits(r), 1980, 2020);
        Assert.InRange(Nits(g), 990, 1010);
        Assert.InRange(Nits(b), 99, 101);

        // Black stays black.
        Rgb10A2.Unpack(words[1], out r, out g, out b, out a);
        Assert.Equal((0u, 0u), (r, a));
        Assert.InRange(Nits(g), 0.97, 1.03);
        Assert.InRange(Nits(b), 402, 410);

        // Grey stays grey.
        Rgb10A2.Unpack(words[2], out r, out g, out b, out a);
        Assert.Equal((r, r, 2u), (g, b, a));
    }

    /// <summary>The effect's 1,024 codes stay in their order and none are lost: two that differed still differ after any gain a peak can ask for.</summary>
    [Theory]
    [InlineData(1.01)]
    [InlineData(1.35)]
    [InlineData(2.0)]
    public void No_two_levels_of_the_effects_picture_become_one(double gain)
    {
        var scale = new TrueHdrScale(1000, 50, gain);

        // The effect writes nothing above 1,000 nits.
        var top = Code(1000);
        for (var code = 1u; code <= top; code++)
        {
            Assert.True(scale.Scaled(code) > scale.Scaled(code - 1), $"codes {code - 1} and {code} both become {scale.Scaled(code)}");
        }

        Assert.Equal(0u, scale.Scaled(0));
        Assert.InRange(Nits(scale.Scaled(top)), 990 * gain, 1010 * gain);
    }
}
