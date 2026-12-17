using NvHdrVk.Core.Color;
using NvHdrVk.Core.Settings;
using NvVkCommon.Core.Color;

namespace NvHdrVk.Core.TrueHdr;

/// <summary>
/// How a peak above 1,000 nits is had from TrueHDR, which writes nothing brighter. Asked for a higher peak, the effect
/// shapes its picture for that peak and then cuts it off at 1,000 nits: at 2,000 every grey from 247 up comes out the
/// same, and the highlights are flat (measured with SDK 1.3.0, through the VFX SDK and through NGX alike).
/// <para>
/// Its picture does scale. For half the peak and half the middle grey it writes half the light, to within one 10-bit
/// code (the tests hold it to that), and what a higher peak gives below the cut is what 1,000 gives multiplied up. So
/// for a peak above <see cref="EffectMaxPeakNits"/> the effect is asked for that much and for a middle grey lower in
/// the same proportion, and the picture it writes is multiplied by <see cref="Gain"/> in linear light.
/// </para>
/// <para>
/// Only peak and middle grey are scaled. With the saturation turned up, a few strongly saturated colours come out a
/// little differently than the effect would write them at the higher peak (it saturates more at lower luminance).
/// </para>
/// </summary>
/// <param name="EffectPeakNits">The Luminance the effect is given: the settings' peak, and no more than <see cref="EffectMaxPeakNits"/>.</param>
/// <param name="EffectMiddleGrey">
/// The MiddleGray the effect is given: the settings' divided by <see cref="Gain"/>, to the nearest whole number and no
/// less than the effect takes. So above 1,000 nits the middle grey moves in steps of <see cref="Gain"/>, and its
/// least is <see cref="HdrLimits.MinMiddleGrey"/> times that.
/// </param>
/// <param name="Gain">What the effect's picture is multiplied by, in linear light: 1 up to a peak of 1,000 nits.</param>
public readonly record struct TrueHdrScale(int EffectPeakNits, int EffectMiddleGrey, double Gain)
{
    /// <summary>The brightest the effect writes, whatever it is asked for.</summary>
    public const int EffectMaxPeakNits = 1000;

    private const int Codes = (int)Rgb10A2.MaxCode + 1;

    /// <summary>A middle grey halfway between two whole numbers is the lower one, and this near to halfway counts as halfway: 50 at 1,010 nits is 50.</summary>
    private const double HalfwayTolerance = 1e-9;

    /// <summary>The effect's picture is used as it is written.</summary>
    public bool IsIdentity => Gain == 1.0;

    /// <summary>
    /// The middle grey the picture has, in the settings' numbers: the settings' own up to a peak of 1,000 nits, and
    /// above that the nearest to it the effect's steps and its least allow, as a whole number. Settings with this
    /// middle grey ask for the same picture, which is how a table is named (<see cref="TrueHdrTableKey.Of"/>).
    /// </summary>
    public int MiddleGrey => IsIdentity
        ? EffectMiddleGrey
        : (int)Math.Clamp(Math.Ceiling((EffectMiddleGrey * Gain) - 0.5 - HalfwayTolerance), HdrLimits.MinMiddleGrey, HdrLimits.MaxMiddleGrey);

    /// <summary>The scale for the peak and middle grey of <paramref name="settings"/>, brought inside <see cref="HdrLimits"/> first.</summary>
    public static TrueHdrScale Of(in HdrSettings settings)
    {
        var clamped = settings.Clamped(null);
        if (clamped.PeakNits <= EffectMaxPeakNits)
        {
            return new TrueHdrScale(clamped.PeakNits, clamped.MiddleGrey, 1.0);
        }

        var gain = clamped.PeakNits / (double)EffectMaxPeakNits;
        var grey = Math.Round(clamped.MiddleGrey / gain, MidpointRounding.AwayFromZero);
        return new TrueHdrScale(EffectMaxPeakNits, (int)Math.Clamp(grey, HdrLimits.MinMiddleGrey, HdrLimits.MaxMiddleGrey), gain);
    }

    /// <summary>The 10-bit PQ code of <see cref="Gain"/> times the light of <paramref name="code"/>.</summary>
    public uint Scaled(uint code) =>
        IsIdentity ? code & Rgb10A2.MaxCode : Rgb10A2.Quantize(TransferFunctions.PqEncode(TransferFunctions.PqDecode(Rgb10A2.Dequantize(code)) * Gain));

    /// <summary>
    /// Multiplies a picture of <c>A2B10G10R10</c> words in BT.2020 PQ, as the effect writes it, by <see cref="Gain"/>,
    /// in place: each channel on its own, which keeps a colour's hue. Alpha is left as it is. Nothing is done where
    /// <see cref="IsIdentity"/>.
    /// </summary>
    public void Apply(Span<uint> words)
    {
        if (IsIdentity)
        {
            return;
        }

        // A channel has 1,024 values, so the curve is worked out once for each and looked up from there.
        Span<uint> scaled = stackalloc uint[Codes];
        for (var code = 0; code < Codes; code++)
        {
            scaled[code] = Scaled((uint)code);
        }

        for (var i = 0; i < words.Length; i++)
        {
            var word = words[i];
            words[i] = (word & 0xC000_0000u)
                | scaled[(int)(word & Rgb10A2.MaxCode)]
                | (scaled[(int)((word >> 10) & Rgb10A2.MaxCode)] << 10)
                | (scaled[(int)((word >> 20) & Rgb10A2.MaxCode)] << 20);
        }
    }
}
