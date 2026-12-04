using Vortice.Vulkan;

namespace NvHdrVk.Vulkan;

/// <summary>
/// A 2D image with device-local memory of its own, bound whole. The caller says everything about the image (format,
/// usage, flags, anything chained to the create info); this only adds the memory and keeps the two together.
/// </summary>
public sealed unsafe class DeviceImage : IDisposable
{
    private readonly VulkanDevice _device;
    private VkImage _image;
    private VkDeviceMemory _memory;

    private DeviceImage(VulkanDevice device, VkFormat format, int width, int height)
    {
        _device = device;
        Format = format;
        Width = width;
        Height = height;
    }

    public VkImage Image => _image;

    public VkDeviceMemory Memory => _memory;

    public VkFormat Format { get; }

    public int Width { get; }

    public int Height { get; }

    /// <summary>Creates the image <paramref name="info"/> describes and binds new device-local memory to it.</summary>
    /// <exception cref="VulkanException">A call failed. Nothing is left behind.</exception>
    public static DeviceImage Create(VulkanDevice device, VkImageCreateInfo* info)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(info);
        if (info->imageType != VkImageType.Image2D)
        {
            throw new ArgumentException($"A 2D image is wanted, not {info->imageType}.", nameof(info));
        }

        var created = new DeviceImage(device, info->format, checked((int)info->extent.width), checked((int)info->extent.height));
        try
        {
            created.Allocate(info);
            return created;
        }
        catch
        {
            created.Dispose();
            throw;
        }
    }

    /// <summary>Destroys the image and frees its memory. The caller guarantees nothing that uses the image is still executing.</summary>
    public void Dispose()
    {
        var d = _device.Dispatch;
        if (_image.IsNotNull)
        {
            d.DestroyImage(_device.Handle, _image, null);
            _image = default;
        }

        if (_memory.IsNotNull)
        {
            d.FreeMemory(_device.Handle, _memory, null);
            _memory = default;
        }
    }

    private void Allocate(VkImageCreateInfo* info)
    {
        var d = _device.Dispatch;
        VkImage image;
        VulkanException.Check(d.CreateImage(_device.Handle, info, null, &image), "vkCreateImage");
        _image = image;

        VkMemoryRequirements requirements;
        d.GetImageMemoryRequirements(_device.Handle, image, &requirements);
        var allocation = new VkMemoryAllocateInfo
        {
            allocationSize = requirements.size,
            memoryTypeIndex = _device.FindMemoryType(requirements.memoryTypeBits, VkMemoryPropertyFlags.DeviceLocal),
        };
        VkDeviceMemory memory;
        VulkanException.Check(d.AllocateMemory(_device.Handle, &allocation, null, &memory), "vkAllocateMemory");
        _memory = memory;
        VulkanException.Check(d.BindImageMemory(_device.Handle, image, memory, 0), "vkBindImageMemory");
    }
}
