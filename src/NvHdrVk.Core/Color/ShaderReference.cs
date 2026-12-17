using NvHdrVk.Core.Settings;
using NvVkCommon.Core.Color;

namespace NvHdrVk.Core.Color;

/// <summary>What the shader is set to for a picture it does not convert, taken from a settings snapshot.</summary>
public readonly record struct ShaderTransferParameters(SdrTransfer Transfer, double PaperWhiteNits)
{
    /// <summary>The parameters a settings snapshot asks for.</summary>
    public static ShaderTransferParameters From(in HdrSettings settings) => new(settings.SdrTransfer, settings.PaperWhiteNits);
}

/// <summary>
/// What the shader writes for a picture it does not look up in TrueHDR's table, on the CPU in double precision: SDR
/// placed inside the HDR signal, unchanged otherwise. The GLSL implements exactly this and is tested against it to
/// within one 10-bit code.
/// <para>
/// Steps: decode the SDR signal (sRGB or gamma 2.2) to linear BT.709; convert to BT.2020; scale so SDR white is the
/// paper white; PQ encode.
/// </para>
/// </summary>
public static class ShaderReference
{
    /// <summary>Encoded SDR red, green and blue (0 to 1) to BT.2020 luminance per channel in nits.</summary>
    public static void ToNits(double red, double green, double blue, in ShaderTransferParameters parameters, out double redNits, out double greenNits, out double blueNits)
    {
        var r = SdrCurve.Decode(parameters.Transfer, red);
        var g = SdrCurve.Decode(parameters.Transfer, green);
        var b = SdrCurve.Decode(parameters.Transfer, blue);

        var scale = parameters.PaperWhiteNits;
        ColorMatrices.Bt709ToBt2020.Transform(r, g, b, out var r2020, out var g2020, out var b2020);
        redNits = Math.Max(r2020, 0.0) * scale;
        greenNits = Math.Max(g2020, 0.0) * scale;
        blueNits = Math.Max(b2020, 0.0) * scale;
    }

    /// <summary>Encoded SDR red, green and blue (0 to 1) to BT.2020 PQ signals (0 to 1).</summary>
    public static void Convert(double red, double green, double blue, in ShaderTransferParameters parameters, out double pqRed, out double pqGreen, out double pqBlue)
    {
        ToNits(red, green, blue, parameters, out var rn, out var gn, out var bn);
        pqRed = TransferFunctions.PqEncode(rn);
        pqGreen = TransferFunctions.PqEncode(gn);
        pqBlue = TransferFunctions.PqEncode(bn);
    }

    /// <summary>An 8-bit SDR pixel to the packed 10-bit HDR10 pixel the converter writes (opaque alpha).</summary>
    public static uint ConvertPixel(byte red, byte green, byte blue, in ShaderTransferParameters parameters)
    {
        Convert(red / 255.0, green / 255.0, blue / 255.0, parameters, out var r, out var g, out var b);
        return Rgb10A2.Pack(Rgb10A2.Quantize(r), Rgb10A2.Quantize(g), Rgb10A2.Quantize(b));
    }

    /// <summary>A 10-bit SDR pixel (each channel 0 to 1023) to the packed 10-bit HDR10 pixel the converter writes.</summary>
    public static uint ConvertPixel10(int red, int green, int blue, in ShaderTransferParameters parameters)
    {
        Convert(red / 1023.0, green / 1023.0, blue / 1023.0, parameters, out var r, out var g, out var b);
        return Rgb10A2.Pack(Rgb10A2.Quantize(r), Rgb10A2.Quantize(g), Rgb10A2.Quantize(b));
    }

    /// <summary>
    /// The 8-bit value whose entry of a table (<c>TrueHdrTable</c>, one entry for every 8-bit colour) a 10-bit SDR
    /// channel is looked up in: the nearest, as the shader's <c>encoded * 255 + 0.5</c> finds it. No 10-bit value is
    /// half-way between two.
    /// </summary>
    public static byte TableIndexOf10(int value) => (byte)((Math.Clamp(value, 0, 1023) * 255.0 / 1023.0) + 0.5);
}
