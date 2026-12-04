using System.Numerics;
using System.Runtime.InteropServices;
using Hexa.NET.ImGui;
using NvHdrVk.Core.Color;
using NvHdrVk.Vulkan;
using NvHdrVk.Vulkan.Dispatch;
using Vortice.Vulkan;

namespace NvHdrVk.Overlay;

/// <summary>What the pictures the menu is drawn into hold, which decides what the menu's sRGB colours are turned into.</summary>
public enum MenuEncoding
{
    /// <summary>sRGB-encoded values in a UNORM format: an SDR picture as most games present it. Colours are written as they are.</summary>
    SrgbEncoded = 0,

    /// <summary>An sRGB format, which encodes what is written to it: colours are decoded first.</summary>
    SrgbFormat = 1,

    /// <summary>HDR10: BT.2020 primaries, PQ-encoded. Colours are given the menu's luminance and encoded.</summary>
    Hdr10 = 2,
}

/// <summary>
/// What a <see cref="MenuRenderer"/> draws into: a set of images of one size and format. The array is read while the
/// renderer is created and not kept.
/// </summary>
/// <param name="Width">Pixels across, of every image.</param>
/// <param name="Height">Pixels down.</param>
/// <param name="Format">The images' format; they are viewed in it.</param>
/// <param name="Images">The pictures. Each can be a colour attachment.</param>
/// <param name="Layout">The layout an image is in when the menu is drawn over it, and is left in.</param>
/// <param name="Encoding">What the images hold.</param>
public readonly record struct MenuTarget(int Width, int Height, VkFormat Format, VkImage[] Images, VkImageLayout Layout, MenuEncoding Encoding);

/// <summary>The push constants of <c>native/shaders/menu.vert</c> and <c>menu.frag</c>, member for member.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct MenuConstants
{
    public Vector2 Scale;
    public Vector2 Translate;
    public float White;
    public int Encoding;
}

/// <summary>
/// Draws Dear ImGui's triangles over a set of pictures, on a device it does not own: in the layer the game's, which
/// may be Vulkan 1.0 with no feature and no extension enabled, so nothing beyond that is used. Like
/// <see cref="ShaderHdrConverter"/> it creates nothing dispatchable: the caller gives <see cref="Record"/> a command
/// buffer it has begun, and ends and submits it.
/// <para>
/// The menu is drawn in the pictures' own colours (<see cref="MenuEncoding"/>): into HDR10 its sRGB colours go as
/// BT.2020 PQ with white at the luminance <see cref="Record"/> is given.
/// </para>
/// <para>
/// Everything a frame needs lives once for each picture (vertices, indices, the bytes of a texture on their way to
/// the GPU), and <see cref="Record"/> for a picture may only be called when the commands it recorded for that picture
/// the time before have finished executing: that is what makes writing over them safe. A swapchain gives exactly
/// that, an image coming round again after its present.
/// </para>
/// <para>
/// It owns the toolkit's textures (the font) for as long as it lives: one renderer draws a menu at a time. Disposing
/// of it hands them back, and the toolkit asks the next renderer to make them again.
/// </para>
/// <para>Not thread-safe. A frame allocates nothing on the managed heap.</para>
/// </summary>
public sealed unsafe class MenuRenderer : IDisposable
{
    /// <summary><c>VK_SUBPASS_EXTERNAL</c>: whatever comes before or after the render pass.</summary>
    private const uint SubpassExternal = ~0u;

    /// <summary>Textures alive at once, those waiting to be destroyed included. The toolkit has one, and two while it makes a bigger one.</summary>
    private const int MaxTextures = 16;

    private readonly VulkanDevice _device;
    private readonly DeviceDispatch _d;
    private readonly int _width;
    private readonly int _height;
    private readonly MenuEncoding _encoding;
    private readonly VkImageView[] _views;
    private readonly VkFramebuffer[] _framebuffers;
    private readonly PictureBuffers[] _pictures;
    private readonly Texture[] _textures = new Texture[MaxTextures];
    private readonly VkDescriptorSet[] _sets = new VkDescriptorSet[MaxTextures];
    private VkRenderPass _renderPass;
    private VkSampler _sampler;
    private VkDescriptorSetLayout _setLayout;
    private VkPipelineLayout _layout;
    private VkDescriptorPool _pool;
    private VkPipeline _pipeline;
    private bool _disposed;

    private MenuRenderer(VulkanDevice device, in MenuTarget target)
    {
        _device = device;
        _d = device.Dispatch;
        _width = target.Width;
        _height = target.Height;
        _encoding = target.Encoding;
        _views = new VkImageView[target.Images.Length];
        _framebuffers = new VkFramebuffer[target.Images.Length];
        _pictures = new PictureBuffers[target.Images.Length];
    }

    /// <summary>How many pictures there are: <see cref="Record"/> takes an index below this.</summary>
    public int ImageCount => _framebuffers.Length;

    /// <summary>Frames recorded.</summary>
    public long Frames { get; private set; }

    /// <summary>Whether the record under way has put a texture's pixels into its command buffer, which must then be submitted whatever else happens.</summary>
    private bool _copied;

    /// <summary>
    /// Why the last <see cref="Record"/> that returned false recorded nothing, for a log: null when there was simply
    /// nothing to draw. One of a few fixed sentences, so that reading it costs a frame nothing.
    /// </summary>
    public string? LastFailure { get; private set; }

    /// <summary>Textures made for the toolkit so far.</summary>
    public long TexturesCreated { get; private set; }

    /// <summary>Textures made and not yet destroyed, those waiting for the GPU to let go of them included.</summary>
    public int TexturesAlive
    {
        get
        {
            var alive = 0;
            foreach (ref readonly var texture in _textures.AsSpan())
            {
                alive += texture.Image.IsNotNull ? 1 : 0;
            }

            return alive;
        }
    }

    /// <summary>
    /// Makes everything drawing needs for <paramref name="target"/>: views of every image, the render pass and
    /// framebuffers, the pipeline. Buffers and textures are made by the first frames, to the size they need.
    /// </summary>
    /// <exception cref="ArgumentException">The target is not one the menu can be drawn into. Nothing has been created.</exception>
    /// <exception cref="VulkanException">A Vulkan call failed. Everything made up to it has been destroyed.</exception>
    public static MenuRenderer Create(VulkanDevice device, in MenuTarget target)
    {
        ArgumentNullException.ThrowIfNull(device);
        Validate(target);
        var renderer = new MenuRenderer(device, target);
        try
        {
            renderer.Build(target);
            return renderer;
        }
        catch
        {
            renderer.Dispose();
            throw;
        }
    }

    /// <summary>
    /// What a draw command's callback is when the command is a change of luminance and not a call. Never called:
    /// only compared with.
    /// </summary>
    public static void* LuminanceMarker => (void*)0x4E56_4844;

    /// <summary>
    /// Records one frame of menu over picture <paramref name="index"/> into a command buffer the caller has begun and
    /// will end and submit: the toolkit's textures that are new or have changed, then one render pass with the
    /// triangles. When it executes the picture must be in the target's layout, and is left in it.
    /// <para>
    /// The commands this recorded for the same picture the time before must have finished executing (see the class).
    /// </para>
    /// </summary>
    /// <param name="commandBuffer">Begun by the caller.</param>
    /// <param name="index">Which picture.</param>
    /// <param name="drawData">The toolkit's frame: <see cref="ImGuiMenu.DrawData"/>.</param>
    /// <param name="whiteNits">HDR10: the luminance of the menu's white.</param>
    /// <remarks>
    /// A command whose callback is <see cref="LuminanceMarker"/> draws nothing: the commands after it are drawn with
    /// white at the luminance its data holds (a float's bits, in nits), which is how a calibration pattern is
    /// brighter than the menu. In an SDR target it changes nothing.
    /// </remarks>
    /// <returns>
    /// False when nothing was recorded: there is nothing to draw, or a buffer or a texture could not be made (the
    /// frame goes without the menu, and the next one tries again). True when anything was, and the command buffer
    /// must then be submitted: a texture that was new in a frame with no triangles (the toolkit's first) has been
    /// told to the toolkit as made, and its pixels are in these commands.
    /// </returns>
    public bool Record(VkCommandBuffer commandBuffer, int index, ImDrawData* drawData, float whiteNits)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, _framebuffers.Length);
        LastFailure = null;
        _copied = false;
        if (drawData == null)
        {
            return false;
        }

        // Whatever waited for this picture's last frame to finish need wait no longer.
        Collect(index);
        ref var picture = ref _pictures[index];
        if (!Upload(commandBuffer, ref picture, index, drawData))
        {
            return _copied;
        }

        if (drawData->CmdListsCount == 0 || drawData->TotalVtxCount == 0 || drawData->TotalIdxCount == 0)
        {
            return _copied;
        }

        if (!Reserve(ref picture.Vertices, (ulong)drawData->TotalVtxCount * (ulong)sizeof(ImDrawVert), VkBufferUsageFlags.VertexBuffer)
            || !Reserve(ref picture.Indices, (ulong)drawData->TotalIdxCount * sizeof(ushort), VkBufferUsageFlags.IndexBuffer))
        {
            LastFailure = "a buffer for the menu's triangles could not be made";
            return _copied;
        }

        var vertices = (ImDrawVert*)picture.Vertices.Mapped;
        var indices = (ushort*)picture.Indices.Mapped;
        for (var l = 0; l < drawData->CmdListsCount; l++)
        {
            var list = drawData->CmdLists.Data[l].Handle;
            NativeMemory.Copy(list->VtxBuffer.Data, vertices, (nuint)list->VtxBuffer.Size * (nuint)sizeof(ImDrawVert));
            NativeMemory.Copy(list->IdxBuffer.Data, indices, (nuint)list->IdxBuffer.Size * sizeof(ushort));
            vertices += list->VtxBuffer.Size;
            indices += list->IdxBuffer.Size;
        }

        var begin = new VkRenderPassBeginInfo
        {
            renderPass = _renderPass,
            framebuffer = _framebuffers[index],
            renderArea = new VkRect2D(0, 0, (uint)_width, (uint)_height),
        };
        _d.CmdBeginRenderPass(commandBuffer, &begin, VkSubpassContents.Inline);
        _d.CmdBindPipeline(commandBuffer, VkPipelineBindPoint.Graphics, _pipeline);
        var vertexBuffer = picture.Vertices.Buffer;
        ulong offset = 0;
        _d.CmdBindVertexBuffers(commandBuffer, 0, 1, &vertexBuffer, &offset);
        _d.CmdBindIndexBuffer(commandBuffer, picture.Indices.Buffer, 0, VkIndexType.Uint16);
        var viewport = new VkViewport { x = 0, y = 0, width = _width, height = _height, minDepth = 0, maxDepth = 1 };
        _d.CmdSetViewport(commandBuffer, 0, 1, &viewport);

        // The toolkit's positions are pixels from DisplayPos; the picture is DisplaySize of them across and down.
        var scale = new Vector2(2f / drawData->DisplaySize.X, 2f / drawData->DisplaySize.Y);
        var constants = new MenuConstants
        {
            Scale = scale,
            Translate = new Vector2(-1f - (drawData->DisplayPos.X * scale.X), -1f - (drawData->DisplayPos.Y * scale.Y)),
            White = (float)(Math.Max(whiteNits, 1f) / TransferFunctions.PqPeakNits),
            Encoding = (int)_encoding,
        };
        _d.CmdPushConstants(commandBuffer, _layout, VkShaderStageFlags.Vertex | VkShaderStageFlags.Fragment, 0, (uint)sizeof(MenuConstants), &constants);

        var bound = -1;
        uint firstVertex = 0;
        uint firstIndex = 0;
        for (var l = 0; l < drawData->CmdListsCount; l++)
        {
            var list = drawData->CmdLists.Data[l].Handle;
            for (var c = 0; c < list->CmdBuffer.Size; c++)
            {
                ref var command = ref list->CmdBuffer.Data[c];
                // Read as it stands, not through the toolkit's own reader: that one asserts that the texture has
                // been made, and here one that has not is simply not drawn.
                var named = command.TexRef.TexData != null ? command.TexRef.TexData->TexID : command.TexRef.TexID;
                var entry = (int)named.Handle - 1;
                if (command.UserCallback == LuminanceMarker)
                {
                    // Not a call: what follows is drawn with its white at this luminance, or (0) at the menu's again.
                    var nits = BitConverter.UInt32BitsToSingle((uint)(nuint)command.UserCallbackData);
                    constants.White = (float)(Math.Max(nits > 0f ? nits : whiteNits, 1f) / TransferFunctions.PqPeakNits);
                    _d.CmdPushConstants(commandBuffer, _layout, VkShaderStageFlags.Vertex | VkShaderStageFlags.Fragment, 0, (uint)sizeof(MenuConstants), &constants);
                    continue;
                }

                if (command.UserCallback != null || command.ElemCount == 0 || (uint)entry >= MaxTextures || _textures[entry].Image.IsNull)
                {
                    continue;
                }

                // The clip rectangle is in the toolkit's pixels: brought to the picture's and cut to it.
                var left = Math.Clamp(command.ClipRect.X - drawData->DisplayPos.X, 0f, _width);
                var top = Math.Clamp(command.ClipRect.Y - drawData->DisplayPos.Y, 0f, _height);
                var right = Math.Clamp(command.ClipRect.Z - drawData->DisplayPos.X, 0f, _width);
                var bottom = Math.Clamp(command.ClipRect.W - drawData->DisplayPos.Y, 0f, _height);
                if (right <= left || bottom <= top)
                {
                    continue;
                }

                var scissor = new VkRect2D((int)left, (int)top, (uint)(right - left), (uint)(bottom - top));
                _d.CmdSetScissor(commandBuffer, 0, 1, &scissor);
                if (entry != bound)
                {
                    var set = _sets[entry];
                    _d.CmdBindDescriptorSets(commandBuffer, VkPipelineBindPoint.Graphics, _layout, 0, 1, &set, 0, null);
                    _textures[entry].UsedBy |= 1u << index;
                    bound = entry;
                }

                _d.CmdDrawIndexed(commandBuffer, command.ElemCount, 1, firstIndex + command.IdxOffset, (int)(firstVertex + command.VtxOffset), 0);
            }

            firstVertex += (uint)list->VtxBuffer.Size;
            firstIndex += (uint)list->IdxBuffer.Size;
        }

        _d.CmdEndRenderPass(commandBuffer);
        Frames++;
        return true;
    }

    /// <summary>
    /// Hands the toolkit's textures back to it and destroys nothing: for a renderer whose device may still be
    /// executing what it recorded and cannot be waited for. What it made is leaked, which is safe; the toolkit asks
    /// whoever draws it next for its textures again. After this the renderer records nothing.
    /// </summary>
    public void Abandon()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        for (var i = 0; i < _textures.Length; i++)
        {
            ref var texture = ref _textures[i];
            if (texture.Owner != null)
            {
                texture.Owner->SetTexID(default);
                texture.Owner->SetStatus(ImTextureStatus.Destroyed);
                texture.Owner = null;
            }
        }
    }

    /// <summary>
    /// Destroys everything this made and hands the toolkit's textures back to it. The caller guarantees that no
    /// command buffer that names any of it is executing or will be submitted, and that the toolkit is not in the
    /// middle of a frame on another thread.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        var device = _device.Handle;
        for (var i = 0; i < _textures.Length; i++)
        {
            ref var texture = ref _textures[i];
            if (texture.Owner != null)
            {
                // The toolkit sees a texture its renderer destroyed, and asks for it again from whoever draws next.
                texture.Owner->SetTexID(default);
                texture.Owner->SetStatus(ImTextureStatus.Destroyed);
            }

            Destroy(ref texture);
        }

        for (var i = 0; i < _pictures.Length; i++)
        {
            Destroy(ref _pictures[i].Vertices);
            Destroy(ref _pictures[i].Indices);
            Destroy(ref _pictures[i].Staging);
        }

        if (_pipeline.IsNotNull)
        {
            _d.DestroyPipeline(device, _pipeline, null);
            _pipeline = default;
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

        for (var i = 0; i < _framebuffers.Length; i++)
        {
            if (_framebuffers[i].IsNotNull)
            {
                _d.DestroyFramebuffer(device, _framebuffers[i], null);
                _framebuffers[i] = default;
            }

            if (_views[i].IsNotNull)
            {
                _d.DestroyImageView(device, _views[i], null);
                _views[i] = default;
            }
        }

        if (_renderPass.IsNotNull)
        {
            _d.DestroyRenderPass(device, _renderPass, null);
            _renderPass = default;
        }
    }

    private static void Validate(in MenuTarget target)
    {
        if (target.Width <= 0 || target.Height <= 0)
        {
            throw new ArgumentException($"A menu cannot be drawn into a picture of {target.Width}x{target.Height}.", nameof(target));
        }

        if (target.Format == VkFormat.Undefined || !Enum.IsDefined(target.Encoding))
        {
            throw new ArgumentException($"A menu cannot be drawn into {target.Format} as {target.Encoding}.", nameof(target));
        }

        // A render pass can neither begin nor end in either of these.
        if (target.Layout is VkImageLayout.Undefined or VkImageLayout.Preinitialized)
        {
            throw new ArgumentException($"A picture in {target.Layout} holds nothing to draw over.", nameof(target));
        }

        if (target.Images is null || target.Images.Length is 0 or > 32)
        {
            throw new ArgumentException("There must be between 1 and 32 pictures.", nameof(target));
        }

        foreach (var image in target.Images)
        {
            if (image.IsNull)
            {
                throw new ArgumentException("A picture is a null handle.", nameof(target));
            }
        }
    }

    private void Build(in MenuTarget target)
    {
        var device = _device.Handle;
        CreateRenderPass(target.Format, target.Layout);
        for (var i = 0; i < _framebuffers.Length; i++)
        {
            var viewInfo = new VkImageViewCreateInfo
            {
                image = target.Images[i],
                viewType = VkImageViewType.Image2D,
                format = target.Format,
                subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1),
            };
            VkImageView view;
            Check(_d.CreateImageView(device, &viewInfo, null, &view), "vkCreateImageView");
            _views[i] = view;
            var framebufferInfo = new VkFramebufferCreateInfo
            {
                renderPass = _renderPass,
                attachmentCount = 1,
                pAttachments = &view,
                width = (uint)_width,
                height = (uint)_height,
                layers = 1,
            };
            VkFramebuffer framebuffer;
            Check(_d.CreateFramebuffer(device, &framebufferInfo, null, &framebuffer), "vkCreateFramebuffer");
            _framebuffers[i] = framebuffer;
        }

        // The font's texture is drawn at its own size; linear for the menu's sizes in between.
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
        Check(_d.CreateSampler(device, &samplerInfo, null, &sampler), "vkCreateSampler");
        _sampler = sampler;

        var binding = new VkDescriptorSetLayoutBinding
        {
            binding = 0,
            descriptorType = VkDescriptorType.CombinedImageSampler,
            descriptorCount = 1,
            stageFlags = VkShaderStageFlags.Fragment,
        };
        var setLayoutInfo = new VkDescriptorSetLayoutCreateInfo { bindingCount = 1, pBindings = &binding };
        VkDescriptorSetLayout setLayout;
        Check(_d.CreateDescriptorSetLayout(device, &setLayoutInfo, null, &setLayout), "vkCreateDescriptorSetLayout");
        _setLayout = setLayout;

        var range = new VkPushConstantRange { stageFlags = VkShaderStageFlags.Vertex | VkShaderStageFlags.Fragment, offset = 0, size = (uint)sizeof(MenuConstants) };
        var layoutInfo = new VkPipelineLayoutCreateInfo { setLayoutCount = 1, pSetLayouts = &setLayout, pushConstantRangeCount = 1, pPushConstantRanges = &range };
        VkPipelineLayout layout;
        Check(_d.CreatePipelineLayout(device, &layoutInfo, null, &layout), "vkCreatePipelineLayout");
        _layout = layout;

        // One set for each texture there can be, made now and written when a texture takes the place: nothing is
        // ever freed back to the pool.
        var size = new VkDescriptorPoolSize { type = VkDescriptorType.CombinedImageSampler, descriptorCount = MaxTextures };
        var poolInfo = new VkDescriptorPoolCreateInfo { maxSets = MaxTextures, poolSizeCount = 1, pPoolSizes = &size };
        VkDescriptorPool pool;
        Check(_d.CreateDescriptorPool(device, &poolInfo, null, &pool), "vkCreateDescriptorPool");
        _pool = pool;
        for (var i = 0; i < MaxTextures; i++)
        {
            var allocation = new VkDescriptorSetAllocateInfo { descriptorPool = pool, descriptorSetCount = 1, pSetLayouts = &setLayout };
            VkDescriptorSet set;
            Check(_d.AllocateDescriptorSets(device, &allocation, &set), "vkAllocateDescriptorSets");
            _sets[i] = set;
        }

        CreatePipeline();
    }

    private void CreateRenderPass(VkFormat format, VkImageLayout layout)
    {
        // The picture is there already and stays: loaded, drawn over, stored, and left in the layout it came in.
        var attachment = new VkAttachmentDescription
        {
            format = format,
            samples = VkSampleCountFlags.Count1,
            loadOp = VkAttachmentLoadOp.Load,
            storeOp = VkAttachmentStoreOp.Store,
            stencilLoadOp = VkAttachmentLoadOp.DontCare,
            stencilStoreOp = VkAttachmentStoreOp.DontCare,
            initialLayout = layout,
            finalLayout = layout,
        };
        var reference = new VkAttachmentReference { attachment = 0, layout = VkImageLayout.ColorAttachmentOptimal };
        var subpass = new VkSubpassDescription
        {
            pipelineBindPoint = VkPipelineBindPoint.Graphics,
            colorAttachmentCount = 1,
            pColorAttachments = &reference,
        };

        // As in ShaderHdrConverter. The first comes after whatever wrote the picture, at whatever stage (the
        // conversion's colour output, a game's last pass) and holds the change of layout back to the colour output
        // stage, where a submission waits for an acquired swapchain image. The second makes the change back
        // something every later command in the queue comes after.
        var dependencies = stackalloc VkSubpassDependency[2];
        dependencies[0] = new VkSubpassDependency
        {
            srcSubpass = SubpassExternal,
            dstSubpass = 0,
            srcStageMask = VkPipelineStageFlags.AllCommands,
            dstStageMask = VkPipelineStageFlags.ColorAttachmentOutput,
            srcAccessMask = VkAccessFlags.MemoryRead | VkAccessFlags.MemoryWrite,
            dstAccessMask = VkAccessFlags.ColorAttachmentRead | VkAccessFlags.ColorAttachmentWrite,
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
        Check(_d.CreateRenderPass(_device.Handle, &info, null, &renderPass), "vkCreateRenderPass");
        _renderPass = renderPass;
    }

    private void CreatePipeline()
    {
        var device = _device.Handle;
        var vertex = CreateShaderModule(MenuResources.Shader("menu.vert.spv"));
        var fragment = default(VkShaderModule);
        try
        {
            fragment = CreateShaderModule(MenuResources.Shader("menu.frag.spv"));
            fixed (byte* entry = "main"u8)
            {
                var stages = stackalloc VkPipelineShaderStageCreateInfo[2];
                stages[0] = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.Vertex, module = vertex, pName = entry };
                stages[1] = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.Fragment, module = fragment, pName = entry };

                // ImDrawVert: a position, a place in the texture, a colour of four bytes.
                var bindingDescription = new VkVertexInputBindingDescription { binding = 0, stride = (uint)sizeof(ImDrawVert), inputRate = VkVertexInputRate.Vertex };
                var attributes = stackalloc VkVertexInputAttributeDescription[3];
                attributes[0] = new VkVertexInputAttributeDescription { location = 0, binding = 0, format = VkFormat.R32G32Sfloat, offset = 0 };
                attributes[1] = new VkVertexInputAttributeDescription { location = 1, binding = 0, format = VkFormat.R32G32Sfloat, offset = 8 };
                attributes[2] = new VkVertexInputAttributeDescription { location = 2, binding = 0, format = VkFormat.R8G8B8A8Unorm, offset = 16 };
                var vertexInput = new VkPipelineVertexInputStateCreateInfo
                {
                    vertexBindingDescriptionCount = 1,
                    pVertexBindingDescriptions = &bindingDescription,
                    vertexAttributeDescriptionCount = 3,
                    pVertexAttributeDescriptions = attributes,
                };
                var inputAssembly = new VkPipelineInputAssemblyStateCreateInfo { topology = VkPrimitiveTopology.TriangleList };

                // The scissor changes with every command and the viewport is set with it.
                var viewportState = new VkPipelineViewportStateCreateInfo { viewportCount = 1, scissorCount = 1 };
                var dynamicStates = stackalloc VkDynamicState[2] { VkDynamicState.Viewport, VkDynamicState.Scissor };
                var dynamic = new VkPipelineDynamicStateCreateInfo { dynamicStateCount = 2, pDynamicStates = dynamicStates };
                var raster = new VkPipelineRasterizationStateCreateInfo
                {
                    polygonMode = VkPolygonMode.Fill,
                    cullMode = VkCullModeFlags.None,
                    frontFace = VkFrontFace.CounterClockwise,
                    lineWidth = 1.0f,
                };
                var multisample = new VkPipelineMultisampleStateCreateInfo { rasterizationSamples = VkSampleCountFlags.Count1 };

                // Over the picture, by the menu's alpha. The picture's own alpha is left as it was: a swapchain's is
                // not the menu's to change, and in ten-bit formats it is two bits.
                var blendAttachment = new VkPipelineColorBlendAttachmentState
                {
                    blendEnable = true,
                    srcColorBlendFactor = VkBlendFactor.SrcAlpha,
                    dstColorBlendFactor = VkBlendFactor.OneMinusSrcAlpha,
                    colorBlendOp = VkBlendOp.Add,
                    srcAlphaBlendFactor = VkBlendFactor.One,
                    dstAlphaBlendFactor = VkBlendFactor.OneMinusSrcAlpha,
                    alphaBlendOp = VkBlendOp.Add,
                    colorWriteMask = VkColorComponentFlags.R | VkColorComponentFlags.G | VkColorComponentFlags.B,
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
                    pDynamicState = &dynamic,
                    layout = _layout,
                    renderPass = _renderPass,
                    subpass = 0,
                };
                VkPipeline pipeline;
                Check(_d.CreateGraphicsPipelines(device, default, 1, &info, null, &pipeline), "vkCreateGraphicsPipelines");
                _pipeline = pipeline;
            }
        }
        finally
        {
            // The pipeline keeps what it needs of them.
            _d.DestroyShaderModule(device, vertex, null);
            if (fragment.IsNotNull)
            {
                _d.DestroyShaderModule(device, fragment, null);
            }
        }
    }

    private static void Check(VkResult result, string call)
    {
        if (result != VkResult.Success)
        {
            throw new VulkanException(result, call);
        }
    }

    private VkShaderModule CreateShaderModule(byte[] code)
    {
        fixed (byte* p = code)
        {
            var info = new VkShaderModuleCreateInfo { codeSize = (nuint)code.Length, pCode = (uint*)p };
            VkShaderModule module;
            Check(_d.CreateShaderModule(_device.Handle, &info, null, &module), "vkCreateShaderModule");
            return module;
        }
    }

    /// <summary>
    /// Does what the toolkit asks about its textures in this frame: makes the new ones, copies in what changed, and
    /// lets go of those it has done with. The copies are recorded ahead of the render pass.
    /// </summary>
    /// <returns>False when a texture could not be made or filled: the frame is not drawn.</returns>
    private bool Upload(VkCommandBuffer commandBuffer, ref PictureBuffers picture, int index, ImDrawData* drawData)
    {
        if (drawData->Textures == null)
        {
            return true;
        }

        // First how many bytes go to the GPU in this frame, so that they have one buffer to go through.
        ulong bytes = 0;
        var textures = drawData->Textures;
        for (var t = 0; t < textures->Size; t++)
        {
            var texture = textures->Data[t].Handle;
            if (texture->Status == ImTextureStatus.WantCreate)
            {
                bytes += (ulong)texture->Width * (ulong)texture->Height * 4;
            }
            else if (texture->Status == ImTextureStatus.WantUpdates)
            {
                bytes += (ulong)texture->UpdateRect.W * texture->UpdateRect.H * 4;
            }
        }

        if (bytes != 0 && !Reserve(ref picture.Staging, bytes, VkBufferUsageFlags.TransferSrc))
        {
            LastFailure = "a buffer for the menu's letters could not be made";
            return false;
        }

        ulong offset = 0;
        for (var t = 0; t < textures->Size; t++)
        {
            var texture = textures->Data[t].Handle;
            switch (texture->Status)
            {
                case ImTextureStatus.WantCreate:
                    if (texture->Format != ImTextureFormat.Rgba32)
                    {
                        LastFailure = "the toolkit's texture is not of four bytes a pixel";
                        return false;
                    }

                    if (!TryCreate(texture, out var entry))
                    {
                        LastFailure = "a texture for the menu's letters could not be made";
                        return false;
                    }

                    Copy(commandBuffer, index, ref picture, ref _textures[entry], texture, 0, 0, texture->Width, texture->Height, ref offset, created: true);
                    texture->SetTexID(new ImTextureID((ulong)entry + 1));
                    texture->SetStatus(ImTextureStatus.Ok);
                    break;

                case ImTextureStatus.WantUpdates:
                    var updated = (int)texture->GetTexID().Handle - 1;
                    if ((uint)updated >= MaxTextures || _textures[updated].Owner != texture)
                    {
                        LastFailure = "the toolkit changed a texture this renderer did not make";
                        return false;
                    }

                    Copy(commandBuffer, index, ref picture, ref _textures[updated], texture, texture->UpdateRect.X, texture->UpdateRect.Y, texture->UpdateRect.W, texture->UpdateRect.H, ref offset, created: false);
                    texture->SetStatus(ImTextureStatus.Ok);
                    break;

                case ImTextureStatus.WantDestroy when texture->UnusedFrames > 0:
                    var retired = (int)texture->GetTexID().Handle - 1;
                    if ((uint)retired < MaxTextures && _textures[retired].Owner == texture)
                    {
                        // Frames recorded for other pictures may still be drawing with it: it goes when each of
                        // those has come round again (Collect). Only the pictures whose frame names it are waited
                        // for: a swapchain need not hand out every one of its images, and waiting for one that
                        // never comes would keep the texture, and in the end every place there is for one.
                        _textures[retired].Owner = null;
                        if (_textures[retired].UsedBy == 0)
                        {
                            Destroy(ref _textures[retired]);
                        }
                    }

                    texture->SetTexID(default);
                    texture->SetStatus(ImTextureStatus.Destroyed);
                    break;

                default:
                    break;
            }
        }

        return true;
    }

    /// <summary>
    /// Picture <paramref name="index"/>'s last frame has finished: it names no texture any more, and retired
    /// textures that waited only for it are destroyed.
    /// </summary>
    private void Collect(int index)
    {
        for (var i = 0; i < _textures.Length; i++)
        {
            ref var texture = ref _textures[i];
            if (texture.Image.IsNotNull)
            {
                texture.UsedBy &= ~(1u << index);
                if (texture.Owner == null && texture.UsedBy == 0)
                {
                    Destroy(ref texture);
                }
            }
        }
    }

    private bool TryCreate(ImTextureData* owner, out int entry)
    {
        entry = -1;
        for (var i = 0; i < _textures.Length; i++)
        {
            if (_textures[i].Image.IsNull)
            {
                entry = i;
                break;
            }
        }

        if (entry < 0 || owner->Width <= 0 || owner->Height <= 0)
        {
            return false;
        }

        var device = _device.Handle;
        ref var texture = ref _textures[entry];
        var imageInfo = new VkImageCreateInfo
        {
            imageType = VkImageType.Image2D,
            format = VkFormat.R8G8B8A8Unorm,
            extent = new VkExtent3D(owner->Width, owner->Height, 1),
            mipLevels = 1,
            arrayLayers = 1,
            samples = VkSampleCountFlags.Count1,
            tiling = VkImageTiling.Optimal,
            usage = VkImageUsageFlags.Sampled | VkImageUsageFlags.TransferDst,
            sharingMode = VkSharingMode.Exclusive,
            initialLayout = VkImageLayout.Undefined,
        };
        VkImage image;
        if (_d.CreateImage(device, &imageInfo, null, &image) != VkResult.Success)
        {
            return false;
        }

        texture.Image = image;
        VkMemoryRequirements requirements;
        _d.GetImageMemoryRequirements(device, image, &requirements);
        VkDeviceMemory memory;
        var allocation = new VkMemoryAllocateInfo();
        var found = true;
        try
        {
            allocation = new VkMemoryAllocateInfo { allocationSize = requirements.size, memoryTypeIndex = _device.FindMemoryType(requirements.memoryTypeBits, VkMemoryPropertyFlags.DeviceLocal) };
        }
        catch (VulkanException)
        {
            found = false;
        }

        if (!found || _d.AllocateMemory(device, &allocation, null, &memory) != VkResult.Success)
        {
            Destroy(ref texture);
            return false;
        }

        texture.Memory = memory;
        var viewInfo = new VkImageViewCreateInfo
        {
            image = image,
            viewType = VkImageViewType.Image2D,
            format = VkFormat.R8G8B8A8Unorm,
            subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1),
        };
        VkImageView view;
        if (_d.BindImageMemory(device, image, memory, 0) != VkResult.Success || _d.CreateImageView(device, &viewInfo, null, &view) != VkResult.Success)
        {
            Destroy(ref texture);
            return false;
        }

        texture.View = view;
        texture.Owner = owner;
        texture.UsedBy = 0;

        // The place's set has not been in a frame since the texture before it was destroyed, which was after every
        // frame that used it.
        var imageDescription = new VkDescriptorImageInfo { sampler = _sampler, imageView = view, imageLayout = VkImageLayout.ShaderReadOnlyOptimal };
        var write = new VkWriteDescriptorSet
        {
            dstSet = _sets[entry],
            dstBinding = 0,
            descriptorCount = 1,
            descriptorType = VkDescriptorType.CombinedImageSampler,
            pImageInfo = &imageDescription,
        };
        _d.UpdateDescriptorSets(device, 1, &write, 0, null);
        TexturesCreated++;
        return true;
    }

    /// <summary>Copies a rectangle of the toolkit's pixels into the picture's staging buffer and records its way into the texture.</summary>
    private void Copy(VkCommandBuffer commandBuffer, int index, ref PictureBuffers picture, ref Texture texture, ImTextureData* source, int x, int y, int width, int height, ref ulong offset, bool created)
    {
        _copied = true;
        texture.UsedBy |= 1u << index;
        var row = (nuint)width * 4;
        var destination = (byte*)picture.Staging.Mapped + offset;
        for (var line = 0; line < height; line++)
        {
            NativeMemory.Copy(source->GetPixelsAt(x, y + line), destination + ((nuint)line * row), row);
        }

        // A texture that has been drawn with is read by the fragment shader until the frames before this one are done.
        Transition(commandBuffer, texture.Image, created ? VkImageLayout.Undefined : VkImageLayout.ShaderReadOnlyOptimal, VkImageLayout.TransferDstOptimal,
            created ? VkAccessFlags.None : VkAccessFlags.ShaderRead, VkAccessFlags.TransferWrite, created ? VkPipelineStageFlags.TopOfPipe : VkPipelineStageFlags.FragmentShader, VkPipelineStageFlags.Transfer);
        var region = new VkBufferImageCopy
        {
            bufferOffset = offset,
            imageSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
            imageOffset = new VkOffset3D(x, y, 0),
            imageExtent = new VkExtent3D(width, height, 1),
        };
        _d.CmdCopyBufferToImage(commandBuffer, picture.Staging.Buffer, texture.Image, VkImageLayout.TransferDstOptimal, 1, &region);
        Transition(commandBuffer, texture.Image, VkImageLayout.TransferDstOptimal, VkImageLayout.ShaderReadOnlyOptimal,
            VkAccessFlags.TransferWrite, VkAccessFlags.ShaderRead, VkPipelineStageFlags.Transfer, VkPipelineStageFlags.FragmentShader);
        offset += row * (nuint)height;
    }

    private void Transition(VkCommandBuffer commandBuffer, VkImage image, VkImageLayout from, VkImageLayout to, VkAccessFlags fromAccess, VkAccessFlags toAccess, VkPipelineStageFlags fromStage, VkPipelineStageFlags toStage)
    {
        var barrier = new VkImageMemoryBarrier
        {
            srcAccessMask = fromAccess,
            dstAccessMask = toAccess,
            oldLayout = from,
            newLayout = to,
            srcQueueFamilyIndex = uint.MaxValue,
            dstQueueFamilyIndex = uint.MaxValue,
            image = image,
            subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1),
        };
        _d.CmdPipelineBarrier(commandBuffer, fromStage, toStage, 0, 0, null, 0, null, 1, &barrier);
    }

    /// <summary>
    /// Makes sure a buffer of a picture holds <paramref name="bytes"/>: a bigger one is made when it does not, half as
    /// big again as asked so that a menu that grows a little does not make one every frame, and the old one is
    /// destroyed, which the picture's last frame having finished allows.
    /// </summary>
    private bool Reserve(ref MappedBuffer buffer, ulong bytes, VkBufferUsageFlags usage)
    {
        if (buffer.Size >= bytes)
        {
            return true;
        }

        Destroy(ref buffer);
        var device = _device.Handle;
        var size = Math.Max(bytes + (bytes / 2), 4096);
        var bufferInfo = new VkBufferCreateInfo { size = size, usage = usage, sharingMode = VkSharingMode.Exclusive };
        VkBuffer created;
        if (_d.CreateBuffer(device, &bufferInfo, null, &created) != VkResult.Success)
        {
            return false;
        }

        buffer.Buffer = created;
        VkMemoryRequirements requirements;
        _d.GetBufferMemoryRequirements(device, created, &requirements);

        // Coherent, so that a write needs no flush. Every device has such a type for a buffer.
        var allocation = new VkMemoryAllocateInfo
        {
            allocationSize = requirements.size,
            memoryTypeIndex = _device.FindMemoryType(requirements.memoryTypeBits, VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent),
        };
        VkDeviceMemory memory;
        if (_d.AllocateMemory(device, &allocation, null, &memory) != VkResult.Success)
        {
            Destroy(ref buffer);
            return false;
        }

        buffer.Memory = memory;
        void* mapped;
        if (_d.BindBufferMemory(device, created, memory, 0) != VkResult.Success || _d.MapMemory(device, memory, 0, size, 0, &mapped) != VkResult.Success)
        {
            Destroy(ref buffer);
            return false;
        }

        buffer.Mapped = mapped;
        buffer.Size = size;
        return true;
    }

    private void Destroy(ref MappedBuffer buffer)
    {
        if (buffer.Buffer.IsNotNull)
        {
            _d.DestroyBuffer(_device.Handle, buffer.Buffer, null);
        }

        // Freeing mapped memory unmaps it.
        if (buffer.Memory.IsNotNull)
        {
            _d.FreeMemory(_device.Handle, buffer.Memory, null);
        }

        buffer = default;
    }

    private void Destroy(ref Texture texture)
    {
        var device = _device.Handle;
        if (texture.View.IsNotNull)
        {
            _d.DestroyImageView(device, texture.View, null);
        }

        if (texture.Image.IsNotNull)
        {
            _d.DestroyImage(device, texture.Image, null);
        }

        if (texture.Memory.IsNotNull)
        {
            _d.FreeMemory(device, texture.Memory, null);
        }

        texture = default;
    }

    /// <summary>A buffer the CPU writes and the GPU reads, mapped for as long as it lives.</summary>
    private struct MappedBuffer
    {
        public VkBuffer Buffer;
        public VkDeviceMemory Memory;
        public void* Mapped;
        public ulong Size;
    }

    /// <summary>What one picture's frame is drawn from.</summary>
    private struct PictureBuffers
    {
        public MappedBuffer Vertices;
        public MappedBuffer Indices;
        public MappedBuffer Staging;
    }

    /// <summary>One of the toolkit's textures on the device.</summary>
    private struct Texture
    {
        /// <summary>The toolkit's record of it, while the toolkit still uses it. Null: retired, waiting to be destroyed.</summary>
        public ImTextureData* Owner;
        public VkImage Image;
        public VkDeviceMemory Memory;
        public VkImageView View;

        /// <summary>
        /// The pictures whose last recorded frame draws with it or copies into it, a bit each. Retired, it is
        /// destroyed when there are none left.
        /// </summary>
        public uint UsedBy;
    }
}
