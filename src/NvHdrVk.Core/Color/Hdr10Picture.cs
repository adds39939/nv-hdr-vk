using NvVkCommon.Core.Color;

namespace NvHdrVk.Core.Color;

/// <summary>What an HDR10 picture asks of a display, in nits.</summary>
/// <param name="MeanLuminance">The mean of every pixel's luminance (CIE Y).</param>
/// <param name="PeakLuminance">The luminance of the brightest pixel.</param>
/// <param name="MaxChannel">The largest single channel of any pixel: what HDR10 metadata calls MaxCLL for a picture.</param>
/// <param name="MeanMaxChannel">The mean over pixels of each pixel's largest channel: MaxFALL's measure for a picture.</param>
public readonly record struct Hdr10PictureLevels(double MeanLuminance, double PeakLuminance, double MaxChannel, double MeanMaxChannel);

/// <summary>
/// Pictures in HDR10's signal (BT.2020 primaries, PQ) packed as <see cref="Rgb10A2"/>: what TrueHDR and the shader
/// converter write. Measuring them and repacking them for files, for tools and tests; nothing here is per-frame work
/// in a game.
/// </summary>
public static class Hdr10Picture
{
    private static readonly double[] _nits = NitsByCode();

    private static double[] NitsByCode()
    {
        var table = new double[Rgb10A2.MaxCode + 1];
        for (var code = 0u; code <= Rgb10A2.MaxCode; code++)
        {
            table[code] = TransferFunctions.PqDecode(Rgb10A2.Dequantize(code));
        }

        return table;
    }

    /// <summary>The light a full-range 10-bit PQ code stands for, in nits.</summary>
    public static double NitsOf(uint code) => _nits[code & Rgb10A2.MaxCode];

    /// <summary>The luminance of one packed pixel, in nits.</summary>
    public static double LuminanceOf(uint pixel)
    {
        var (red, green, blue) = ColorMatrices.Bt2020Luminance;
        return (red * _nits[pixel & Rgb10A2.MaxCode]) + (green * _nits[(pixel >> 10) & Rgb10A2.MaxCode]) + (blue * _nits[(pixel >> 20) & Rgb10A2.MaxCode]);
    }

    /// <summary>Measures a picture. An empty one measures zero.</summary>
    public static Hdr10PictureLevels Measure(ReadOnlySpan<uint> pixels)
    {
        if (pixels.IsEmpty)
        {
            return default;
        }

        var (weightRed, weightGreen, weightBlue) = ColorMatrices.Bt2020Luminance;
        var nits = _nits;
        double sum = 0, peak = 0, sumMax = 0;
        var maxCode = 0u;
        foreach (var pixel in pixels)
        {
            var r = pixel & Rgb10A2.MaxCode;
            var g = (pixel >> 10) & Rgb10A2.MaxCode;
            var b = (pixel >> 20) & Rgb10A2.MaxCode;
            var luminance = (weightRed * nits[r]) + (weightGreen * nits[g]) + (weightBlue * nits[b]);
            sum += luminance;
            peak = Math.Max(peak, luminance);

            // PQ rises with its code, so the largest channel is the one with the largest code.
            var largest = Math.Max(r, Math.Max(g, b));
            sumMax += nits[largest];
            maxCode = Math.Max(maxCode, largest);
        }

        return new Hdr10PictureLevels(sum / pixels.Length, peak, nits[maxCode], sumMax / pixels.Length);
    }

    /// <summary>
    /// Unpacks a picture to 16-bit samples, three a pixel (red, green, blue), each 10-bit code scaled to the full 16
    /// bits: what a 16-bit PNG holds and what FFmpeg reads as <c>rgb48</c>.
    /// </summary>
    public static void ToRgb48(ReadOnlySpan<uint> pixels, Span<ushort> rgb)
    {
        if (rgb.Length < (long)pixels.Length * 3)
        {
            throw new ArgumentException($"{pixels.Length} pixels need {(long)pixels.Length * 3} samples; there is room for {rgb.Length}.", nameof(rgb));
        }

        for (var i = 0; i < pixels.Length; i++)
        {
            var pixel = pixels[i];
            rgb[i * 3] = Widen(pixel & Rgb10A2.MaxCode);
            rgb[(i * 3) + 1] = Widen((pixel >> 10) & Rgb10A2.MaxCode);
            rgb[(i * 3) + 2] = Widen((pixel >> 20) & Rgb10A2.MaxCode);
        }
    }

    /// <summary>A 10-bit code as the nearest 16-bit one for the same signal; <see cref="Narrow"/> gives the code back.</summary>
    public static ushort Widen(uint code) => (ushort)((((code & Rgb10A2.MaxCode) * 65535u) + 511u) / 1023u);

    /// <summary>A 16-bit sample as the nearest 10-bit code.</summary>
    public static uint Narrow(ushort sample) => ((sample * 1023u) + 32767u) / 65535u;
}
