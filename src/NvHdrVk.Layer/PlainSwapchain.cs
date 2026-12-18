using NvHdrVk.Core.Conversion;
using NvHdrVk.Overlay;
using NvHdrVk.Pipeline;
using NvVkCommon.Overlay;
using NvVkCommon.Vulkan;
using Vortice.Vulkan;

namespace NvHdrVk.Layer;

/// <summary>Something the menu can be drawn on: a swapchain the layer converts, or one it left as the game asked.</summary>
internal abstract class KeptSwapchain : MenuHost
{
    /// <summary>Which of its device's swapchains it is, from 1.</summary>
    public abstract int Number { get; }

    /// <summary>
    /// What the menu is drawn into here: the images that are presented, their format and how colours are written
    /// to them. Makes whatever else drawing on it needs.
    /// </summary>
    /// <exception cref="InvalidOperationException">The menu cannot be drawn on it; the message says why.</exception>
    public abstract MenuTarget CreateMenuTarget(DeviceState state);
}

/// <summary>
/// A swapchain the layer left as the game asked for it: what it is and why, so that the menu can be drawn on it
/// and say so. Nothing is made for it until the menu is first shown on it, and its presents are passed on untouched
/// while the menu is closed.
/// </summary>
internal sealed unsafe class PlainSwapchain(VkSwapchainKHR swapchain, int number, VkSwapchainCreateInfoKHR* info, ConversionRefusal refusal, string? detail) : KeptSwapchain
{
    private readonly GameImages _images = new(swapchain, info);

    public VkSwapchainKHR Swapchain => _images.Swapchain;

    public override int Number { get; } = number;

    public override int Width => _images.Width;

    public override int Height => _images.Height;

    public VkFormat Format => _images.Format;

    public VkColorSpaceKHR ColorSpace => _images.ColorSpace;

    /// <summary>Why it is not converted.</summary>
    public ConversionRefusal Refusal { get; } = refusal;

    /// <summary>What the log said in brackets about it, if anything.</summary>
    public string? Detail { get; } = detail;

    /// <summary>What submits the menu's frames for it. Null until the menu is first shown on it.</summary>
    public OverlayBinding? Drawing => _images.Drawing;

    /// <summary>How colours are written to a swapchain of this format and colour space, or null when the menu is not drawn in it.</summary>
    public static MenuEncoding? EncodingOf(VkFormat format, VkColorSpaceKHR colorSpace) => (format, colorSpace) switch
    {
        (VkFormat.B8G8R8A8Unorm or VkFormat.R8G8B8A8Unorm or VkFormat.A8B8G8R8UnormPack32, VkColorSpaceKHR.SrgbNonLinear) => MenuEncoding.SrgbEncoded,

        // Ten bits of SDR, as DXVK asks for where it can: the same values, more finely.
        (VkFormat.A2B10G10R10UnormPack32 or VkFormat.A2R10G10B10UnormPack32, VkColorSpaceKHR.SrgbNonLinear) => MenuEncoding.SrgbEncoded,
        (VkFormat.B8G8R8A8Srgb or VkFormat.R8G8B8A8Srgb or VkFormat.A8B8G8R8SrgbPack32, VkColorSpaceKHR.SrgbNonLinear) => MenuEncoding.SrgbFormat,
        (VkFormat.A2B10G10R10UnormPack32 or VkFormat.A2R10G10B10UnormPack32, VkColorSpaceKHR.Hdr10St2084EXT) => MenuEncoding.Hdr10,

        // A game doing its own HDR in scRGB: half floats of linear BT.709, 1.0 at 80 nits. Wine's Wayland driver presents
        // a Windows game's as PASS_THROUGH, handing the compositor the colour space itself.
        (VkFormat.R16G16B16A16Sfloat, VkColorSpaceKHR.ExtendedSrgbLinearEXT or VkColorSpaceKHR.Bt709LinearEXT or VkColorSpaceKHR.PassThroughEXT) => MenuEncoding.ScRgb,
        _ => null,
    };

    public override bool OverlaysFinished() => _images.OverlaysFinished();

    public override MenuTarget CreateMenuTarget(DeviceState state)
    {
        var encoding = _images.Check(EncodingOf(Format, ColorSpace));
        var resources = SwapchainHooks.EnsureResources(state);
        return _images.CreateTarget(encoding, resources.Device, resources.SetLoaderData, resources.DrawFamilies);
    }
}
