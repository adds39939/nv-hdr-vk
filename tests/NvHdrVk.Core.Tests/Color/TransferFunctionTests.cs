using NvHdrVk.Core.Color;
using NvHdrVk.Core.Settings;
using NvVkCommon.Core.Color;

namespace NvHdrVk.Core.Tests.Color;

/// <summary>What is made of the transfer functions here: the functions themselves are nv-vk-common's, and tested there.</summary>
public class TransferFunctionTests
{
    /// <summary>203 nits is HDR reference white.</summary>
    [Theory]
    [InlineData(100, 520)]
    [InlineData(203, 594)]
    [InlineData(1000, 769)]
    [InlineData(10000, 1023)]
    public void Pq_ten_bit_codes(double nits, uint code) => Assert.Equal(code, Rgb10A2.Quantize(TransferFunctions.PqEncode(nits)));

    [Fact]
    public void Gamma_22_is_a_pure_power_and_differs_from_srgb_in_the_shadows()
    {
        Assert.Equal(Math.Pow(0.5, 2.2), SdrCurve.Decode(SdrTransfer.Gamma22, 0.5), 12);
        Assert.Equal(0.5, SdrCurve.Encode(SdrTransfer.Gamma22, Math.Pow(0.5, 2.2)), 12);
        Assert.Equal(TransferFunctions.SrgbDecode(0.5), SdrCurve.Decode(SdrTransfer.Srgb, 0.5));

        // The reason the setting exists: near black a 2.2 power is darker than piecewise sRGB.
        Assert.True(SdrCurve.Decode(SdrTransfer.Gamma22, 0.05) < SdrCurve.Decode(SdrTransfer.Srgb, 0.05));
        Assert.Equal(1.0, SdrCurve.Decode(SdrTransfer.Gamma22, 1.0), 12);
        Assert.Equal(0.0, SdrCurve.Decode(SdrTransfer.Gamma22, 0.0), 12);
    }
}
