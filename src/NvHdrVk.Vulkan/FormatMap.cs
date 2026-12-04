using NvHdrVk.Core.Conversion;
using Vortice.Vulkan;

namespace NvHdrVk.Vulkan;

/// <summary>Core's formats and colour spaces as Vulkan names them, and back.</summary>
public static class FormatMap
{
    /// <summary>The Core format a Vulkan format is, or <see cref="PixelFormat.Unknown"/> for one no converter takes.</summary>
    public static PixelFormat ToPixelFormat(this VkFormat format) => format switch
    {
        VkFormat.R8G8B8A8Unorm => PixelFormat.Rgba8Unorm,
        VkFormat.R8G8B8A8Srgb => PixelFormat.Rgba8Srgb,
        VkFormat.B8G8R8A8Unorm => PixelFormat.Bgra8Unorm,
        VkFormat.B8G8R8A8Srgb => PixelFormat.Bgra8Srgb,
        VkFormat.A2B10G10R10UnormPack32 => PixelFormat.A2B10G10R10Unorm,
        VkFormat.A2R10G10B10UnormPack32 => PixelFormat.A2R10G10B10Unorm,
        _ => PixelFormat.Unknown,
    };

    /// <summary>The Vulkan format a Core format is, or <c>VK_FORMAT_UNDEFINED</c>.</summary>
    public static VkFormat ToVulkan(this PixelFormat format) => format switch
    {
        PixelFormat.Rgba8Unorm => VkFormat.R8G8B8A8Unorm,
        PixelFormat.Rgba8Srgb => VkFormat.R8G8B8A8Srgb,
        PixelFormat.Bgra8Unorm => VkFormat.B8G8R8A8Unorm,
        PixelFormat.Bgra8Srgb => VkFormat.B8G8R8A8Srgb,
        PixelFormat.A2B10G10R10Unorm => VkFormat.A2B10G10R10UnormPack32,
        PixelFormat.A2R10G10B10Unorm => VkFormat.A2R10G10B10UnormPack32,
        _ => VkFormat.Undefined,
    };

    /// <summary>
    /// The sRGB format with the same layout as an 8-bit format, or the UNORM one for an sRGB format: the other member of
    /// the pair a mutable image is viewed through. <c>VK_FORMAT_UNDEFINED</c> for a format with no such pair.
    /// </summary>
    public static VkFormat Sibling(this VkFormat format) => format switch
    {
        VkFormat.R8G8B8A8Unorm => VkFormat.R8G8B8A8Srgb,
        VkFormat.R8G8B8A8Srgb => VkFormat.R8G8B8A8Unorm,
        VkFormat.B8G8R8A8Unorm => VkFormat.B8G8R8A8Srgb,
        VkFormat.B8G8R8A8Srgb => VkFormat.B8G8R8A8Unorm,
        _ => VkFormat.Undefined,
    };

    /// <summary>How Core classes a surface's colour space.</summary>
    public static SurfaceColorSpace ToSurfaceColorSpace(this VkColorSpaceKHR colorSpace) => colorSpace switch
    {
        VkColorSpaceKHR.SrgbNonLinear => SurfaceColorSpace.SrgbNonlinear,
        VkColorSpaceKHR.Hdr10St2084EXT => SurfaceColorSpace.Hdr10St2084,
        _ => SurfaceColorSpace.OtherHdr,
    };
}
