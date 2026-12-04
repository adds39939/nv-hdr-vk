using NvHdrVk.Core.Color;
using NvHdrVk.Core.Settings;
using NvHdrVk.Vulkan.Tests.Support;

namespace NvHdrVk.Vulkan.Tests;

/// <summary>
/// The compare views' places: the reference (SDR inside HDR) on the left, the conversion on the right, and a column of
/// SDR white at the first column of the right half between them. Without TrueHDR's table both halves are SDR inside
/// HDR (Pipeline's TableTests has the table on the right); what is tested here is where each half's pixels come from.
/// </summary>
[Collection(GpuSerialDefinition.Name)]
[Trait("Category", "Gpu")]
public class CompareModeTests(GpuFixture fixture) : GpuTest(fixture)
{
    private static HdrSettings Settings(CompareMode compare) => Targets.Shader(2000, 100f, SdrTransfer.Srgb, compare);

    [Theory]
    [InlineData(256, 64)]
    [InlineData(255, 33)]
    [InlineData(3, 3)]
    [InlineData(2, 2)]
    [InlineData(1, 1)]
    public void Split_shows_the_reference_on_the_left_and_the_conversion_on_the_right(int width, int height)
    {
        var rig = Rig;
        var picture = Patterns.Random(width, height, 5);
        var settings = Settings(CompareMode.Split);
        using var conversion = new Conversion(rig, picture, settings);

        var actual = conversion.Run();

        var converted = ShaderTransferParameters.From(settings);
        var reference = converted;
        var split = width / 2;
        var line = width >= 3 ? split : -1;
        var expected = new uint[actual.Length];
        for (var i = 0; i < expected.Length; i++)
        {
            var x = i % width;
            expected[i] = x == line ? ShaderReference.ConvertPixel(255, 255, 255, reference)
                : Expected.One(picture.Pixels[i], x < split ? reference : converted);
        }

        var difference = Expected.Compare(expected, actual);
        Assert.True(difference.Largest <= 1 && difference.WrongAlpha == 0, difference.ToString());

        // Turning the view off again gives the whole picture converted.
        conversion.Converter.Apply(settings with { Compare = CompareMode.Off });
        Assert.True(Expected.Compare(Expected.Convert(picture, converted), conversion.Run()).Largest <= 1);
    }

    /// <summary>
    /// The whole picture twice, each squeezed into its half. Squeezing to half the width has the sampler average two
    /// neighbouring pixels of the encoded picture, and how finely a device does that is its own affair (a software
    /// device rounds the average to 8 bits, which is several 10-bit codes in the dark). So the picture here is noise
    /// in which every pixel is repeated once across: the average of two equal pixels is that pixel on any device, and
    /// each output pixel has exactly one right answer.
    /// </summary>
    [Theory]
    [InlineData(256, 64, 12)]
    [InlineData(640, 360, 13)]
    public void Side_by_side_shows_the_whole_picture_twice(int width, int height, int seed)
    {
        var rig = Rig;
        var noise = Patterns.Random(width / 2, height, seed);
        var picture = Picture.Make("noise, doubled across", width, height, (x, y) => noise.Pixels[(y * noise.Width) + (x / 2)]);
        var settings = Settings(CompareMode.SideBySide);
        using var conversion = new Conversion(rig, picture, settings);

        var actual = conversion.Run();

        var converted = ShaderTransferParameters.From(settings);
        var reference = converted;
        var half = width / 2;
        var expected = new uint[actual.Length];
        for (var i = 0; i < expected.Length; i++)
        {
            var x = i % width;
            expected[i] = x == half ? ShaderReference.ConvertPixel(255, 255, 255, reference)
                : Expected.One(noise.Pixels[((i / width) * half) + (x < half ? x : x - half)], x < half ? reference : converted);
        }

        var difference = Expected.Compare(expected, actual);
        Log($"{rig.DeviceName}, {width}x{height} side by side: {difference}");
        Assert.True(difference.Largest <= 1 && difference.WrongAlpha == 0, difference.ToString());
    }

    /// <summary>
    /// Odd widths and pictures too narrow to halve: the left picture is the narrower by a column, and a width of one
    /// has no left picture at all. One colour everywhere, so that how the filter weighs its neighbours cannot matter.
    /// </summary>
    [Theory]
    [InlineData(255, 33)]
    [InlineData(3, 2)]
    [InlineData(2, 3)]
    [InlineData(1, 1)]
    public void Side_by_side_handles_widths_that_do_not_halve(int width, int height)
    {
        var rig = Rig;
        var pixel = Picture.Rgba(250, 200, 150, 17);
        var picture = Patterns.Solid(width, height, pixel);
        var settings = Settings(CompareMode.SideBySide);
        using var conversion = new Conversion(rig, picture, settings);

        var actual = conversion.Run();

        var converted = ShaderTransferParameters.From(settings);
        var reference = converted;
        var split = width / 2;
        var line = width >= 3 ? split : -1;
        var expected = new uint[actual.Length];
        for (var i = 0; i < expected.Length; i++)
        {
            var x = i % width;
            expected[i] = x == line ? ShaderReference.ConvertPixel(255, 255, 255, reference) : Expected.One(pixel, x < split ? reference : converted);
        }

        var difference = Expected.Compare(expected, actual);
        Assert.True(difference.Largest <= 1 && difference.WrongAlpha == 0, difference.ToString());
    }
}
