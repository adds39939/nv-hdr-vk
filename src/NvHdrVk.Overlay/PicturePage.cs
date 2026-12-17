using NvVkCommon.Overlay;

namespace NvHdrVk.Overlay;

/// <summary>The conversion's settings, and the buttons that keep them; above them, for a game that is not converted, why.</summary>
internal sealed class PicturePage(HdrMenu menu)
    : MenuPage("Picture", menu.Enabled, menu.PeakNits, menu.MiddleGrey, menu.Contrast, menu.Saturation, menu.Debanding, menu.Compare)
{
    public override void Draw(MenuPen pen)
    {
        if (!menu.Status.Converting && !menu.Reason.IsEmpty)
        {
            Reason(pen, menu);
            pen.Separator();
        }

        pen.Controls(Controls);
        pen.Separator();
        pen.SaveRow();
        pen.Message();
    }

    /// <summary>Why the picture is not converted, and what the person can do about it where there is something.</summary>
    internal static void Reason(MenuPen pen, HdrMenu menu)
    {
        pen.Sentence(menu.Reason.Text);
        if (!menu.Advice.IsEmpty)
        {
            pen.Sentence(menu.Advice.Text);
        }
    }
}
