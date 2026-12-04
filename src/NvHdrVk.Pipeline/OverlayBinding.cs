using NvHdrVk.Vulkan;
using NvHdrVk.Vulkan.Dispatch;
using Vortice.Vulkan;

namespace NvHdrVk.Pipeline;

/// <summary>
/// Draws over images that are presented as they are: for a set of images nothing converts (a swapchain the layer
/// leaves alone), what a <see cref="SwapchainBinding"/> does for the ones it converts. One command buffer, one fence
/// and one semaphore for each image and nothing else: what is drawn, and with what, is the overlay's.
/// <para>
/// Nothing here costs anything until <see cref="TryDraw"/> is called, and a call in which the overlay records nothing
/// submits nothing: the caller presents as it would have without this.
/// </para>
/// <para>
/// As with a binding, one thread at a time (a swapchain's presents are externally synchronised), except
/// <see cref="OverlaysFinished"/>.
/// </para>
/// </summary>
public sealed unsafe class OverlayBinding : IDisposable
{
    private readonly VulkanDevice _device;
    private readonly DeviceDispatch _vk;
    private readonly uint[] _families;
    private readonly VkCommandPool[] _pools;
    private readonly VkCommandBuffer[][] _commands;
    private readonly VkSemaphore[] _done;
    private readonly VkFence[] _fences;

    /// <summary>For each image, 1 while its fence has been given to a submission and not been seen signalled since. Read by other threads.</summary>
    private readonly int[] _pending;
    private readonly VkFence[] _fenceScratch;
    private VkPipelineStageFlags[] _stages;
    private bool _disposed;
    private bool _detached;

    private OverlayBinding(VulkanDevice device, int images, ReadOnlySpan<uint> queueFamilies)
    {
        _device = device;
        _vk = device.Dispatch;
        _families = queueFamilies.ToArray();
        _pools = new VkCommandPool[_families.Length];
        _commands = new VkCommandBuffer[_families.Length][];
        _done = new VkSemaphore[images];
        _fences = new VkFence[images];
        _pending = new int[images];
        _fenceScratch = GC.AllocateArray<VkFence>(images, pinned: true);
        _stages = NewStages(16);
    }

    /// <summary>How many images there are.</summary>
    public int ImageCount => _done.Length;

    /// <summary>How many frames have had something drawn over them.</summary>
    public long Overlays { get; private set; }

    /// <summary>How many times an image's last frame was not finished when its next one came, and was waited for.</summary>
    public long FenceWaits { get; private set; }

    /// <summary>
    /// True when the last <see cref="TryDraw"/> returned false because something failed, not because there was
    /// nothing to draw: the overlay may then have recorded what was never submitted.
    /// </summary>
    public bool LastDrawFailed { get; private set; }

    /// <summary>
    /// Makes what drawing over <paramref name="images"/> images needs. Not for every swapchain of every game: for one
    /// that is about to be drawn over.
    /// </summary>
    /// <param name="pipeline">The device's pipeline: its device, and how its command buffers are shown to a loader.</param>
    /// <param name="images">How many images.</param>
    /// <param name="queueFamilies">Every queue family a frame may be submitted on; each must be able to draw.</param>
    /// <exception cref="VulkanException">A Vulkan call failed; nothing is left behind.</exception>
    public static OverlayBinding Create(HdrPipeline pipeline, int images, ReadOnlySpan<uint> queueFamilies)
    {
        ArgumentNullException.ThrowIfNull(pipeline);
        ArgumentOutOfRangeException.ThrowIfLessThan(images, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(images, 256);
        if (queueFamilies.Length == 0)
        {
            throw new ArgumentException("There is no queue family to submit on.", nameof(queueFamilies));
        }

        var binding = new OverlayBinding(pipeline.Device, images, queueFamilies);
        try
        {
            binding.CreateResources(pipeline.Options.SetLoaderData);
            return binding;
        }
        catch
        {
            binding.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Has <paramref name="overlay"/> record over image <paramref name="imageIndex"/> and submits what it recorded on
    /// <paramref name="queue"/>, after <paramref name="waits"/>. The image is in the layout it is presented in, and
    /// the overlay leaves it so.
    /// </summary>
    /// <param name="queue">The queue the image is about to be presented on.</param>
    /// <param name="queueFamily">That queue's family: one of those given to <see cref="Create"/>.</param>
    /// <param name="imageIndex">Which image.</param>
    /// <param name="waitCount">How many semaphores the submission waits on.</param>
    /// <param name="waits">What the present was to wait on.</param>
    /// <param name="overlay">What draws.</param>
    /// <param name="done">Signalled when the drawing has finished: what the present is to wait on in place of <paramref name="waits"/>, which the submission has waited on.</param>
    /// <returns>
    /// False when nothing was submitted: there was nothing to draw, or something failed. <paramref name="waits"/> have
    /// then not been waited on, and the caller presents as it would have.
    /// </returns>
    public bool TryDraw(VkQueue queue, uint queueFamily, uint imageIndex, uint waitCount, VkSemaphore* waits, IFrameOverlay overlay, out VkSemaphore done)
    {
        ArgumentNullException.ThrowIfNull(overlay);
        done = default;
        LastDrawFailed = true;
        var slot = SlotOf(queueFamily);
        if (_disposed || _detached || slot < 0 || imageIndex >= (uint)_done.Length)
        {
            return false;
        }

        if (waitCount > (uint)_stages.Length)
        {
            _stages = NewStages((int)waitCount);
        }

        var device = _device.Handle;
        var fence = _fences[imageIndex];
        if (_pending[imageIndex] != 0)
        {
            // The image has been through a whole present since: its last frame is finished, or all but.
            var status = _vk.GetFenceStatus(device, fence);
            if (status == VkResult.NotReady)
            {
                FenceWaits++;
                status = _vk.WaitForFences(device, 1, &fence, true, SwapchainBinding.FenceWaitNs);
            }

            if (status != VkResult.Success || _vk.ResetFences(device, 1, &fence) != VkResult.Success)
            {
                return false;
            }

            Volatile.Write(ref _pending[imageIndex], 0);
        }

        var commands = _commands[slot][imageIndex];
        var begin = new VkCommandBufferBeginInfo { flags = VkCommandBufferUsageFlags.OneTimeSubmit };
        if (_vk.ResetCommandBuffer(commands, 0) != VkResult.Success || _vk.BeginCommandBuffer(commands, &begin) != VkResult.Success)
        {
            return false;
        }

        // Ended whether or not anything was recorded: a buffer left recording could not be reset the next time.
        var recorded = overlay.Record(commands, (int)imageIndex);
        var ended = _vk.EndCommandBuffer(commands) == VkResult.Success;
        if (!recorded)
        {
            // Nothing to draw is not a failure, whatever became of the empty buffer.
            LastDrawFailed = false;
            return false;
        }

        if (!ended)
        {
            return false;
        }

        var signal = _done[imageIndex];
        fixed (VkPipelineStageFlags* stages = _stages)
        {
            var submit = new VkSubmitInfo
            {
                waitSemaphoreCount = waitCount,
                pWaitSemaphores = waits,
                pWaitDstStageMask = stages,
                commandBufferCount = 1,
                pCommandBuffers = &commands,
                signalSemaphoreCount = 1,
                pSignalSemaphores = &signal,
            };
            if (_vk.QueueSubmit(queue, 1, &submit, fence) != VkResult.Success)
            {
                return false;
            }
        }

        Volatile.Write(ref _pending[imageIndex], 1);
        Overlays++;
        LastDrawFailed = false;
        done = signal;
        return true;
    }

    /// <summary>
    /// Waits until the GPU has finished everything submitted here. True when it has; false when the wait ran out:
    /// this must then not be disposed.
    /// </summary>
    public bool WaitIdle(ulong timeoutNs)
    {
        var count = 0u;
        for (var i = 0; !_disposed && i < _pending.Length; i++)
        {
            if (_pending[i] != 0)
            {
                _fenceScratch[count++] = _fences[i];
            }
        }

        if (count == 0)
        {
            return true;
        }

        fixed (VkFence* fences = _fenceScratch)
        {
            return _vk.WaitForFences(_device.Handle, count, fences, true, timeoutNs) == VkResult.Success;
        }
    }

    /// <summary>
    /// True when everything an overlay has recorded here has finished executing: what it drew with may then be
    /// destroyed, provided nothing more is drawn with it. Any thread, at any time; it waits for nothing, and when it
    /// cannot tell it says false.
    /// </summary>
    public bool OverlaysFinished()
    {
        for (var i = 0; !_disposed && i < _pending.Length; i++)
        {
            if (Volatile.Read(ref _pending[i]) != 0 && _vk.GetFenceStatus(_device.Handle, _fences[i]) != VkResult.Success)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Hands the caller the semaphores <see cref="TryDraw"/> signals, to destroy when it knows that the present that
    /// waited on the last one has finished; <see cref="Dispose"/> then leaves them alone, and nothing more is drawn.
    /// </summary>
    /// <returns>How many were written to <paramref name="into"/>; zero when it is too short or there are none left.</returns>
    public int DetachSemaphores(Span<VkSemaphore> into)
    {
        if (_disposed || _detached || into.Length < _done.Length)
        {
            return 0;
        }

        _done.CopyTo(into);
        _done.AsSpan().Clear();
        _detached = true;
        return _done.Length;
    }

    /// <summary>
    /// Destroys what this made. The caller has made sure the GPU is finished with it (<see cref="WaitIdle"/>) and
    /// that whatever waited on a semaphore of it has finished waiting.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        var device = _device.Handle;
        foreach (var pool in _pools)
        {
            if (pool.Handle != 0)
            {
                _vk.DestroyCommandPool(device, pool, null);
            }
        }

        for (var i = 0; i < _done.Length; i++)
        {
            if (_done[i].Handle != 0)
            {
                _vk.DestroySemaphore(device, _done[i], null);
            }

            if (_fences[i].Handle != 0)
            {
                _vk.DestroyFence(device, _fences[i], null);
            }
        }
    }

    private static VkPipelineStageFlags[] NewStages(int count)
    {
        // Every wait holds the whole command buffer back: what is drawn over was drawn by what signals them.
        var stages = GC.AllocateArray<VkPipelineStageFlags>(count, pinned: true);
        stages.AsSpan().Fill(VkPipelineStageFlags.AllCommands);
        return stages;
    }

    private static void Check(VkResult result, string call)
    {
        if (result != VkResult.Success)
        {
            throw new VulkanException(result, call);
        }
    }

    private int SlotOf(uint queueFamily)
    {
        for (var i = 0; i < _families.Length; i++)
        {
            if (_families[i] == queueFamily)
            {
                return i;
            }
        }

        return -1;
    }

    private void CreateResources(delegate* unmanaged<VkDevice, void*, VkResult> setLoaderData)
    {
        var device = _device.Handle;
        var semaphoreInfo = new VkSemaphoreCreateInfo();
        var fenceInfo = new VkFenceCreateInfo();
        for (var i = 0; i < _done.Length; i++)
        {
            VkSemaphore semaphore;
            Check(_vk.CreateSemaphore(device, &semaphoreInfo, null, &semaphore), "vkCreateSemaphore");
            _done[i] = semaphore;
            VkFence fence;
            Check(_vk.CreateFence(device, &fenceInfo, null, &fence), "vkCreateFence");
            _fences[i] = fence;
        }

        for (var slot = 0; slot < _families.Length; slot++)
        {
            var poolInfo = new VkCommandPoolCreateInfo { flags = VkCommandPoolCreateFlags.ResetCommandBuffer, queueFamilyIndex = _families[slot] };
            VkCommandPool pool;
            Check(_vk.CreateCommandPool(device, &poolInfo, null, &pool), "vkCreateCommandPool");
            _pools[slot] = pool;

            var buffers = new VkCommandBuffer[_done.Length];
            fixed (VkCommandBuffer* p = buffers)
            {
                var allocate = new VkCommandBufferAllocateInfo { commandPool = pool, level = VkCommandBufferLevel.Primary, commandBufferCount = (uint)buffers.Length };
                Check(_vk.AllocateCommandBuffers(device, &allocate, p), "vkAllocateCommandBuffers");
            }

            if (setLoaderData != null)
            {
                // Command buffers a layer allocates down the chain are shown to the loader before anything takes them.
                foreach (var buffer in buffers)
                {
                    Check(setLoaderData(device, (void*)buffer.Handle), "pfnSetDeviceLoaderData");
                }
            }

            _commands[slot] = buffers;
        }
    }
}
