using NvHdrVk.Core.Settings;

namespace NvHdrVk.Core.Conversion;

/// <summary>The picture a converter is given: what the game renders.</summary>
/// <param name="Width">Pixels across.</param>
/// <param name="Height">Pixels down.</param>
/// <param name="Format">The format the game chose for its swapchain.</param>
/// <param name="ColorSpace">The colour space the game chose.</param>
public readonly record struct SourceDescription(int Width, int Height, PixelFormat Format, SurfaceColorSpace ColorSpace)
{
    /// <summary>An SDR picture a converter can take: 8 bits per channel, sRGB colour space, a real size.</summary>
    public bool IsConvertibleSdr => Width > 0 && Height > 0 && Format.Is8Bit() && ColorSpace == SurfaceColorSpace.SrgbNonlinear;
}

/// <summary>What a converter needs and what it does, so a pipeline can choose one without knowing which it has.</summary>
/// <param name="RequiresCuda">Needs an NVIDIA GPU, CUDA and the VFX SDK.</param>
/// <param name="AcceptsBlueFirst">Takes BGRA sources as they are; otherwise the pipeline reorders channels on the way in.</param>
/// <param name="LoadMayBlock">Becoming ready takes long enough (tens of milliseconds or more) that it must happen off the present thread.</param>
/// <param name="ReloadsOnResize">A new source size needs the converter loaded again.</param>
public readonly record struct HdrConverterCapabilities(
    bool RequiresCuda,
    bool AcceptsBlueFirst,
    bool LoadMayBlock,
    bool ReloadsOnResize);

/// <summary>
/// One way of turning an SDR picture into HDR10. This is only what every converter has in common; how frames are handed
/// over belongs to the level the converter works at (CUDA pointers for <c>TrueHdrEffect</c>, Vulkan images for the
/// pipeline's converters), and those interfaces extend this one in their own projects.
/// </summary>
public interface IHdrConverter : IDisposable
{
    HdrConverterCapabilities Capabilities { get; }

    /// <summary>
    /// False while the converter is still loading, and after it has failed. A pipeline uses another converter meanwhile:
    /// it never waits for this to turn true.
    /// </summary>
    bool IsReady { get; }

    /// <summary>
    /// Takes a new settings snapshot. Called on the thread that enqueues frames, between frames, whenever the snapshot
    /// changes; must be cheap and must not allocate. The snapshot has been clamped (<see cref="HdrSettings.IsValid"/>).
    /// </summary>
    void Apply(in HdrSettings settings);
}
