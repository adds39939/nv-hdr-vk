namespace NvHdrVk.Core.Conversion;

/// <summary>
/// The pixel formats the converters meet, named by memory layout. Each corresponds to one Vulkan format; the Vulkan
/// project maps them, so this project needs no Vulkan types.
/// </summary>
public enum PixelFormat
{
    Unknown = 0,

    /// <summary><c>VK_FORMAT_R8G8B8A8_UNORM</c>: what TrueHDR takes.</summary>
    Rgba8Unorm,

    /// <summary><c>VK_FORMAT_R8G8B8A8_SRGB</c>.</summary>
    Rgba8Srgb,

    /// <summary><c>VK_FORMAT_B8G8R8A8_UNORM</c>: the usual swapchain format.</summary>
    Bgra8Unorm,

    /// <summary><c>VK_FORMAT_B8G8R8A8_SRGB</c>.</summary>
    Bgra8Srgb,

    /// <summary><c>VK_FORMAT_A2B10G10R10_UNORM_PACK32</c>: red in the low bits. What TrueHDR writes and HDR10 swapchains take.</summary>
    A2B10G10R10Unorm,

    /// <summary><c>VK_FORMAT_A2R10G10B10_UNORM_PACK32</c>: blue in the low bits.</summary>
    A2R10G10B10Unorm,
}

/// <summary>How a surface's pixel values are to be read.</summary>
public enum SurfaceColorSpace
{
    Unknown = 0,

    /// <summary><c>VK_COLOR_SPACE_SRGB_NONLINEAR_KHR</c>: SDR.</summary>
    SrgbNonlinear,

    /// <summary><c>VK_COLOR_SPACE_HDR10_ST2084_EXT</c>: BT.2020 primaries, PQ.</summary>
    Hdr10St2084,

    /// <summary>Any other HDR or wide-gamut space (scRGB, HLG ...): the game is already doing its own.</summary>
    OtherHdr,
}

public static class PixelFormatExtensions
{
    /// <summary>Bytes per pixel (every format here is 4).</summary>
    public static int BytesPerPixel(this PixelFormat format) => format == PixelFormat.Unknown ? 0 : 4;

    /// <summary>Eight bits per channel.</summary>
    public static bool Is8Bit(this PixelFormat format) =>
        format is PixelFormat.Rgba8Unorm or PixelFormat.Rgba8Srgb or PixelFormat.Bgra8Unorm or PixelFormat.Bgra8Srgb;

    /// <summary>Ten bits per colour channel.</summary>
    public static bool Is10Bit(this PixelFormat format) => format is PixelFormat.A2B10G10R10Unorm or PixelFormat.A2R10G10B10Unorm;

    /// <summary>
    /// A format the shader pass converts from when its colour space is SDR's: eight or ten bits a channel. Ten bits
    /// of SDR is what DXVK and VKD3D-Proton give a game that asked Direct3D for a 10-bit back buffer.
    /// </summary>
    public static bool IsSdrSource(this PixelFormat format) => format.Is8Bit() || format.Is10Bit();

    /// <summary>
    /// The extension of a file holding pixels of this format as they are stored, four bytes each: <c>rgba</c>,
    /// <c>bgra</c>, and for the packed 10-bit words <c>rgb10</c> (red in the low bits) and <c>bgr10</c>.
    /// </summary>
    public static string RawExtension(this PixelFormat format) => format switch
    {
        PixelFormat.A2B10G10R10Unorm => "rgb10",
        PixelFormat.A2R10G10B10Unorm => "bgr10",
        _ => format.IsBlueFirst() ? "bgra" : "rgba",
    };

    /// <summary>An sRGB format: sampling it decodes, writing to it encodes. A converter reads the encoded values through the UNORM sibling.</summary>
    public static bool IsSrgbEncoded(this PixelFormat format) => format is PixelFormat.Rgba8Srgb or PixelFormat.Bgra8Srgb;

    /// <summary>Blue is the first channel in memory, so the channels need reordering for TrueHDR.</summary>
    public static bool IsBlueFirst(this PixelFormat format) =>
        format is PixelFormat.Bgra8Unorm or PixelFormat.Bgra8Srgb or PixelFormat.A2R10G10B10Unorm;

    /// <summary>The format with the same layout whose values are read as stored: <c>Bgra8Srgb</c> gives <c>Bgra8Unorm</c>.</summary>
    public static PixelFormat UnormSibling(this PixelFormat format) => format switch
    {
        PixelFormat.Rgba8Srgb => PixelFormat.Rgba8Unorm,
        PixelFormat.Bgra8Srgb => PixelFormat.Bgra8Unorm,
        _ => format,
    };
}
