using Vortice.Vulkan;

namespace NvHdrVk.Pipeline;

/// <summary>
/// Something drawn over a frame after its conversion and in the same submission, so that the present waits for both:
/// the layer's menu. <see cref="SwapchainBinding.Convert(VkQueue, uint, uint, uint, VkSemaphore*, bool, IFrameOverlay?, out VkSemaphore)"/>
/// takes one.
/// </summary>
public interface IFrameOverlay
{
    /// <summary>
    /// Records what is to be drawn over target image <paramref name="image"/> into a command buffer the binding has
    /// begun and will end and submit after the conversion's. When the commands run the image is in the binding's
    /// target layout, and they must leave it there.
    /// <para>
    /// Called only when everything recorded for this image the time before has finished executing: what was made for
    /// that frame can be written over.
    /// </para>
    /// </summary>
    /// <returns>False when nothing was recorded: the buffer is not submitted, and the frame goes as it was converted.</returns>
    bool Record(VkCommandBuffer commands, int image);
}
