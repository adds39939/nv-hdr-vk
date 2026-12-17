using System.Numerics;
using NvHdrVk.Core.Conversion;
using NvHdrVk.Core.Settings;
using NvHdrVk.Core.TrueHdr;
using NvVkCommon.Core.Color;
using NvVkCommon.Overlay;

namespace NvHdrVk.Overlay;

/// <summary>What the calibration page draws over the game's picture, while it is the page that is open.</summary>
public enum CalibrationPattern
{
    None = 0,

    /// <summary>
    /// A square at the peak setting inside a field at <see cref="HdrMenu.PatternFieldNits"/>: where the display
    /// shows no more than its own peak, the square is gone once the setting has reached it.
    /// </summary>
    Peak,

    /// <summary>
    /// TrueHDR's middle grey beside the middle grey of the desktop's own white: 203 nits of a picture is what a desktop
    /// that follows the colour-management protocol shows its own white windows at.
    /// </summary>
    Brightness,
}

/// <summary>Where TrueHDR is with a converted picture.</summary>
public enum TrueHdrState
{
    /// <summary>TrueHDR converts the picture.</summary>
    Converting = 0,

    /// <summary>Conversion is switched off: the picture is SDR inside HDR.</summary>
    SwitchedOff,

    /// <summary>TrueHDR's table for the settings is on its way: the picture is SDR inside HDR until it is there.</summary>
    Waiting,

    /// <summary>TrueHDR's table cannot be had: the picture is SDR inside HDR, and <see cref="HdrMenu.Reason"/> says why.</summary>
    Unavailable,
}

/// <summary>
/// nv-hdr-vk's menu: the picture's settings, the status, and the calibration with its patterns. The host puts the
/// settings in force into <see cref="Hdr"/> and <see cref="MenuModel.Overlay"/> before a frame of it, and afterwards
/// takes what the frame changed.
/// </summary>
public sealed class HdrMenu : MenuModel
{
    /// <summary>
    /// The luminance of the peak pattern's field: the most the peak can be set to. While the pattern shows, the host
    /// states it as the picture's peak, so that a desktop that fits pictures to the display by what they state does
    /// not cut the field down to the setting.
    /// </summary>
    public const float PatternFieldNits = HdrLimits.MaxPeakNits;

    /// <summary>The linear value of an sRGB-encoded half: what "middle grey" is of a white.</summary>
    public const float MiddleGreyOfWhite = 0.21404114f;

    public HdrMenu()
        : base("nv-hdr-vk", "Conversion on/off key", "As bright as paper white")
    {
        Enabled = MenuControl.Toggle("Enable", () => Hdr.Enabled, on => Hdr = Hdr with { Enabled = on });
        PeakNits = MenuControl.Slider("Peak brightness", HdrLimits.MinPeakNits, HdrLimits.MaxPeakNits, 10, () => Hdr.PeakNits, nits => Hdr = Hdr with { PeakNits = Whole(nits) }, unit: "nits");
        MiddleGrey = MenuControl.Slider("Middle grey", HdrLimits.MinMiddleGrey, HdrLimits.MaxMiddleGrey, 1, () => Hdr.MiddleGrey, nits => Hdr = Hdr with { MiddleGrey = Whole(nits) }, unit: "nits");
        Contrast = MenuControl.Slider("Contrast", HdrLimits.MinContrast, HdrLimits.MaxContrast, 1, () => Hdr.Contrast, percent => Hdr = Hdr with { Contrast = Whole(percent) }, unit: "%");
        Saturation = MenuControl.Slider("Saturation", HdrLimits.MinSaturation, HdrLimits.MaxSaturation, 1, () => Hdr.Saturation, percent => Hdr = Hdr with { Saturation = Whole(percent) }, unit: "%");
        Debanding = MenuControl.Toggle("Debanding", () => Hdr.Debanding, on => Hdr = Hdr with { Debanding = on });
        Compare = MenuControl.Choice("Compare", ["Off", "Split", "Side by side"], () => (int)Hdr.Compare, place => Hdr = Hdr with { Compare = (CompareMode)place });
        PatternChoice = MenuControl.Choice("Pattern", ["None", "Peak", "Brightness"], () => (int)Pattern, place => Pattern = (CalibrationPattern)place);
        Picture = new PicturePage(this);
        Details = new StatusPage(this);
        Calibrate = new CalibratePage(this);
        Show(Picture, Details, MenuSettings, Calibrate);
    }

    public MenuControl Enabled { get; }

    public MenuControl PeakNits { get; }

    public MenuControl MiddleGrey { get; }

    public MenuControl Contrast { get; }

    public MenuControl Saturation { get; }

    public MenuControl Debanding { get; }

    /// <summary>A <see cref="CompareMode"/>.</summary>
    public MenuControl Compare { get; }

    /// <summary>The pattern of the calibration page: a <see cref="CalibrationPattern"/>. Not a setting that is kept.</summary>
    public MenuControl PatternChoice { get; }

    /// <summary>The conversion's settings.</summary>
    public MenuPage Picture { get; }

    /// <summary>The status page.</summary>
    public MenuPage Details { get; }

    /// <summary>Matching the peak and the brightness to the display, by what the desktop says and by eye.</summary>
    public MenuPage Calibrate { get; }

    /// <summary>The conversion settings the menu shows. A change by the person is written here.</summary>
    public HdrSettings Hdr { get; set; } = HdrSettings.Default;

    /// <summary>The pattern chosen on the calibration page. It is drawn only while that page is open: <see cref="Showing"/>.</summary>
    public CalibrationPattern Pattern { get; set; }

    /// <summary>
    /// The pattern that is drawn over the picture now: the one chosen, while the calibration page is open and the
    /// picture is an HDR one.
    /// </summary>
    public CalibrationPattern Showing => ReferenceEquals(Page, Calibrate) && Status.Converting ? Pattern : CalibrationPattern.None;

    /// <summary>What the desktop says of the display the picture is on, where it says. The host fills it in.</summary>
    public DisplayLuminance Display { get; set; }

    /// <summary>The numbers of the status page. The host fills them in.</summary>
    public MenuStatus Status { get; set; }

    /// <summary>The picture the game presents: its format and colour space.</summary>
    public MenuLine Source { get; } = new();

    /// <summary>The picture that goes to the display.</summary>
    public MenuLine Target { get; } = new();

    /// <summary>Why the picture is not converted, when it is not.</summary>
    public MenuLine Reason { get; } = new();

    /// <summary>
    /// What the person can do about <see cref="Reason"/>, when there is something. A line of its own: the two
    /// together are longer than a line holds.
    /// </summary>
    public MenuLine Advice { get; } = new();

    /// <summary>The menu's white is the picture's paper white.</summary>
    public override float StandardWhiteNits => Hdr.PaperWhiteNits;

    /// <summary>
    /// The pattern, behind the menu and over the whole picture, which it blacks out: a display dims a picture that
    /// is bright all over, and what is measured by eye is a patch. The patches are in the middle of the wider of
    /// the two parts of the picture beside the menu, so that the menu, which lets through some of what is behind
    /// it, is over black.
    /// </summary>
    public override void DrawBehind(MenuBackdrop behind)
    {
        var pattern = Showing;
        if (pattern == CalibrationPattern.None)
        {
            return;
        }

        var centre = new Vector2((behind.Left + behind.Right) / 2f, behind.Picture.Y / 2f);
        var unit = MathF.Min(behind.Right - behind.Left, behind.Picture.Y);
        behind.Black();
        if (pattern == CalibrationPattern.Peak)
        {
            var outer = new Vector2(unit * 0.25f);
            var inner = new Vector2(unit * 0.125f);
            behind.Patch(centre - outer, centre + outer, PatternFieldNits);
            behind.Patch(centre - inner, centre + inner, Hdr.PeakNits);
        }
        else
        {
            // The desktop's own white is so many nits of a picture (203, or kwinrc's for a Proton game on KDE): its
            // middle grey beside TrueHDR's, which has no white of its own to set. TrueHDR's is the one its picture has:
            // above a peak of 1,000 nits not every middle grey the slider names can be had.
            var half = new Vector2(unit * 0.18f, unit * 0.2f);
            var apart = new Vector2(unit * 0.2f, 0f);
            behind.Patch(centre - apart - half, centre - apart + half, Display.PictureReference * MiddleGreyOfWhite);
            behind.Patch(centre + apart - half, centre + apart + half, TrueHdrScale.Of(Hdr).MiddleGrey);
        }
    }

    private static int Whole(float value) => (int)MathF.Round(value);
}
