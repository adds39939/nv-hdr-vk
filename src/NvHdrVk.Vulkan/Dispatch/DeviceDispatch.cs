using Vortice.Vulkan;

namespace NvHdrVk.Vulkan.Dispatch;

/// <summary>
/// The device-level functions the libraries call, as pointers into the chain below. A pointer is null when the chain
/// does not provide the function (its extension was not enabled); callers that depend on an extension check first.
/// </summary>
public sealed unsafe class DeviceDispatch
{
    public DeviceDispatch(VkDevice device, ProcAddr next)
    {
        Device = device;
        DestroyDevice = (delegate* unmanaged<VkDevice, VkAllocationCallbacks*, void>)next.Get("vkDestroyDevice"u8);
        GetDeviceQueue = (delegate* unmanaged<VkDevice, uint, uint, VkQueue*, void>)next.Get("vkGetDeviceQueue"u8);
        DeviceWaitIdle = (delegate* unmanaged<VkDevice, VkResult>)next.Get("vkDeviceWaitIdle"u8);
        QueueSubmit = (delegate* unmanaged<VkQueue, uint, VkSubmitInfo*, VkFence, VkResult>)next.Get("vkQueueSubmit"u8);
        QueueWaitIdle = (delegate* unmanaged<VkQueue, VkResult>)next.Get("vkQueueWaitIdle"u8);

        CreateSwapchainKHR = (delegate* unmanaged<VkDevice, VkSwapchainCreateInfoKHR*, VkAllocationCallbacks*, VkSwapchainKHR*, VkResult>)next.Get("vkCreateSwapchainKHR"u8);
        DestroySwapchainKHR = (delegate* unmanaged<VkDevice, VkSwapchainKHR, VkAllocationCallbacks*, void>)next.Get("vkDestroySwapchainKHR"u8);
        GetSwapchainImagesKHR = (delegate* unmanaged<VkDevice, VkSwapchainKHR, uint*, VkImage*, VkResult>)next.Get("vkGetSwapchainImagesKHR"u8);
        AcquireNextImageKHR = (delegate* unmanaged<VkDevice, VkSwapchainKHR, ulong, VkSemaphore, VkFence, uint*, VkResult>)next.Get("vkAcquireNextImageKHR"u8);
        QueuePresentKHR = (delegate* unmanaged<VkQueue, VkPresentInfoKHR*, VkResult>)next.Get("vkQueuePresentKHR"u8);

        CreateCommandPool = (delegate* unmanaged<VkDevice, VkCommandPoolCreateInfo*, VkAllocationCallbacks*, VkCommandPool*, VkResult>)next.Get("vkCreateCommandPool"u8);
        DestroyCommandPool = (delegate* unmanaged<VkDevice, VkCommandPool, VkAllocationCallbacks*, void>)next.Get("vkDestroyCommandPool"u8);
        AllocateCommandBuffers = (delegate* unmanaged<VkDevice, VkCommandBufferAllocateInfo*, VkCommandBuffer*, VkResult>)next.Get("vkAllocateCommandBuffers"u8);
        BeginCommandBuffer = (delegate* unmanaged<VkCommandBuffer, VkCommandBufferBeginInfo*, VkResult>)next.Get("vkBeginCommandBuffer"u8);
        EndCommandBuffer = (delegate* unmanaged<VkCommandBuffer, VkResult>)next.Get("vkEndCommandBuffer"u8);
        ResetCommandBuffer = (delegate* unmanaged<VkCommandBuffer, VkCommandBufferResetFlags, VkResult>)next.Get("vkResetCommandBuffer"u8);
        CmdPipelineBarrier = (delegate* unmanaged<VkCommandBuffer, VkPipelineStageFlags, VkPipelineStageFlags, VkDependencyFlags, uint, VkMemoryBarrier*, uint, VkBufferMemoryBarrier*, uint, VkImageMemoryBarrier*, void>)next.Get("vkCmdPipelineBarrier"u8);
        CmdClearColorImage = (delegate* unmanaged<VkCommandBuffer, VkImage, VkImageLayout, VkClearColorValue*, uint, VkImageSubresourceRange*, void>)next.Get("vkCmdClearColorImage"u8);
        CmdCopyBufferToImage = (delegate* unmanaged<VkCommandBuffer, VkBuffer, VkImage, VkImageLayout, uint, VkBufferImageCopy*, void>)next.Get("vkCmdCopyBufferToImage"u8);
        CmdBlitImage = (delegate* unmanaged<VkCommandBuffer, VkImage, VkImageLayout, VkImage, VkImageLayout, uint, VkImageBlit*, VkFilter, void>)next.Get("vkCmdBlitImage"u8);

        CreateSemaphore = (delegate* unmanaged<VkDevice, VkSemaphoreCreateInfo*, VkAllocationCallbacks*, VkSemaphore*, VkResult>)next.Get("vkCreateSemaphore"u8);
        DestroySemaphore = (delegate* unmanaged<VkDevice, VkSemaphore, VkAllocationCallbacks*, void>)next.Get("vkDestroySemaphore"u8);
        CreateFence = (delegate* unmanaged<VkDevice, VkFenceCreateInfo*, VkAllocationCallbacks*, VkFence*, VkResult>)next.Get("vkCreateFence"u8);
        DestroyFence = (delegate* unmanaged<VkDevice, VkFence, VkAllocationCallbacks*, void>)next.Get("vkDestroyFence"u8);
        WaitForFences = (delegate* unmanaged<VkDevice, uint, VkFence*, VkBool32, ulong, VkResult>)next.Get("vkWaitForFences"u8);
        ResetFences = (delegate* unmanaged<VkDevice, uint, VkFence*, VkResult>)next.Get("vkResetFences"u8);

        CreateBuffer = (delegate* unmanaged<VkDevice, VkBufferCreateInfo*, VkAllocationCallbacks*, VkBuffer*, VkResult>)next.Get("vkCreateBuffer"u8);
        DestroyBuffer = (delegate* unmanaged<VkDevice, VkBuffer, VkAllocationCallbacks*, void>)next.Get("vkDestroyBuffer"u8);
        GetBufferMemoryRequirements = (delegate* unmanaged<VkDevice, VkBuffer, VkMemoryRequirements*, void>)next.Get("vkGetBufferMemoryRequirements"u8);
        CreateImage = (delegate* unmanaged<VkDevice, VkImageCreateInfo*, VkAllocationCallbacks*, VkImage*, VkResult>)next.Get("vkCreateImage"u8);
        DestroyImage = (delegate* unmanaged<VkDevice, VkImage, VkAllocationCallbacks*, void>)next.Get("vkDestroyImage"u8);
        GetImageMemoryRequirements = (delegate* unmanaged<VkDevice, VkImage, VkMemoryRequirements*, void>)next.Get("vkGetImageMemoryRequirements"u8);
        AllocateMemory = (delegate* unmanaged<VkDevice, VkMemoryAllocateInfo*, VkAllocationCallbacks*, VkDeviceMemory*, VkResult>)next.Get("vkAllocateMemory"u8);
        FreeMemory = (delegate* unmanaged<VkDevice, VkDeviceMemory, VkAllocationCallbacks*, void>)next.Get("vkFreeMemory"u8);
        BindBufferMemory = (delegate* unmanaged<VkDevice, VkBuffer, VkDeviceMemory, ulong, VkResult>)next.Get("vkBindBufferMemory"u8);
        BindImageMemory = (delegate* unmanaged<VkDevice, VkImage, VkDeviceMemory, ulong, VkResult>)next.Get("vkBindImageMemory"u8);
        MapMemory = (delegate* unmanaged<VkDevice, VkDeviceMemory, ulong, ulong, VkMemoryMapFlags, void**, VkResult>)next.Get("vkMapMemory"u8);
        UnmapMemory = (delegate* unmanaged<VkDevice, VkDeviceMemory, void>)next.Get("vkUnmapMemory"u8);

        // What converting a swapchain's pictures needs.
        GetDeviceQueue2 = (delegate* unmanaged<VkDevice, VkDeviceQueueInfo2*, VkQueue*, void>)next.Get("vkGetDeviceQueue2"u8);
        FreeCommandBuffers = (delegate* unmanaged<VkDevice, VkCommandPool, uint, VkCommandBuffer*, void>)next.Get("vkFreeCommandBuffers"u8);
        GetFenceStatus = (delegate* unmanaged<VkDevice, VkFence, VkResult>)next.Get("vkGetFenceStatus"u8);
        FlushMappedMemoryRanges = (delegate* unmanaged<VkDevice, uint, VkMappedMemoryRange*, VkResult>)next.Get("vkFlushMappedMemoryRanges"u8);

        CreateImageView = (delegate* unmanaged<VkDevice, VkImageViewCreateInfo*, VkAllocationCallbacks*, VkImageView*, VkResult>)next.Get("vkCreateImageView"u8);
        DestroyImageView = (delegate* unmanaged<VkDevice, VkImageView, VkAllocationCallbacks*, void>)next.Get("vkDestroyImageView"u8);
        CreateSampler = (delegate* unmanaged<VkDevice, VkSamplerCreateInfo*, VkAllocationCallbacks*, VkSampler*, VkResult>)next.Get("vkCreateSampler"u8);
        DestroySampler = (delegate* unmanaged<VkDevice, VkSampler, VkAllocationCallbacks*, void>)next.Get("vkDestroySampler"u8);
        CreateShaderModule = (delegate* unmanaged<VkDevice, VkShaderModuleCreateInfo*, VkAllocationCallbacks*, VkShaderModule*, VkResult>)next.Get("vkCreateShaderModule"u8);
        DestroyShaderModule = (delegate* unmanaged<VkDevice, VkShaderModule, VkAllocationCallbacks*, void>)next.Get("vkDestroyShaderModule"u8);
        CreateRenderPass = (delegate* unmanaged<VkDevice, VkRenderPassCreateInfo*, VkAllocationCallbacks*, VkRenderPass*, VkResult>)next.Get("vkCreateRenderPass"u8);
        DestroyRenderPass = (delegate* unmanaged<VkDevice, VkRenderPass, VkAllocationCallbacks*, void>)next.Get("vkDestroyRenderPass"u8);
        CreateFramebuffer = (delegate* unmanaged<VkDevice, VkFramebufferCreateInfo*, VkAllocationCallbacks*, VkFramebuffer*, VkResult>)next.Get("vkCreateFramebuffer"u8);
        DestroyFramebuffer = (delegate* unmanaged<VkDevice, VkFramebuffer, VkAllocationCallbacks*, void>)next.Get("vkDestroyFramebuffer"u8);
        CreatePipelineLayout = (delegate* unmanaged<VkDevice, VkPipelineLayoutCreateInfo*, VkAllocationCallbacks*, VkPipelineLayout*, VkResult>)next.Get("vkCreatePipelineLayout"u8);
        DestroyPipelineLayout = (delegate* unmanaged<VkDevice, VkPipelineLayout, VkAllocationCallbacks*, void>)next.Get("vkDestroyPipelineLayout"u8);
        CreateGraphicsPipelines = (delegate* unmanaged<VkDevice, VkPipelineCache, uint, VkGraphicsPipelineCreateInfo*, VkAllocationCallbacks*, VkPipeline*, VkResult>)next.Get("vkCreateGraphicsPipelines"u8);
        DestroyPipeline = (delegate* unmanaged<VkDevice, VkPipeline, VkAllocationCallbacks*, void>)next.Get("vkDestroyPipeline"u8);
        CreateDescriptorSetLayout = (delegate* unmanaged<VkDevice, VkDescriptorSetLayoutCreateInfo*, VkAllocationCallbacks*, VkDescriptorSetLayout*, VkResult>)next.Get("vkCreateDescriptorSetLayout"u8);
        DestroyDescriptorSetLayout = (delegate* unmanaged<VkDevice, VkDescriptorSetLayout, VkAllocationCallbacks*, void>)next.Get("vkDestroyDescriptorSetLayout"u8);
        CreateDescriptorPool = (delegate* unmanaged<VkDevice, VkDescriptorPoolCreateInfo*, VkAllocationCallbacks*, VkDescriptorPool*, VkResult>)next.Get("vkCreateDescriptorPool"u8);
        DestroyDescriptorPool = (delegate* unmanaged<VkDevice, VkDescriptorPool, VkAllocationCallbacks*, void>)next.Get("vkDestroyDescriptorPool"u8);
        AllocateDescriptorSets = (delegate* unmanaged<VkDevice, VkDescriptorSetAllocateInfo*, VkDescriptorSet*, VkResult>)next.Get("vkAllocateDescriptorSets"u8);
        UpdateDescriptorSets = (delegate* unmanaged<VkDevice, uint, VkWriteDescriptorSet*, uint, VkCopyDescriptorSet*, void>)next.Get("vkUpdateDescriptorSets"u8);
        CreateQueryPool = (delegate* unmanaged<VkDevice, VkQueryPoolCreateInfo*, VkAllocationCallbacks*, VkQueryPool*, VkResult>)next.Get("vkCreateQueryPool"u8);
        DestroyQueryPool = (delegate* unmanaged<VkDevice, VkQueryPool, VkAllocationCallbacks*, void>)next.Get("vkDestroyQueryPool"u8);
        GetQueryPoolResults = (delegate* unmanaged<VkDevice, VkQueryPool, uint, uint, nuint, void*, ulong, VkQueryResultFlags, VkResult>)next.Get("vkGetQueryPoolResults"u8);

        CmdBeginRenderPass = (delegate* unmanaged<VkCommandBuffer, VkRenderPassBeginInfo*, VkSubpassContents, void>)next.Get("vkCmdBeginRenderPass"u8);
        CmdEndRenderPass = (delegate* unmanaged<VkCommandBuffer, void>)next.Get("vkCmdEndRenderPass"u8);
        CmdBindPipeline = (delegate* unmanaged<VkCommandBuffer, VkPipelineBindPoint, VkPipeline, void>)next.Get("vkCmdBindPipeline"u8);
        CmdBindDescriptorSets = (delegate* unmanaged<VkCommandBuffer, VkPipelineBindPoint, VkPipelineLayout, uint, uint, VkDescriptorSet*, uint, uint*, void>)next.Get("vkCmdBindDescriptorSets"u8);
        CmdSetViewport = (delegate* unmanaged<VkCommandBuffer, uint, uint, VkViewport*, void>)next.Get("vkCmdSetViewport"u8);
        CmdSetScissor = (delegate* unmanaged<VkCommandBuffer, uint, uint, VkRect2D*, void>)next.Get("vkCmdSetScissor"u8);
        CmdPushConstants = (delegate* unmanaged<VkCommandBuffer, VkPipelineLayout, VkShaderStageFlags, uint, uint, void*, void>)next.Get("vkCmdPushConstants"u8);
        CmdDraw = (delegate* unmanaged<VkCommandBuffer, uint, uint, uint, uint, void>)next.Get("vkCmdDraw"u8);
        CmdDrawIndexed = (delegate* unmanaged<VkCommandBuffer, uint, uint, uint, int, uint, void>)next.Get("vkCmdDrawIndexed"u8);
        CmdBindVertexBuffers = (delegate* unmanaged<VkCommandBuffer, uint, uint, VkBuffer*, ulong*, void>)next.Get("vkCmdBindVertexBuffers"u8);
        CmdBindIndexBuffer = (delegate* unmanaged<VkCommandBuffer, VkBuffer, ulong, VkIndexType, void>)next.Get("vkCmdBindIndexBuffer"u8);
        CmdCopyImageToBuffer = (delegate* unmanaged<VkCommandBuffer, VkImage, VkImageLayout, VkBuffer, uint, VkBufferImageCopy*, void>)next.Get("vkCmdCopyImageToBuffer"u8);
        CmdCopyImage = (delegate* unmanaged<VkCommandBuffer, VkImage, VkImageLayout, VkImage, VkImageLayout, uint, VkImageCopy*, void>)next.Get("vkCmdCopyImage"u8);
        CmdResetQueryPool = (delegate* unmanaged<VkCommandBuffer, VkQueryPool, uint, uint, void>)next.Get("vkCmdResetQueryPool"u8);
        CmdWriteTimestamp = (delegate* unmanaged<VkCommandBuffer, VkPipelineStageFlags, VkQueryPool, uint, void>)next.Get("vkCmdWriteTimestamp"u8);

        SetHdrMetadataEXT = (delegate* unmanaged<VkDevice, uint, VkSwapchainKHR*, VkHdrMetadataEXT*, void>)next.Get("vkSetHdrMetadataEXT"u8);
    }

    public VkDevice Device { get; }

    /// <summary>The chain below has the swapchain functions: <c>VK_KHR_swapchain</c> is enabled on this device.</summary>
    public bool HasSwapchain => CreateSwapchainKHR != null && QueuePresentKHR != null && AcquireNextImageKHR != null;

#pragma warning disable CA1051 // Function pointers are called as fields; a property would copy nothing useful.
    public readonly delegate* unmanaged<VkDevice, VkAllocationCallbacks*, void> DestroyDevice;
    public readonly delegate* unmanaged<VkDevice, uint, uint, VkQueue*, void> GetDeviceQueue;
    public readonly delegate* unmanaged<VkDevice, VkResult> DeviceWaitIdle;
    public readonly delegate* unmanaged<VkQueue, uint, VkSubmitInfo*, VkFence, VkResult> QueueSubmit;
    public readonly delegate* unmanaged<VkQueue, VkResult> QueueWaitIdle;

    public readonly delegate* unmanaged<VkDevice, VkSwapchainCreateInfoKHR*, VkAllocationCallbacks*, VkSwapchainKHR*, VkResult> CreateSwapchainKHR;
    public readonly delegate* unmanaged<VkDevice, VkSwapchainKHR, VkAllocationCallbacks*, void> DestroySwapchainKHR;
    public readonly delegate* unmanaged<VkDevice, VkSwapchainKHR, uint*, VkImage*, VkResult> GetSwapchainImagesKHR;
    public readonly delegate* unmanaged<VkDevice, VkSwapchainKHR, ulong, VkSemaphore, VkFence, uint*, VkResult> AcquireNextImageKHR;
    public readonly delegate* unmanaged<VkQueue, VkPresentInfoKHR*, VkResult> QueuePresentKHR;

    public readonly delegate* unmanaged<VkDevice, VkCommandPoolCreateInfo*, VkAllocationCallbacks*, VkCommandPool*, VkResult> CreateCommandPool;
    public readonly delegate* unmanaged<VkDevice, VkCommandPool, VkAllocationCallbacks*, void> DestroyCommandPool;
    public readonly delegate* unmanaged<VkDevice, VkCommandBufferAllocateInfo*, VkCommandBuffer*, VkResult> AllocateCommandBuffers;
    public readonly delegate* unmanaged<VkCommandBuffer, VkCommandBufferBeginInfo*, VkResult> BeginCommandBuffer;
    public readonly delegate* unmanaged<VkCommandBuffer, VkResult> EndCommandBuffer;
    public readonly delegate* unmanaged<VkCommandBuffer, VkCommandBufferResetFlags, VkResult> ResetCommandBuffer;
    public readonly delegate* unmanaged<VkCommandBuffer, VkPipelineStageFlags, VkPipelineStageFlags, VkDependencyFlags, uint, VkMemoryBarrier*, uint, VkBufferMemoryBarrier*, uint, VkImageMemoryBarrier*, void> CmdPipelineBarrier;
    public readonly delegate* unmanaged<VkCommandBuffer, VkImage, VkImageLayout, VkClearColorValue*, uint, VkImageSubresourceRange*, void> CmdClearColorImage;
    public readonly delegate* unmanaged<VkCommandBuffer, VkBuffer, VkImage, VkImageLayout, uint, VkBufferImageCopy*, void> CmdCopyBufferToImage;
    public readonly delegate* unmanaged<VkCommandBuffer, VkImage, VkImageLayout, VkImage, VkImageLayout, uint, VkImageBlit*, VkFilter, void> CmdBlitImage;

    public readonly delegate* unmanaged<VkDevice, VkSemaphoreCreateInfo*, VkAllocationCallbacks*, VkSemaphore*, VkResult> CreateSemaphore;
    public readonly delegate* unmanaged<VkDevice, VkSemaphore, VkAllocationCallbacks*, void> DestroySemaphore;
    public readonly delegate* unmanaged<VkDevice, VkFenceCreateInfo*, VkAllocationCallbacks*, VkFence*, VkResult> CreateFence;
    public readonly delegate* unmanaged<VkDevice, VkFence, VkAllocationCallbacks*, void> DestroyFence;
    public readonly delegate* unmanaged<VkDevice, uint, VkFence*, VkBool32, ulong, VkResult> WaitForFences;
    public readonly delegate* unmanaged<VkDevice, uint, VkFence*, VkResult> ResetFences;

    public readonly delegate* unmanaged<VkDevice, VkBufferCreateInfo*, VkAllocationCallbacks*, VkBuffer*, VkResult> CreateBuffer;
    public readonly delegate* unmanaged<VkDevice, VkBuffer, VkAllocationCallbacks*, void> DestroyBuffer;
    public readonly delegate* unmanaged<VkDevice, VkBuffer, VkMemoryRequirements*, void> GetBufferMemoryRequirements;
    public readonly delegate* unmanaged<VkDevice, VkImageCreateInfo*, VkAllocationCallbacks*, VkImage*, VkResult> CreateImage;
    public readonly delegate* unmanaged<VkDevice, VkImage, VkAllocationCallbacks*, void> DestroyImage;
    public readonly delegate* unmanaged<VkDevice, VkImage, VkMemoryRequirements*, void> GetImageMemoryRequirements;
    public readonly delegate* unmanaged<VkDevice, VkMemoryAllocateInfo*, VkAllocationCallbacks*, VkDeviceMemory*, VkResult> AllocateMemory;
    public readonly delegate* unmanaged<VkDevice, VkDeviceMemory, VkAllocationCallbacks*, void> FreeMemory;
    public readonly delegate* unmanaged<VkDevice, VkBuffer, VkDeviceMemory, ulong, VkResult> BindBufferMemory;
    public readonly delegate* unmanaged<VkDevice, VkImage, VkDeviceMemory, ulong, VkResult> BindImageMemory;
    public readonly delegate* unmanaged<VkDevice, VkDeviceMemory, ulong, ulong, VkMemoryMapFlags, void**, VkResult> MapMemory;
    public readonly delegate* unmanaged<VkDevice, VkDeviceMemory, void> UnmapMemory;

    public readonly delegate* unmanaged<VkDevice, VkDeviceQueueInfo2*, VkQueue*, void> GetDeviceQueue2;
    public readonly delegate* unmanaged<VkDevice, VkCommandPool, uint, VkCommandBuffer*, void> FreeCommandBuffers;
    public readonly delegate* unmanaged<VkDevice, VkFence, VkResult> GetFenceStatus;
    public readonly delegate* unmanaged<VkDevice, uint, VkMappedMemoryRange*, VkResult> FlushMappedMemoryRanges;

    public readonly delegate* unmanaged<VkDevice, VkImageViewCreateInfo*, VkAllocationCallbacks*, VkImageView*, VkResult> CreateImageView;
    public readonly delegate* unmanaged<VkDevice, VkImageView, VkAllocationCallbacks*, void> DestroyImageView;
    public readonly delegate* unmanaged<VkDevice, VkSamplerCreateInfo*, VkAllocationCallbacks*, VkSampler*, VkResult> CreateSampler;
    public readonly delegate* unmanaged<VkDevice, VkSampler, VkAllocationCallbacks*, void> DestroySampler;
    public readonly delegate* unmanaged<VkDevice, VkShaderModuleCreateInfo*, VkAllocationCallbacks*, VkShaderModule*, VkResult> CreateShaderModule;
    public readonly delegate* unmanaged<VkDevice, VkShaderModule, VkAllocationCallbacks*, void> DestroyShaderModule;
    public readonly delegate* unmanaged<VkDevice, VkRenderPassCreateInfo*, VkAllocationCallbacks*, VkRenderPass*, VkResult> CreateRenderPass;
    public readonly delegate* unmanaged<VkDevice, VkRenderPass, VkAllocationCallbacks*, void> DestroyRenderPass;
    public readonly delegate* unmanaged<VkDevice, VkFramebufferCreateInfo*, VkAllocationCallbacks*, VkFramebuffer*, VkResult> CreateFramebuffer;
    public readonly delegate* unmanaged<VkDevice, VkFramebuffer, VkAllocationCallbacks*, void> DestroyFramebuffer;
    public readonly delegate* unmanaged<VkDevice, VkPipelineLayoutCreateInfo*, VkAllocationCallbacks*, VkPipelineLayout*, VkResult> CreatePipelineLayout;
    public readonly delegate* unmanaged<VkDevice, VkPipelineLayout, VkAllocationCallbacks*, void> DestroyPipelineLayout;
    public readonly delegate* unmanaged<VkDevice, VkPipelineCache, uint, VkGraphicsPipelineCreateInfo*, VkAllocationCallbacks*, VkPipeline*, VkResult> CreateGraphicsPipelines;
    public readonly delegate* unmanaged<VkDevice, VkPipeline, VkAllocationCallbacks*, void> DestroyPipeline;
    public readonly delegate* unmanaged<VkDevice, VkDescriptorSetLayoutCreateInfo*, VkAllocationCallbacks*, VkDescriptorSetLayout*, VkResult> CreateDescriptorSetLayout;
    public readonly delegate* unmanaged<VkDevice, VkDescriptorSetLayout, VkAllocationCallbacks*, void> DestroyDescriptorSetLayout;
    public readonly delegate* unmanaged<VkDevice, VkDescriptorPoolCreateInfo*, VkAllocationCallbacks*, VkDescriptorPool*, VkResult> CreateDescriptorPool;
    public readonly delegate* unmanaged<VkDevice, VkDescriptorPool, VkAllocationCallbacks*, void> DestroyDescriptorPool;
    public readonly delegate* unmanaged<VkDevice, VkDescriptorSetAllocateInfo*, VkDescriptorSet*, VkResult> AllocateDescriptorSets;
    public readonly delegate* unmanaged<VkDevice, uint, VkWriteDescriptorSet*, uint, VkCopyDescriptorSet*, void> UpdateDescriptorSets;
    public readonly delegate* unmanaged<VkDevice, VkQueryPoolCreateInfo*, VkAllocationCallbacks*, VkQueryPool*, VkResult> CreateQueryPool;
    public readonly delegate* unmanaged<VkDevice, VkQueryPool, VkAllocationCallbacks*, void> DestroyQueryPool;
    public readonly delegate* unmanaged<VkDevice, VkQueryPool, uint, uint, nuint, void*, ulong, VkQueryResultFlags, VkResult> GetQueryPoolResults;

    public readonly delegate* unmanaged<VkCommandBuffer, VkRenderPassBeginInfo*, VkSubpassContents, void> CmdBeginRenderPass;
    public readonly delegate* unmanaged<VkCommandBuffer, void> CmdEndRenderPass;
    public readonly delegate* unmanaged<VkCommandBuffer, VkPipelineBindPoint, VkPipeline, void> CmdBindPipeline;
    public readonly delegate* unmanaged<VkCommandBuffer, VkPipelineBindPoint, VkPipelineLayout, uint, uint, VkDescriptorSet*, uint, uint*, void> CmdBindDescriptorSets;
    public readonly delegate* unmanaged<VkCommandBuffer, uint, uint, VkViewport*, void> CmdSetViewport;
    public readonly delegate* unmanaged<VkCommandBuffer, uint, uint, VkRect2D*, void> CmdSetScissor;
    public readonly delegate* unmanaged<VkCommandBuffer, VkPipelineLayout, VkShaderStageFlags, uint, uint, void*, void> CmdPushConstants;
    public readonly delegate* unmanaged<VkCommandBuffer, uint, uint, uint, uint, void> CmdDraw;
    public readonly delegate* unmanaged<VkCommandBuffer, uint, uint, uint, int, uint, void> CmdDrawIndexed;
    public readonly delegate* unmanaged<VkCommandBuffer, uint, uint, VkBuffer*, ulong*, void> CmdBindVertexBuffers;
    public readonly delegate* unmanaged<VkCommandBuffer, VkBuffer, ulong, VkIndexType, void> CmdBindIndexBuffer;
    public readonly delegate* unmanaged<VkCommandBuffer, VkImage, VkImageLayout, VkBuffer, uint, VkBufferImageCopy*, void> CmdCopyImageToBuffer;
    public readonly delegate* unmanaged<VkCommandBuffer, VkImage, VkImageLayout, VkImage, VkImageLayout, uint, VkImageCopy*, void> CmdCopyImage;
    public readonly delegate* unmanaged<VkCommandBuffer, VkQueryPool, uint, uint, void> CmdResetQueryPool;
    public readonly delegate* unmanaged<VkCommandBuffer, VkPipelineStageFlags, VkQueryPool, uint, void> CmdWriteTimestamp;

    public readonly delegate* unmanaged<VkDevice, uint, VkSwapchainKHR*, VkHdrMetadataEXT*, void> SetHdrMetadataEXT;
#pragma warning restore CA1051
}
