using System.Globalization;
using NvHdrVk.Core.Settings;

namespace NvHdrVk.Core.TrueHdr;

/// <summary>
/// What a TrueHDR table is a table of: the four settings that change the picture. Debanding is not one of
/// them (it changes no pixel), and nothing else in the settings reaches TrueHDR.
/// Two snapshots of the settings with the same key are converted by the same table.
/// </summary>
/// <param name="PeakNits">The settings' peak: TrueHDR's Luminance up to 1,000 nits, and beyond that what its picture is multiplied up to (<see cref="TrueHdrScale"/>).</param>
/// <param name="MiddleGrey">
/// The middle grey the picture has, in the settings' numbers: TrueHDR's MiddleGray up to a peak of 1,000 nits, and
/// above that <see cref="TrueHdrScale.MiddleGrey"/>, which moves in steps.
/// </param>
/// <param name="Contrast">The settings' contrast, -100 to 100 (TrueHDR's Contrast is <see cref="HdrLimits.TrueHdrNeutral"/> more).</param>
/// <param name="Saturation">The settings' saturation, -100 to 100 (TrueHDR's Saturation is <see cref="HdrLimits.TrueHdrNeutral"/> more).</param>
public readonly record struct TrueHdrTableKey(int PeakNits, int MiddleGrey, int Contrast, int Saturation)
{
    /// <summary>
    /// The key of <paramref name="settings"/>: the four as the table's builder is given them, which is inside
    /// <see cref="HdrLimits"/> whatever the snapshot holds (as <see cref="HdrSettings.Clamped"/> brings them), in the
    /// settings' numbers (<see cref="TrueHdrContrast"/> and <see cref="TrueHdrSaturation"/> are TrueHDR's). Above a
    /// peak of 1,000 nits several middle greys come to one picture, and they have one key: the table is built once.
    /// </summary>
    public static TrueHdrTableKey Of(in HdrSettings settings)
    {
        var clamped = settings.Clamped(null);
        return new TrueHdrTableKey(clamped.PeakNits, TrueHdrScale.Of(clamped).MiddleGrey, clamped.Contrast, clamped.Saturation);
    }

    /// <summary>True when every value is one the settings take. A key made by <see cref="Of"/> always is.</summary>
    public bool IsValid =>
        PeakNits is >= HdrLimits.MinPeakNits and <= HdrLimits.MaxPeakNits
        && MiddleGrey is >= HdrLimits.MinMiddleGrey and <= HdrLimits.MaxMiddleGrey
        && Contrast is >= HdrLimits.MinContrast and <= HdrLimits.MaxContrast
        && Saturation is >= HdrLimits.MinSaturation and <= HdrLimits.MaxSaturation;

    /// <summary>TrueHDR's own Contrast, 0 to 200: what the effect is given, and what a table's name and file hold.</summary>
    public int TrueHdrContrast => Contrast + HdrLimits.TrueHdrNeutral;

    /// <summary>TrueHDR's own Saturation, 0 to 200: what the effect is given, and what a table's name and file hold.</summary>
    public int TrueHdrSaturation => Saturation + HdrLimits.TrueHdrNeutral;

    /// <summary>The key whose TrueHDR numbers are these: the way back from <see cref="TrueHdrContrast"/> and <see cref="TrueHdrSaturation"/>.</summary>
    public static TrueHdrTableKey FromTrueHdr(int peakNits, int middleGrey, int contrast, int saturation) =>
        new(peakNits, middleGrey, contrast - HdrLimits.TrueHdrNeutral, saturation - HdrLimits.TrueHdrNeutral);

    /// <summary>
    /// The name of this key's table in the cache, e.g. <c>truehdr-p1000-m50-c100-s100.tbl</c>: the peak and middle
    /// grey as the settings have them, contrast and saturation in TrueHDR's own numbers. The same on every machine
    /// and in every culture, and made of lower-case letters, digits, dots and dashes only.
    /// </summary>
    public string FileName => string.Create(
        CultureInfo.InvariantCulture,
        $"truehdr-p{PeakNits}-m{MiddleGrey}-c{TrueHdrContrast}-s{TrueHdrSaturation}{TrueHdrTableFile.Extension}");

    /// <summary><paramref name="settings"/> with this key's four values: what the table's builder is given.</summary>
    public HdrSettings ApplyTo(in HdrSettings settings) =>
        settings with { PeakNits = PeakNits, MiddleGrey = MiddleGrey, Contrast = Contrast, Saturation = Saturation };

    /// <summary>The key as words for a sentence, in the settings' numbers: "peak 1000, middle grey 50, contrast 0, saturation 0".</summary>
    public override string ToString() => string.Create(
        CultureInfo.InvariantCulture,
        $"peak {PeakNits}, middle grey {MiddleGrey}, contrast {Contrast}, saturation {Saturation}");
}
