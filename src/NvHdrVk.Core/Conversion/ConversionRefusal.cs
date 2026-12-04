namespace NvHdrVk.Core.Conversion;

/// <summary>
/// Why a swapchain is not converted. Decided once, when the swapchain is created; a swapchain that is not converted is
/// created exactly as the game asked and the layer stays out of its way. The log, <c>nvhdr doctor</c> and the
/// menu show the code and the sentence.
/// </summary>
public enum ConversionRefusal
{
    /// <summary>Nothing stands in the way: the swapchain is converted.</summary>
    None = 0,

    /// <summary>The game asked for an HDR or wide-gamut colour space itself.</summary>
    GameIsHdr,

    /// <summary>The game's format is not RGBA or BGRA of 8 or 10 bits a channel.</summary>
    NotAnSdrFormat,

    /// <summary>More than one array layer (stereo).</summary>
    Layered,

    /// <summary>Swapchain flags or a present mode the layer's own images cannot honour (protected content, split-instance binding, shared presentable images).</summary>
    UnsupportedFlags,

    /// <summary>The swapchain's create info carries an extension structure the layer does not know, so what it asks for cannot be judged.</summary>
    UnknownStructure,

    /// <summary>The window is blended with what is behind it by its alpha, and HDR10 has two bits of alpha.</summary>
    Translucent,

    /// <summary>A size of nothing, or one beyond what an image can be.</summary>
    BadExtent,

    /// <summary>The instance could not be created with <c>VK_EXT_swapchain_colorspace</c>.</summary>
    NoColorSpaceExtension,

    /// <summary>The surface could not be asked what it offers.</summary>
    SurfaceQueryFailed,

    /// <summary>The surface does not offer <c>A2B10G10R10_UNORM_PACK32</c> with <c>HDR10_ST2084</c> (X11 and XWayland surfaces, an SDR desktop).</summary>
    NoHdrFormat,

    /// <summary>The surface's images cannot be drawn to.</summary>
    NoColorAttachment,

    /// <summary>An ordinary image cannot have the game's format with the uses the game asked for.</summary>
    ProxyUnsupported,

    /// <summary>None of the game's queues that can present to the surface can draw (or they are protected), so none could run the conversion.</summary>
    PresentQueueCannotDraw,

    /// <summary>Creating the HDR swapchain or the layer's own images, pipeline or buffers failed.</summary>
    SetupFailed,

    /// <summary>The process was started with <c>NV_HDR_VK_PASS_THROUGH=1</c>: the layer is loaded and converts nothing.</summary>
    PassThrough,
}

/// <summary>What the game asked of a swapchain, as far as deciding about conversion goes.</summary>
/// <param name="Format">The game's image format, <see cref="PixelFormat.Unknown"/> for one the converters do not take.</param>
/// <param name="ColorSpace">The game's colour space.</param>
/// <param name="Width">Pixels across.</param>
/// <param name="Height">Pixels down.</param>
/// <param name="ArrayLayers">Layers per image.</param>
/// <param name="HasUnsupportedFlags">Protected, split-instance or any flag the layer does not know, or a shared present mode.</param>
/// <param name="HasUnknownStructure">The create info's chain has a structure the layer does not know.</param>
/// <param name="BlendsWithAlpha">Composite alpha is pre-multiplied or post-multiplied.</param>
public readonly record struct SwapchainRequest(
    PixelFormat Format,
    SurfaceColorSpace ColorSpace,
    int Width,
    int Height,
    int ArrayLayers,
    bool HasUnsupportedFlags,
    bool HasUnknownStructure,
    bool BlendsWithAlpha);

public static class ConversionRefusals
{
    /// <summary>The largest side a converted swapchain may have: what every desktop GPU's 2D images go to.</summary>
    public const int MaxSide = 16384;

    /// <summary>Every value, for tables and tests.</summary>
    public static ReadOnlySpan<ConversionRefusal> All =>
    [
        ConversionRefusal.None, ConversionRefusal.GameIsHdr, ConversionRefusal.NotAnSdrFormat, ConversionRefusal.Layered,
        ConversionRefusal.UnsupportedFlags, ConversionRefusal.UnknownStructure, ConversionRefusal.Translucent,
        ConversionRefusal.BadExtent, ConversionRefusal.NoColorSpaceExtension, ConversionRefusal.SurfaceQueryFailed,
        ConversionRefusal.NoHdrFormat, ConversionRefusal.NoColorAttachment, ConversionRefusal.ProxyUnsupported,
        ConversionRefusal.PresentQueueCannotDraw, ConversionRefusal.SetupFailed, ConversionRefusal.PassThrough,
    ];

    /// <summary>
    /// What the request alone rules out, before the surface or the device is asked anything. The order is from what
    /// says most about the game to what says least.
    /// </summary>
    public static ConversionRefusal OfRequest(in SwapchainRequest request)
    {
        if (request.ColorSpace != SurfaceColorSpace.SrgbNonlinear)
        {
            return ConversionRefusal.GameIsHdr;
        }

        if (!request.Format.IsSdrSource())
        {
            return ConversionRefusal.NotAnSdrFormat;
        }

        if (request.ArrayLayers != 1)
        {
            return ConversionRefusal.Layered;
        }

        if (request.HasUnsupportedFlags)
        {
            return ConversionRefusal.UnsupportedFlags;
        }

        if (request.HasUnknownStructure)
        {
            return ConversionRefusal.UnknownStructure;
        }

        if (request.BlendsWithAlpha)
        {
            return ConversionRefusal.Translucent;
        }

        if (request.Width <= 0 || request.Height <= 0 || request.Width > MaxSide || request.Height > MaxSide)
        {
            return ConversionRefusal.BadExtent;
        }

        return ConversionRefusal.None;
    }

    /// <summary>The short name the log carries as <c>reason=</c>: lower case, hyphens, never changed once released.</summary>
    public static string Code(this ConversionRefusal refusal) => refusal switch
    {
        ConversionRefusal.None => "none",
        ConversionRefusal.GameIsHdr => "game-is-hdr",
        ConversionRefusal.NotAnSdrFormat => "not-an-sdr-format",
        ConversionRefusal.Layered => "layered",
        ConversionRefusal.UnsupportedFlags => "unsupported-flags",
        ConversionRefusal.UnknownStructure => "unknown-structure",
        ConversionRefusal.Translucent => "translucent",
        ConversionRefusal.BadExtent => "bad-extent",
        ConversionRefusal.NoColorSpaceExtension => "no-colorspace-extension",
        ConversionRefusal.SurfaceQueryFailed => "surface-query-failed",
        ConversionRefusal.NoHdrFormat => "no-hdr-format",
        ConversionRefusal.NoColorAttachment => "no-color-attachment",
        ConversionRefusal.ProxyUnsupported => "proxy-unsupported",
        ConversionRefusal.PresentQueueCannotDraw => "present-queue-cannot-draw",
        ConversionRefusal.SetupFailed => "setup-failed",
        ConversionRefusal.PassThrough => "pass-through",
        _ => "unknown",
    };

    /// <summary>The refusal a code names, or null for a code that is not one.</summary>
    public static ConversionRefusal? FromCode(string? code)
    {
        foreach (var refusal in All)
        {
            if (string.Equals(refusal.Code(), code, StringComparison.Ordinal))
            {
                return refusal;
            }
        }

        return null;
    }

    /// <summary>The most characters <see cref="Why"/> has.</summary>
    public const int MaxWhyLength = 105;

    /// <summary>For a person: what stood in the way and, where there is something to do, what (<see cref="Why"/> and <see cref="Advice"/>).</summary>
    public static string Describe(this ConversionRefusal refusal) =>
        refusal.Advice() is { Length: > 0 } advice ? $"{refusal.Why()} {advice}" : refusal.Why();

    /// <summary>
    /// What the person can do about it, as a sentence; empty when there is nothing, or when <see cref="Why"/> has said
    /// it. Apart from <see cref="Why"/> because a line of the layer's log holds 240 bytes, and the two together are
    /// cut short just where the advice begins.
    /// </summary>
    public static string Advice(this ConversionRefusal refusal) => refusal switch
    {
        ConversionRefusal.NoHdrFormat =>
            "Turn HDR on for the display, and run the game on native Wayland (a Proton game: a build with Wine's Wayland driver, such as GE-Proton, and PROTON_ENABLE_WAYLAND=1) or inside gamescope --hdr-enabled.",
        _ => "",
    };

    /// <summary>
    /// One sentence for a person, saying what stood in the way. Of <see cref="MaxWhyLength"/> characters at most, all
    /// of them ASCII: the layer's log says it after what the swapchain is, on a line of 240 bytes.
    /// </summary>
    public static string Why(this ConversionRefusal refusal) => refusal switch
    {
        ConversionRefusal.None => "The swapchain is converted to HDR10.",
        ConversionRefusal.GameIsHdr => "The game asked for an HDR or wide-gamut colour space itself, so it is left alone.",
        ConversionRefusal.NotAnSdrFormat => "The game's swapchain format is not RGBA or BGRA of 8 or 10 bits a channel.",
        ConversionRefusal.Layered => "The swapchain has more than one layer per image (stereo).",
        ConversionRefusal.UnsupportedFlags => "The swapchain's flags or present mode are ones the layer cannot honour (protected or shared images).",
        ConversionRefusal.UnknownStructure => "The swapchain was created with a structure this version of the layer does not know; the log names it.",
        ConversionRefusal.Translucent => "The window is blended with what is behind it by its alpha, which HDR10's two alpha bits cannot carry.",
        ConversionRefusal.BadExtent => "The swapchain's size is nothing, or larger than an image can be.",
        ConversionRefusal.NoColorSpaceExtension => "The Vulkan driver does not have VK_EXT_swapchain_colorspace, so no HDR colour space can be asked for.",
        ConversionRefusal.SurfaceQueryFailed => "The surface could not be asked which formats it offers.",
        ConversionRefusal.NoHdrFormat => "The surface does not offer HDR10: the game is on X11 or XWayland, or HDR is off on the desktop.",
        ConversionRefusal.NoColorAttachment => "The surface's images cannot be drawn to.",
        ConversionRefusal.ProxyUnsupported => "The GPU cannot make an ordinary image with the game's swapchain format and uses.",
        ConversionRefusal.PresentQueueCannotDraw => "None of the queues the game can present with can draw, so none could run the conversion.",
        ConversionRefusal.SetupFailed => "Creating the HDR swapchain or the layer's own images failed; the log has the Vulkan error.",
        ConversionRefusal.PassThrough => "NV_HDR_VK_PASS_THROUGH is set: the layer is loaded and converts nothing.",
        _ => "Unknown.",
    };
}
