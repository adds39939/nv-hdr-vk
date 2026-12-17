using NvVkCommon.Vulkan;
using NvVkCommon.Vulkan.Dispatch;
using Vortice.Vulkan;

namespace NvHdrVk.Vulkan;

/// <summary>
/// A conversion as a table on the GPU: one HDR10 colour for every 8-bit colour, in a 3D texture with red along x, green
/// along y and blue along z, so that entry <c>r | g &lt;&lt; 8 | b &lt;&lt; 16</c> of the table TrueHDR was run for
/// (<c>NvHdrVk.Vfx.TrueHdrTable</c>) is texel (r, g, b). <see cref="ShaderHdrConverter"/> looks pixels up in it in
/// place of computing them, which gives TrueHDR's own words without TrueHDR in the game.
/// <para>
/// The words are <c>A2B10G10R10</c>, the format of the HDR10 picture, so what is fetched is what is written: nothing is
/// filtered, scaled or rounded on the way.
/// </para>
/// <para>
/// Life: <see cref="Create"/> (any thread; it allocates 64 MiB twice, the texture and a staging buffer), fill
/// <see cref="Staging"/>, <see cref="RecordUpload"/> into a command buffer and submit it, then
/// <see cref="ReleaseStaging"/> once that has executed. From then on <see cref="DescriptorSet"/> can be bound by any
/// converter on the same device. <see cref="Dispose"/> when nothing recorded with it can run again; the counting of
/// who still uses it is the caller's (<see cref="Users"/> is where to keep it).
/// </para>
/// </summary>
public sealed unsafe class LookupTable : IDisposable
{
    /// <summary>Texels along each side: one for each value of an 8-bit channel.</summary>
    public const int Side = 256;

    /// <summary>Entries in the table.</summary>
    public const int Entries = Side * Side * Side;

    /// <summary>Bytes of the table, and of <see cref="Staging"/>.</summary>
    public const int Bytes = Entries * sizeof(uint);

    /// <summary>The texture's format: the words of the table as they are.</summary>
    public const VkFormat Format = VkFormat.A2B10G10R10UnormPack32;

    /// <summary>What the texture is used for: ask the physical device whether a 3D image of <see cref="Format"/> can have these before <see cref="Create"/>.</summary>
    public const VkImageUsageFlags Usage = VkImageUsageFlags.Sampled | VkImageUsageFlags.TransferDst;

    private readonly ChainDevice _device;
    private readonly DeviceDispatch _d;
    private VkImage _image;
    private VkDeviceMemory _memory;
    private VkImageView _view;
    private VkSampler _sampler;
    private VkDescriptorSetLayout _setLayout;
    private VkDescriptorPool _pool;
    private VkDescriptorSet _set;
    private VkBuffer _stagingBuffer;
    private VkDeviceMemory _stagingMemory;
    private byte* _staging;
    private int _users;
    private bool _disposed;

    private LookupTable(ChainDevice device)
    {
        _device = device;
        _d = device.Dispatch;
    }

    /// <summary>The set to bind as set 1 of the converter's table pipeline: binding 0, this texture.</summary>
    public VkDescriptorSet DescriptorSet => _set;

    /// <summary>
    /// Where the table's words go before the upload: <see cref="Bytes"/> of mapped memory, entry after entry, little
    /// endian. Empty after <see cref="ReleaseStaging"/>.
    /// </summary>
    public Span<byte> Staging => _staging == null ? default : new Span<byte>(_staging, Bytes);

    /// <summary>
    /// How many things have said they use this table and not yet said they have stopped. Kept here so that whoever
    /// retires a table can see when it is safe to destroy; the table itself does nothing with it.
    /// </summary>
    public int Users => Volatile.Read(ref _users);

    public void AddUser() => Interlocked.Increment(ref _users);

    public void RemoveUser() => Interlocked.Decrement(ref _users);

    /// <summary>The layout of set 1 as the table pipeline declares it; a set made with one layout so defined binds with any other.</summary>
    internal static VkDescriptorSetLayout CreateSetLayout(ChainDevice device)
    {
        var binding = new VkDescriptorSetLayoutBinding
        {
            binding = 0,
            descriptorType = VkDescriptorType.CombinedImageSampler,
            descriptorCount = 1,
            stageFlags = VkShaderStageFlags.Fragment,
        };
        var info = new VkDescriptorSetLayoutCreateInfo { bindingCount = 1, pBindings = &binding };
        VkDescriptorSetLayout layout;
        VulkanException.Check(device.Dispatch.CreateDescriptorSetLayout(device.Handle, &info, null, &layout), "vkCreateDescriptorSetLayout");
        return layout;
    }

    /// <summary>
    /// Creates the texture, its staging buffer (mapped) and its descriptor set. The texture holds nothing until the
    /// upload has run. Not for a thread that presents: two allocations of 64 MiB.
    /// </summary>
    /// <exception cref="VulkanException">A call failed. Nothing is left behind.</exception>
    public static LookupTable Create(ChainDevice device)
    {
        ArgumentNullException.ThrowIfNull(device);
        var table = new LookupTable(device);
        try
        {
            table.Build();
            return table;
        }
        catch
        {
            table.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Records the copy of <see cref="Staging"/> into the texture, which is left ready to be sampled. Into a command
    /// buffer the caller has begun and will end and submit, on any queue that takes transfers (every graphics queue
    /// does). The staging memory must hold the table by the time this executes and stay until it has.
    /// </summary>
    public void RecordUpload(VkCommandBuffer commandBuffer)
    {
        ObjectDisposedException.ThrowIf(_disposed || _staging == null, this);
        var range = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1);
        var toTransfer = new VkImageMemoryBarrier
        {
            srcAccessMask = VkAccessFlags.None,
            dstAccessMask = VkAccessFlags.TransferWrite,
            oldLayout = VkImageLayout.Undefined,
            newLayout = VkImageLayout.TransferDstOptimal,
            srcQueueFamilyIndex = uint.MaxValue,
            dstQueueFamilyIndex = uint.MaxValue,
            image = _image,
            subresourceRange = range,
        };
        _d.CmdPipelineBarrier(commandBuffer, VkPipelineStageFlags.TopOfPipe, VkPipelineStageFlags.Transfer, 0, 0, null, 0, null, 1, &toTransfer);

        var region = new VkBufferImageCopy
        {
            imageSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
            imageExtent = new VkExtent3D(Side, Side, Side),
        };
        _d.CmdCopyBufferToImage(commandBuffer, _stagingBuffer, _image, VkImageLayout.TransferDstOptimal, 1, &region);

        var toRead = new VkImageMemoryBarrier
        {
            srcAccessMask = VkAccessFlags.TransferWrite,
            dstAccessMask = VkAccessFlags.ShaderRead,
            oldLayout = VkImageLayout.TransferDstOptimal,
            newLayout = VkImageLayout.ShaderReadOnlyOptimal,
            srcQueueFamilyIndex = uint.MaxValue,
            dstQueueFamilyIndex = uint.MaxValue,
            image = _image,
            subresourceRange = range,
        };
        _d.CmdPipelineBarrier(commandBuffer, VkPipelineStageFlags.Transfer, VkPipelineStageFlags.FragmentShader, 0, 0, null, 0, null, 1, &toRead);
    }

    /// <summary>
    /// Frees the staging buffer: 64 MiB the texture no longer needs once the upload has executed. Not for a thread
    /// that presents (unmapping that much takes a moment).
    /// </summary>
    public void ReleaseStaging()
    {
        var device = _device.Handle;
        if (_stagingBuffer.IsNotNull)
        {
            _d.DestroyBuffer(device, _stagingBuffer, null);
            _stagingBuffer = default;
        }

        // Freeing mapped memory unmaps it.
        _staging = null;
        if (_stagingMemory.IsNotNull)
        {
            _d.FreeMemory(device, _stagingMemory, null);
            _stagingMemory = default;
        }
    }

    /// <summary>Destroys everything. The caller guarantees that no command buffer that names the table is executing or will be submitted again.</summary>
    public void Dispose()
    {
        _disposed = true;
        var device = _device.Handle;
        ReleaseStaging();

        // The set goes with its pool.
        if (_pool.IsNotNull)
        {
            _d.DestroyDescriptorPool(device, _pool, null);
            _pool = default;
            _set = default;
        }

        if (_setLayout.IsNotNull)
        {
            _d.DestroyDescriptorSetLayout(device, _setLayout, null);
            _setLayout = default;
        }

        if (_sampler.IsNotNull)
        {
            _d.DestroySampler(device, _sampler, null);
            _sampler = default;
        }

        if (_view.IsNotNull)
        {
            _d.DestroyImageView(device, _view, null);
            _view = default;
        }

        if (_image.IsNotNull)
        {
            _d.DestroyImage(device, _image, null);
            _image = default;
        }

        if (_memory.IsNotNull)
        {
            _d.FreeMemory(device, _memory, null);
            _memory = default;
        }
    }

    private void Build()
    {
        var device = _device.Handle;

        var bufferInfo = new VkBufferCreateInfo { size = Bytes, usage = VkBufferUsageFlags.TransferSrc, sharingMode = VkSharingMode.Exclusive };
        VkBuffer buffer;
        VulkanException.Check(_d.CreateBuffer(device, &bufferInfo, null, &buffer), "vkCreateBuffer");
        _stagingBuffer = buffer;

        VkMemoryRequirements requirements;
        _d.GetBufferMemoryRequirements(device, buffer, &requirements);
        var allocation = new VkMemoryAllocateInfo
        {
            allocationSize = requirements.size,
            // Cached when there is such a type: whoever fills the table may read it back (a file's checksum), and
            // memory that is host-visible and not cached is write-combined, which is read at a crawl. Measured on
            // the RTX 5090 with a game presenting flat out: a table read from the cache and checked in 698 ms with
            // the first host-visible type, in 22 ms with the cached one.
            memoryTypeIndex = _device.FindMemoryType(requirements.memoryTypeBits, VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent, VkMemoryPropertyFlags.HostCached),
        };
        VkDeviceMemory memory;
        VulkanException.Check(_d.AllocateMemory(device, &allocation, null, &memory), "vkAllocateMemory");
        _stagingMemory = memory;
        VulkanException.Check(_d.BindBufferMemory(device, buffer, memory, 0), "vkBindBufferMemory");
        void* mapped;
        VulkanException.Check(_d.MapMemory(device, memory, 0, Bytes, 0, &mapped), "vkMapMemory");
        _staging = (byte*)mapped;

        var imageInfo = new VkImageCreateInfo
        {
            imageType = VkImageType.Image3D,
            format = Format,
            extent = new VkExtent3D(Side, Side, Side),
            mipLevels = 1,
            arrayLayers = 1,
            samples = VkSampleCountFlags.Count1,
            tiling = VkImageTiling.Optimal,
            usage = Usage,
            sharingMode = VkSharingMode.Exclusive,
            initialLayout = VkImageLayout.Undefined,
        };
        VkImage image;
        VulkanException.Check(_d.CreateImage(device, &imageInfo, null, &image), "vkCreateImage");
        _image = image;
        _d.GetImageMemoryRequirements(device, image, &requirements);
        allocation = new VkMemoryAllocateInfo
        {
            allocationSize = requirements.size,
            memoryTypeIndex = _device.FindMemoryType(requirements.memoryTypeBits, VkMemoryPropertyFlags.DeviceLocal),
        };
        VulkanException.Check(_d.AllocateMemory(device, &allocation, null, &memory), "vkAllocateMemory");
        _memory = memory;
        VulkanException.Check(_d.BindImageMemory(device, image, memory, 0), "vkBindImageMemory");

        var viewInfo = new VkImageViewCreateInfo
        {
            image = image,
            viewType = VkImageViewType.Image3D,
            format = Format,
            subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1),
        };
        VkImageView view;
        VulkanException.Check(_d.CreateImageView(device, &viewInfo, null, &view), "vkCreateImageView");
        _view = view;

        // Nearest: an entry is a colour's own answer, and the shader fetches texels without consulting the sampler anyway.
        var samplerInfo = new VkSamplerCreateInfo
        {
            magFilter = VkFilter.Nearest,
            minFilter = VkFilter.Nearest,
            mipmapMode = VkSamplerMipmapMode.Nearest,
            addressModeU = VkSamplerAddressMode.ClampToEdge,
            addressModeV = VkSamplerAddressMode.ClampToEdge,
            addressModeW = VkSamplerAddressMode.ClampToEdge,
            maxLod = 0,
        };
        VkSampler sampler;
        VulkanException.Check(_d.CreateSampler(device, &samplerInfo, null, &sampler), "vkCreateSampler");
        _sampler = sampler;

        var setLayout = CreateSetLayout(_device);
        _setLayout = setLayout;
        var size = new VkDescriptorPoolSize { type = VkDescriptorType.CombinedImageSampler, descriptorCount = 1 };
        var poolInfo = new VkDescriptorPoolCreateInfo { maxSets = 1, poolSizeCount = 1, pPoolSizes = &size };
        VkDescriptorPool pool;
        VulkanException.Check(_d.CreateDescriptorPool(device, &poolInfo, null, &pool), "vkCreateDescriptorPool");
        _pool = pool;
        var setInfo = new VkDescriptorSetAllocateInfo { descriptorPool = pool, descriptorSetCount = 1, pSetLayouts = &setLayout };
        VkDescriptorSet set;
        VulkanException.Check(_d.AllocateDescriptorSets(device, &setInfo, &set), "vkAllocateDescriptorSets");
        _set = set;

        var imageDescriptor = new VkDescriptorImageInfo { sampler = sampler, imageView = view, imageLayout = VkImageLayout.ShaderReadOnlyOptimal };
        var write = new VkWriteDescriptorSet
        {
            dstSet = set,
            dstBinding = 0,
            descriptorCount = 1,
            descriptorType = VkDescriptorType.CombinedImageSampler,
            pImageInfo = &imageDescriptor,
        };
        _d.UpdateDescriptorSets(device, 1, &write, 0, null);
    }
}
