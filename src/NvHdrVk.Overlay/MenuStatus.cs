namespace NvHdrVk.Overlay;

/// <summary>
/// The numbers of the status page. The host fills them in before a frame of the menu; they cost it nothing to keep
/// up to date. The page's words (the formats, why the picture is not converted) are in <see cref="MenuModel"/>.
/// </summary>
public struct MenuStatus : IEquatable<MenuStatus>
{
    /// <summary>The picture's size in pixels.</summary>
    public int Width { get; set; }

    public int Height { get; set; }

    /// <summary>The picture is being converted. False: <see cref="MenuModel.Reason"/> says why not.</summary>
    public bool Converting { get; set; }

    /// <summary>Where TrueHDR is with the picture, while it is converted.</summary>
    public TrueHdrState TrueHdr { get; set; }

    /// <summary>What the conversion adds to a present on the game's thread, at the median, in nanoseconds. 0: not known.</summary>
    public long PresentMedianNs { get; set; }

    /// <summary>The same at the 99th percentile.</summary>
    public long PresentHighNs { get; set; }

    /// <summary>Presents a second, over the last second or so. 0: not known.</summary>
    public float FramesPerSecond { get; set; }

    /// <summary>The GPU memory the game's process has, in bytes. 0: not known.</summary>
    public long GpuMemoryBytes { get; set; }

    public static bool operator ==(MenuStatus left, MenuStatus right) => left.Equals(right);

    public static bool operator !=(MenuStatus left, MenuStatus right) => !left.Equals(right);

    public readonly bool Equals(MenuStatus other) =>
        Width == other.Width && Height == other.Height && Converting == other.Converting && TrueHdr == other.TrueHdr
        && PresentMedianNs == other.PresentMedianNs && PresentHighNs == other.PresentHighNs
        && FramesPerSecond.Equals(other.FramesPerSecond) && GpuMemoryBytes == other.GpuMemoryBytes;

    public override readonly bool Equals(object? obj) => obj is MenuStatus other && Equals(other);

    public override readonly int GetHashCode() => HashCode.Combine(Width, Height, Converting, TrueHdr, PresentMedianNs, PresentHighNs, FramesPerSecond, GpuMemoryBytes);
}
