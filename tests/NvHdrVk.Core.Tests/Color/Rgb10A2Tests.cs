using NvHdrVk.Core.Color;

namespace NvHdrVk.Core.Tests.Color;

public class Rgb10A2Tests
{
    /// <summary>VK_FORMAT_A2B10G10R10_UNORM_PACK32: alpha in bits 30-31, blue 20-29, green 10-19, red 0-9.</summary>
    [Fact]
    public void Packs_red_in_the_low_bits()
    {
        Assert.Equal(0x000003FFu, Rgb10A2.Pack(1023, 0, 0, 0));
        Assert.Equal(0x000FFC00u, Rgb10A2.Pack(0, 1023, 0, 0));
        Assert.Equal(0x3FF00000u, Rgb10A2.Pack(0, 0, 1023, 0));
        Assert.Equal(0xC0000000u, Rgb10A2.Pack(0, 0, 0, 3));
        Assert.Equal(0xFFFFFFFFu, Rgb10A2.Pack(1023, 1023, 1023));
        Assert.Equal(0xC0000000u | (3u << 20) | (2u << 10) | 1u, Rgb10A2.Pack(1, 2, 3));
    }

    [Fact]
    public void Pack_and_unpack_round_trip_and_mask_overflow()
    {
        Rgb10A2.Unpack(Rgb10A2.Pack(769, 12, 1001, 2), out var r, out var g, out var b, out var a);
        Assert.Equal((769u, 12u, 1001u, 2u), (r, g, b, a));

        // A component that does not fit must not spill into its neighbour.
        Rgb10A2.Unpack(Rgb10A2.Pack(1024 + 5, 0, 0, 4 + 1), out r, out g, out b, out a);
        Assert.Equal((5u, 0u, 0u, 1u), (r, g, b, a));
    }

    [Fact]
    public void Quantize_rounds_to_nearest_and_clamps()
    {
        Assert.Equal(0u, Rgb10A2.Quantize(0));
        Assert.Equal(1023u, Rgb10A2.Quantize(1));
        Assert.Equal(0u, Rgb10A2.Quantize(-0.2));
        Assert.Equal(1023u, Rgb10A2.Quantize(1.7));
        Assert.Equal(512u, Rgb10A2.Quantize(0.5)); // 511.5 rounds up
        Assert.Equal(0u, Rgb10A2.Quantize(0.49 / 1023));
        Assert.Equal(1u, Rgb10A2.Quantize(0.51 / 1023));
        Assert.Equal(0u, Rgb10A2.Quantize(double.NaN));
        for (uint code = 0; code <= 1023; code++)
        {
            Assert.Equal(code, Rgb10A2.Quantize(Rgb10A2.Dequantize(code)));
        }
    }

    [Fact]
    public void Hdr10_metadata_describes_a_bt2020_d65_display_at_the_peak()
    {
        var m = Hdr10Metadata.ForPeak(800);
        Assert.Equal(Primaries.Bt2020.Red, m.Red);
        Assert.Equal(Primaries.Bt2020.Green, m.Green);
        Assert.Equal(Primaries.Bt2020.Blue, m.Blue);
        Assert.Equal(new Chromaticity(0.3127, 0.3290), m.White);
        Assert.Equal(800f, m.MaxLuminanceNits);
        Assert.Equal(800f, m.MaxContentLightLevel);
        Assert.Equal(Hdr10Metadata.DefaultMinLuminanceNits, m.MinLuminanceNits);
        Assert.Equal(0f, m.MaxFrameAverageLightLevel);
        Assert.NotEqual(m, Hdr10Metadata.ForPeak(1000));
    }

    /// <summary>SDR inside HDR goes up to the paper white, whatever the peak, and that is what is declared for it.</summary>
    [Fact]
    public void Hdr10_metadata_for_sdr_inside_hdr_declares_the_paper_white_and_nothing_is_written_above_it()
    {
        var settings = NvHdrVk.Core.Settings.HdrSettings.Default;
        Assert.Equal(Hdr10Metadata.ForPeak(203), Hdr10Metadata.ForSdrInsideHdr(settings));
        Assert.Equal(Hdr10Metadata.ForPeak(203), Hdr10Metadata.ForSdrInsideHdr(settings with { PeakNits = 1800 }));

        var bright = settings with { PeakNits = 400, PaperWhiteNits = 480.5f };
        var metadata = Hdr10Metadata.ForSdrInsideHdr(bright);
        Assert.Equal(481f, metadata.MaxLuminanceNits);
        ShaderReference.ToNits(1, 1, 1, ShaderTransferParameters.From(bright), out var white, out _, out _);
        Assert.True(white <= metadata.MaxContentLightLevel, $"white is written at {white} nits, above the declared {metadata.MaxContentLightLevel}");
    }
}
