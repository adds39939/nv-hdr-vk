using NvHdrVk.Core.Settings;

namespace NvHdrVk.Core.Color;

/// <summary>
/// HDR10 static metadata (SMPTE ST 2086 mastering display plus content light levels), laid out as
/// <c>VkHdrMetadataEXT</c> wants it. Luminances are in nits. A compositor may shape its tone curve on these (KWin keys
/// on MaxCLL, then the mastering peak), so they are sent to match the peak the converter is set to.
/// </summary>
public readonly record struct Hdr10Metadata(
    Chromaticity Red,
    Chromaticity Green,
    Chromaticity Blue,
    Chromaticity White,
    float MaxLuminanceNits,
    float MinLuminanceNits,
    float MaxContentLightLevel,
    float MaxFrameAverageLightLevel)
{
    /// <summary>What an OLED-class mastering display states as its black level; also what frame-motion-plus sends on this desktop.</summary>
    public const float DefaultMinLuminanceNits = 0.0001f;

    /// <summary>
    /// The metadata of a picture that no TrueHDR table converts: SDR inside HDR, in which nothing is brighter than the
    /// paper white of <paramref name="settings"/>, so that is the peak declared. A compositor told more would make
    /// room for highlights that are not there, and on a display dimmer than that would squeeze the picture.
    /// </summary>
    public static Hdr10Metadata ForSdrInsideHdr(in HdrSettings settings) =>
        ForPeak((int)MathF.Ceiling(settings.PaperWhiteNits));

    /// <summary>
    /// BT.2020 primaries and D65 white, a mastering peak and MaxCLL of <paramref name="peakNits"/>, and MaxFALL not
    /// stated (0): the converter knows the brightest pixel it will write, not the frame average.
    /// </summary>
    public static Hdr10Metadata ForPeak(int peakNits)
    {
        var p = Primaries.Bt2020;
        return new Hdr10Metadata(p.Red, p.Green, p.Blue, p.White, peakNits, DefaultMinLuminanceNits, peakNits, 0f);
    }
}
