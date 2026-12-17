using System.Runtime.InteropServices;
using NvHdrVk.Core.Color;
using NvHdrVk.Core.Conversion;
using NvHdrVk.Core.Settings;
using NvVkCommon.Core.Color;
using NvVkCommon.Vulkan;
using NvVkCommon.Vulkan.Dispatch;
using Vortice.Vulkan;

namespace NvHdrVk.Vulkan;

/// <summary>
/// What a <see cref="ShaderHdrConverter"/> converts from and to: pairs of images of one size. The arrays are read while
/// the converter is created and not kept.
/// </summary>
/// <param name="Width">Pixels across, of every image (an image cannot be asked: the caller must have it right).</param>
/// <param name="Height">Pixels down.</param>
/// <param name="SourceViewFormat">
/// The format the sources are viewed in: <c>R8G8B8A8_UNORM</c>, <c>B8G8R8A8_UNORM</c>, or ten bits of the same
/// (<c>A2B10G10R10_UNORM_PACK32</c>, <c>A2R10G10B10_UNORM_PACK32</c>); never an sRGB format, so the shader reads the
/// encoded values. A source that is itself sRGB must have been created with the mutable-format flag. With a table,
/// ten bits are looked up at the nearest of its 8-bit entries.
/// </param>
/// <param name="Sources">The SDR pictures. Each can be sampled.</param>
/// <param name="Destinations">The HDR10 pictures, one for each source. Each can be a colour attachment.</param>
/// <param name="DestinationFormat">
/// <c>A2B10G10R10_UNORM_PACK32</c> or <c>A2R10G10B10_UNORM_PACK32</c>, whichever the destinations are: the shader
/// writes red, green and blue, and the format puts them in their bits.
/// </param>
/// <param name="DestinationFinalLayout">
/// The layout a destination is left in after a conversion: <c>PRESENT_SRC_KHR</c> for a swapchain's image.
/// </param>
public readonly record struct ShaderConverterTarget(
    int Width,
    int Height,
    VkFormat SourceViewFormat,
    VkImage[] Sources,
    VkImage[] Destinations,
    VkFormat DestinationFormat,
    VkImageLayout DestinationFinalLayout);

/// <summary>
/// The uniform block of <c>native/shaders/hdr.frag</c>, member for member (std140; a test checks the offsets against
/// the SPIR-V).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct ShaderUniforms
{
    /// <summary>The rows of the linear BT.709 to BT.2020 matrix, four floats each with the fourth unused.</summary>
    public fixed float ToBt2020[12];

    /// <summary>Side by side: 1 / the left picture's width, 1 / the right's, 1 / the height; unused.</summary>
    public fixed float Squeeze[4];

    public float PaperWhite;
    public int Transfer;
    public int SplitColumn;
    public int LineColumn;
    public int SideBySide;
    public int Pad0;
    public int Pad1;
    public int Pad2;

    /// <summary>What the shader is told for <paramref name="settings"/> on a picture of this size.</summary>
    public static ShaderUniforms From(in HdrSettings settings, int width, int height)
    {
        var parameters = ShaderTransferParameters.From(settings);
        var matrix = ColorMatrices.Bt709ToBt2020;

        var u = default(ShaderUniforms);
        u.ToBt2020[0] = (float)matrix.M11;
        u.ToBt2020[1] = (float)matrix.M12;
        u.ToBt2020[2] = (float)matrix.M13;
        u.ToBt2020[4] = (float)matrix.M21;
        u.ToBt2020[5] = (float)matrix.M22;
        u.ToBt2020[6] = (float)matrix.M23;
        u.ToBt2020[8] = (float)matrix.M31;
        u.ToBt2020[9] = (float)matrix.M32;
        u.ToBt2020[10] = (float)matrix.M33;
        u.PaperWhite = (float)(parameters.PaperWhiteNits / TransferFunctions.PqPeakNits);
        u.Transfer = parameters.Transfer == SdrTransfer.Gamma22 ? 1 : 0;

        // Comparing: the reference on the left of the middle column, the conversion from it on. A picture too narrow
        // to have both halves and a line between them gets no line.
        var comparing = settings.Compare is CompareMode.Split or CompareMode.SideBySide;
        var left = comparing ? width / 2 : 0;
        u.SplitColumn = left;
        u.LineColumn = comparing && width >= 3 ? left : -1;
        u.SideBySide = settings.Compare == CompareMode.SideBySide ? 1 : 0;
        u.Squeeze[0] = left > 0 ? 1.0f / left : 0.0f;
        u.Squeeze[1] = 1.0f / (width - left);
        u.Squeeze[2] = 1.0f / height;
        return u;
    }
}

/// <summary>
/// One full-screen pass that turns an SDR picture into HDR10: each pixel looked up in TrueHDR's table
/// (<see cref="LookupTable"/>, built from the effect's own output), or, without a table, the SDR picture placed inside
/// the HDR signal as <see cref="ShaderReference"/> defines it (decode, BT.2020, paper white, PQ).
/// <para>
/// It runs on a device it does not own, which in the layer is the game's and may be Vulkan 1.0 with no feature and no
/// extension enabled, so it uses nothing beyond that: a classic render pass and framebuffers, one combined image
/// sampler and one uniform buffer. It creates nothing dispatchable (no command buffer, no queue use): the caller
/// records the conversion into a command buffer of its own with <see cref="Record"/>.
/// </para>
/// <para>
/// The settings live in a uniform buffer that stays mapped, not in push constants, so that a command buffer recorded
/// once can be submitted for every frame and still follow <see cref="Apply"/>.
/// </para>
/// </summary>
public sealed unsafe class ShaderHdrConverter : IHdrConverter
{
    /// <summary><c>VK_SUBPASS_EXTERNAL</c>: whatever comes before or after the render pass.</summary>
    private const uint SubpassExternal = ~0u;

    private readonly ChainDevice _device;
    private readonly DeviceDispatch _d;
    private readonly int _width;
    private readonly int _height;
    private readonly VkImageView[] _sourceViews;
    private readonly VkImageView[] _destinationViews;
    private readonly VkFramebuffer[] _framebuffers;
    private readonly VkDescriptorSet[] _sets;
    private VkShaderModule _vertex;
    private VkShaderModule _fragment;
    private VkShaderModule _tableFragment;
    private VkRenderPass _renderPass;
    private VkSampler _sampler;
    private VkDescriptorSetLayout _setLayout;
    private VkDescriptorSetLayout _tableSetLayout;
    private VkPipelineLayout _layout;
    private VkDescriptorPool _pool;
    private VkPipeline _pipeline;
    private VkPipeline _tablePipeline;
    private VkBuffer _uniformBuffer;
    private VkDeviceMemory _uniformMemory;
    private ShaderUniforms* _uniforms;
    private bool _disposed;

    private ShaderHdrConverter(ChainDevice device, int width, int height, int imageCount)
    {
        _device = device;
        _d = device.Dispatch;
        _width = width;
        _height = height;
        _sourceViews = new VkImageView[imageCount];
        _destinationViews = new VkImageView[imageCount];
        _framebuffers = new VkFramebuffer[imageCount];
        _sets = new VkDescriptorSet[imageCount];
    }

    public HdrConverterCapabilities Capabilities { get; } = new(
        RequiresCuda: false,
        AcceptsBlueFirst: true,
        LoadMayBlock: false,
        ReloadsOnResize: true);

    /// <summary>True from <see cref="Create"/> until <see cref="Dispose"/>: there is nothing to load.</summary>
    public bool IsReady => !_disposed;

    /// <summary>How many source and destination pairs there are: <see cref="Record"/> takes an index below this.</summary>
    public int ImageCount => _framebuffers.Length;

    /// <summary>
    /// Makes everything a conversion needs for <paramref name="target"/>: views of every image, the render pass and
    /// framebuffers, the pipeline, the descriptor sets and the uniform buffer, already holding
    /// <paramref name="settings"/>.
    /// </summary>
    /// <exception cref="ArgumentException">The target is not one this converter takes. Nothing has been created.</exception>
    /// <exception cref="VulkanException">A Vulkan call failed. Everything made up to it has been destroyed.</exception>
    public static ShaderHdrConverter Create(ChainDevice device, in ShaderConverterTarget target, in HdrSettings settings)
    {
        ArgumentNullException.ThrowIfNull(device);
        Validate(target);

        var converter = new ShaderHdrConverter(device, target.Width, target.Height, target.Sources.Length);
        try
        {
            converter.Build(target);
            converter.Apply(settings);
            return converter;
        }
        catch
        {
            converter.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Writes the uniform block for <paramref name="settings"/>: a few dozen bytes into mapped memory, no Vulkan call
    /// and no allocation. Frames the GPU executes afterwards use it, including ones recorded earlier. A frame executing
    /// at this very moment may see part of the old values and part of the new for that one frame.
    /// <para>
    /// Without a table (conversion switched off, the table on its way, TrueHDR not to be had) the picture is SDR inside
    /// HDR. In a compare mode the left of the picture is that and the right TrueHDR's table, with a column of SDR white
    /// between them.
    /// </para>
    /// </summary>
    public void Apply(in HdrSettings settings)
    {
        ObjectDisposedException.ThrowIf(_disposed || _uniforms == null, this);
        *_uniforms = ShaderUniforms.From(settings, _width, _height);
    }

    /// <summary>
    /// Records the conversion of source <paramref name="index"/> into destination <paramref name="index"/>: one render
    /// pass with one draw, into a command buffer the caller has begun and will end and submit. No allocation.
    /// <para>
    /// When it executes, the source must be in <c>SHADER_READ_ONLY_OPTIMAL</c> and readable by the fragment shader stage;
    /// the caller makes it so before and puts it back after. The destination may be in any layout: what it held is
    /// discarded, every pixel is written, and it is left in the target's final layout, ready for anything that follows
    /// in the queue without another barrier. The destination is first touched at the colour attachment output stage,
    /// so a submission that waits for it on a semaphore (an acquired swapchain image) waits at that stage.
    /// </para>
    /// <para>
    /// The recorded commands hold no settings: a buffer recorded once may be submitted for every frame.
    /// </para>
    /// </summary>
    public void Record(VkCommandBuffer commandBuffer, int index) => Record(commandBuffer, index, null);

    /// <summary>
    /// <see cref="Record(VkCommandBuffer, int)"/> with the conversion looked up in <paramref name="table"/> in place
    /// of computed: each pixel becomes the table's entry for its stored red, green and blue. Null: computed, as
    /// before. The reference half of a compare view and its divider are computed either way, so
    /// <see cref="Apply"/> still matters.
    /// <para>
    /// When it executes the table's upload must have run, and the table must outlive every execution: a command
    /// buffer recorded with a table names it.
    /// </para>
    /// </summary>
    public void Record(VkCommandBuffer commandBuffer, int index, LookupTable? table)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, _framebuffers.Length);

        var begin = new VkRenderPassBeginInfo
        {
            renderPass = _renderPass,
            framebuffer = _framebuffers[index],
            renderArea = new VkRect2D(0, 0, (uint)_width, (uint)_height),
        };
        var sets = stackalloc VkDescriptorSet[2];
        sets[0] = _sets[index];
        sets[1] = table?.DescriptorSet ?? default;
        _d.CmdBeginRenderPass(commandBuffer, &begin, VkSubpassContents.Inline);
        _d.CmdBindPipeline(commandBuffer, VkPipelineBindPoint.Graphics, table is null ? _pipeline : _tablePipeline);
        _d.CmdBindDescriptorSets(commandBuffer, VkPipelineBindPoint.Graphics, _layout, 0, table is null ? 1u : 2u, sets, 0, null);
        _d.CmdDraw(commandBuffer, 3, 1, 0, 0);
        _d.CmdEndRenderPass(commandBuffer);
    }

    /// <summary>
    /// Destroys everything <see cref="Create"/> made. The caller guarantees that no command buffer that names it is
    /// still executing; recorded buffers that name it must not be submitted again.
    /// </summary>
    public void Dispose()
    {
        _disposed = true;
        var device = _device.Handle;
        if (_pipeline.IsNotNull)
        {
            _d.DestroyPipeline(device, _pipeline, null);
            _pipeline = default;
        }

        if (_tablePipeline.IsNotNull)
        {
            _d.DestroyPipeline(device, _tablePipeline, null);
            _tablePipeline = default;
        }

        if (_layout.IsNotNull)
        {
            _d.DestroyPipelineLayout(device, _layout, null);
            _layout = default;
        }

        // The sets go with their pool.
        if (_pool.IsNotNull)
        {
            _d.DestroyDescriptorPool(device, _pool, null);
            _pool = default;
            Array.Clear(_sets);
        }

        if (_setLayout.IsNotNull)
        {
            _d.DestroyDescriptorSetLayout(device, _setLayout, null);
            _setLayout = default;
        }

        if (_tableSetLayout.IsNotNull)
        {
            _d.DestroyDescriptorSetLayout(device, _tableSetLayout, null);
            _tableSetLayout = default;
        }

        if (_sampler.IsNotNull)
        {
            _d.DestroySampler(device, _sampler, null);
            _sampler = default;
        }

        for (var i = 0; i < _framebuffers.Length; i++)
        {
            if (_framebuffers[i].IsNotNull)
            {
                _d.DestroyFramebuffer(device, _framebuffers[i], null);
                _framebuffers[i] = default;
            }

            if (_destinationViews[i].IsNotNull)
            {
                _d.DestroyImageView(device, _destinationViews[i], null);
                _destinationViews[i] = default;
            }

            if (_sourceViews[i].IsNotNull)
            {
                _d.DestroyImageView(device, _sourceViews[i], null);
                _sourceViews[i] = default;
            }
        }

        if (_renderPass.IsNotNull)
        {
            _d.DestroyRenderPass(device, _renderPass, null);
            _renderPass = default;
        }

        DestroyShaderModules();

        if (_uniformBuffer.IsNotNull)
        {
            _d.DestroyBuffer(device, _uniformBuffer, null);
            _uniformBuffer = default;
        }

        // Freeing mapped memory unmaps it.
        _uniforms = null;
        if (_uniformMemory.IsNotNull)
        {
            _d.FreeMemory(device, _uniformMemory, null);
            _uniformMemory = default;
        }
    }

    private static void Validate(in ShaderConverterTarget target)
    {
        if (target.Width <= 0 || target.Height <= 0)
        {
            throw new ArgumentException($"A picture of {target.Width}x{target.Height} cannot be converted.", nameof(target));
        }

        if (target.SourceViewFormat is not (VkFormat.R8G8B8A8Unorm or VkFormat.B8G8R8A8Unorm or VkFormat.A2B10G10R10UnormPack32 or VkFormat.A2R10G10B10UnormPack32))
        {
            throw new ArgumentException($"Sources are viewed as R8G8B8A8_UNORM, B8G8R8A8_UNORM, A2B10G10R10_UNORM_PACK32 or A2R10G10B10_UNORM_PACK32, not {target.SourceViewFormat}.", nameof(target));
        }

        if (target.DestinationFormat is not (VkFormat.A2B10G10R10UnormPack32 or VkFormat.A2R10G10B10UnormPack32))
        {
            throw new ArgumentException($"Destinations are A2B10G10R10_UNORM_PACK32 or A2R10G10B10_UNORM_PACK32, not {target.DestinationFormat}.", nameof(target));
        }

        // A render pass cannot end in either of these.
        if (target.DestinationFinalLayout is VkImageLayout.Undefined or VkImageLayout.Preinitialized)
        {
            throw new ArgumentException($"A destination cannot be left in {target.DestinationFinalLayout}.", nameof(target));
        }

        if (target.Sources is null || target.Destinations is null || target.Sources.Length == 0 || target.Sources.Length != target.Destinations.Length)
        {
            throw new ArgumentException("There must be at least one source and as many destinations as sources.", nameof(target));
        }

        for (var i = 0; i < target.Sources.Length; i++)
        {
            if (target.Sources[i].IsNull || target.Destinations[i].IsNull)
            {
                throw new ArgumentException($"Source or destination {i} is a null handle.", nameof(target));
            }
        }
    }

    private void Build(in ShaderConverterTarget target)
    {
        var device = _device.Handle;

        CreateUniformBuffer();
        _vertex = CreateShaderModule(Shaders.Load("hdr.vert.spv"));
        _fragment = CreateShaderModule(Shaders.Load("hdr.frag.spv"));
        _tableFragment = CreateShaderModule(Shaders.Load("hdr.table.frag.spv"));
        CreateRenderPass(target.DestinationFormat, target.DestinationFinalLayout);

        for (var i = 0; i < _framebuffers.Length; i++)
        {
            _sourceViews[i] = CreateView(target.Sources[i], target.SourceViewFormat);
            _destinationViews[i] = CreateView(target.Destinations[i], target.DestinationFormat);

            var attachment = _destinationViews[i];
            var framebufferInfo = new VkFramebufferCreateInfo
            {
                renderPass = _renderPass,
                attachmentCount = 1,
                pAttachments = &attachment,
                width = (uint)_width,
                height = (uint)_height,
                layers = 1,
            };
            VkFramebuffer framebuffer;
            VulkanException.Check(_d.CreateFramebuffer(device, &framebufferInfo, null, &framebuffer), "vkCreateFramebuffer");
            _framebuffers[i] = framebuffer;
        }

        // Linear, for the side-by-side view only: everything else fetches texels and never consults the sampler.
        // Both source view formats can be filtered on every device.
        var samplerInfo = new VkSamplerCreateInfo
        {
            magFilter = VkFilter.Linear,
            minFilter = VkFilter.Linear,
            mipmapMode = VkSamplerMipmapMode.Nearest,
            addressModeU = VkSamplerAddressMode.ClampToEdge,
            addressModeV = VkSamplerAddressMode.ClampToEdge,
            addressModeW = VkSamplerAddressMode.ClampToEdge,
            maxLod = 0,
        };
        VkSampler sampler;
        VulkanException.Check(_d.CreateSampler(device, &samplerInfo, null, &sampler), "vkCreateSampler");
        _sampler = sampler;

        CreateDescriptorSets();
        _pipeline = CreatePipeline(_fragment);
        _tablePipeline = CreatePipeline(_tableFragment);

        // The pipeline keeps what it needs of them.
        DestroyShaderModules();
    }

    private void CreateUniformBuffer()
    {
        var device = _device.Handle;
        var bufferInfo = new VkBufferCreateInfo
        {
            size = (ulong)sizeof(ShaderUniforms),
            usage = VkBufferUsageFlags.UniformBuffer,
            sharingMode = VkSharingMode.Exclusive,
        };
        VkBuffer buffer;
        VulkanException.Check(_d.CreateBuffer(device, &bufferInfo, null, &buffer), "vkCreateBuffer");
        _uniformBuffer = buffer;

        // Coherent, so a write needs no flush: Apply makes no Vulkan call. Every device has such a type for a buffer.
        VkMemoryRequirements requirements;
        _d.GetBufferMemoryRequirements(device, buffer, &requirements);
        var allocation = new VkMemoryAllocateInfo
        {
            allocationSize = requirements.size,
            memoryTypeIndex = _device.FindMemoryType(requirements.memoryTypeBits, VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent),
        };
        VkDeviceMemory memory;
        VulkanException.Check(_d.AllocateMemory(device, &allocation, null, &memory), "vkAllocateMemory");
        _uniformMemory = memory;
        VulkanException.Check(_d.BindBufferMemory(device, buffer, memory, 0), "vkBindBufferMemory");

        void* mapped;
        VulkanException.Check(_d.MapMemory(device, memory, 0, (ulong)sizeof(ShaderUniforms), 0, &mapped), "vkMapMemory");
        _uniforms = (ShaderUniforms*)mapped;
    }

    private VkShaderModule CreateShaderModule(byte[] code)
    {
        fixed (byte* p = code)
        {
            var info = new VkShaderModuleCreateInfo { codeSize = (nuint)code.Length, pCode = (uint*)p };
            VkShaderModule module;
            VulkanException.Check(_d.CreateShaderModule(_device.Handle, &info, null, &module), "vkCreateShaderModule");
            return module;
        }
    }

    private void DestroyShaderModules()
    {
        if (_vertex.IsNotNull)
        {
            _d.DestroyShaderModule(_device.Handle, _vertex, null);
            _vertex = default;
        }

        if (_fragment.IsNotNull)
        {
            _d.DestroyShaderModule(_device.Handle, _fragment, null);
            _fragment = default;
        }

        if (_tableFragment.IsNotNull)
        {
            _d.DestroyShaderModule(_device.Handle, _tableFragment, null);
            _tableFragment = default;
        }
    }

    private void CreateRenderPass(VkFormat format, VkImageLayout finalLayout)
    {
        // Every pixel is written, so what the destination held is not loaded and its layout does not matter.
        var attachment = new VkAttachmentDescription
        {
            format = format,
            samples = VkSampleCountFlags.Count1,
            loadOp = VkAttachmentLoadOp.DontCare,
            storeOp = VkAttachmentStoreOp.Store,
            stencilLoadOp = VkAttachmentLoadOp.DontCare,
            stencilStoreOp = VkAttachmentStoreOp.DontCare,
            initialLayout = VkImageLayout.Undefined,
            finalLayout = finalLayout,
        };
        var reference = new VkAttachmentReference { attachment = 0, layout = VkImageLayout.ColorAttachmentOptimal };
        var subpass = new VkSubpassDescription
        {
            pipelineBindPoint = VkPipelineBindPoint.Graphics,
            colorAttachmentCount = 1,
            pColorAttachments = &reference,
        };

        // Without these the pass's two layout changes are tied to nothing useful. The first holds the change to the
        // attachment layout back to the colour output stage, which is where a submission waits for an acquired
        // swapchain image; the default would let it happen before the image is the caller's. The second makes the
        // change to the final layout something every later command in the queue comes after, whatever it does with the
        // destination (the default orders nothing after it).
        var dependencies = stackalloc VkSubpassDependency[2];
        dependencies[0] = new VkSubpassDependency
        {
            srcSubpass = SubpassExternal,
            dstSubpass = 0,
            srcStageMask = VkPipelineStageFlags.ColorAttachmentOutput,
            dstStageMask = VkPipelineStageFlags.ColorAttachmentOutput,
            srcAccessMask = 0,
            dstAccessMask = VkAccessFlags.ColorAttachmentWrite,
        };
        dependencies[1] = new VkSubpassDependency
        {
            srcSubpass = 0,
            dstSubpass = SubpassExternal,
            srcStageMask = VkPipelineStageFlags.ColorAttachmentOutput,
            dstStageMask = VkPipelineStageFlags.AllCommands,
            srcAccessMask = VkAccessFlags.ColorAttachmentWrite,
            dstAccessMask = VkAccessFlags.MemoryRead | VkAccessFlags.MemoryWrite,
        };
        var info = new VkRenderPassCreateInfo
        {
            attachmentCount = 1,
            pAttachments = &attachment,
            subpassCount = 1,
            pSubpasses = &subpass,
            dependencyCount = 2,
            pDependencies = dependencies,
        };
        VkRenderPass renderPass;
        VulkanException.Check(_d.CreateRenderPass(_device.Handle, &info, null, &renderPass), "vkCreateRenderPass");
        _renderPass = renderPass;
    }

    private VkImageView CreateView(VkImage image, VkFormat format)
    {
        var info = new VkImageViewCreateInfo
        {
            image = image,
            viewType = VkImageViewType.Image2D,
            format = format,
            subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1),
        };
        VkImageView view;
        VulkanException.Check(_d.CreateImageView(_device.Handle, &info, null, &view), "vkCreateImageView");
        return view;
    }

    private void CreateDescriptorSets()
    {
        var device = _device.Handle;
        var count = (uint)_sets.Length;

        var bindings = stackalloc VkDescriptorSetLayoutBinding[2];
        bindings[0] = new VkDescriptorSetLayoutBinding
        {
            binding = 0,
            descriptorType = VkDescriptorType.CombinedImageSampler,
            descriptorCount = 1,
            stageFlags = VkShaderStageFlags.Fragment,
        };
        bindings[1] = new VkDescriptorSetLayoutBinding
        {
            binding = 1,
            descriptorType = VkDescriptorType.UniformBuffer,
            descriptorCount = 1,
            stageFlags = VkShaderStageFlags.Fragment,
        };
        var setLayoutInfo = new VkDescriptorSetLayoutCreateInfo { bindingCount = 2, pBindings = bindings };
        VkDescriptorSetLayout setLayout;
        VulkanException.Check(_d.CreateDescriptorSetLayout(device, &setLayoutInfo, null, &setLayout), "vkCreateDescriptorSetLayout");
        _setLayout = setLayout;

        // Set 1 is the table's (LookupTable makes its own set against a layout defined the same way). The pipeline
        // that computes does not use it and nothing is bound there for it.
        _tableSetLayout = LookupTable.CreateSetLayout(_device);
        var setLayouts = stackalloc VkDescriptorSetLayout[2] { setLayout, _tableSetLayout };
        var layoutInfo = new VkPipelineLayoutCreateInfo { setLayoutCount = 2, pSetLayouts = setLayouts };
        VkPipelineLayout layout;
        VulkanException.Check(_d.CreatePipelineLayout(device, &layoutInfo, null, &layout), "vkCreatePipelineLayout");
        _layout = layout;

        var sizes = stackalloc VkDescriptorPoolSize[2];
        sizes[0] = new VkDescriptorPoolSize { type = VkDescriptorType.CombinedImageSampler, descriptorCount = count };
        sizes[1] = new VkDescriptorPoolSize { type = VkDescriptorType.UniformBuffer, descriptorCount = count };
        var poolInfo = new VkDescriptorPoolCreateInfo { maxSets = count, poolSizeCount = 2, pPoolSizes = sizes };
        VkDescriptorPool pool;
        VulkanException.Check(_d.CreateDescriptorPool(device, &poolInfo, null, &pool), "vkCreateDescriptorPool");
        _pool = pool;

        // One set for each source: the same uniform buffer, that source's view.
        var writes = stackalloc VkWriteDescriptorSet[2];
        for (var i = 0; i < _sets.Length; i++)
        {
            var allocation = new VkDescriptorSetAllocateInfo { descriptorPool = pool, descriptorSetCount = 1, pSetLayouts = &setLayout };
            VkDescriptorSet set;
            VulkanException.Check(_d.AllocateDescriptorSets(device, &allocation, &set), "vkAllocateDescriptorSets");
            _sets[i] = set;

            var image = new VkDescriptorImageInfo { sampler = _sampler, imageView = _sourceViews[i], imageLayout = VkImageLayout.ShaderReadOnlyOptimal };
            var buffer = new VkDescriptorBufferInfo { buffer = _uniformBuffer, offset = 0, range = (ulong)sizeof(ShaderUniforms) };
            writes[0] = new VkWriteDescriptorSet
            {
                dstSet = set,
                dstBinding = 0,
                descriptorCount = 1,
                descriptorType = VkDescriptorType.CombinedImageSampler,
                pImageInfo = &image,
            };
            writes[1] = new VkWriteDescriptorSet
            {
                dstSet = set,
                dstBinding = 1,
                descriptorCount = 1,
                descriptorType = VkDescriptorType.UniformBuffer,
                pBufferInfo = &buffer,
            };
            _d.UpdateDescriptorSets(device, 2, writes, 0, null);
        }
    }

    private VkPipeline CreatePipeline(VkShaderModule fragment)
    {
        fixed (byte* entry = "main"u8)
        {
            var stages = stackalloc VkPipelineShaderStageCreateInfo[2];
            stages[0] = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.Vertex, module = _vertex, pName = entry };
            stages[1] = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.Fragment, module = fragment, pName = entry };

            // The size never changes (a new size is a new converter), so the viewport is part of the pipeline and
            // Record has nothing to set.
            var viewport = new VkViewport { x = 0, y = 0, width = _width, height = _height, minDepth = 0, maxDepth = 1 };
            var scissor = new VkRect2D(0, 0, (uint)_width, (uint)_height);
            var vertexInput = new VkPipelineVertexInputStateCreateInfo();
            var inputAssembly = new VkPipelineInputAssemblyStateCreateInfo { topology = VkPrimitiveTopology.TriangleList };
            var viewportState = new VkPipelineViewportStateCreateInfo { viewportCount = 1, pViewports = &viewport, scissorCount = 1, pScissors = &scissor };
            var raster = new VkPipelineRasterizationStateCreateInfo
            {
                polygonMode = VkPolygonMode.Fill,
                cullMode = VkCullModeFlags.None,
                frontFace = VkFrontFace.CounterClockwise,
                lineWidth = 1.0f,
            };
            var multisample = new VkPipelineMultisampleStateCreateInfo { rasterizationSamples = VkSampleCountFlags.Count1 };
            var blendAttachment = new VkPipelineColorBlendAttachmentState
            {
                blendEnable = false,
                colorWriteMask = VkColorComponentFlags.R | VkColorComponentFlags.G | VkColorComponentFlags.B | VkColorComponentFlags.A,
            };
            var blend = new VkPipelineColorBlendStateCreateInfo { attachmentCount = 1, pAttachments = &blendAttachment };

            var info = new VkGraphicsPipelineCreateInfo
            {
                stageCount = 2,
                pStages = stages,
                pVertexInputState = &vertexInput,
                pInputAssemblyState = &inputAssembly,
                pViewportState = &viewportState,
                pRasterizationState = &raster,
                pMultisampleState = &multisample,
                pColorBlendState = &blend,
                layout = _layout,
                renderPass = _renderPass,
                subpass = 0,
            };
            VkPipeline pipeline;
            VulkanException.Check(_d.CreateGraphicsPipelines(_device.Handle, default, 1, &info, null, &pipeline), "vkCreateGraphicsPipelines");
            return pipeline;
        }
    }
}

/// <summary>The SPIR-V checked in under <c>native/shaders/spirv</c>, embedded in this assembly.</summary>
internal static class Shaders
{
    public const string ResourcePrefix = "NvHdrVk.Vulkan.Shaders.";

    public static byte[] Load(string name)
    {
        using var stream = typeof(Shaders).Assembly.GetManifestResourceStream(ResourcePrefix + name)
            ?? throw new InvalidOperationException($"Embedded shader {name} is missing.");
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }
}
