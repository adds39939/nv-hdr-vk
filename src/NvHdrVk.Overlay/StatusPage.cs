using NvVkCommon.Overlay;

namespace NvHdrVk.Overlay;

/// <summary>The status page: the game, its picture and what it is turned into, and what that costs.</summary>
internal sealed class StatusPage(HdrMenu menu) : MenuPage("Status")
{
    public override void Draw(MenuPen pen)
    {
        var status = menu.Status;
        Span<byte> buffer = stackalloc byte[128];

        // The values in one column, clear of the longest label.
        var column = pen.Column("Added to a present"u8);

        if (!menu.Game.IsEmpty)
        {
            pen.Line("Game"u8, menu.Game.Text, column);
        }

        var line = new LineWriter(buffer);
        line.Add(status.Width);
        line.Add(" x "u8);
        line.Add(status.Height);
        pen.Line("Picture"u8, line, column);

        if (!menu.Source.IsEmpty)
        {
            pen.Line("From"u8, menu.Source.Text, column);
        }

        if (!menu.Target.IsEmpty)
        {
            pen.Line("To"u8, menu.Target.Text, column);
        }

        pen.Line("TrueHDR"u8, !status.Converting ? "no"u8 : status.TrueHdr switch
        {
            TrueHdrState.Converting => "converting"u8,
            TrueHdrState.SwitchedOff => "switched off"u8,
            TrueHdrState.Waiting => "its table is on its way"u8,
            _ => "not available"u8,
        }, column);
        if (status.PresentMedianNs > 0)
        {
            line = new LineWriter(buffer);
            line.Add(status.PresentMedianNs / 1000.0, 1);
            line.Add(" µs at the median, "u8);
            line.Add(status.PresentHighNs / 1000.0, 1);
            line.Add(" µs at the 99th percentile"u8);
            pen.Line("Added to a present"u8, line, column);
        }

        if (status.FramesPerSecond > 0f)
        {
            line = new LineWriter(buffer);
            line.Add(status.FramesPerSecond, 0);
            pen.Line("Frames a second"u8, line, column);
        }

        if (status.GpuMemoryBytes > 0)
        {
            line = new LineWriter(buffer);
            line.Add(status.GpuMemoryBytes / (1024 * 1024));
            line.Add(" MiB"u8);
            pen.Line("GPU memory"u8, line, column);
        }

        if ((!status.Converting || status.TrueHdr == TrueHdrState.Unavailable) && !menu.Reason.IsEmpty)
        {
            pen.Separator();
            PicturePage.Reason(pen, menu);
        }
    }
}
