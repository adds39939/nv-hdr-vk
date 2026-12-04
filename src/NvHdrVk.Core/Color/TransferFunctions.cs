using NvHdrVk.Core.Settings;

namespace NvHdrVk.Core.Color;

/// <summary>
/// The transfer functions the converters use, in double precision: the CPU reference every GPU result is judged
/// against. "Encoded" and "signal" values are 0 to 1; linear SDR values are 0 to 1 relative to SDR white; HDR luminance
/// is in nits (cd/m2).
/// </summary>
public static class TransferFunctions
{
    /// <summary>The largest luminance PQ can state.</summary>
    public const double PqPeakNits = 10000.0;

    // SMPTE ST 2084 (also BT.2100 table 4), as exact rationals.
    private const double PqM1 = 2610.0 / 16384.0;
    private const double PqM2 = 2523.0 / 4096.0 * 128.0;
    private const double PqC1 = 3424.0 / 4096.0;
    private const double PqC2 = 2413.0 / 4096.0 * 32.0;
    private const double PqC3 = 2392.0 / 4096.0 * 32.0;

    /// <summary>IEC 61966-2-1 sRGB decoding: the piecewise curve, not a pure power.</summary>
    public static double SrgbDecode(double encoded)
    {
        encoded = Math.Clamp(encoded, 0.0, 1.0);
        return encoded <= 0.04045 ? encoded / 12.92 : Math.Pow((encoded + 0.055) / 1.055, 2.4);
    }

    public static double SrgbEncode(double linear)
    {
        linear = Math.Clamp(linear, 0.0, 1.0);
        return linear <= 0.0031308 ? linear * 12.92 : (1.055 * Math.Pow(linear, 1.0 / 2.4)) - 0.055;
    }

    /// <summary>A pure power curve: what a display that treats SDR as gamma 2.2 does.</summary>
    public static double GammaDecode(double encoded, double gamma) => Math.Pow(Math.Clamp(encoded, 0.0, 1.0), gamma);

    public static double GammaEncode(double linear, double gamma) => Math.Pow(Math.Clamp(linear, 0.0, 1.0), 1.0 / gamma);

    /// <summary>Encoded SDR to linear light by the curve the settings name.</summary>
    public static double Decode(SdrTransfer transfer, double encoded) => transfer switch
    {
        SdrTransfer.Gamma22 => GammaDecode(encoded, 2.2),
        _ => SrgbDecode(encoded),
    };

    public static double Encode(SdrTransfer transfer, double linear) => transfer switch
    {
        SdrTransfer.Gamma22 => GammaEncode(linear, 2.2),
        _ => SrgbEncode(linear),
    };

    /// <summary>PQ inverse EOTF: luminance in nits (clamped to 0 to 10,000) to a signal of 0 to 1.</summary>
    public static double PqEncode(double nits)
    {
        var y = Math.Clamp(nits, 0.0, PqPeakNits) / PqPeakNits;
        var p = Math.Pow(y, PqM1);
        return Math.Pow((PqC1 + (PqC2 * p)) / (1.0 + (PqC3 * p)), PqM2);
    }

    /// <summary>PQ EOTF: a signal of 0 to 1 to luminance in nits.</summary>
    public static double PqDecode(double signal)
    {
        var e = Math.Pow(Math.Clamp(signal, 0.0, 1.0), 1.0 / PqM2);
        var numerator = Math.Max(e - PqC1, 0.0);
        return PqPeakNits * Math.Pow(numerator / (PqC2 - (PqC3 * e)), 1.0 / PqM1);
    }
}
