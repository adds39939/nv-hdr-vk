using System.Text.Json.Serialization;

namespace NvHdrVk.Core.Settings;

/// <summary>The curve an SDR picture is decoded with.</summary>
[JsonConverter(typeof(EnumNameConverter<SdrTransfer>))]
public enum SdrTransfer
{
    /// <summary>The piecewise IEC 61966-2-1 sRGB curve.</summary>
    Srgb = 0,

    /// <summary>A pure 2.2 power curve, as most SDR displays apply.</summary>
    Gamma22 = 1,
}

/// <summary>Showing TrueHDR's picture beside the SDR one, to judge one against the other.</summary>
[JsonConverter(typeof(EnumNameConverter<CompareMode>))]
public enum CompareMode
{
    Off = 0,

    /// <summary>The left half of the picture from the reference (SDR inside HDR), the right half converted.</summary>
    Split = 1,

    /// <summary>The whole picture twice, squeezed side by side.</summary>
    SideBySide = 2,
}

/// <summary>Where the menu sits on the picture.</summary>
[JsonConverter(typeof(EnumNameConverter<OverlayPosition>))]
public enum OverlayPosition
{
    TopLeft = 0,
    TopRight = 1,
    BottomLeft = 2,
    BottomRight = 3,
    Center = 4,
}
