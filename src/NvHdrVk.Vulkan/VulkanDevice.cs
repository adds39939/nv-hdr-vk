using NvHdrVk.Vulkan.Dispatch;
using Vortice.Vulkan;

namespace NvHdrVk.Vulkan;

/// <summary>
/// A device somebody else created and still owns: in the layer it is the game's, in a test the test's. This is only
/// what the library's classes need to work on it (the handle, the functions of the chain below, and the physical
/// device's memory types, which cannot be asked for through a device). It owns nothing and there is nothing to dispose.
/// </summary>
public sealed unsafe class VulkanDevice
{
    private readonly VkPhysicalDeviceMemoryProperties _memory;

    public VulkanDevice(VkDevice device, DeviceDispatch dispatch, in VkPhysicalDeviceMemoryProperties memory)
    {
        ArgumentNullException.ThrowIfNull(dispatch);
        Handle = device;
        Dispatch = dispatch;
        _memory = memory;
    }

    public VkDevice Handle { get; }

    public DeviceDispatch Dispatch { get; }

    /// <summary>
    /// The first memory type among <paramref name="typeBits"/> with <paramref name="required"/> and
    /// <paramref name="preferred"/>; failing that, the first with <paramref name="required"/>.
    /// </summary>
    /// <exception cref="VulkanException">No type has <paramref name="required"/>.</exception>
    public uint FindMemoryType(uint typeBits, VkMemoryPropertyFlags required, VkMemoryPropertyFlags preferred)
    {
        var count = Math.Min(_memory.memoryTypeCount, 32u);
        for (var i = 0; i < count; i++)
        {
            if ((typeBits & (1u << i)) != 0 && (_memory.memoryTypes[i].propertyFlags & (required | preferred)) == (required | preferred))
            {
                return (uint)i;
            }
        }

        return FindMemoryType(typeBits, required);
    }

    /// <summary>
    /// The first memory type among <paramref name="typeBits"/> (a <c>memoryTypeBits</c> from the driver) that has every
    /// property in <paramref name="required"/>. Drivers list their types best first, so the first match is the one to use.
    /// </summary>
    /// <exception cref="VulkanException">No such type. There is no result code for this: it carries <see cref="VkResult.ErrorUnknown"/>.</exception>
    public uint FindMemoryType(uint typeBits, VkMemoryPropertyFlags required)
    {
        var count = Math.Min(_memory.memoryTypeCount, 32u);
        for (var i = 0; i < count; i++)
        {
            if ((typeBits & (1u << i)) != 0 && (_memory.memoryTypes[i].propertyFlags & required) == required)
            {
                return (uint)i;
            }
        }

        throw new VulkanException(VkResult.ErrorUnknown, nameof(FindMemoryType), $"no memory type with {required} among 0x{typeBits:x}");
    }
}
