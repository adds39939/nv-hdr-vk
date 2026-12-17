using NvHdrVk.Core.Conversion;
using NvHdrVk.Core.Settings;
using NvHdrVk.Vulkan;
using NvVkCommon.Vulkan;
using NvVkCommon.Vulkan.Dispatch;
using Vortice.Vulkan;

namespace NvHdrVk.Pipeline;

/// <summary>What a pipeline is told about the device it works on, beyond the device itself.</summary>
public unsafe struct HdrPipelineOptions
{
    /// <summary>
    /// Inside a Vulkan layer: the loader's <c>pfnSetDeviceLoaderData</c> from the device's creation, which every
    /// dispatchable object the pipeline creates down-chain (its command buffers) is passed through, or the loader and
    /// the layers below do not recognise it. Null in an ordinary application, where the loader does this itself.
    /// </summary>
#pragma warning disable CA1051 // A function pointer cannot be a property's type argument; it is read as a field, like the dispatch tables.
    public delegate* unmanaged<VkDevice, void*, VkResult> SetLoaderData;
#pragma warning restore CA1051
}

/// <summary>What a set of images to convert looks like.</summary>
/// <param name="Width">Pixels across, of the sources and the targets alike.</param>
/// <param name="Height">Pixels down.</param>
/// <param name="SourceFormat">The sources' format: RGBA or BGRA of 8 bits (UNORM or sRGB) or 10 (<c>A2B10G10R10</c>, <c>A2R10G10B10</c>). An sRGB source is a mutable-format image, read through its UNORM sibling.</param>
/// <param name="SourceLayout">The layout the caller leaves a source in when it asks for a conversion; the pipeline returns it to this.</param>
/// <param name="TargetFormat">The targets' format: <c>A2B10G10R10_UNORM_PACK32</c>.</param>
/// <param name="TargetLayout">The layout a target is left in: <c>PRESENT_SRC_KHR</c> for a swapchain's image.</param>
/// <param name="CanCapture">The sources and targets were all created with <c>TRANSFER_SRC</c> usage, so a frame can be read back (<see cref="SwapchainBinding.ReadCapture"/>).</param>
public readonly record struct SwapchainBindingInfo(
    int Width,
    int Height,
    PixelFormat SourceFormat,
    VkImageLayout SourceLayout,
    VkFormat TargetFormat,
    VkImageLayout TargetLayout,
    bool CanCapture);

/// <summary>
/// Level two of the project's libraries: for any Vulkan application that has SDR images and wants HDR10 ones.
/// One pipeline per device; one <see cref="SwapchainBinding"/> per set of images, which is a swapchain for the layer.
/// Every Vulkan call goes through the device's dispatch table, so the same code runs inside the layer and in an
/// ordinary program.
/// <para>
/// TrueHDR converts, as a table built from the effect's own output (<see cref="SwapchainBinding.TrySetTable"/>). Until
/// a binding has a table, and whenever it is given none, it places the SDR picture inside HDR unchanged.
/// </para>
/// </summary>
public sealed class HdrPipeline
{
    public HdrPipeline(ChainDevice device, HdrPipelineOptions options)
    {
        ArgumentNullException.ThrowIfNull(device);
        Device = device;
        Options = options;
    }

    public ChainDevice Device { get; }

    internal HdrPipelineOptions Options { get; }

    /// <summary>
    /// Makes everything needed to convert <paramref name="sources"/> into <paramref name="targets"/>, image for image.
    /// Not for a present thread: it creates Vulkan objects and compiles a pipeline.
    /// </summary>
    /// <param name="info">What the images look like.</param>
    /// <param name="sources">The SDR images. They stay the caller's.</param>
    /// <param name="targets">The HDR10 images, as many. They stay the caller's.</param>
    /// <param name="queueFamilies">Every queue family a conversion may be submitted on; each must be able to draw.</param>
    /// <param name="settings">The settings the first frames are converted with.</param>
    /// <exception cref="ArgumentException">The images cannot be converted (the formats, the counts, the size).</exception>
    /// <exception cref="VulkanException">A Vulkan call failed; nothing is left behind.</exception>
    public SwapchainBinding Bind(in SwapchainBindingInfo info, ReadOnlySpan<VkImage> sources, ReadOnlySpan<VkImage> targets, ReadOnlySpan<uint> queueFamilies, in HdrSettings settings)
    {
        if (!info.SourceFormat.IsSdrSource())
        {
            throw new ArgumentException($"A source in {info.SourceFormat} cannot be converted: RGBA or BGRA of 8 or 10 bits only.", nameof(info));
        }

        if (sources.Length == 0 || sources.Length != targets.Length)
        {
            throw new ArgumentException($"{sources.Length} sources and {targets.Length} targets: there must be as many of each, and at least one.", nameof(sources));
        }

        if (queueFamilies.Length == 0)
        {
            throw new ArgumentException("No queue family to submit conversions on.", nameof(queueFamilies));
        }

        return SwapchainBinding.Create(this, info, sources, targets, queueFamilies, settings);
    }
}
