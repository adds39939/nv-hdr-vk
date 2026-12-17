using NvHdrVk.Vulkan;
using NvVkCommon.Vulkan;
using NvVkCommon.Vulkan.Dispatch;
using Vortice.Vulkan;

namespace NvHdrVk.Pipeline;

/// <summary>
/// A <see cref="LookupTable"/> on its way to the GPU, split by who may do what. A table is 64 MiB: making the texture
/// and filling its staging memory belong on a helper thread, but the copy into the texture has to be submitted on a
/// queue, and inside a layer the only moment a queue is the layer's to use is while the game is in a call that names
/// it, such as a present.
/// <list type="number">
/// <item><see cref="Create"/> and filling <see cref="Staging"/>, then <see cref="Record"/>: any thread.</item>
/// <item><see cref="Submit"/>: the thread that owns the queue. One <c>vkQueueSubmit</c>, no allocation, no wait.</item>
/// <item><see cref="IsDone"/>: polled by that thread. From true on, <see cref="Table"/> can be given to
/// <see cref="SwapchainBinding.TrySetTable"/>.</item>
/// <item><see cref="Finish"/>: any thread, once done: frees the staging memory, the command pool and the fence, and
/// hands the table over. <see cref="Dispose"/> instead destroys the table too.</item>
/// </list>
/// Each step is for one thread at a time; passing the object from thread to thread is the caller's to make safe.
/// </summary>
public sealed unsafe class TableUpload : IDisposable
{
    private readonly ChainDevice _device;
    private readonly DeviceDispatch _vk;
    private LookupTable? _table;
    private VkCommandPool _pool;
    private VkCommandBuffer _commands;
    private VkFence _fence;
    private bool _submitted;

    private TableUpload(ChainDevice device, uint queueFamily)
    {
        _device = device;
        _vk = device.Dispatch;
        QueueFamily = queueFamily;
    }

    /// <summary>The family of the queue <see cref="Submit"/> must be given.</summary>
    public uint QueueFamily { get; }

    /// <summary>The table being uploaded. Usable once <see cref="IsDone"/>.</summary>
    public LookupTable Table => _table ?? throw new ObjectDisposedException(nameof(TableUpload));

    /// <summary>Where the table's words go, before <see cref="Submit"/>: <see cref="LookupTable.Bytes"/> of mapped memory.</summary>
    public Span<byte> Staging => _table is null ? default : _table.Staging;

    /// <summary>True once <see cref="Submit"/> has succeeded.</summary>
    public bool IsSubmitted => _submitted;

    /// <summary>
    /// Makes the texture, its staging memory, and a command buffer for a queue of <paramref name="queueFamily"/>
    /// (which must take transfers: every family that draws does).
    /// </summary>
    /// <exception cref="VulkanException">A call failed. Nothing is left behind.</exception>
    public static TableUpload Create(HdrPipeline pipeline, uint queueFamily)
    {
        ArgumentNullException.ThrowIfNull(pipeline);
        var upload = new TableUpload(pipeline.Device, queueFamily);
        try
        {
            upload.Build(pipeline.Options.SetLoaderData);
            return upload;
        }
        catch
        {
            upload.Dispose();
            throw;
        }
    }

    /// <summary>Records the copy. Before <see cref="Submit"/>; the staging memory may be filled before or after, as long as it is before the submission.</summary>
    /// <exception cref="VulkanException">A call failed.</exception>
    public void Record()
    {
        var begin = new VkCommandBufferBeginInfo { flags = VkCommandBufferUsageFlags.OneTimeSubmit };
        Check(_vk.BeginCommandBuffer(_commands, &begin), "vkBeginCommandBuffer");
        Table.RecordUpload(_commands);
        Check(_vk.EndCommandBuffer(_commands), "vkEndCommandBuffer");
    }

    /// <summary>Submits the copy on <paramref name="queue"/>, which the caller owns for the length of the call.</summary>
    /// <returns><c>VK_SUCCESS</c>, or the error of <c>vkQueueSubmit</c>; then nothing was submitted.</returns>
    public VkResult Submit(VkQueue queue)
    {
        if (_submitted || _table is null)
        {
            return VkResult.ErrorUnknown;
        }

        var commands = _commands;
        var submit = new VkSubmitInfo { commandBufferCount = 1, pCommandBuffers = &commands };
        var result = _vk.QueueSubmit(queue, 1, &submit, _fence);
        _submitted = result == VkResult.Success;
        return result;
    }

    /// <summary>True when the copy has executed. One <c>vkGetFenceStatus</c>.</summary>
    public bool IsDone() => _submitted && _vk.GetFenceStatus(_device.Handle, _fence) == VkResult.Success;

    /// <summary>Waits for a submitted copy to have executed, for no longer than <paramref name="timeoutNs"/>. Not at a present: for tearing down.</summary>
    /// <returns>True when nothing is executing any more (or nothing was submitted).</returns>
    public bool Wait(ulong timeoutNs)
    {
        if (!_submitted || _fence.Handle == 0)
        {
            return true;
        }

        var fence = _fence;
        return _vk.WaitForFences(_device.Handle, 1, &fence, true, timeoutNs) == VkResult.Success;
    }

    /// <summary>
    /// After <see cref="IsDone"/>: frees everything but the table, which is returned and is from now on the caller's
    /// to dispose. Not for a thread that presents (it gives 64 MiB back).
    /// </summary>
    public LookupTable Finish()
    {
        var table = Table;
        table.ReleaseStaging();
        _table = null;
        DestroyQueueSide();
        return table;
    }

    /// <summary>
    /// Destroys what is left, the table included unless <see cref="Finish"/> took it. If the copy was submitted the
    /// caller guarantees it has executed (or that the device is idle).
    /// </summary>
    public void Dispose()
    {
        DestroyQueueSide();
        _table?.Dispose();
        _table = null;
    }

    private static void Check(VkResult result, string call)
    {
        if (result != VkResult.Success)
        {
            throw new VulkanException(result, call);
        }
    }

    private void DestroyQueueSide()
    {
        var device = _device.Handle;

        // The pool's command buffer goes with it.
        if (_pool.Handle != 0)
        {
            _vk.DestroyCommandPool(device, _pool, null);
            _pool = default;
            _commands = default;
        }

        if (_fence.Handle != 0)
        {
            _vk.DestroyFence(device, _fence, null);
            _fence = default;
        }
    }

    private void Build(delegate* unmanaged<VkDevice, void*, VkResult> setLoaderData)
    {
        var device = _device.Handle;
        _table = LookupTable.Create(_device);

        var poolInfo = new VkCommandPoolCreateInfo { queueFamilyIndex = QueueFamily };
        VkCommandPool pool;
        Check(_vk.CreateCommandPool(device, &poolInfo, null, &pool), "vkCreateCommandPool");
        _pool = pool;

        var allocate = new VkCommandBufferAllocateInfo { commandPool = pool, level = VkCommandBufferLevel.Primary, commandBufferCount = 1 };
        VkCommandBuffer commands;
        Check(_vk.AllocateCommandBuffers(device, &allocate, &commands), "vkAllocateCommandBuffers");
        _commands = commands;
        if (setLoaderData != null)
        {
            Check(setLoaderData(device, (void*)commands.Handle), "pfnSetDeviceLoaderData");
        }

        var fenceInfo = new VkFenceCreateInfo();
        VkFence fence;
        Check(_vk.CreateFence(device, &fenceInfo, null, &fence), "vkCreateFence");
        _fence = fence;
    }
}
