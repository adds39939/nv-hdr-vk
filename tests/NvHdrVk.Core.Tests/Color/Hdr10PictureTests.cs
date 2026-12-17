using NvHdrVk.Core.Color;
using NvVkCommon.Core.Color;

namespace NvHdrVk.Core.Tests.Color;

public class Hdr10PictureTests
{
    [Fact]
    public void A_code_stands_for_the_light_pq_gives_it()
    {
        Assert.Equal(0.0, Hdr10Picture.NitsOf(0));
        Assert.Equal(10000.0, Hdr10Picture.NitsOf(1023), 6);
        for (var code = 0u; code < 1024; code += 31)
        {
            Assert.Equal(TransferFunctions.PqDecode(code / 1023.0), Hdr10Picture.NitsOf(code), 9);
        }

        // 1,000 nits is code 769 in full-range 10-bit PQ; SDR reference white at 203 nits is 594.
        Assert.Equal(769u, Rgb10A2.Quantize(TransferFunctions.PqEncode(1000)));
        Assert.InRange(Hdr10Picture.NitsOf(769), 995, 1005);
        Assert.InRange(Hdr10Picture.NitsOf(594), 200, 206);
    }

    [Fact]
    public void A_grey_pixels_luminance_is_its_channels_light_and_colours_weigh_as_bt2020_says()
    {
        Assert.Equal(Hdr10Picture.NitsOf(500), Hdr10Picture.LuminanceOf(Rgb10A2.Pack(500, 500, 500)), 9);
        var red = Hdr10Picture.LuminanceOf(Rgb10A2.Pack(769, 0, 0));
        var green = Hdr10Picture.LuminanceOf(Rgb10A2.Pack(0, 769, 0));
        var blue = Hdr10Picture.LuminanceOf(Rgb10A2.Pack(0, 0, 769));
        var white = Hdr10Picture.NitsOf(769);
        Assert.Equal(0.2627, red / white, 4);
        Assert.Equal(0.6780, green / white, 4);
        Assert.Equal(0.0593, blue / white, 4);
        Assert.Equal(white, red + green + blue, 6);

        // Alpha is no part of it.
        Assert.Equal(Hdr10Picture.LuminanceOf(Rgb10A2.Pack(100, 200, 300, 0)), Hdr10Picture.LuminanceOf(Rgb10A2.Pack(100, 200, 300, 3)));
    }

    [Fact]
    public void A_picture_is_measured_by_its_mean_its_brightest_pixel_and_its_largest_channel()
    {
        // Three black pixels and one pure green at 1,000 nits in its channel.
        uint[] picture = [Rgb10A2.Pack(0, 0, 0), Rgb10A2.Pack(0, 0, 0), Rgb10A2.Pack(0, 769, 0), Rgb10A2.Pack(0, 0, 0)];
        var levels = Hdr10Picture.Measure(picture);
        var channel = Hdr10Picture.NitsOf(769);
        Assert.Equal(channel * 0.6780, levels.PeakLuminance, 0);
        Assert.Equal(levels.PeakLuminance / 4, levels.MeanLuminance, 9);
        Assert.Equal(channel, levels.MaxChannel, 9);
        Assert.Equal(channel / 4, levels.MeanMaxChannel, 9);

        // A flat grey picture: every measure is the same number.
        var grey = new uint[64];
        grey.AsSpan().Fill(Rgb10A2.Pack(594, 594, 594));
        levels = Hdr10Picture.Measure(grey);
        Assert.Equal(Hdr10Picture.NitsOf(594), levels.MeanLuminance, 9);
        Assert.Equal(levels.MeanLuminance, levels.PeakLuminance, 9);
        Assert.Equal(levels.MeanLuminance, levels.MaxChannel, 9);
        Assert.Equal(levels.MeanLuminance, levels.MeanMaxChannel, 9);

        Assert.Equal(default, Hdr10Picture.Measure([]));
    }

    [Fact]
    public void Every_ten_bit_code_survives_being_widened_to_sixteen_bits_and_back()
    {
        Assert.Equal(0, Hdr10Picture.Widen(0));
        Assert.Equal(65535, Hdr10Picture.Widen(1023));
        for (var code = 0u; code < 1024; code++)
        {
            var wide = Hdr10Picture.Widen(code);
            Assert.Equal(code, Hdr10Picture.Narrow(wide));
            Assert.InRange(Math.Abs((wide / 65535.0) - (code / 1023.0)), 0, 0.5 / 65535);
        }
    }

    [Fact]
    public void A_picture_unpacks_to_three_samples_a_pixel_red_first()
    {
        uint[] picture = [Rgb10A2.Pack(1023, 0, 512), Rgb10A2.Pack(1, 2, 3, 0)];
        var samples = new ushort[7];
        samples[6] = 4242;
        Hdr10Picture.ToRgb48(picture, samples);
        Assert.Equal([65535, 0, Hdr10Picture.Widen(512), Hdr10Picture.Widen(1), Hdr10Picture.Widen(2), Hdr10Picture.Widen(3), 4242], samples);
        Assert.Throws<ArgumentException>(() => Hdr10Picture.ToRgb48(picture, new ushort[5]));
    }
}
