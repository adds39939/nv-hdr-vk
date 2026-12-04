namespace NvHdrVk.Core.Telemetry;

[Flags]
public enum FrameEvents
{
    None = 0,

    /// <summary>TrueHDR was asked for and could not convert this frame: SDR was placed inside HDR instead.</summary>
    FellBack = 1,

    /// <summary>A new settings snapshot took effect with this frame.</summary>
    SettingsChanged = 2,

    /// <summary>The menu was drawn on this frame.</summary>
    MenuOpen = 4,
}

/// <summary>
/// One presented frame as the layer saw it. All times are ns on CLOCK_MONOTONIC; durations of 0 mean "not measured".
/// </summary>
public readonly record struct FrameRecord
{
    public long Frame { get; init; }

    /// <summary>When the game called present.</summary>
    public long PresentNs { get; init; }

    /// <summary>CPU time the layer added to the game's present call.</summary>
    public long LayerCpuNs { get; init; }

    /// <summary>GPU time of the conversion, from the first copy to the image being ready to present.</summary>
    public long ConvertGpuNs { get; init; }

    /// <summary>TrueHDR converted this frame; otherwise SDR was placed inside HDR as it was.</summary>
    public bool TrueHdr { get; init; }

    public int Width { get; init; }

    public int Height { get; init; }

    public FrameEvents Events { get; init; }
}

/// <summary>Receives frame records. Implementations used on the hot path must not allocate.</summary>
public interface ITelemetrySink
{
    void Write(in FrameRecord record);
}
