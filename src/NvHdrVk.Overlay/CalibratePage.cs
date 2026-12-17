using NvHdrVk.Core.Color;
using NvVkCommon.Overlay;

namespace NvHdrVk.Overlay;

/// <summary>
/// The calibration page: what the desktop says of the display, the pattern, and the settings the pattern is for,
/// which are the Picture page's own.
/// </summary>
internal sealed class CalibratePage(HdrMenu menu) : MenuPage("Calibrate", menu.PatternChoice, menu.PeakNits, menu.MiddleGrey)
{
    public override void Draw(MenuPen pen)
    {
        Span<byte> buffer = stackalloc byte[MenuLine.Capacity + 1];
        var display = menu.Display;
        if (display.IsKnown)
        {
            var line = new LineWriter(buffer);
            line.Add("The desktop shows "u8);
            line.Add(display.PictureReference, 0);
            line.Add(" nits of this picture at "u8);
            line.Add(display.ReferenceNits, 0);
            line.Add(" nits, and takes the display's peak to be "u8);
            line.Add(display.MaxNits, 0);
            line.Add(" nits: that is reached at "u8);
            line.Add(display.PeakInPictureNits, 0);
            line.Add(" nits here."u8);
            pen.Sentence(line);
            if (display.Compressed)
            {
                // KWin's peak for a Proton game, which it fits to the display's whatever the layer says.
                line = new LineWriter(buffer);
                line.Add("It takes this game's peak to be "u8);
                line.Add(display.PictureMaxNits, 0);
                line.Add(" nits, and fits that to the display's, mid-tones and all."u8);
                pen.Sentence(line);
            }

            if (display.PeakSetting is { } match && match != menu.Hdr.PeakNits)
            {
                if (pen.Button("Match the display"u8))
                {
                    menu.PeakNits.Set(match);
                }
            }
            else
            {
                pen.Sentence("Peak brightness matches the display."u8);
            }
        }
        else
        {
            pen.Sentence("The desktop does not say what the display shows. The Peak pattern finds it by eye."u8);
        }

        pen.Separator();
        if (menu.Status.Converting)
        {
            pen.Control(menu.PatternChoice);
        }
        else
        {
            pen.Sentence("The patterns need the picture in HDR."u8);
        }

        pen.Control(menu.PeakNits);
        pen.Control(menu.MiddleGrey);
        switch (menu.Showing)
        {
            case CalibrationPattern.Peak:
                pen.Sentence("Raise Peak brightness until the inner square is gone, then go back until it only just shows. If it never goes, the desktop is fitting the picture to the display itself: use what it says."u8);
                break;
            case CalibrationPattern.Brightness:
                pen.Sentence("Left: the middle grey of a white window on the desktop. Right: TrueHDR's middle grey."u8);
                break;
        }
    }
}
