using NvHdrVk.Core.Settings;
using NvVkCommon.Core.Color;

namespace NvHdrVk.Core.Color;

/// <summary>The curve an SDR picture is decoded with, by the name the settings have for it (<see cref="SdrTransfer"/>).</summary>
public static class SdrCurve
{
    /// <summary>Encoded SDR to linear light.</summary>
    public static double Decode(SdrTransfer transfer, double encoded) => transfer switch
    {
        SdrTransfer.Gamma22 => TransferFunctions.GammaDecode(encoded, 2.2),
        _ => TransferFunctions.SrgbDecode(encoded),
    };

    /// <summary>Linear light to encoded SDR.</summary>
    public static double Encode(SdrTransfer transfer, double linear) => transfer switch
    {
        SdrTransfer.Gamma22 => TransferFunctions.GammaEncode(linear, 2.2),
        _ => TransferFunctions.SrgbEncode(linear),
    };
}
