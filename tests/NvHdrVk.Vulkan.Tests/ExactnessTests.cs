using NvHdrVk.Core.Color;
using NvHdrVk.Core.Settings;
using NvHdrVk.Vulkan.Tests.Support;
using NvVkCommon.Core.Color;

namespace NvHdrVk.Vulkan.Tests;

/// <summary>
/// Without TrueHDR's table the picture is SDR inside HDR and nothing else. What "exactly" means here, in 10-bit codes:
/// the output does not depend on the peak or on whether conversion is switched on (bit for bit); a grey pixel comes
/// out with red, green and blue equal (bit for bit); and every channel is within one code of the SDR signal decoded,
/// scaled to paper white and PQ encoded in double precision, the one code being single-precision arithmetic landing
/// the other side of a rounding boundary.
/// </summary>
[Collection(GpuSerialDefinition.Name)]
[Trait("Category", "Gpu")]
public class ExactnessTests(GpuFixture fixture) : GpuTest(fixture)
{
    [Theory]
    [InlineData(SdrTransfer.Srgb, 80f)]
    [InlineData(SdrTransfer.Srgb, 203f)]
    [InlineData(SdrTransfer.Srgb, 500f)]
    [InlineData(SdrTransfer.Gamma22, 80f)]
    [InlineData(SdrTransfer.Gamma22, 203f)]
    [InlineData(SdrTransfer.Gamma22, 500f)]
    public void Without_a_table_the_output_is_SDR_inside_HDR(SdrTransfer transfer, float paperWhite)
    {
        var rig = Rig;
        var greys = Patterns.Greys(256, 16);
        var noise = Patterns.Random(256, 64, 11);
        var settings = Targets.Shader(1000, paperWhite, transfer);
        using var grey = new Conversion(rig, greys, settings);
        using var random = new Conversion(rig, noise, settings);

        var greyOut = grey.Run();
        var randomOut = random.Run();

        // Whatever the peak and TrueHDR's own settings, and switched on or off, the picture is the same one.
        HdrSettings[] others =
        [
            Targets.Shader(400, paperWhite, transfer),
            Targets.Shader(2000, paperWhite, transfer),
            Targets.Shader(2000, paperWhite, transfer) with { Enabled = false },
            Targets.Shader(2000, paperWhite, transfer) with { MiddleGrey = 100, Contrast = 50, Saturation = -50 },
        ];
        foreach (var other in others)
        {
            grey.Converter.Apply(other);
            random.Converter.Apply(other);
            Assert.Equal(greyOut, grey.Run());
            Assert.Equal(randomOut, random.Run());
        }

        // Grey stays grey, and is the grey the standard formulas give, written out here without ShaderReference.
        long exact = 0, off = 0;
        for (var i = 0; i < greyOut.Length; i++)
        {
            Rgb10A2.Unpack(greyOut[i], out var r, out var g, out var b, out var a);
            Assert.True(r == g && g == b, $"grey {greys.Pixels[i] & 0xFF} came out as ({r}, {g}, {b})");
            Assert.Equal(Rgb10A2.OpaqueAlpha, a);

            var encoded = (greys.Pixels[i] & 0xFF) / 255.0;
            var linear = transfer == SdrTransfer.Gamma22 ? Math.Pow(encoded, 2.2) : TransferFunctions.SrgbDecode(encoded);
            var expected = Rgb10A2.Quantize(TransferFunctions.PqEncode(linear * paperWhite));
            var d = Math.Abs((int)r - (int)expected);
            Assert.True(d <= 1, $"grey {greys.Pixels[i] & 0xFF}: {r}, expected {expected}");
            exact += d == 0 ? 1 : 0;
            off += d;
        }

        // Black is code 0 and SDR white is paper white's code, not one either side.
        Rgb10A2.Unpack(greyOut[0], out var black, out _, out _, out _);
        Rgb10A2.Unpack(greyOut[255], out var white, out _, out _, out _);
        Assert.Equal(0u, black);
        Assert.Equal(Rgb10A2.Quantize(TransferFunctions.PqEncode(paperWhite)), white);

        var difference = Expected.Compare(Expected.Convert(noise, ShaderTransferParameters.From(settings)), randomOut);
        Assert.True(difference.Largest <= 1 && difference.WrongAlpha == 0, difference.ToString());
        Log($"{rig.DeviceName}, {transfer}, paper white {paperWhite}: greys {exact} of {greyOut.Length} exact, {off} off by one; random pixels {difference}");
    }
}
