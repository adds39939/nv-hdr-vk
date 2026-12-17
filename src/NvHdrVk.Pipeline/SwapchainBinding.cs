using NvHdrVk.Core.Conversion;
using NvHdrVk.Core.Settings;
using NvHdrVk.Vulkan;
using NvVkCommon.Vulkan;
using NvVkCommon.Vulkan.Dispatch;
using Vortice.Vulkan;

namespace NvHdrVk.Pipeline;

/// <summary>
/// Everything that converts one set of SDR images into one set of HDR10 images: the converter, command buffers
/// recorded for each image and queue family (once, and again when the table changes: see <see cref="TrySetTable"/>),
/// and for each image a semaphore that says "converted" and a fence that says "the GPU has finished with it".
/// <para>
/// <see cref="Convert"/> is the per-frame call. It submits one recorded command buffer and returns: it allocates
/// nothing, takes no lock and does not wait for the GPU. The one exception is written at the call.
/// </para>
/// <para>
/// Not thread-safe: the caller presents an image set from one thread at a time, which Vulkan asks of a swapchain's
/// owner anyway.
/// </para>
/// </summary>
public sealed unsafe class SwapchainBinding : IDisposable
{
    /// <summary>The longest <see cref="Convert"/> waits for an image's earlier conversion: see there.</summary>
    public const ulong FenceWaitNs = 1_000_000_000;

    private readonly ChainDevice _device;
    private readonly DeviceDispatch _vk;
    private readonly SwapchainBindingInfo _info;
    private readonly delegate* unmanaged<VkDevice, void*, VkResult> _setLoaderData;
    private readonly VkImage[] _sources;
    private readonly VkImage[] _targets;
    private readonly uint[] _families;
    private readonly VkCommandPool[] _pools;
    private readonly VkCommandBuffer[][] _commands;
    private readonly VkCommandBuffer[] _captureCommands;

    /// <summary>For each queue family and image, the buffer an overlay is recorded into again for every frame it draws.</summary>
    private readonly VkCommandBuffer[][] _overlayCommands;
    private readonly VkSemaphore[] _done;
    private readonly VkFence[] _fences;
    private readonly bool[] _pending;

    /// <summary>For each image, 1 while the submission its fence was last given to had an overlay in it. Read by other threads (<see cref="OverlaysFinished"/>).</summary>
    private readonly int[] _overlaid;
    private readonly byte[] _submittedWith;
    private readonly LookupTable?[] _tables = new LookupTable?[2];
    private int _generation;
    private readonly VkFence[] _fenceScratch;
    private VkPipelineStageFlags[] _stages;
    private ShaderHdrConverter? _converter;
    private VkBuffer _captureSource;
    private VkBuffer _captureTarget;
    private VkDeviceMemory _captureSourceMemory;
    private VkDeviceMemory _captureTargetMemory;
    private void* _captureSourceMapped;
    private void* _captureTargetMapped;
    private int _captured = -1;

    /// <summary>The image whose submission last copied a frame out, until that submission is known to have finished: -1 otherwise.</summary>
    private int _captureInFlight = -1;
    private bool _disposed;
    private bool _detached;

    private SwapchainBinding(HdrPipeline pipeline, in SwapchainBindingInfo info, ReadOnlySpan<VkImage> sources, ReadOnlySpan<VkImage> targets, ReadOnlySpan<uint> queueFamilies)
    {
        _device = pipeline.Device;
        _vk = _device.Dispatch;
        _info = info;
        _setLoaderData = pipeline.Options.SetLoaderData;
        _sources = sources.ToArray();
        _targets = targets.ToArray();
        _families = queueFamilies.ToArray();
        _pools = new VkCommandPool[_families.Length];
        _commands = new VkCommandBuffer[_families.Length][];
        _captureCommands = new VkCommandBuffer[_families.Length];
        _overlayCommands = new VkCommandBuffer[_families.Length][];
        _done = new VkSemaphore[_sources.Length];
        _fences = new VkFence[_sources.Length];
        _pending = new bool[_sources.Length];
        _overlaid = new int[_sources.Length];
        _submittedWith = new byte[_sources.Length];

        // Pinned, so that a pointer into them can be handed to Vulkan without fixing them on every frame.
        _fenceScratch = GC.AllocateArray<VkFence>(_sources.Length, pinned: true);
        _stages = NewStages(16);
    }

    /// <summary>How many images each side has.</summary>
    public int ImageCount => _sources.Length;

    public SwapchainBindingInfo Info => _info;

    /// <summary>TrueHDR's table, which conversions are looked up in, or null when the SDR picture is placed inside HDR as it is.</summary>
    public LookupTable? Table => _tables[_generation];

    /// <summary>
    /// True while the binding still names a table it no longer converts with: the command buffers recorded with it
    /// may be executing. <see cref="DropRetiredTable"/> lets go of it once they are not.
    /// </summary>
    public bool HoldsRetiredTable => _tables[1 - _generation] is not null;

    /// <summary>Times the conversion's command buffers were recorded again for another table.</summary>
    public long TableSwitches { get; private set; }

    /// <summary>Conversions submitted.</summary>
    public long Conversions { get; private set; }

    /// <summary>Conversions submitted with something drawn over them (see <see cref="IFrameOverlay"/>).</summary>
    public long Overlays { get; private set; }

    /// <summary>The images conversions are written into, in order: what an overlay draws over. A copy.</summary>
    public VkImage[] Targets => [.. _targets];

    /// <summary>
    /// Times <see cref="Convert"/> had to wait for an image's earlier conversion to finish. Expected to stay 0: an
    /// image comes round again only after its present, and its present waits for its conversion.
    /// </summary>
    public long FenceWaits { get; private set; }

    internal static SwapchainBinding Create(HdrPipeline pipeline, in SwapchainBindingInfo info, ReadOnlySpan<VkImage> sources, ReadOnlySpan<VkImage> targets, ReadOnlySpan<uint> queueFamilies, in HdrSettings settings)
    {
        var binding = new SwapchainBinding(pipeline, info, sources, targets, queueFamilies);
        try
        {
            binding.CreateResources(settings);
            return binding;
        }
        catch
        {
            binding.Dispose();
            throw;
        }
    }

    /// <summary>
    /// From the next <see cref="Convert"/> on, conversions are looked up in <paramref name="table"/> (TrueHDR as a
    /// table), or the SDR picture is placed inside HDR when it is null. For the thread that calls <see cref="Convert"/>, between
    /// frames; it allocates nothing and waits for nothing.
    /// <para>
    /// The binding keeps two sets of command buffers. The set not in use is recorded again for the new table and
    /// then becomes the one in use, so frames already submitted run as they were recorded. That cannot be done while
    /// the GPU still executes a buffer of that set, which is only so for a moment after the switch before: then this
    /// returns false and changes nothing, and the caller asks again at its next frame.
    /// </para>
    /// <para>
    /// The table's upload must have executed, or be ahead of the next conversion on the same queue. The binding
    /// counts itself among the table's <see cref="LookupTable.Users"/> for as long as a command buffer of either set
    /// names it; whoever owns the table destroys it only when that count is back to zero.
    /// </para>
    /// </summary>
    /// <returns>True when conversions now use <paramref name="table"/>.</returns>
    public bool TrySetTable(LookupTable? table)
    {
        if (_disposed || _detached || _converter is null)
        {
            return false;
        }

        if (ReferenceEquals(table, _tables[_generation]))
        {
            return true;
        }

        var next = 1 - _generation;
        if (!IsIdle(next))
        {
            return false;
        }

        for (var slot = 0; slot < _families.Length; slot++)
        {
            for (var image = 0; image < _sources.Length; image++)
            {
                // Beginning a buffer again resets it: the pools are made for that.
                if (TryRecord(_commands[slot][(next * _sources.Length) + image], image, table) != VkResult.Success)
                {
                    // Some of that set are now half recorded. It is not the set in use and is recorded whole before it ever is.
                    return false;
                }
            }
        }

        _tables[next]?.RemoveUser();
        table?.AddUser();
        _tables[next] = table;
        _generation = next;
        TableSwitches++;
        return true;
    }

    /// <summary>
    /// Lets go of the table the binding converted with before the last <see cref="TrySetTable"/>, once no command
    /// buffer recorded with it is executing. Cheap; for the thread that calls <see cref="Convert"/>.
    /// </summary>
    /// <returns>True when the binding names no table but the one in use.</returns>
    public bool DropRetiredTable()
    {
        var retired = 1 - _generation;
        if (_tables[retired] is not { } table)
        {
            return true;
        }

        if (_disposed || !IsIdle(retired))
        {
            return false;
        }

        // The set stays recorded with a table that may now be destroyed; TrySetTable records it again before it is used.
        _tables[retired] = null;
        table.RemoveUser();
        return true;
    }

    /// <summary>Takes a new settings snapshot. Cheap, allocates nothing; for the thread that calls <see cref="Convert"/>, between frames.</summary>
    public void Apply(in HdrSettings settings) => _converter?.Apply(settings);

    /// <summary>
    /// Submits the conversion of source <paramref name="imageIndex"/> into its target on <paramref name="queue"/>, to
    /// run once every semaphore in <paramref name="waits"/> has been signalled. <paramref name="done"/> is signalled
    /// when the target holds the picture and is in its final layout; the caller hands it to whatever comes next (the
    /// present) and to nothing else, and it must be waited on once before this image is converted again.
    /// <para>
    /// The caller owns <paramref name="queue"/> for the length of the call, as Vulkan asks of anyone submitting to it.
    /// </para>
    /// <para>
    /// The exception to "never waits": if the same image's previous conversion has not finished executing, which the
    /// present of that image waiting on <paramref name="done"/> makes all but impossible, the call waits for it, up
    /// to <see cref="FenceWaitNs"/>, because a fence that is still in use cannot be given to another submission.
    /// <see cref="FenceWaits"/> counts those.
    /// </para>
    /// </summary>
    /// <param name="queue">The queue to submit on.</param>
    /// <param name="queueFamily">Its family: one of those the binding was made for.</param>
    /// <param name="imageIndex">Which image.</param>
    /// <param name="waitCount">How many semaphores <paramref name="waits"/> points at.</param>
    /// <param name="waits">Semaphores that say the source is ready (the game's, at present). Each is consumed.</param>
    /// <param name="capture">
    /// Also copy this frame's source and target where <see cref="ReadCapture"/> finds them. The first frame asked for
    /// makes the buffers they are copied into; when the images cannot be copied from, or the buffers cannot be had,
    /// the frame is converted all the same and <see cref="ReadCapture"/> says there is nothing.
    /// </param>
    /// <param name="done">The semaphore that will be signalled.</param>
    /// <returns>
    /// <c>VK_SUCCESS</c>; <c>VK_TIMEOUT</c> when the image's earlier conversion was still running after
    /// <see cref="FenceWaitNs"/>; or the error of the Vulkan call that failed. In every case but success nothing was
    /// submitted and no semaphore consumed.
    /// </returns>
    public VkResult Convert(VkQueue queue, uint queueFamily, uint imageIndex, uint waitCount, VkSemaphore* waits, bool capture, out VkSemaphore done) =>
        Convert(queue, queueFamily, imageIndex, waitCount, waits, capture, null, out done);

    /// <summary>
    /// <see cref="Convert(VkQueue, uint, uint, uint, VkSemaphore*, bool, out VkSemaphore)"/>, with something drawn
    /// over the converted picture in the same submission: <paramref name="overlay"/> is asked to record it once the
    /// image's earlier frame is known to have finished, and what it records runs after the conversion and before the
    /// copy of a captured frame, so that a captured frame shows it. An overlay that records nothing, or cannot be
    /// given a command buffer to record into, costs the frame nothing: it is converted without.
    /// </summary>
    public VkResult Convert(VkQueue queue, uint queueFamily, uint imageIndex, uint waitCount, VkSemaphore* waits, bool capture, IFrameOverlay? overlay, out VkSemaphore done)
    {
        done = default;
        var slot = SlotOf(queueFamily);
        if (_disposed || _detached || slot < 0 || imageIndex >= (uint)_sources.Length)
        {
            return VkResult.ErrorUnknown;
        }

        // The buffers a frame is copied into are made when the first copy is asked for, not for every swapchain of
        // every game: two of them are 66 MiB at 3840 by 2160. A frame that cannot be copied is still converted.
        capture = capture && _info.CanCapture && CaptureIsFree() && (_captureSource.Handle != 0 || TryCreateCaptureBuffers());

        if (waitCount > (uint)_stages.Length)
        {
            // More semaphores than any game has been seen to pass: allocates, once.
            _stages = NewStages((int)waitCount);
        }

        var device = _device.Handle;
        var fence = _fences[imageIndex];
        if (_pending[imageIndex])
        {
            var status = _vk.GetFenceStatus(device, fence);
            if (status == VkResult.NotReady)
            {
                FenceWaits++;
                status = _vk.WaitForFences(device, 1, &fence, true, FenceWaitNs);
                if (status == VkResult.Timeout)
                {
                    return VkResult.Timeout;
                }
            }

            if (status != VkResult.Success)
            {
                return status;
            }

            var reset = _vk.ResetFences(device, 1, &fence);
            if (reset != VkResult.Success)
            {
                return reset;
            }

            _pending[imageIndex] = false;
            Volatile.Write(ref _overlaid[imageIndex], 0);
        }

        var buffers = stackalloc VkCommandBuffer[3];
        buffers[0] = _commands[slot][(_generation * _sources.Length) + (int)imageIndex];
        var bufferCount = 1u;
        var overlaid = overlay is not null && RecordOverlay(slot, (int)imageIndex, overlay);
        if (overlaid)
        {
            buffers[bufferCount++] = _overlayCommands[slot][imageIndex];
        }

        if (capture)
        {
            var recorded = RecordCapture(slot, (int)imageIndex);
            if (recorded != VkResult.Success)
            {
                return recorded;
            }

            buffers[bufferCount++] = _captureCommands[slot];
        }

        var signal = _done[imageIndex];
        fixed (VkPipelineStageFlags* stages = _stages)
        {
            var submit = new VkSubmitInfo
            {
                waitSemaphoreCount = waitCount,
                pWaitSemaphores = waits,
                pWaitDstStageMask = stages,
                commandBufferCount = bufferCount,
                pCommandBuffers = buffers,
                signalSemaphoreCount = 1,
                pSignalSemaphores = &signal,
            };
            var submitted = _vk.QueueSubmit(queue, 1, &submit, fence);
            if (submitted != VkResult.Success)
            {
                return submitted;
            }
        }

        _pending[imageIndex] = true;
        _submittedWith[imageIndex] = (byte)_generation;
        if (capture)
        {
            _captured = (int)imageIndex;
            _captureInFlight = (int)imageIndex;
        }

        Conversions++;
        if (overlaid)
        {
            Volatile.Write(ref _overlaid[imageIndex], 1);
            Overlays++;
        }

        done = signal;
        return VkResult.Success;
    }

    /// <summary>
    /// The frame last submitted with <c>capture</c>: waits for the GPU to finish it (up to <paramref name="timeoutNs"/>)
    /// and copies the source's pixels as stored (four bytes each, in the source format's order) and the target's
    /// (packed 10-bit words). False when there is no such frame, the wait ran out, or a span is too small.
    /// A debugging and testing aid: it blocks.
    /// </summary>
    public bool ReadCapture(Span<uint> source, Span<uint> target, ulong timeoutNs)
    {
        var pixels = _info.Width * _info.Height;
        if (source.Length < pixels || target.Length < pixels || !TryTakeCapture(timeoutNs, out var capturedSource, out var capturedTarget))
        {
            return false;
        }

        capturedSource.CopyTo(source);
        capturedTarget.CopyTo(target);
        return true;
    }

    /// <summary>
    /// As <see cref="ReadCapture"/>, but hands out the read-back buffers themselves and copies nothing: for a caller
    /// that writes them straight to a file. They are good until the next conversion that captures, or the binding's
    /// disposal, whichever comes first; the caller must be done with them by then.
    /// </summary>
    public bool TryTakeCapture(ulong timeoutNs, out ReadOnlySpan<uint> source, out ReadOnlySpan<uint> target)
    {
        source = default;
        target = default;
        if (_disposed || _captured < 0)
        {
            return false;
        }

        var fence = _fences[_captured];
        if (_vk.WaitForFences(_device.Handle, 1, &fence, true, timeoutNs) != VkResult.Success)
        {
            return false;
        }

        var pixels = _info.Width * _info.Height;
        source = new ReadOnlySpan<uint>(_captureSourceMapped, pixels);
        target = new ReadOnlySpan<uint>(_captureTargetMapped, pixels);
        _captured = -1;
        _captureInFlight = -1;
        return true;
    }

    /// <summary>
    /// True when the GPU is not still copying a frame out: the one command buffer and the two buffers a capture
    /// uses are free for the next. A frame that was captured and never taken (its present failed) can leave them
    /// in use for a moment; a capture asked for in that moment is not made, and the frame is converted without it.
    /// Does not wait.
    /// </summary>
    public bool CaptureIsFree()
    {
        if (_captureInFlight < 0)
        {
            return true;
        }

        // Not pending: a later conversion of that image has already waited the submission out.
        if (_disposed || (_pending[_captureInFlight] && _vk.GetFenceStatus(_device.Handle, _fences[_captureInFlight]) != VkResult.Success))
        {
            return false;
        }

        _captureInFlight = -1;
        return true;
    }

    /// <summary>Forgets the frame captured last, which nobody is going to take: its present never happened.</summary>
    public void DiscardCapture() => _captured = -1;

    /// <summary>
    /// Gives back the read-back buffers (two frames of host memory, mapped: some 125 MB of the process at 3840 by
    /// 2160) once nothing is waiting in them. The next conversion that captures makes them again. For a caller that
    /// captures once in a long while; one that captures often keeps them. Does nothing while a captured frame has
    /// not been taken: the GPU may still be writing it.
    /// </summary>
    public void ReleaseCapture()
    {
        if (_disposed || _captured >= 0 || _captureSource.Handle == 0 || !CaptureIsFree())
        {
            return;
        }

        DestroyCaptureBuffer(_captureSource, _captureSourceMemory);
        DestroyCaptureBuffer(_captureTarget, _captureTargetMemory);
        _captureSource = _captureTarget = default;
        _captureSourceMemory = _captureTargetMemory = default;
        _captureSourceMapped = _captureTargetMapped = null;
    }

    /// <summary>True when the GPU has finished every conversion submitted (and always once disposed). Does not wait.</summary>
    public bool IsIdle()
    {
        for (var i = 0; !_disposed && i < _pending.Length; i++)
        {
            if (_pending[i] && _vk.GetFenceStatus(_device.Handle, _fences[i]) != VkResult.Success)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Waits until the GPU has finished every conversion submitted, or <paramref name="timeoutNs"/> has passed. False
    /// when it has not: the binding must then not be disposed. For the moments an image set goes away, never for a
    /// frame.
    /// </summary>
    public bool WaitIdle(ulong timeoutNs)
    {
        var count = 0u;
        for (var i = 0; !_disposed && i < _pending.Length; i++)
        {
            if (_pending[i])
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
    /// True when everything an overlay has recorded here has finished executing: what the overlay drew with may then
    /// be destroyed, provided no overlay is given to <see cref="Convert"/> from now on (or only one that draws with
    /// other things). Unlike everything else here this may be called by any thread at any time, also while another
    /// converts: it waits for nothing, and when it cannot tell it says false.
    /// </summary>
    public bool OverlaysFinished()
    {
        for (var i = 0; !_disposed && i < _overlaid.Length; i++)
        {
            // A fence that has been reset for a later submission reads as not signalled: false, and asked again.
            if (Volatile.Read(ref _overlaid[i]) != 0 && _vk.GetFenceStatus(_device.Handle, _fences[i]) != VkResult.Success)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Hands the caller the semaphores <see cref="Convert"/> signals, to destroy when it knows that whatever waited on
    /// them last has finished; <see cref="Dispose"/> then leaves them alone. For a caller that cannot wait for its own
    /// last consumer: the layer, whose consumer is a present it cannot ask about. After this the binding converts
    /// nothing more.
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
    /// Destroys everything the binding made. The caller has made sure the GPU is finished with it
    /// (<see cref="WaitIdle"/>) and that whatever it gave a <c>done</c> semaphore to has finished waiting on it; the
    /// sources and targets are the caller's and are not touched.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        var device = _device.Handle;
        _converter?.Dispose();
        _converter = null;
        for (var i = 0; i < _tables.Length; i++)
        {
            _tables[i]?.RemoveUser();
            _tables[i] = null;
        }

        // A pool's command buffers go with it.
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

        DestroyCaptureBuffer(_captureSource, _captureSourceMemory);
        DestroyCaptureBuffer(_captureTarget, _captureTargetMemory);
        _captureSource = _captureTarget = default;
        _captureSourceMemory = _captureTargetMemory = default;
    }

    private static VkPipelineStageFlags[] NewStages(int count)
    {
        // Every wait holds the whole command buffer back: the conversion reads the source from its first command on.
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

    private void CreateResources(in HdrSettings settings)
    {
        var device = _device.Handle;
        _converter = ShaderHdrConverter.Create(
            _device,
            new ShaderConverterTarget
            {
                Width = _info.Width,
                Height = _info.Height,
                SourceViewFormat = _info.SourceFormat.UnormSibling().ToVulkan(),
                Sources = _sources,
                Destinations = _targets,
                DestinationFormat = _info.TargetFormat,
                DestinationFinalLayout = _info.TargetLayout,
            },
            settings);

        var semaphoreInfo = new VkSemaphoreCreateInfo();
        var fenceInfo = new VkFenceCreateInfo();
        for (var i = 0; i < _sources.Length; i++)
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
            // The capture buffer is recorded again for each capture; the others once, here.
            var poolInfo = new VkCommandPoolCreateInfo { flags = VkCommandPoolCreateFlags.ResetCommandBuffer, queueFamilyIndex = _families[slot] };
            VkCommandPool pool;
            Check(_vk.CreateCommandPool(device, &poolInfo, null, &pool), "vkCreateCommandPool");
            _pools[slot] = pool;

            // Two sets of conversion buffers (see TrySetTable), one of overlay buffers, and the capture's.
            var count = (3 * _sources.Length) + (_info.CanCapture ? 1 : 0);
            var buffers = new VkCommandBuffer[count];
            fixed (VkCommandBuffer* p = buffers)
            {
                var allocate = new VkCommandBufferAllocateInfo { commandPool = pool, level = VkCommandBufferLevel.Primary, commandBufferCount = (uint)count };
                Check(_vk.AllocateCommandBuffers(device, &allocate, p), "vkAllocateCommandBuffers");
            }

            if (_setLoaderData != null)
            {
                foreach (var buffer in buffers)
                {
                    Check(_setLoaderData(device, (void*)buffer.Handle), "pfnSetDeviceLoaderData");
                }
            }

            _commands[slot] = buffers[..(2 * _sources.Length)];
            _overlayCommands[slot] = buffers[(2 * _sources.Length)..(3 * _sources.Length)];
            if (_info.CanCapture)
            {
                _captureCommands[slot] = buffers[^1];
            }

            // The first set places SDR inside HDR. The second is recorded when a table first arrives.
            for (var image = 0; image < _sources.Length; image++)
            {
                Check(TryRecord(_commands[slot][image], image, null), "recording the conversion");
            }
        }
    }

    /// <summary>True when the GPU is executing no command buffer of that set.</summary>
    private bool IsIdle(int generation)
    {
        for (var image = 0; image < _sources.Length; image++)
        {
            if (_pending[image] && _submittedWith[image] == generation && _vk.GetFenceStatus(_device.Handle, _fences[image]) != VkResult.Success)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The conversion of one image, recorded once and submitted every time that image is presented.</summary>
    private VkResult TryRecord(VkCommandBuffer commands, int image, LookupTable? table)
    {
        var begin = new VkCommandBufferBeginInfo();
        var result = _vk.BeginCommandBuffer(commands, &begin);
        if (result != VkResult.Success)
        {
            return result;
        }

        var readable = _info.SourceLayout == VkImageLayout.ShaderReadOnlyOptimal;
        if (!readable)
        {
            // After every command before it on the queue: a caller that passes no semaphore relies on the order of
            // submission alone, and only a source stage that covers those commands makes that an order.
            Transition(commands, _sources[image], _info.SourceLayout, VkImageLayout.ShaderReadOnlyOptimal,
                VkAccessFlags.None, VkAccessFlags.ShaderRead, VkPipelineStageFlags.AllCommands, VkPipelineStageFlags.FragmentShader);
        }

        _converter!.Record(commands, image, table);
        if (!readable)
        {
            Transition(commands, _sources[image], VkImageLayout.ShaderReadOnlyOptimal, _info.SourceLayout,
                VkAccessFlags.ShaderRead, VkAccessFlags.None, VkPipelineStageFlags.FragmentShader, VkPipelineStageFlags.BottomOfPipe);
        }

        return _vk.EndCommandBuffer(commands);
    }

    /// <summary>
    /// Has the overlay record over an image, into the buffer kept for that image: the image's last frame has
    /// finished, so the buffer is free to be recorded again.
    /// </summary>
    /// <returns>True when there is something to submit.</returns>
    private bool RecordOverlay(int slot, int image, IFrameOverlay overlay)
    {
        var commands = _overlayCommands[slot][image];
        var begin = new VkCommandBufferBeginInfo { flags = VkCommandBufferUsageFlags.OneTimeSubmit };
        if (_vk.ResetCommandBuffer(commands, 0) != VkResult.Success || _vk.BeginCommandBuffer(commands, &begin) != VkResult.Success)
        {
            return false;
        }

        // Ended whether or not anything was recorded: a buffer left recording could not be reset the next time.
        var recorded = overlay.Record(commands, image);
        return _vk.EndCommandBuffer(commands) == VkResult.Success && recorded;
    }

    /// <summary>Copies an image's source and target into the capture buffers, after its conversion in the same submission.</summary>
    private VkResult RecordCapture(int slot, int image)
    {
        var commands = _captureCommands[slot];
        var result = _vk.ResetCommandBuffer(commands, 0);
        if (result != VkResult.Success)
        {
            return result;
        }

        var begin = new VkCommandBufferBeginInfo { flags = VkCommandBufferUsageFlags.OneTimeSubmit };
        result = _vk.BeginCommandBuffer(commands, &begin);
        if (result != VkResult.Success)
        {
            return result;
        }

        CopyOut(commands, _sources[image], _info.SourceLayout, VkAccessFlags.None, VkPipelineStageFlags.FragmentShader, _captureSource);
        CopyOut(commands, _targets[image], _info.TargetLayout, VkAccessFlags.ColorAttachmentWrite, VkPipelineStageFlags.ColorAttachmentOutput, _captureTarget);
        return _vk.EndCommandBuffer(commands);
    }

    private void CopyOut(VkCommandBuffer commands, VkImage image, VkImageLayout layout, VkAccessFlags written, VkPipelineStageFlags writtenAt, VkBuffer buffer)
    {
        if (layout != VkImageLayout.TransferSrcOptimal)
        {
            Transition(commands, image, layout, VkImageLayout.TransferSrcOptimal, written, VkAccessFlags.TransferRead, writtenAt, VkPipelineStageFlags.Transfer);
        }

        var region = new VkBufferImageCopy
        {
            imageSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
            imageExtent = new VkExtent3D(_info.Width, _info.Height, 1),
        };
        _vk.CmdCopyImageToBuffer(commands, image, VkImageLayout.TransferSrcOptimal, buffer, 1, &region);
        if (layout != VkImageLayout.TransferSrcOptimal)
        {
            Transition(commands, image, VkImageLayout.TransferSrcOptimal, layout, VkAccessFlags.TransferRead, VkAccessFlags.None, VkPipelineStageFlags.Transfer, VkPipelineStageFlags.BottomOfPipe);
        }
    }

    private void Transition(VkCommandBuffer commands, VkImage image, VkImageLayout from, VkImageLayout to, VkAccessFlags fromAccess, VkAccessFlags toAccess, VkPipelineStageFlags fromStage, VkPipelineStageFlags toStage)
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
        _vk.CmdPipelineBarrier(commands, fromStage, toStage, 0, 0, null, 0, null, 1, &barrier);
    }

    /// <summary>Makes the two buffers a captured frame is copied into. False, with nothing left behind, when the device will not give them.</summary>
    private bool TryCreateCaptureBuffers()
    {
        try
        {
            CreateCaptureBuffer(out _captureSource, out _captureSourceMemory, out _captureSourceMapped);
            CreateCaptureBuffer(out _captureTarget, out _captureTargetMemory, out _captureTargetMapped);
            return true;
        }
        catch (VulkanException)
        {
            DestroyCaptureBuffer(_captureSource, _captureSourceMemory);
            DestroyCaptureBuffer(_captureTarget, _captureTargetMemory);
            _captureSource = _captureTarget = default;
            _captureSourceMemory = _captureTargetMemory = default;
            _captureSourceMapped = _captureTargetMapped = null;
            return false;
        }
    }

    private void CreateCaptureBuffer(out VkBuffer buffer, out VkDeviceMemory memory, out void* mapped)
    {
        buffer = default;
        memory = default;
        mapped = null;
        var device = _device.Handle;
        var bytes = (ulong)_info.Width * (ulong)_info.Height * 4;
        var bufferInfo = new VkBufferCreateInfo { size = bytes, usage = VkBufferUsageFlags.TransferDst, sharingMode = VkSharingMode.Exclusive };
        VkBuffer created;
        Check(_vk.CreateBuffer(device, &bufferInfo, null, &created), "vkCreateBuffer");
        buffer = created;

        VkMemoryRequirements requirements;
        _vk.GetBufferMemoryRequirements(device, created, &requirements);
        var allocate = new VkMemoryAllocateInfo
        {
            allocationSize = requirements.size,
            // Cached when there is such a type: the frame is read back from here, and reading write-combined
            // memory is many times slower (see LookupTable's staging buffer).
            memoryTypeIndex = _device.FindMemoryType(requirements.memoryTypeBits, VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent, VkMemoryPropertyFlags.HostCached),
        };
        VkDeviceMemory allocated;
        Check(_vk.AllocateMemory(device, &allocate, null, &allocated), "vkAllocateMemory");
        memory = allocated;
        Check(_vk.BindBufferMemory(device, created, allocated, 0), "vkBindBufferMemory");
        void* address;
        Check(_vk.MapMemory(device, allocated, 0, bytes, 0, &address), "vkMapMemory");
        mapped = address;
    }

    private void DestroyCaptureBuffer(VkBuffer buffer, VkDeviceMemory memory)
    {
        if (buffer.Handle != 0)
        {
            _vk.DestroyBuffer(_device.Handle, buffer, null);
        }

        if (memory.Handle != 0)
        {
            // Freeing memory unmaps it.
            _vk.FreeMemory(_device.Handle, memory, null);
        }
    }
}
