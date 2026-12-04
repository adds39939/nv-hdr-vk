using NvHdrVk.Core.Color;
using NvHdrVk.Core.Settings;

namespace NvHdrVk.Core.Tests.Color;

/// <summary>
/// The CPU model the shader is tested against for a picture it does not look up in TrueHDR's table: SDR inside HDR.
/// Expected values here were computed outside this code base (a few lines of Python: sRGB decode, the BT.2087 matrix to
/// four decimals, ST 2084), so they check the model rather than restate it.
/// </summary>
public class ShaderReferenceTests
{
    private static readonly ShaderTransferParameters Defaults = new(SdrTransfer.Srgb, 203);

    private static (uint R, uint G, uint B) Pixel(byte r, byte g, byte b, in ShaderTransferParameters p)
    {
        Rgb10A2.Unpack(ShaderReference.ConvertPixel(r, g, b, p), out var red, out var green, out var blue, out var alpha);
        Assert.Equal(Rgb10A2.OpaqueAlpha, alpha);
        return (red, green, blue);
    }

    [Fact]
    public void White_is_paper_white()
    {
        ShaderReference.ToNits(1, 1, 1, Defaults, out var r, out var g, out var b);
        Assert.Equal(203, r, 9);
        Assert.Equal(203, g, 9);
        Assert.Equal(203, b, 9);
        Assert.Equal((594u, 594u, 594u), Pixel(255, 255, 255, Defaults));
        Assert.Equal((692u, 692u, 692u), Pixel(255, 255, 255, Defaults with { PaperWhiteNits = 500 }));
    }

    [Fact]
    public void Black_stays_black()
    {
        Assert.Equal((0u, 0u, 0u), Pixel(0, 0, 0, Defaults));
        Assert.Equal((0u, 0u, 0u), Pixel(0, 0, 0, Defaults with { PaperWhiteNits = 500 }));
    }

    /// <summary>Mid-tones are where an SDR display whose white is paper white would put them.</summary>
    [Fact]
    public void Mid_grey_is_where_an_sdr_display_at_paper_white_puts_it()
    {
        ShaderReference.ToNits(128 / 255.0, 128 / 255.0, 128 / 255.0, Defaults, out var nits, out _, out _);
        Assert.Equal(43.820, nits, 3);
        Assert.Equal((438u, 438u, 438u), Pixel(128, 128, 128, Defaults));
    }

    /// <summary>Expected 10-bit codes for saturated and mixed colours. One code of slack: the reference matrix was rounded to four decimals.</summary>
    [Theory]
    [InlineData(255, 0, 0, 545, 335, 225)]
    [InlineData(0, 255, 0, 479, 585, 355)]
    [InlineData(0, 0, 255, 296, 202, 582)]
    public void Primaries_at_the_defaults(byte r, byte g, byte b, int red, int green, int blue)
    {
        var actual = Pixel(r, g, b, Defaults);
        Assert.InRange((int)actual.R, red - 1, red + 1);
        Assert.InRange((int)actual.G, green - 1, green + 1);
        Assert.InRange((int)actual.B, blue - 1, blue + 1);
    }

    [Fact]
    public void A_mixed_colour_at_another_paper_white()
    {
        var actual = Pixel(200, 150, 100, new ShaderTransferParameters(SdrTransfer.Srgb, 250));
        Assert.InRange((int)actual.R, 535, 537);
        Assert.InRange((int)actual.G, 497, 499);
        Assert.InRange((int)actual.B, 422, 424);
    }

    [Fact]
    public void Gamma_22_input_is_decoded_with_a_pure_power()
    {
        var p = Defaults with { Transfer = SdrTransfer.Gamma22 };
        ShaderReference.ToNits(128 / 255.0, 128 / 255.0, 128 / 255.0, p, out var nits, out _, out _);
        Assert.Equal(44.563, nits, 3);
        Assert.Equal((439u, 439u, 439u), Pixel(128, 128, 128, p));
    }

    [Fact]
    public void Output_never_exceeds_paper_white_and_rises_with_input()
    {
        var previous = -1.0;
        for (var code = 0; code <= 255; code++)
        {
            ShaderReference.ToNits(code / 255.0, code / 255.0, code / 255.0, Defaults, out var nits, out _, out _);
            Assert.True(nits > previous || code == 0, $"grey {code} did not rise");
            Assert.InRange(nits, 0, Defaults.PaperWhiteNits + 1e-9);
            previous = nits;
        }
    }

    [Fact]
    public void Parameters_come_from_a_settings_snapshot()
    {
        var settings = HdrSettings.Default with { PeakNits = 800, PaperWhiteNits = 250, SdrTransfer = SdrTransfer.Gamma22, MiddleGrey = 90 };
        Assert.Equal(new ShaderTransferParameters(SdrTransfer.Gamma22, 250), ShaderTransferParameters.From(settings));

        // Whether conversion is switched on makes no difference to what is not converted.
        Assert.Equal(ShaderTransferParameters.From(settings), ShaderTransferParameters.From(settings with { Enabled = false }));
    }

    /// <summary>
    /// Ten bits of SDR are the same signal more finely: the values that are also 8-bit values (every 341st is every
    /// 85th) convert to the same pixel, and those between two 8-bit neighbours to something between theirs.
    /// </summary>
    [Fact]
    public void Ten_bit_values_convert_as_the_same_signal_more_finely()
    {
        foreach (var (ten, eight) in ((int, byte)[])[(0, 0), (341, 85), (682, 170), (1023, 255)])
        {
            Assert.Equal(ShaderReference.ConvertPixel(eight, eight, eight, Defaults), ShaderReference.ConvertPixel10(ten, ten, ten, Defaults));
            Assert.Equal(ShaderReference.ConvertPixel(eight, 0, 255, Defaults), ShaderReference.ConvertPixel10(ten, 0, 1023, Defaults));
        }

        // 514 of 1023 is between 128 and 129 of 255.
        Rgb10A2.Unpack(ShaderReference.ConvertPixel10(514, 514, 514, Defaults), out var between, out _, out _, out var alpha);
        Rgb10A2.Unpack(ShaderReference.ConvertPixel(128, 128, 128, Defaults), out var below, out _, out _, out _);
        Rgb10A2.Unpack(ShaderReference.ConvertPixel(129, 129, 129, Defaults), out var above, out _, out _, out _);
        Assert.InRange(between, below, above);
        Assert.Equal(Rgb10A2.OpaqueAlpha, alpha);
    }

    /// <summary>A table of every 8-bit colour is looked up, for ten bits, at the nearest 8-bit value: rounded, never half-way.</summary>
    [Fact]
    public void A_ten_bit_value_is_looked_up_at_the_nearest_eight_bit_value()
    {
        Assert.Equal((0, 85, 170, 255), (ShaderReference.TableIndexOf10(0), ShaderReference.TableIndexOf10(341), ShaderReference.TableIndexOf10(682), ShaderReference.TableIndexOf10(1023)));
        Assert.Equal((0, 1, 255, 0, 255), (ShaderReference.TableIndexOf10(2), ShaderReference.TableIndexOf10(3), ShaderReference.TableIndexOf10(1021), ShaderReference.TableIndexOf10(-5), ShaderReference.TableIndexOf10(4000)));
        var counts = new int[256];
        for (var value = 0; value < 1024; value++)
        {
            var index = ShaderReference.TableIndexOf10(value);
            counts[index]++;
            var exact = value * 255.0 / 1023.0;
            Assert.InRange(Math.Abs(exact - index), 0.0, 0.4999);
        }

        // Every entry is somebody's nearest: none of the table is out of a ten-bit game's reach.
        Assert.All(counts, count => Assert.InRange(count, 3, 5));
    }
}
