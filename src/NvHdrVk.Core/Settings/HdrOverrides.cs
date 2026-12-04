namespace NvHdrVk.Core.Settings;

/// <summary>
/// A partial <see cref="HdrSettings"/>: each value is either stated or absent. The settings file's global section, a
/// game's profile, the <c>NV_HDR_VK_*</c> environment variables and live changes are all one of these, laid over the
/// defaults in that order.
/// </summary>
public sealed class HdrOverrides
{
    public bool? Enabled { get; set; }

    public int? PeakNits { get; set; }

    public int? MiddleGrey { get; set; }

    public int? Contrast { get; set; }

    public int? Saturation { get; set; }

    public bool? Debanding { get; set; }

    public float? PaperWhiteNits { get; set; }

    public SdrTransfer? SdrTransfer { get; set; }

    public CompareMode? Compare { get; set; }

    /// <summary>True when nothing is stated. A method, not a property, so that it is no part of the file's format.</summary>
    public bool IsEmpty() =>
        Enabled is null && PeakNits is null && MiddleGrey is null && Contrast is null && Saturation is null
        && Debanding is null && PaperWhiteNits is null && SdrTransfer is null && Compare is null;

    /// <summary>Every value stated, from a snapshot.</summary>
    public static HdrOverrides From(in HdrSettings settings) => new()
    {
        Enabled = settings.Enabled,
        PeakNits = settings.PeakNits,
        MiddleGrey = settings.MiddleGrey,
        Contrast = settings.Contrast,
        Saturation = settings.Saturation,
        Debanding = settings.Debanding,
        PaperWhiteNits = settings.PaperWhiteNits,
        SdrTransfer = settings.SdrTransfer,
        Compare = settings.Compare,
    };

    /// <summary><paramref name="settings"/> with the stated values replaced. Values are taken as they are: clamp afterwards.</summary>
    public HdrSettings ApplyTo(in HdrSettings settings) => settings with
    {
        Enabled = Enabled ?? settings.Enabled,
        PeakNits = PeakNits ?? settings.PeakNits,
        MiddleGrey = MiddleGrey ?? settings.MiddleGrey,
        Contrast = Contrast ?? settings.Contrast,
        Saturation = Saturation ?? settings.Saturation,
        Debanding = Debanding ?? settings.Debanding,
        PaperWhiteNits = PaperWhiteNits ?? settings.PaperWhiteNits,
        SdrTransfer = SdrTransfer ?? settings.SdrTransfer,
        Compare = Compare ?? settings.Compare,
    };

    public HdrOverrides Clone() => (HdrOverrides)MemberwiseClone();
}
