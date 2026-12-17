using System.Globalization;
using NvVkCommon.Core.Settings;

namespace NvHdrVk.Core.Settings;

/// <summary>
/// The ranges every setting is held to. TrueHDR's four are the SDK's own (nvVFXTrueHDR.h, confirmed by
/// <c>tools/sdk-probe</c>): it refuses a value outside them rather than clamping, so nothing outside them may reach it.
/// A peak above 1,000 nits is in its range and still does not reach it: the effect cuts its picture off there, so
/// such a peak is had by multiplying the picture for 1,000 (<see cref="TrueHdr.TrueHdrScale"/>). Contrast and
/// saturation are shown as the NVIDIA app shows RTX HDR's on Windows, from -100% to 100% with 0 neutral, and are
/// <see cref="TrueHdrNeutral"/> more when TrueHDR is given them (its own range is 0 to 200, 100 neutral).
/// </summary>
public static class HdrLimits
{
    public const int MinPeakNits = 400;
    public const int MaxPeakNits = 2000;

    public const int MinMiddleGrey = 10;
    public const int MaxMiddleGrey = 100;

    public const int MinContrast = -100;
    public const int MaxContrast = 100;

    public const int MinSaturation = -100;
    public const int MaxSaturation = 100;

    /// <summary>What is added to contrast and saturation to give TrueHDR its own numbers: 0% is its neutral 100.</summary>
    public const int TrueHdrNeutral = 100;

    /// <summary>SDR reference white inside the HDR signal. 80 is sRGB's, 203 is BT.2408's.</summary>
    public const float MinPaperWhiteNits = 80f;
    public const float MaxPaperWhiteNits = 500f;
}

/// <summary>
/// One immutable snapshot of everything the conversion is told. The present thread reads it; writers publish a new one.
/// TrueHDR converts. What is not converted (with <paramref name="Enabled"/> off, the left half of a comparison, and a
/// picture TrueHDR's table is not yet there for or cannot be had for) is SDR placed inside the HDR signal at
/// <paramref name="PaperWhiteNits"/>, unchanged otherwise.
/// </summary>
/// <param name="Enabled">Convert at all. Off, on an HDR swapchain, shows SDR inside HDR.</param>
/// <param name="PeakNits">The display's peak luminance: where TrueHDR's picture puts white, and the HDR metadata's peak.</param>
/// <param name="MiddleGrey">About the luminance of mid-grey in TrueHDR's picture, in nits. The brightness control.</param>
/// <param name="Contrast">TrueHDR's Contrast, in percent from -100 to 100, 0 being neutral.</param>
/// <param name="Saturation">TrueHDR's Saturation, in percent from -100 to 100, 0 being neutral.</param>
/// <param name="Debanding">
/// TrueHDR's debanding switch. With SDK 1.3.0 it changes no pixel of any picture tried and takes 40% to 60% of a
/// run's time, so it is off unless asked for.
/// </param>
/// <param name="PaperWhiteNits">The luminance SDR white is placed at where the picture is not converted.</param>
/// <param name="SdrTransfer">How an SDR picture that is not converted is decoded.</param>
/// <param name="Compare">Comparison view.</param>
public readonly record struct HdrSettings(
    bool Enabled,
    int PeakNits,
    int MiddleGrey,
    int Contrast,
    int Saturation,
    bool Debanding,
    float PaperWhiteNits,
    SdrTransfer SdrTransfer,
    CompareMode Compare)
{
    /// <summary>
    /// TrueHDR at its own neutral values, except the peak and debanding: the SDK's default peak is 650 nits, and 1,000
    /// is the most the effect itself writes; debanding, which the SDK has on, was measured to cost time and change
    /// nothing.
    /// </summary>
    public static HdrSettings Default { get; } = new(
        Enabled: true,
        PeakNits: 1000,
        MiddleGrey: 50,
        Contrast: 0,
        Saturation: 0,
        Debanding: false,
        PaperWhiteNits: 203f,
        SdrTransfer: SdrTransfer.Srgb,
        Compare: CompareMode.Off);

    /// <summary>True when every value is inside <see cref="HdrLimits"/> and every enum is a defined value.</summary>
    public bool IsValid => this == Clamped(null);

    /// <summary>
    /// The same settings with every number brought inside <see cref="HdrLimits"/>, anything that is not a number
    /// replaced by its default, and undefined enum values replaced by their defaults. Each change adds a sentence to
    /// <paramref name="notes"/>.
    /// </summary>
    public HdrSettings Clamped(ICollection<string>? notes)
    {
        var d = Default;
        return this with
        {
            PeakNits = Clamp(PeakNits, HdrLimits.MinPeakNits, HdrLimits.MaxPeakNits, "peakNits", notes),
            MiddleGrey = Clamp(MiddleGrey, HdrLimits.MinMiddleGrey, HdrLimits.MaxMiddleGrey, "middleGrey", notes),
            Contrast = Clamp(Contrast, HdrLimits.MinContrast, HdrLimits.MaxContrast, "contrast", notes),
            Saturation = Clamp(Saturation, HdrLimits.MinSaturation, HdrLimits.MaxSaturation, "saturation", notes),
            PaperWhiteNits = Clamp(PaperWhiteNits, HdrLimits.MinPaperWhiteNits, HdrLimits.MaxPaperWhiteNits, d.PaperWhiteNits, "paperWhiteNits", notes),
            SdrTransfer = Defined(SdrTransfer, d.SdrTransfer, "sdrTransfer", notes),
            Compare = Defined(Compare, d.Compare, "compare", notes),
        };
    }

    private static int Clamp(int value, int min, int max, string name, ICollection<string>? notes)
    {
        var clamped = Math.Clamp(value, min, max);
        if (clamped != value)
        {
            notes?.Add(string.Create(CultureInfo.InvariantCulture, $"hdr.{name} {value} is outside {min} to {max}; using {clamped}"));
        }

        return clamped;
    }

    private static float Clamp(float value, float min, float max, float fallback, string name, ICollection<string>? notes)
    {
        if (!float.IsFinite(value))
        {
            notes?.Add(string.Create(CultureInfo.InvariantCulture, $"hdr.{name} is not a number; using {fallback}"));
            return fallback;
        }

        var clamped = Math.Clamp(value, min, max);
        if (clamped != value)
        {
            notes?.Add(string.Create(CultureInfo.InvariantCulture, $"hdr.{name} {value} is outside {min} to {max}; using {clamped}"));
        }

        return clamped;
    }

    private static TEnum Defined<TEnum>(TEnum value, TEnum fallback, string name, ICollection<string>? notes)
        where TEnum : struct, Enum
    {
        if (Enum.IsDefined(value))
        {
            return value;
        }

        notes?.Add(string.Create(CultureInfo.InvariantCulture, $"hdr.{name} is not a known value; using {EnumNames.Of(fallback)}"));
        return fallback;
    }
}
