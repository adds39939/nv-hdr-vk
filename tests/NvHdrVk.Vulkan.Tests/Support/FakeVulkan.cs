using System.Runtime.InteropServices;
using NvVkCommon.Vulkan.Dispatch;
using Vortice.Vulkan;

namespace NvHdrVk.Vulkan.Tests.Support;

/// <summary>
/// A device made up: the functions the converter and <see cref="DeviceImage"/> call, with Vulkan's signatures, that
/// keep count of what is alive and can be told to fail. It shows what no real driver will on demand: that a failure at
/// any step of creation leaves nothing behind, and that a refused target reaches no Vulkan function at all. It needs
/// no GPU, so these tests run everywhere.
/// <para>
/// The state is static (the functions are unmanaged callbacks), so the tests that use it run one at a time.
/// </para>
/// </summary>
internal static unsafe class FakeVulkan
{
    private static readonly Dictionary<ulong, string> _live = [];
    private static readonly Dictionary<ulong, ulong> _setPools = [];
    private static readonly Dictionary<ulong, nint> _memory = [];
    private static readonly List<string> _errors = [];
    private static readonly HashSet<ulong> _signalled = [];
    private static readonly Dictionary<ulong, ulong> _bufferSizes = [];
    private static ulong _nextHandle;

    /// <summary>Every call of any function since <see cref="Reset"/>.</summary>
    public static int Calls { get; private set; }

    /// <summary>Calls that can fail (they return a <c>VkResult</c>) since <see cref="Reset"/>.</summary>
    public static int FallibleCalls { get; private set; }

    /// <summary>Commands recorded since <see cref="Reset"/>, by name.</summary>
    public static List<string> Commands { get; } = [];

    /// <summary>
    /// What was bound since <see cref="Reset"/> or the list's last <c>Clear</c>: each pipeline's handle, and how many
    /// descriptor sets the bind after it named. The first 64 only: the tests that count allocations record thousands.
    /// </summary>
    public static List<(ulong Pipeline, uint Sets)> Binds { get; } = new(64);

    /// <summary>The fallible call with this number (the first is 1) returns <see cref="FailWith"/> and makes nothing. 0: none fails.</summary>
    public static int FailAt { get; set; }

    public static VkResult FailWith { get; set; }

    /// <summary>The Vulkan name of the call that was made to fail.</summary>
    public static string? Failed { get; private set; }

    /// <summary>The <c>memoryTypeBits</c> buffers and images report.</summary>
    public static uint MemoryTypeBits { get; set; }

    /// <summary>Objects and allocations created and not yet destroyed, by kind.</summary>
    public static string[] Live => [.. _live.Values.Order()];

    /// <summary>Things no correct caller does: destroying what does not exist, a function the fake does not have.</summary>
    public static string[] Errors => [.. _errors];

    /// <summary>The uniform block as the converter last wrote it, or null before it has mapped its buffer.</summary>
    public static ShaderUniforms* MappedUniforms { get; private set; }

    /// <summary>One <c>vkQueueSubmit</c> batch as the device saw it.</summary>
    public sealed record Submission(ulong Queue, ulong[] Waits, int CommandBuffers, ulong[] Signals, bool HasFence);

    /// <summary>Every batch submitted since <see cref="Reset"/> (kept only while <see cref="Recording"/>).</summary>
    public static List<Submission> Submissions { get; } = [];

    /// <summary>Semaphores signalled and not yet waited on.</summary>
    public static ulong[] Signalled => [.. _signalled.Order()];

    /// <summary>The <c>maxLuminance</c> of each <c>vkSetHdrMetadataEXT</c> call, in order.</summary>
    public static List<float> HdrMetadata { get; } = [];

    /// <summary>What <c>vkGetFenceStatus</c> and <c>vkWaitForFences</c> answer: success by default, as if the GPU kept up.</summary>
    public static VkResult FenceStatus { get; set; } = VkResult.Success;

    /// <summary>The fake's function of that name, as a device's <c>vkGetDeviceProcAddr</c> would give it: for a made-up chain that wants a device below it.</summary>
    public static nint Lookup(string name) => Find(name);

    /// <summary>A semaphore that is signalled, as a game's is when its frame is done.</summary>
    public static VkSemaphore NewSignalledSemaphore()
    {
        var handle = Create("semaphore");
        _signalled.Add(handle);
        return new VkSemaphore(handle);
    }

    /// <summary>What a present or a batch does with the semaphores it waits on. A wait on one nothing signalled is noted: on a real device it would never end.</summary>
    public static void Wait(VkSemaphore* semaphores, uint count, string by)
    {
        for (var i = 0; i < count; i++)
        {
            if (!_signalled.Remove(semaphores[i].Handle))
            {
                _errors.Add($"{by} waits on semaphore {semaphores[i].Handle}, which nothing has signalled");
            }
        }
    }

    public static void Reset()
    {
        _signalled.Clear();
        _bufferSizes.Clear();
        Submissions.Clear();
        Binds.Clear();
        HdrMetadata.Clear();
        FenceStatus = VkResult.Success;
        foreach (var block in _memory.Values)
        {
            NativeMemory.Free((void*)block);
        }

        _memory.Clear();
        _live.Clear();
        _setPools.Clear();
        _errors.Clear();
        Commands.Clear();
        Calls = FallibleCalls = FailAt = 0;
        FailWith = VkResult.ErrorOutOfDeviceMemory;
        Failed = null;
        MemoryTypeBits = 0b1;
        MappedUniforms = null;
        Recording = true;
    }

    /// <summary>
    /// A device over the fake's functions. Its memory types: 0 is device-local and host-visible, 1 device-local only, 2
    /// host-visible and coherent only.
    /// </summary>
    public static ChainDevice NewDevice()
    {
        var memory = default(VkPhysicalDeviceMemoryProperties);
        memory.memoryTypeCount = 3;
        memory.memoryTypes[0] = new VkMemoryType { propertyFlags = VkMemoryPropertyFlags.DeviceLocal | VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent };
        memory.memoryTypes[1] = new VkMemoryType { propertyFlags = VkMemoryPropertyFlags.DeviceLocal };
        memory.memoryTypes[2] = new VkMemoryType { propertyFlags = VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent };
        var device = new VkDevice(0xDE71CE);
        return new ChainDevice(device, new DeviceDispatch(device, new ProcAddr(&GetDeviceProcAddr, device.Handle)), memory);
    }

    private static bool Fails(string call)
    {
        Calls++;
        FallibleCalls++;
        if (FallibleCalls == FailAt)
        {
            Failed = call;
            return true;
        }

        return false;
    }

    private static ulong Create(string kind)
    {
        var handle = ++_nextHandle;
        _live.Add(handle, kind);
        return handle;
    }

    private static void Destroy(ulong handle, string kind)
    {
        Calls++;
        if (handle == 0)
        {
            return; // destroying a null handle is allowed and does nothing
        }

        if (!_live.Remove(handle, out var was) || was != kind)
        {
            _errors.Add($"destroyed {kind} {handle}, which is {was ?? "not alive"}");
        }
    }

    [UnmanagedCallersOnly]
    private static nint GetDeviceProcAddr(nint device, byte* name) => Find(Marshal.PtrToStringUTF8((nint)name));

    private static nint Find(string? wanted)
    {
        return wanted switch
        {
            // What the pipeline adds to the converter's calls: command buffers, and the semaphores and fences of a frame.
            "vkCreateCommandPool" => (nint)(delegate* unmanaged<VkDevice, VkCommandPoolCreateInfo*, VkAllocationCallbacks*, VkCommandPool*, VkResult>)&CreateCommandPool,
            "vkDestroyCommandPool" => (nint)(delegate* unmanaged<VkDevice, VkCommandPool, VkAllocationCallbacks*, void>)&DestroyCommandPool,
            "vkAllocateCommandBuffers" => (nint)(delegate* unmanaged<VkDevice, VkCommandBufferAllocateInfo*, VkCommandBuffer*, VkResult>)&AllocateCommandBuffers,
            "vkBeginCommandBuffer" => (nint)(delegate* unmanaged<VkCommandBuffer, VkCommandBufferBeginInfo*, VkResult>)&BeginCommandBuffer,
            "vkEndCommandBuffer" => (nint)(delegate* unmanaged<VkCommandBuffer, VkResult>)&EndCommandBuffer,
            "vkResetCommandBuffer" => (nint)(delegate* unmanaged<VkCommandBuffer, VkCommandBufferResetFlags, VkResult>)&ResetCommandBuffer,
            "vkCmdPipelineBarrier" => (nint)(delegate* unmanaged<VkCommandBuffer, VkPipelineStageFlags, VkPipelineStageFlags, VkDependencyFlags, uint, void*, uint, void*, uint, void*, void>)&CmdPipelineBarrier,
            "vkCmdCopyImageToBuffer" => (nint)(delegate* unmanaged<VkCommandBuffer, VkImage, VkImageLayout, VkBuffer, uint, void*, void>)&CmdCopyImageToBuffer,
            "vkCmdCopyBufferToImage" => (nint)(delegate* unmanaged<VkCommandBuffer, VkBuffer, VkImage, VkImageLayout, uint, void*, void>)&CmdCopyBufferToImage,
            "vkCreateSemaphore" => (nint)(delegate* unmanaged<VkDevice, VkSemaphoreCreateInfo*, VkAllocationCallbacks*, VkSemaphore*, VkResult>)&CreateSemaphore,
            "vkDestroySemaphore" => (nint)(delegate* unmanaged<VkDevice, VkSemaphore, VkAllocationCallbacks*, void>)&DestroySemaphore,
            "vkCreateFence" => (nint)(delegate* unmanaged<VkDevice, VkFenceCreateInfo*, VkAllocationCallbacks*, VkFence*, VkResult>)&CreateFence,
            "vkDestroyFence" => (nint)(delegate* unmanaged<VkDevice, VkFence, VkAllocationCallbacks*, void>)&DestroyFence,
            "vkGetFenceStatus" => (nint)(delegate* unmanaged<VkDevice, VkFence, VkResult>)&GetFenceStatus,
            "vkWaitForFences" => (nint)(delegate* unmanaged<VkDevice, uint, VkFence*, VkBool32, ulong, VkResult>)&WaitForFences,
            "vkResetFences" => (nint)(delegate* unmanaged<VkDevice, uint, VkFence*, VkResult>)&ResetFences,
            "vkQueueSubmit" => (nint)(delegate* unmanaged<VkQueue, uint, VkSubmitInfo*, VkFence, VkResult>)&QueueSubmit,
            "vkSetHdrMetadataEXT" => (nint)(delegate* unmanaged<VkDevice, uint, VkSwapchainKHR*, VkHdrMetadataEXT*, void>)&SetHdrMetadata,

            "vkCreateBuffer" => (nint)(delegate* unmanaged<VkDevice, VkBufferCreateInfo*, VkAllocationCallbacks*, VkBuffer*, VkResult>)&CreateBuffer,
            "vkDestroyBuffer" => (nint)(delegate* unmanaged<VkDevice, VkBuffer, VkAllocationCallbacks*, void>)&DestroyBuffer,
            "vkGetBufferMemoryRequirements" => (nint)(delegate* unmanaged<VkDevice, VkBuffer, VkMemoryRequirements*, void>)&GetBufferMemoryRequirements,
            "vkCreateImage" => (nint)(delegate* unmanaged<VkDevice, VkImageCreateInfo*, VkAllocationCallbacks*, VkImage*, VkResult>)&CreateImage,
            "vkDestroyImage" => (nint)(delegate* unmanaged<VkDevice, VkImage, VkAllocationCallbacks*, void>)&DestroyImage,
            "vkGetImageMemoryRequirements" => (nint)(delegate* unmanaged<VkDevice, VkImage, VkMemoryRequirements*, void>)&GetImageMemoryRequirements,
            "vkAllocateMemory" => (nint)(delegate* unmanaged<VkDevice, VkMemoryAllocateInfo*, VkAllocationCallbacks*, VkDeviceMemory*, VkResult>)&AllocateMemory,
            "vkFreeMemory" => (nint)(delegate* unmanaged<VkDevice, VkDeviceMemory, VkAllocationCallbacks*, void>)&FreeMemory,
            "vkBindBufferMemory" => (nint)(delegate* unmanaged<VkDevice, VkBuffer, VkDeviceMemory, ulong, VkResult>)&BindBufferMemory,
            "vkBindImageMemory" => (nint)(delegate* unmanaged<VkDevice, VkImage, VkDeviceMemory, ulong, VkResult>)&BindImageMemory,
            "vkMapMemory" => (nint)(delegate* unmanaged<VkDevice, VkDeviceMemory, ulong, ulong, VkMemoryMapFlags, void**, VkResult>)&MapMemory,
            "vkCreateImageView" => (nint)(delegate* unmanaged<VkDevice, VkImageViewCreateInfo*, VkAllocationCallbacks*, VkImageView*, VkResult>)&CreateImageView,
            "vkDestroyImageView" => (nint)(delegate* unmanaged<VkDevice, VkImageView, VkAllocationCallbacks*, void>)&DestroyImageView,
            "vkCreateSampler" => (nint)(delegate* unmanaged<VkDevice, VkSamplerCreateInfo*, VkAllocationCallbacks*, VkSampler*, VkResult>)&CreateSampler,
            "vkDestroySampler" => (nint)(delegate* unmanaged<VkDevice, VkSampler, VkAllocationCallbacks*, void>)&DestroySampler,
            "vkCreateShaderModule" => (nint)(delegate* unmanaged<VkDevice, VkShaderModuleCreateInfo*, VkAllocationCallbacks*, VkShaderModule*, VkResult>)&CreateShaderModule,
            "vkDestroyShaderModule" => (nint)(delegate* unmanaged<VkDevice, VkShaderModule, VkAllocationCallbacks*, void>)&DestroyShaderModule,
            "vkCreateRenderPass" => (nint)(delegate* unmanaged<VkDevice, VkRenderPassCreateInfo*, VkAllocationCallbacks*, VkRenderPass*, VkResult>)&CreateRenderPass,
            "vkDestroyRenderPass" => (nint)(delegate* unmanaged<VkDevice, VkRenderPass, VkAllocationCallbacks*, void>)&DestroyRenderPass,
            "vkCreateFramebuffer" => (nint)(delegate* unmanaged<VkDevice, VkFramebufferCreateInfo*, VkAllocationCallbacks*, VkFramebuffer*, VkResult>)&CreateFramebuffer,
            "vkDestroyFramebuffer" => (nint)(delegate* unmanaged<VkDevice, VkFramebuffer, VkAllocationCallbacks*, void>)&DestroyFramebuffer,
            "vkCreatePipelineLayout" => (nint)(delegate* unmanaged<VkDevice, VkPipelineLayoutCreateInfo*, VkAllocationCallbacks*, VkPipelineLayout*, VkResult>)&CreatePipelineLayout,
            "vkDestroyPipelineLayout" => (nint)(delegate* unmanaged<VkDevice, VkPipelineLayout, VkAllocationCallbacks*, void>)&DestroyPipelineLayout,
            "vkCreateGraphicsPipelines" => (nint)(delegate* unmanaged<VkDevice, VkPipelineCache, uint, VkGraphicsPipelineCreateInfo*, VkAllocationCallbacks*, VkPipeline*, VkResult>)&CreateGraphicsPipelines,
            "vkDestroyPipeline" => (nint)(delegate* unmanaged<VkDevice, VkPipeline, VkAllocationCallbacks*, void>)&DestroyPipeline,
            "vkCreateDescriptorSetLayout" => (nint)(delegate* unmanaged<VkDevice, VkDescriptorSetLayoutCreateInfo*, VkAllocationCallbacks*, VkDescriptorSetLayout*, VkResult>)&CreateDescriptorSetLayout,
            "vkDestroyDescriptorSetLayout" => (nint)(delegate* unmanaged<VkDevice, VkDescriptorSetLayout, VkAllocationCallbacks*, void>)&DestroyDescriptorSetLayout,
            "vkCreateDescriptorPool" => (nint)(delegate* unmanaged<VkDevice, VkDescriptorPoolCreateInfo*, VkAllocationCallbacks*, VkDescriptorPool*, VkResult>)&CreateDescriptorPool,
            "vkDestroyDescriptorPool" => (nint)(delegate* unmanaged<VkDevice, VkDescriptorPool, VkAllocationCallbacks*, void>)&DestroyDescriptorPool,
            "vkAllocateDescriptorSets" => (nint)(delegate* unmanaged<VkDevice, VkDescriptorSetAllocateInfo*, VkDescriptorSet*, VkResult>)&AllocateDescriptorSets,
            "vkUpdateDescriptorSets" => (nint)(delegate* unmanaged<VkDevice, uint, VkWriteDescriptorSet*, uint, VkCopyDescriptorSet*, void>)&UpdateDescriptorSets,
            "vkCmdBeginRenderPass" => (nint)(delegate* unmanaged<VkCommandBuffer, VkRenderPassBeginInfo*, VkSubpassContents, void>)&CmdBeginRenderPass,
            "vkCmdEndRenderPass" => (nint)(delegate* unmanaged<VkCommandBuffer, void>)&CmdEndRenderPass,
            "vkCmdBindPipeline" => (nint)(delegate* unmanaged<VkCommandBuffer, VkPipelineBindPoint, VkPipeline, void>)&CmdBindPipeline,
            "vkCmdBindDescriptorSets" => (nint)(delegate* unmanaged<VkCommandBuffer, VkPipelineBindPoint, VkPipelineLayout, uint, uint, VkDescriptorSet*, uint, uint*, void>)&CmdBindDescriptorSets,
            "vkCmdDraw" => (nint)(delegate* unmanaged<VkCommandBuffer, uint, uint, uint, uint, void>)&CmdDraw,
            "vkCmdDrawIndexed" => (nint)(delegate* unmanaged<VkCommandBuffer, uint, uint, uint, int, uint, void>)&CmdDrawIndexed,
            "vkCmdBindVertexBuffers" => (nint)(delegate* unmanaged<VkCommandBuffer, uint, uint, VkBuffer*, ulong*, void>)&CmdBindVertexBuffers,
            "vkCmdBindIndexBuffer" => (nint)(delegate* unmanaged<VkCommandBuffer, VkBuffer, ulong, VkIndexType, void>)&CmdBindIndexBuffer,
            "vkCmdSetViewport" => (nint)(delegate* unmanaged<VkCommandBuffer, uint, uint, VkViewport*, void>)&CmdSetViewport,
            "vkCmdSetScissor" => (nint)(delegate* unmanaged<VkCommandBuffer, uint, uint, VkRect2D*, void>)&CmdSetScissor,
            "vkCmdPushConstants" => (nint)(delegate* unmanaged<VkCommandBuffer, VkPipelineLayout, VkShaderStageFlags, uint, uint, void*, void>)&CmdPushConstants,

            // Everything else the table asks for: one function that takes nothing and counts. The platforms these
            // tests run on let a caller pass arguments a callee ignores.
            _ => (nint)(delegate* unmanaged<nint>)&Unexpected,
        };
    }

    [UnmanagedCallersOnly]
    private static nint Unexpected()
    {
        Calls++;
        _errors.Add("a function the fake device does not have was called");
        return 0;
    }

    [UnmanagedCallersOnly]
    private static VkResult CreateBuffer(VkDevice device, VkBufferCreateInfo* info, VkAllocationCallbacks* allocator, VkBuffer* buffer)
    {
        if (Fails("vkCreateBuffer"))
        {
            return FailWith;
        }

        *buffer = new VkBuffer(Create("buffer"));
        _bufferSizes[buffer->Handle] = info->size;
        return VkResult.Success;
    }

    [UnmanagedCallersOnly]
    private static void DestroyBuffer(VkDevice device, VkBuffer buffer, VkAllocationCallbacks* allocator) => Destroy(buffer.Handle, "buffer");

    [UnmanagedCallersOnly]
    private static void GetBufferMemoryRequirements(VkDevice device, VkBuffer buffer, VkMemoryRequirements* requirements)
    {
        Calls++;
        // As large as the buffer was asked to be: what is mapped is written to (a table's staging memory, all of it).
        *requirements = new VkMemoryRequirements { size = Math.Max(256, _bufferSizes.GetValueOrDefault(buffer.Handle)), alignment = 64, memoryTypeBits = MemoryTypeBits };
    }

    [UnmanagedCallersOnly]
    private static VkResult CreateImage(VkDevice device, VkImageCreateInfo* info, VkAllocationCallbacks* allocator, VkImage* image)
    {
        if (Fails("vkCreateImage"))
        {
            return FailWith;
        }

        *image = new VkImage(Create("image"));
        return VkResult.Success;
    }

    [UnmanagedCallersOnly]
    private static void DestroyImage(VkDevice device, VkImage image, VkAllocationCallbacks* allocator) => Destroy(image.Handle, "image");

    [UnmanagedCallersOnly]
    private static void GetImageMemoryRequirements(VkDevice device, VkImage image, VkMemoryRequirements* requirements)
    {
        Calls++;
        *requirements = new VkMemoryRequirements { size = 4096, alignment = 64, memoryTypeBits = MemoryTypeBits };
    }

    [UnmanagedCallersOnly]
    private static VkResult AllocateMemory(VkDevice device, VkMemoryAllocateInfo* info, VkAllocationCallbacks* allocator, VkDeviceMemory* memory)
    {
        if (Fails("vkAllocateMemory"))
        {
            return FailWith;
        }

        var handle = Create("memory");
        _memory.Add(handle, (nint)NativeMemory.AllocZeroed((nuint)info->allocationSize));
        *memory = new VkDeviceMemory(handle);
        return VkResult.Success;
    }

    [UnmanagedCallersOnly]
    private static void FreeMemory(VkDevice device, VkDeviceMemory memory, VkAllocationCallbacks* allocator)
    {
        Destroy(memory.Handle, "memory");
        if (_memory.Remove(memory.Handle, out var block))
        {
            if ((nint)MappedUniforms == block)
            {
                MappedUniforms = null;
            }

            NativeMemory.Free((void*)block);
        }
    }

    [UnmanagedCallersOnly]
    private static VkResult BindBufferMemory(VkDevice device, VkBuffer buffer, VkDeviceMemory memory, ulong offset) =>
        Fails("vkBindBufferMemory") ? FailWith : VkResult.Success;

    [UnmanagedCallersOnly]
    private static VkResult BindImageMemory(VkDevice device, VkImage image, VkDeviceMemory memory, ulong offset) =>
        Fails("vkBindImageMemory") ? FailWith : VkResult.Success;

    [UnmanagedCallersOnly]
    private static VkResult MapMemory(VkDevice device, VkDeviceMemory memory, ulong offset, ulong size, VkMemoryMapFlags flags, void** data)
    {
        if (Fails("vkMapMemory"))
        {
            return FailWith;
        }

        *data = (void*)_memory[memory.Handle];
        MappedUniforms = (ShaderUniforms*)*data;
        return VkResult.Success;
    }

    [UnmanagedCallersOnly]
    private static VkResult CreateImageView(VkDevice device, VkImageViewCreateInfo* info, VkAllocationCallbacks* allocator, VkImageView* view)
    {
        if (Fails("vkCreateImageView"))
        {
            return FailWith;
        }

        *view = new VkImageView(Create("image view"));
        return VkResult.Success;
    }

    [UnmanagedCallersOnly]
    private static void DestroyImageView(VkDevice device, VkImageView view, VkAllocationCallbacks* allocator) => Destroy(view.Handle, "image view");

    [UnmanagedCallersOnly]
    private static VkResult CreateSampler(VkDevice device, VkSamplerCreateInfo* info, VkAllocationCallbacks* allocator, VkSampler* sampler)
    {
        if (Fails("vkCreateSampler"))
        {
            return FailWith;
        }

        *sampler = new VkSampler(Create("sampler"));
        return VkResult.Success;
    }

    [UnmanagedCallersOnly]
    private static void DestroySampler(VkDevice device, VkSampler sampler, VkAllocationCallbacks* allocator) => Destroy(sampler.Handle, "sampler");

    [UnmanagedCallersOnly]
    private static VkResult CreateShaderModule(VkDevice device, VkShaderModuleCreateInfo* info, VkAllocationCallbacks* allocator, VkShaderModule* module)
    {
        if (Fails("vkCreateShaderModule"))
        {
            return FailWith;
        }

        *module = new VkShaderModule(Create("shader module"));
        return VkResult.Success;
    }

    [UnmanagedCallersOnly]
    private static void DestroyShaderModule(VkDevice device, VkShaderModule module, VkAllocationCallbacks* allocator) => Destroy(module.Handle, "shader module");

    [UnmanagedCallersOnly]
    private static VkResult CreateRenderPass(VkDevice device, VkRenderPassCreateInfo* info, VkAllocationCallbacks* allocator, VkRenderPass* renderPass)
    {
        if (Fails("vkCreateRenderPass"))
        {
            return FailWith;
        }

        *renderPass = new VkRenderPass(Create("render pass"));
        return VkResult.Success;
    }

    [UnmanagedCallersOnly]
    private static void DestroyRenderPass(VkDevice device, VkRenderPass renderPass, VkAllocationCallbacks* allocator) => Destroy(renderPass.Handle, "render pass");

    [UnmanagedCallersOnly]
    private static VkResult CreateFramebuffer(VkDevice device, VkFramebufferCreateInfo* info, VkAllocationCallbacks* allocator, VkFramebuffer* framebuffer)
    {
        if (Fails("vkCreateFramebuffer"))
        {
            return FailWith;
        }

        *framebuffer = new VkFramebuffer(Create("framebuffer"));
        return VkResult.Success;
    }

    [UnmanagedCallersOnly]
    private static void DestroyFramebuffer(VkDevice device, VkFramebuffer framebuffer, VkAllocationCallbacks* allocator) => Destroy(framebuffer.Handle, "framebuffer");

    [UnmanagedCallersOnly]
    private static VkResult CreatePipelineLayout(VkDevice device, VkPipelineLayoutCreateInfo* info, VkAllocationCallbacks* allocator, VkPipelineLayout* layout)
    {
        if (Fails("vkCreatePipelineLayout"))
        {
            return FailWith;
        }

        *layout = new VkPipelineLayout(Create("pipeline layout"));
        return VkResult.Success;
    }

    [UnmanagedCallersOnly]
    private static void DestroyPipelineLayout(VkDevice device, VkPipelineLayout layout, VkAllocationCallbacks* allocator) => Destroy(layout.Handle, "pipeline layout");

    [UnmanagedCallersOnly]
    private static VkResult CreateGraphicsPipelines(VkDevice device, VkPipelineCache cache, uint count, VkGraphicsPipelineCreateInfo* infos, VkAllocationCallbacks* allocator, VkPipeline* pipelines)
    {
        if (Fails("vkCreateGraphicsPipelines"))
        {
            // As the specification has it: the handles of pipelines that were not created are null.
            new Span<VkPipeline>(pipelines, (int)count).Clear();
            return FailWith;
        }

        for (var i = 0; i < count; i++)
        {
            pipelines[i] = new VkPipeline(Create("pipeline"));
        }

        return VkResult.Success;
    }

    [UnmanagedCallersOnly]
    private static void DestroyPipeline(VkDevice device, VkPipeline pipeline, VkAllocationCallbacks* allocator) => Destroy(pipeline.Handle, "pipeline");

    [UnmanagedCallersOnly]
    private static VkResult CreateDescriptorSetLayout(VkDevice device, VkDescriptorSetLayoutCreateInfo* info, VkAllocationCallbacks* allocator, VkDescriptorSetLayout* layout)
    {
        if (Fails("vkCreateDescriptorSetLayout"))
        {
            return FailWith;
        }

        *layout = new VkDescriptorSetLayout(Create("descriptor set layout"));
        return VkResult.Success;
    }

    [UnmanagedCallersOnly]
    private static void DestroyDescriptorSetLayout(VkDevice device, VkDescriptorSetLayout layout, VkAllocationCallbacks* allocator) => Destroy(layout.Handle, "descriptor set layout");

    [UnmanagedCallersOnly]
    private static VkResult CreateDescriptorPool(VkDevice device, VkDescriptorPoolCreateInfo* info, VkAllocationCallbacks* allocator, VkDescriptorPool* pool)
    {
        if (Fails("vkCreateDescriptorPool"))
        {
            return FailWith;
        }

        *pool = new VkDescriptorPool(Create("descriptor pool"));
        return VkResult.Success;
    }

    [UnmanagedCallersOnly]
    private static void DestroyDescriptorPool(VkDevice device, VkDescriptorPool pool, VkAllocationCallbacks* allocator)
    {
        Destroy(pool.Handle, "descriptor pool");

        // Its sets go with it.
        foreach (var set in _setPools.Where(pair => pair.Value == pool.Handle).Select(static pair => pair.Key).ToArray())
        {
            _setPools.Remove(set);
            _live.Remove(set);
        }
    }

    [UnmanagedCallersOnly]
    private static VkResult AllocateDescriptorSets(VkDevice device, VkDescriptorSetAllocateInfo* info, VkDescriptorSet* sets)
    {
        if (Fails("vkAllocateDescriptorSets"))
        {
            return FailWith;
        }

        for (var i = 0; i < info->descriptorSetCount; i++)
        {
            var handle = Create("descriptor set");
            _setPools.Add(handle, info->descriptorPool.Handle);
            sets[i] = new VkDescriptorSet(handle);
        }

        return VkResult.Success;
    }

    [UnmanagedCallersOnly]
    private static void UpdateDescriptorSets(VkDevice device, uint writeCount, VkWriteDescriptorSet* writes, uint copyCount, VkCopyDescriptorSet* copies)
    {
        Calls++;
        for (var i = 0; i < writeCount; i++)
        {
            if (!_live.ContainsKey(writes[i].dstSet.Handle))
            {
                _errors.Add("a descriptor set that is not alive was written");
            }
        }
    }

    [UnmanagedCallersOnly]
    private static void CmdBeginRenderPass(VkCommandBuffer commandBuffer, VkRenderPassBeginInfo* info, VkSubpassContents contents) => Command("vkCmdBeginRenderPass");

    [UnmanagedCallersOnly]
    private static void CmdEndRenderPass(VkCommandBuffer commandBuffer) => Command("vkCmdEndRenderPass");

    [UnmanagedCallersOnly]
    private static void CmdBindPipeline(VkCommandBuffer commandBuffer, VkPipelineBindPoint bindPoint, VkPipeline pipeline)
    {
        if (Binds.Count < Binds.Capacity)
        {
            Binds.Add((pipeline.Handle, 0));
        }

        Command("vkCmdBindPipeline");
    }

    [UnmanagedCallersOnly]
    private static void CmdBindDescriptorSets(VkCommandBuffer commandBuffer, VkPipelineBindPoint bindPoint, VkPipelineLayout layout, uint first, uint count, VkDescriptorSet* sets, uint dynamicCount, uint* dynamicOffsets)
    {
        if (Binds.Count != 0 && Binds.Count < Binds.Capacity)
        {
            Binds[^1] = (Binds[^1].Pipeline, count);
        }

        Command("vkCmdBindDescriptorSets");
    }

    [UnmanagedCallersOnly]
    private static void CmdDraw(VkCommandBuffer commandBuffer, uint vertexCount, uint instanceCount, uint firstVertex, uint firstInstance) => Command("vkCmdDraw");

    [UnmanagedCallersOnly]
    private static void CmdDrawIndexed(VkCommandBuffer commandBuffer, uint indexCount, uint instanceCount, uint firstIndex, int vertexOffset, uint firstInstance) => Command("vkCmdDrawIndexed");

    [UnmanagedCallersOnly]
    private static void CmdBindVertexBuffers(VkCommandBuffer commandBuffer, uint first, uint count, VkBuffer* buffers, ulong* offsets) => Command("vkCmdBindVertexBuffers");

    [UnmanagedCallersOnly]
    private static void CmdBindIndexBuffer(VkCommandBuffer commandBuffer, VkBuffer buffer, ulong offset, VkIndexType type) => Command("vkCmdBindIndexBuffer");

    [UnmanagedCallersOnly]
    private static void CmdSetViewport(VkCommandBuffer commandBuffer, uint first, uint count, VkViewport* viewports) => Command("vkCmdSetViewport");

    [UnmanagedCallersOnly]
    private static void CmdSetScissor(VkCommandBuffer commandBuffer, uint first, uint count, VkRect2D* scissors) => Command("vkCmdSetScissor");

    [UnmanagedCallersOnly]
    private static void CmdPushConstants(VkCommandBuffer commandBuffer, VkPipelineLayout layout, VkShaderStageFlags stages, uint offset, uint size, void* values) => Command("vkCmdPushConstants");

    [UnmanagedCallersOnly]
    private static VkResult CreateCommandPool(VkDevice device, VkCommandPoolCreateInfo* info, VkAllocationCallbacks* allocator, VkCommandPool* pool)
    {
        if (Fails("vkCreateCommandPool"))
        {
            return FailWith;
        }

        *pool = new VkCommandPool(Create("command pool"));
        return VkResult.Success;
    }

    [UnmanagedCallersOnly]
    private static void DestroyCommandPool(VkDevice device, VkCommandPool pool, VkAllocationCallbacks* allocator) => Destroy(pool.Handle, "command pool");

    /// <summary>Command buffers go with their pool, so they are not counted among what is alive.</summary>
    [UnmanagedCallersOnly]
    private static VkResult AllocateCommandBuffers(VkDevice device, VkCommandBufferAllocateInfo* info, VkCommandBuffer* buffers)
    {
        if (Fails("vkAllocateCommandBuffers"))
        {
            return FailWith;
        }

        for (var i = 0; i < info->commandBufferCount; i++)
        {
            buffers[i] = new VkCommandBuffer((nint)(++_nextHandle));
        }

        return VkResult.Success;
    }

    [UnmanagedCallersOnly]
    private static VkResult BeginCommandBuffer(VkCommandBuffer commandBuffer, VkCommandBufferBeginInfo* info) => Fails("vkBeginCommandBuffer") ? FailWith : VkResult.Success;

    [UnmanagedCallersOnly]
    private static VkResult EndCommandBuffer(VkCommandBuffer commandBuffer) => Fails("vkEndCommandBuffer") ? FailWith : VkResult.Success;

    [UnmanagedCallersOnly]
    private static VkResult ResetCommandBuffer(VkCommandBuffer commandBuffer, VkCommandBufferResetFlags flags) => Fails("vkResetCommandBuffer") ? FailWith : VkResult.Success;

    [UnmanagedCallersOnly]
    private static void CmdPipelineBarrier(VkCommandBuffer commandBuffer, VkPipelineStageFlags source, VkPipelineStageFlags destination, VkDependencyFlags flags, uint memoryCount, void* memory, uint bufferCount, void* buffers, uint imageCount, void* images) =>
        Command("vkCmdPipelineBarrier");

    [UnmanagedCallersOnly]
    private static void CmdCopyImageToBuffer(VkCommandBuffer commandBuffer, VkImage image, VkImageLayout layout, VkBuffer buffer, uint regionCount, void* regions) =>
        Command("vkCmdCopyImageToBuffer");

    [UnmanagedCallersOnly]
    private static void CmdCopyBufferToImage(VkCommandBuffer commandBuffer, VkBuffer buffer, VkImage image, VkImageLayout layout, uint regionCount, void* regions) =>
        Command("vkCmdCopyBufferToImage");

    [UnmanagedCallersOnly]
    private static VkResult CreateSemaphore(VkDevice device, VkSemaphoreCreateInfo* info, VkAllocationCallbacks* allocator, VkSemaphore* semaphore)
    {
        if (Fails("vkCreateSemaphore"))
        {
            return FailWith;
        }

        *semaphore = new VkSemaphore(Create("semaphore"));
        return VkResult.Success;
    }

    [UnmanagedCallersOnly]
    private static void DestroySemaphore(VkDevice device, VkSemaphore semaphore, VkAllocationCallbacks* allocator)
    {
        _signalled.Remove(semaphore.Handle);
        Destroy(semaphore.Handle, "semaphore");
    }

    [UnmanagedCallersOnly]
    private static VkResult CreateFence(VkDevice device, VkFenceCreateInfo* info, VkAllocationCallbacks* allocator, VkFence* fence)
    {
        if (Fails("vkCreateFence"))
        {
            return FailWith;
        }

        *fence = new VkFence(Create("fence"));
        return VkResult.Success;
    }

    [UnmanagedCallersOnly]
    private static void DestroyFence(VkDevice device, VkFence fence, VkAllocationCallbacks* allocator) => Destroy(fence.Handle, "fence");

    [UnmanagedCallersOnly]
    private static VkResult GetFenceStatus(VkDevice device, VkFence fence)
    {
        Calls++;
        return FenceStatus;
    }

    [UnmanagedCallersOnly]
    private static VkResult WaitForFences(VkDevice device, uint count, VkFence* fences, VkBool32 all, ulong timeout)
    {
        Calls++;
        return FenceStatus == VkResult.NotReady ? VkResult.Timeout : FenceStatus;
    }

    [UnmanagedCallersOnly]
    private static VkResult ResetFences(VkDevice device, uint count, VkFence* fences) => Fails("vkResetFences") ? FailWith : VkResult.Success;

    /// <summary>
    /// A batch: its waits consume what was signalled, its signals must find their semaphores unsignalled. Both are what
    /// Vulkan asks of binary semaphores, and what a layer that swaps a present's semaphores for its own has to keep true.
    /// </summary>
    [UnmanagedCallersOnly]
    private static VkResult QueueSubmit(VkQueue queue, uint count, VkSubmitInfo* submits, VkFence fence)
    {
        if (Fails("vkQueueSubmit"))
        {
            return FailWith;
        }

        for (var i = 0; i < count; i++)
        {
            var submit = submits[i];
            Wait(submit.pWaitSemaphores, submit.waitSemaphoreCount, "a submission");
            for (var k = 0; k < submit.signalSemaphoreCount; k++)
            {
                if (!_signalled.Add(submit.pSignalSemaphores[k].Handle))
                {
                    _errors.Add($"a submission signals semaphore {submit.pSignalSemaphores[k].Handle}, which is still signalled");
                }
            }

            if (Recording)
            {
                Submissions.Add(new Submission(
                    (ulong)queue.Handle,
                    [.. new ReadOnlySpan<VkSemaphore>(submit.pWaitSemaphores, (int)submit.waitSemaphoreCount).ToArray().Select(s => s.Handle)],
                    (int)submit.commandBufferCount,
                    [.. new ReadOnlySpan<VkSemaphore>(submit.pSignalSemaphores, (int)submit.signalSemaphoreCount).ToArray().Select(s => s.Handle)],
                    fence.Handle != 0));
            }
        }

        return VkResult.Success;
    }

    [UnmanagedCallersOnly]
    private static void SetHdrMetadata(VkDevice device, uint count, VkSwapchainKHR* swapchains, VkHdrMetadataEXT* metadata)
    {
        Calls++;
        for (var i = 0; i < count; i++)
        {
            HdrMetadata.Add(metadata[i].maxLuminance);
        }
    }

    private static void Command(string name)
    {
        Calls++;
        if (Recording)
        {
            Commands.Add(name);
        }
    }

    /// <summary>False: commands are counted in <see cref="Calls"/> but not listed (listing allocates, which a measurement must not).</summary>
    public static bool Recording { get; set; } = true;
}
