using System.Runtime.InteropServices;
using NvHdrVk.Core.Color;
using NvHdrVk.Core.Conversion;
using NvHdrVk.Core.Diagnostics;
using NvHdrVk.Core.Settings;
using NvHdrVk.Core.Threading;
using NvHdrVk.Core.Time;
using NvHdrVk.Overlay;
using NvHdrVk.Pipeline;
using NvHdrVk.Vulkan;
using NvVkCommon.Input;
using NvVkCommon.Vulkan;
using NvVkCommon.Vulkan.Dispatch;
using NvVkCommon.Vulkan.Interop;
using Vortice.Vulkan;

namespace NvHdrVk.Layer;

/// <summary>
/// The swapchain as the game sees it and as it is. For a swapchain the layer converts, the real one below is HDR10
/// (<c>A2B10G10R10_UNORM_PACK32</c>, <c>HDR10_ST2084</c>) and the game is handed the layer's own images in the format
/// it asked for; at each present the image the game drew is converted into the real one and that is presented.
/// <para>
/// The game keeps the real swapchain's handle, so everything that takes a swapchain and is not taken here (acquiring
/// an image above all) goes straight down. A swapchain the layer does not convert is created exactly as asked and is
/// never looked at again.
/// </para>
/// </summary>
internal static unsafe class SwapchainHooks
{
    /// <summary><c>VK_SWAPCHAIN_CREATE_MUTABLE_FORMAT_BIT_KHR</c>: the layer's images are mutable anyway, and the real ones need not be.</summary>
    private const uint MutableFormatFlag = 0x4;

    /// <summary>
    /// <c>VK_SWAPCHAIN_CREATE_DEFERRED_MEMORY_ALLOCATION_BIT_EXT</c>: an image whose memory is not there yet cannot have
    /// the view the converter makes of it, so the real swapchain is created without it. It only ever saved memory.
    /// </summary>
    private const uint DeferredAllocationFlag = 0x8;

    /// <summary><c>VK_COMPOSITE_ALPHA_PRE_MULTIPLIED_BIT_KHR | VK_COMPOSITE_ALPHA_POST_MULTIPLIED_BIT_KHR</c>.</summary>
    private const uint BlendedAlpha = 0x2 | 0x4;

    /// <summary>How long a swapchain's destruction waits for the layer's last conversions on it before giving up on freeing them.</summary>
    private const ulong DestroyWaitNs = 2_000_000_000;

    /// <summary>
    /// How long a destroyed swapchain's "converted" semaphores are kept before they are destroyed: the last present
    /// waits on one, and its wait is over within a frame of the conversion finishing.
    /// </summary>
    private const long SemaphoreGraceNs = 1_000_000_000;

    /// <summary>Semaphores for this many swapchains in one present are kept on the stack; a present naming more allocates.</summary>
    private const int StackSemaphores = 16;

    /// <summary>
    /// Swapchain flags that go down with the HDR10 swapchain as they are: present id 2 (0x40), present wait 2 (0x80)
    /// and present timing (0x200) are about presenting, which the game does to the real swapchain.
    /// </summary>
    private const uint PassedFlags = 0x40 | 0x80 | 0x200;

    /// <summary>How long a frame dump waits for its frame.</summary>
    private const ulong DumpWaitNs = 5_000_000_000;

    /// <summary>The first swapchains of a device are each logged; after that only one that differs from the one before.</summary>
    private const int AlwaysLogged = 4;

    [UnmanagedCallersOnly]
    public static VkResult CreateSwapchain(VkDevice device, VkSwapchainCreateInfoKHR* createInfo, VkAllocationCallbacks* allocator, VkSwapchainKHR* swapchain)
    {
        var state = LayerState.Devices.Find(DispatchKey.Of(device.Handle));
        if (state is null || state.Dispatch.CreateSwapchainKHR == null)
        {
            return VkResult.ErrorInitializationFailed;
        }

        if (createInfo == null || swapchain == null)
        {
            return state.Dispatch.CreateSwapchainKHR(device, createInfo, allocator, swapchain);
        }

        var refusal = ConversionRefusal.SetupFailed;
        string? detail = null;
        VkSwapchainKHR retire = default;
        var attempted = false;
        var number = state.NextSwapchainNumber();
        try
        {
            Sweep(state, all: false);
            var plan = default(ConversionPlan);
            refusal = Decide(state, createInfo, ref plan, out detail);
            if (refusal == ConversionRefusal.None)
            {
                if (CreateConverted(state, createInfo, allocator, plan, number, swapchain, out attempted, out retire, out detail))
                {
                    return VkResult.Success;
                }

                refusal = ConversionRefusal.SetupFailed;
            }
        }
#pragma warning disable CA1031 // Nothing is thrown into native code: whatever went wrong, the swapchain is created as asked.
        catch (Exception e)
#pragma warning restore CA1031
        {
            refusal = ConversionRefusal.SetupFailed;
            detail = e.Message;
        }

        // As the game asked. An HDR swapchain that was made and could not be used took the surface: it is named as the
        // one this replaces, which is the only way to take the surface back from it, and then destroyed.
        VkResult result;
        if (retire.Handle != 0)
        {
            var asked = *createInfo;
            asked.oldSwapchain = retire;
            result = state.Dispatch.CreateSwapchainKHR(device, &asked, allocator, swapchain);
            if (state.Dispatch.DestroySwapchainKHR != null)
            {
                state.Dispatch.DestroySwapchainKHR(device, retire, allocator);
            }
        }
        else if (attempted && createInfo->oldSwapchain.Handle != 0)
        {
            // The attempt at an HDR10 swapchain named the game's old swapchain, and that retires it whether or not
            // the creation succeeds: it cannot be named a second time, and need not be, having let go of the surface.
            var asked = *createInfo;
            asked.oldSwapchain = default;
            result = state.Dispatch.CreateSwapchainKHR(device, &asked, allocator, swapchain);
        }
        else
        {
            result = state.Dispatch.CreateSwapchainKHR(device, createInfo, allocator, swapchain);
        }

        LogDecision(state, createInfo, number, refusal, detail);
        if (result == VkResult.Success && swapchain->Handle != 0 && refusal != ConversionRefusal.PassThrough)
        {
            NotePlain(state, createInfo, *swapchain, number, refusal, detail);
        }

        return result;
    }

    /// <summary>
    /// A swapchain that is left as the game asked is remembered, with the reason, and the game gets its socket and
    /// has its keyboard listened to as a converted one does: the menu opens on it and says why nothing is converted,
    /// and so does <c>nvhdr ctl status</c>. Not one of a layer told to pass everything through, which does nothing
    /// at all.
    /// </summary>
    private static void NotePlain(DeviceState state, VkSwapchainCreateInfoKHR* info, VkSwapchainKHR swapchain, int number, ConversionRefusal refusal, string? detail)
    {
        try
        {
            // A handle seen before is one the game destroyed where the layer did not see it.
            var surface = state.Instance?.Surfaces.Find((nint)info->surface.Handle);
            if (state.Plain.Add((nint)swapchain.Handle, new PlainSwapchain(swapchain, number, info, refusal, detail) { Surface = surface }) is { } stale)
            {
                ReleasePlain(state, stale);
            }

            LayerControl.OnSwapchain(surface);
        }
#pragma warning disable CA1031 // The game has its swapchain whether or not the layer can say anything about it.
        catch (Exception)
#pragma warning restore CA1031
        {
        }
    }

    /// <summary>
    /// A present that names no converted swapchain while the menu is open: the menu's frame is drawn over the image
    /// of one of them, in a submission that waits on what the present was to wait on, and the present waits on that
    /// submission. When there is nothing to draw, or it cannot be drawn, the present goes down as the game made it.
    /// </summary>
    /// <param name="state">The device.</param>
    /// <param name="queue">The queue the game presents on.</param>
    /// <param name="info">The game's present info.</param>
    /// <param name="belowNs">Set to the time spent in the chain's own <c>vkQueuePresentKHR</c>.</param>
    /// <param name="asideAllocated">Set to the bytes the menu allocated: none, unless something was changed in it.</param>
    /// <param name="withMenu">Set to whether the menu's frame was made for this present.</param>
    public static VkResult PresentPlain(DeviceState state, VkQueue queue, VkPresentInfoKHR* info, long* belowNs, long* asideAllocated, bool* withMenu)
    {
        *asideAllocated = 0;
        *withMenu = false;
        VkSemaphore done = default;
        var drawn = false;
        try
        {
            drawn = info->pImageIndices != null && DrawOnPlain(state, queue, info, asideAllocated, &done, withMenu);
        }
#pragma warning disable CA1031 // A menu that cannot be drawn is a present without it.
        catch (Exception)
#pragma warning restore CA1031
        {
        }

        var before = MonotonicClock.NowNs;
        VkResult presented;
        if (!drawn)
        {
            // As the game made it, to the pointer.
            presented = state.Dispatch.QueuePresentKHR(queue, info);
            *belowNs = MonotonicClock.NowNs - before;
            return presented;
        }

        // The submission has waited on the game's semaphores; the present waits on the submission.
        var below = *info;
        below.waitSemaphoreCount = 1;
        below.pWaitSemaphores = &done;
        presented = state.Dispatch.QueuePresentKHR(queue, &below);
        *belowNs = MonotonicClock.NowNs - before;
        if (presented is VkResult.ErrorOutOfHostMemory or VkResult.ErrorOutOfDeviceMemory)
        {
            // The present was not queued, so its wait will never happen.
            Drain(state, queue, &done, 1);
        }

        return presented;
    }

    /// <summary>True when the menu's frame was submitted: <paramref name="done"/> is then what the present waits on.</summary>
    private static bool DrawOnPlain(DeviceState state, VkQueue queue, VkPresentInfoKHR* info, long* asideAllocated, VkSemaphore* done, bool* withMenu)
    {
        if (LayerMenu.Instance.Begin(new MenuPresent(state, Converted: false), info, MonotonicClock.NowNs, out *asideAllocated) is not PlainSwapchain shown)
        {
            return false;
        }

        *withMenu = true;
        try
        {
            if (shown.Drawing is not { } drawing || state.Resources is not { } resources)
            {
                LayerMenu.Instance.Refuse(new MenuPresent(state, Converted: false), shown, "nothing was made to draw it with");
                return false;
            }

            if (!resources.TryFamilyOf(queue, out var family) || Array.IndexOf(resources.DrawFamilies, family) < 0)
            {
                // Said, and not tried again: the menu is open and this is why it is not to be seen.
                LayerMenu.Instance.Refuse(new MenuPresent(state, Converted: false), shown, "the queue the game presents on cannot draw");
                return false;
            }

            for (var i = 0u; i < info->swapchainCount; i++)
            {
                if (info->pSwapchains[i].Handle == shown.Swapchain.Handle)
                {
                    var drawn = drawing.TryDraw(queue, family, info->pImageIndices[i], info->waitSemaphoreCount, info->pWaitSemaphores, LayerMenu.Instance.Overlay, out *done);
                    if (!drawn && drawing.LastDrawFailed)
                    {
                        LayerMenu.Instance.Refuse(new MenuPresent(state, Converted: false), shown, "a frame of it could not be submitted");
                    }

                    return drawn;
                }
            }

            return false;
        }
        finally
        {
            LayerMenu.Instance.End();
        }
    }

    /// <summary>
    /// Frees what was made to draw the menu on a swapchain the layer left alone, as <see cref="Release"/> does for a
    /// converted one. Nothing, for all but the one the menu was shown on.
    /// </summary>
    public static void ReleasePlain(DeviceState state, PlainSwapchain swapchain)
    {
        var drawing = swapchain.Drawing;
        var idle = drawing?.WaitIdle(DestroyWaitNs) ?? true;
        LayerMenu.Instance.OnSwapchainReleased(swapchain, idle);
        if (drawing is null)
        {
            return;
        }

        if (!idle)
        {
            lock (state.SetupLock)
            {
                state.SwapchainsLeaked++;
            }

            LayerLog.Buffer.Write(LogLevel.Warning, $"device {state.Number} swapchain {swapchain.Number}: the GPU had not finished the menu's last frames after {DestroyWaitNs / 1_000_000_000} s; what drew them is not freed");
            LayerLog.Flush();
            return;
        }

        var semaphores = new VkSemaphore[drawing.ImageCount];
        var detached = drawing.DetachSemaphores(semaphores);
        var now = MonotonicClock.NowNs;
        lock (state.SetupLock)
        {
            state.FenceWaits += drawing.FenceWaits;
            for (var i = 0; i < detached; i++)
            {
                state.RetiredSemaphores.Enqueue((semaphores[i], now));
            }
        }

        drawing.Dispose();
    }

    [UnmanagedCallersOnly]
    public static void DestroySwapchain(VkDevice device, VkSwapchainKHR swapchain, VkAllocationCallbacks* allocator)
    {
        var state = LayerState.Devices.Find(DispatchKey.Of(device.Handle));
        if (state is null || state.Dispatch.DestroySwapchainKHR == null)
        {
            return;
        }

        try
        {
            if (swapchain.Handle != 0 && state.Swapchains.Count != 0 && state.Swapchains.Remove((nint)swapchain.Handle) is { } converted)
            {
                // The layer's views of the real images go before the images do.
                Release(state, converted);
            }
            else if (swapchain.Handle != 0 && state.Plain.Count != 0 && state.Plain.Remove((nint)swapchain.Handle) is { } plain)
            {
                ReleasePlain(state, plain);
            }
        }
#pragma warning disable CA1031
        catch (Exception)
#pragma warning restore CA1031
        {
        }

        state.Dispatch.DestroySwapchainKHR(device, swapchain, allocator);
        try
        {
            Sweep(state, all: false);
        }
#pragma warning disable CA1031
        catch (Exception)
#pragma warning restore CA1031
        {
        }
    }

    [UnmanagedCallersOnly]
    public static VkResult GetSwapchainImages(VkDevice device, VkSwapchainKHR swapchain, uint* count, VkImage* images)
    {
        var state = LayerState.Devices.Find(DispatchKey.Of(device.Handle));
        if (state is null || state.Dispatch.GetSwapchainImagesKHR == null)
        {
            return VkResult.ErrorInitializationFailed;
        }

        var converted = state.Swapchains.Count == 0 ? null : state.Swapchains.Find((nint)swapchain.Handle);
        if (converted is null || count == null)
        {
            return state.Dispatch.GetSwapchainImagesKHR(device, swapchain, count, images);
        }

        // Vulkan's two-call answer, with the layer's images in place of the real ones.
        var all = converted.Images;
        if (images == null)
        {
            *count = (uint)all.Length;
            return VkResult.Success;
        }

        var copied = Math.Min(*count, (uint)all.Length);
        all[..(int)copied].CopyTo(new Span<VkImage>(images, (int)copied));
        *count = copied;
        return copied < (uint)all.Length ? VkResult.Incomplete : VkResult.Success;
    }

    /// <summary>
    /// A game that sets HDR metadata on a swapchain it believes is SDR would replace what the layer set for the picture
    /// it actually presents: for a converted swapchain the game's metadata goes nowhere.
    /// </summary>
    [UnmanagedCallersOnly]
    public static void SetHdrMetadata(VkDevice device, uint count, VkSwapchainKHR* swapchains, VkHdrMetadataEXT* metadata)
    {
        var state = LayerState.Devices.Find(DispatchKey.Of(device.Handle));
        if (state is null || state.Dispatch.SetHdrMetadataEXT == null)
        {
            return;
        }

        if (state.Swapchains.Count == 0 || swapchains == null || metadata == null)
        {
            state.Dispatch.SetHdrMetadataEXT(device, count, swapchains, metadata);
            return;
        }

        for (var i = 0u; i < count; i++)
        {
            if (state.Swapchains.Find((nint)swapchains[i].Handle) is null)
            {
                state.Dispatch.SetHdrMetadataEXT(device, 1, &swapchains[i], &metadata[i]);
            }
        }
    }

    /// <summary>True when a present names a swapchain the layer converts. Allocates nothing.</summary>
    public static bool NamesConverted(DeviceState state, VkPresentInfoKHR* info)
    {
        if (info->pSwapchains == null)
        {
            return false;
        }

        for (var i = 0u; i < info->swapchainCount; i++)
        {
            if (state.Swapchains.Find((nint)info->pSwapchains[i].Handle) is not null)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// A present that names at least one converted swapchain. For each of those the conversion of the image the game
    /// drew is submitted on the presenting queue; the first waits on the semaphores the game gave the present. The
    /// present below then waits on the layer's semaphores instead, one for each conversion, with everything else of
    /// the game's present info, its <c>pNext</c> chain included, as it was.
    /// <para>
    /// Allocates nothing and waits for nothing (but see <see cref="SwapchainBinding.Convert"/> and the frame dump),
    /// except that two threads presenting at once take turns at the tables' lock: a few compares, and once for each
    /// table and swapchain the recording of its command buffers.
    /// </para>
    /// </summary>
    /// <param name="state">The device.</param>
    /// <param name="queue">The queue the game presents on.</param>
    /// <param name="info">The game's present info.</param>
    /// <param name="belowNs">Set to the time spent in the chain's own <c>vkQueuePresentKHR</c>.</param>
    /// <param name="asideAllocated">
    /// Set to the bytes allocated by what is not the conversion: the open menu, when something was changed in it, and
    /// a frame written to files. None in a present that had neither, as nearly all have.
    /// </param>
    /// <param name="withMenu">Set to whether the menu's frame was made for this present.</param>
    public static VkResult Present(DeviceState state, VkQueue queue, VkPresentInfoKHR* info, long* belowNs, long* asideAllocated, bool* withMenu)
    {
        *belowNs = 0;
        *asideAllocated = 0;
        *withMenu = false;
        var resources = state.Resources;
        if (resources is null || info->pImageIndices == null || !resources.TryFamilyOf(queue, out var family))
        {
            // A converted swapchain exists only once the resources do, and every queue of the device is in their
            // table: cannot happen. There is no picture to present in the real swapchain's format.
            return Fail(info, VkResult.ErrorUnknown);
        }

        // The semaphores the present below waits on in place of the game's, one for each converted swapchain. On this
        // thread's stack: two threads may present different swapchains on different queues at once.
        var count = info->swapchainCount;
        var onStack = stackalloc VkSemaphore[StackSemaphores];
        var onHeap = count > StackSemaphores ? (VkSemaphore*)NativeMemory.Alloc(count, (nuint)sizeof(VkSemaphore)) : null;
        try
        {
            return Present(state, queue, family, info, onHeap != null ? onHeap : onStack, belowNs, asideAllocated, withMenu);
        }
        finally
        {
            if (onHeap != null)
            {
                NativeMemory.Free(onHeap);
            }
        }
    }

    private static VkResult Present(DeviceState state, VkQueue queue, uint family, VkPresentInfoKHR* info, VkSemaphore* semaphores, long* belowNs, long* asideAllocated, bool* withMenu)
    {
        // The open menu first: its frame is drawn and what was changed in it is in the settings this present reads.
        // The swapchain it is shown on has the menu's triangles recorded after its conversion; until then nothing
        // else may touch the toolkit.
        var shown = LayerMenu.Instance.IsOpen ? LayerMenu.Instance.Begin(new MenuPresent(state, Converted: true), info, MonotonicClock.NowNs, out *asideAllocated) : null;
        *withMenu = shown is not null;
        var conversions = 0u;
        var dumps = false;
        var failed = VkResult.ErrorUnknown;
        try
        {
            failed = Convert(state, queue, family, info, semaphores, shown, ref conversions, ref dumps);
        }
        finally
        {
            if (shown is not null)
            {
                if (failed != VkResult.Success)
                {
                    // What the menu recorded may not have been submitted, and the toolkit thinks it was (its
                    // letters' texture, for one): what drew it here is given up, and it is not drawn here again.
                    LayerMenu.Instance.Refuse(new MenuPresent(state, Converted: true), shown, $"a frame with it could not be converted: {failed}");
                }

                LayerMenu.Instance.End();
            }
        }

        if (failed != VkResult.Success)
        {
            if (dumps)
            {
                ForgetDumps(state, info);
            }

            return Fail(info, failed);
        }

        return PresentBelow(state, queue, info, semaphores, conversions, dumps, belowNs, asideAllocated);
    }

    /// <summary>The conversions of a present, each submitted on the presenting queue; the menu's frame with the one of <paramref name="shown"/>.</summary>
    private static VkResult Convert(DeviceState state, VkQueue queue, uint family, VkPresentInfoKHR* info, VkSemaphore* semaphores, KeptSwapchain? shown, ref uint conversions, ref bool dumps)
    {
        var count = info->swapchainCount;
        var snapshot = LayerRuntime.Settings.Current;
        var tables = state.Resources!.Tables;
        VkResult failed = VkResult.Success;

        // The lock is for two threads presenting on two queues at once: the table in use is one for the device, and
        // each swapchain is told of it here. It is let go of before anything is submitted: a conversion may wait for
        // the image's last one, and the present below may block for a frame. A swapchain that has been given a
        // table counts among its users, so the table outlives the lock.
        tables.PresentLock.Enter();
        try
        {
            var table = tables.OnPresent(queue, family, snapshot);
            for (var i = 0u; i < count; i++)
            {
                if (state.Swapchains.Find((nint)info->pSwapchains[i].Handle) is { } converted)
                {
                    Prepare(state, converted, snapshot, table);
                }
            }
        }
        finally
        {
            tables.PresentLock.Exit();
        }

        for (var i = 0u; i < count; i++)
        {
            var converted = state.Swapchains.Find((nint)info->pSwapchains[i].Handle);
            if (converted is null)
            {
                continue;
            }

            failed = ConvertOne(state, queue, family, info, i, converted, semaphores, ReferenceEquals(converted, shown) ? LayerMenu.Instance.Overlay : null, ref conversions, ref dumps);
            if (failed != VkResult.Success)
            {
                break;
            }
        }

        return failed;
    }

    /// <summary>One converted swapchain of a present, under the tables' lock: the settings and the table its conversions are to have from now on.</summary>
    private static void Prepare(DeviceState state, SwapchainState converted, Snapshot<ResolvedSettings> snapshot, LookupTable? table)
    {
        if (converted.SettingsVersion != snapshot.Version)
        {
            var settings = snapshot.Value.Hdr;
            converted.Binding.Apply(settings);
            SetMetadata(state, converted, settings, converted.Binding.Table is not null);
            converted.SettingsVersion = snapshot.Version;
        }
        else if (converted.StatesPattern != (LayerMenu.Instance.PatternOn(converted) == CalibrationPattern.Peak))
        {
            // The peak pattern has come or gone: what the picture is said to go up to changes with it.
            SetMetadata(state, converted, snapshot.Value.Hdr, converted.Binding.Table is not null);
        }

        converted.Presents++;
        if (!ReferenceEquals(converted.Binding.Table, table) && converted.Binding.TrySetTable(table))
        {
            // The table in use is the device's current one, or none.
            converted.TablePeakNits = table is null ? 0 : state.Resources!.Tables.CurrentPeakNits;
            SetMetadata(state, converted, snapshot.Value.Hdr, table is not null);

            // Said the first times only, of the first swapchains only: a slider being dragged changes tables many
            // times a second, and a window being resized makes a swapchain for every size it passes through.
            if (converted.Number <= AlwaysLogged && converted.Binding.TableSwitches <= AlwaysLogged)
            {
                LayerLog.Buffer.Write(LogLevel.Info, $"device {state.Number} swapchain {converted.Number}: {(table is null ? "SDR inside HDR" : "converted by TrueHDR")} from present {converted.Presents}");
            }
        }

        if (converted.Binding.HoldsRetiredTable && converted.Binding.DropRetiredTable())
        {
            // Nothing of this swapchain's names the table before any more: the helper thread may destroy it.
            TableWorker.Wake();
        }
    }

    /// <summary>One converted swapchain of a present: its conversion, submitted on the presenting queue.</summary>
    /// <returns><c>VK_SUCCESS</c>, or what the present is to fail with: nothing was submitted for this swapchain, and what was submitted for the ones before it has been waited for.</returns>
    private static VkResult ConvertOne(DeviceState state, VkQueue queue, uint family, VkPresentInfoKHR* info, uint i, SwapchainState converted, VkSemaphore* semaphores, IFrameOverlay? overlay, ref uint conversions, ref bool dumps)
    {
        // A frame is written out when the variable set before the game started names this present, or when one was
        // asked for while it runs (nvhdr ctl dump-frame): the first swapchain that can be read back takes that one.
        var prefix = LayerRuntime.DumpPrefix is not null && WantsDump(converted) ? LayerRuntime.DumpPrefix : null;
        var asked = prefix is null && LayerRuntime.DumpRequested && converted.Binding.Info.CanCapture && converted.Binding.CaptureIsFree();
        if (asked)
        {
            prefix = LayerRuntime.TakeDumpRequest();
            asked = prefix is not null;
        }

        var capture = prefix is not null;

        // The game's semaphores are waited on once, by the first conversion; the rest follow it on the same queue.
        var first = conversions == 0;
        var result = converted.Binding.Convert(queue, family, info->pImageIndices[i], first ? info->waitSemaphoreCount : 0, first ? info->pWaitSemaphores : null, capture, overlay, out var done);
        if (result != VkResult.Success)
        {
            // Nothing was submitted for this one. What was submitted for the ones before it has signalled, or
            // will, semaphores nobody is going to wait on now: they are waited on here, or the next conversion of
            // those images would signal a semaphore that is still signalled. A conversion that could not start
            // because the image's last one never finished is told to the game as a swapchain to make again.
            Drain(state, queue, semaphores, conversions);
            if (asked)
            {
                // Not lost with the present: the next one that is converted writes it.
                LayerRuntime.RequestDump(prefix!);
            }

            if (!converted.FailureLogged)
            {
                converted.FailureLogged = true;
                LayerLog.Buffer.Write(LogLevel.Warning, $"device {state.Number} swapchain {converted.Number}: a present on a queue of family {family} could not be converted and failed, VkResult {(int)result} (said once for this swapchain)");
            }

            return result == VkResult.Timeout ? VkResult.ErrorOutOfDateKHR : result;
        }

        semaphores[conversions++] = done;
        if (capture)
        {
            converted.DumpPending = prefix;
            converted.DumpAsked = asked;
            dumps = true;
        }

        return VkResult.Success;
    }

    /// <summary>
    /// A present of several swapchains failed at one of them after another had captured its frame for a dump. That
    /// frame is not presented and is not written: a frame that was asked for is asked for again, to be the next
    /// one converted, unless something newer has been asked for since.
    /// </summary>
    private static void ForgetDumps(DeviceState state, VkPresentInfoKHR* info)
    {
        for (var i = 0u; i < info->swapchainCount; i++)
        {
            if (state.Swapchains.Find((nint)info->pSwapchains[i].Handle) is { DumpPending: { } prefix } captured)
            {
                captured.DumpPending = null;
                captured.Binding.DiscardCapture();
                if (captured.DumpAsked && !LayerRuntime.DumpRequested)
                {
                    LayerRuntime.RequestDump(prefix);
                }

                captured.DumpAsked = false;
            }
        }
    }

    /// <summary>The present itself, waiting on the conversions in place of what the game waited on.</summary>
    private static VkResult PresentBelow(DeviceState state, VkQueue queue, VkPresentInfoKHR* info, VkSemaphore* semaphores, uint conversions, bool dumps, long* belowNs, long* asideAllocated)
    {
        var count = info->swapchainCount;
        var below = *info;
        below.waitSemaphoreCount = conversions;
        below.pWaitSemaphores = semaphores;
        var before = MonotonicClock.NowNs;
        var presented = state.Dispatch.QueuePresentKHR(queue, &below);
        *belowNs = MonotonicClock.NowNs - before;
        if (presented is VkResult.ErrorOutOfHostMemory or VkResult.ErrorOutOfDeviceMemory)
        {
            // The present was not queued at all, so its waits will never happen (an out-of-date or lost surface is
            // different: there the waits still run).
            Drain(state, queue, semaphores, conversions);
        }

        if (dumps)
        {
            // The files' names and the writing of them allocate: that is the dump's, not the conversion's.
            var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0u; i < count; i++)
            {
                if (state.Swapchains.Find((nint)info->pSwapchains[i].Handle) is { DumpPending: { } prefix } captured)
                {
                    captured.DumpPending = null;
                    WriteDump(state, captured, prefix, captured.DumpAsked);
                }
            }

            *asideAllocated += GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
        }

        return presented;
    }

    /// <summary>
    /// Frees what the layer made for a swapchain, once the GPU has finished the conversions submitted on it. The wait is
    /// for the last frame or two at most, and it is at a swapchain's destruction, not at a present. If it runs out, the
    /// objects are left alone for good: leaking them is safe and destroying them in use is not.
    /// </summary>
    public static void Release(DeviceState state, SwapchainState swapchain)
    {
        lock (state.SetupLock)
        {
            state.FenceWaits += swapchain.Binding.FenceWaits;
        }

        var idle = swapchain.Binding.WaitIdle(DestroyWaitNs);

        // What draws the menu on these images goes before they do, or is left with them.
        LayerMenu.Instance.OnSwapchainReleased(swapchain, idle);
        if (!idle)
        {
            lock (state.SetupLock)
            {
                state.SwapchainsLeaked++;
            }

            LayerLog.Buffer.Write(LogLevel.Warning, $"device {state.Number} swapchain {swapchain.Number}: the GPU had not finished its last conversions after {DestroyWaitNs / 1_000_000_000} s; the layer's images and buffers for it are not freed");
            LayerLog.Flush();
            return;
        }

        // The conversions are finished; the present that waited on the last one's semaphore very nearly is, and
        // there is no asking. The semaphores are kept for a moment and everything else goes now.
        var semaphores = new VkSemaphore[swapchain.Binding.ImageCount];
        var detached = swapchain.Binding.DetachSemaphores(semaphores);
        var now = MonotonicClock.NowNs;
        lock (state.SetupLock)
        {
            for (var i = 0; i < detached; i++)
            {
                state.RetiredSemaphores.Enqueue((semaphores[i], now));
            }
        }

        swapchain.Binding.Dispose();
        foreach (var proxy in swapchain.Proxies)
        {
            proxy.Dispose();
        }
    }

    /// <summary>
    /// Destroys the semaphores of destroyed swapchains that have been kept long enough, or all of them when the device
    /// itself is going (the game has then finished with everything on it). Called where swapchains are made and
    /// destroyed, never at a present.
    /// </summary>
    public static void Sweep(DeviceState state, bool all)
    {
        if (state.Dispatch.DestroySemaphore == null)
        {
            return;
        }

        var now = MonotonicClock.NowNs;
        while (true)
        {
            VkSemaphore semaphore;
            lock (state.SetupLock)
            {
                if (!state.RetiredSemaphores.TryPeek(out var oldest) || (!all && now - oldest.RetiredNs < SemaphoreGraceNs))
                {
                    return;
                }

                semaphore = state.RetiredSemaphores.Dequeue().Semaphore;
            }

            state.Dispatch.DestroySemaphore(state.Device, semaphore, null);
        }
    }

    /// <summary>
    /// Waits, on the queue, on semaphores that conversions signal and that no present is going to wait on. An empty
    /// submission: it costs nothing and blocks nothing, and it leaves each semaphore unsignalled for its next use.
    /// </summary>
    private static void Drain(DeviceState state, VkQueue queue, VkSemaphore* semaphores, uint count)
    {
        if (count == 0)
        {
            return;
        }

        var stages = count <= StackSemaphores ? stackalloc VkPipelineStageFlags[StackSemaphores] : new VkPipelineStageFlags[count];
        stages.Fill(VkPipelineStageFlags.AllCommands);
        fixed (VkPipelineStageFlags* masks = stages)
        {
            var submit = new VkSubmitInfo { waitSemaphoreCount = count, pWaitSemaphores = semaphores, pWaitDstStageMask = masks };
            state.Dispatch.QueueSubmit(queue, 1, &submit, default);
        }
    }

    private static VkResult Fail(VkPresentInfoKHR* info, VkResult result)
    {
        if (info->pResults != null)
        {
            for (var i = 0u; i < info->swapchainCount; i++)
            {
                info->pResults[i] = result;
            }
        }

        return result;
    }

    /// <summary>What deciding to convert settles for making the swapchain.</summary>
    private struct ConversionPlan
    {
        /// <summary>The real images and the layer's can be read back for a frame dump.</summary>
        public bool Capture;

        /// <summary>The queue families a present may come from: each can present to the surface and can draw.</summary>
        public uint[] Families;

        public DeviceResources Resources;

        public WindowSystem Surface;
    }

    /// <summary>Whether a swapchain is converted, and if not why. Asks the surface and the device; changes nothing.</summary>
    private static ConversionRefusal Decide(DeviceState state, VkSwapchainCreateInfoKHR* info, ref ConversionPlan plan, out string? detail)
    {
        detail = null;
        if (LayerRuntime.PassThrough)
        {
            return ConversionRefusal.PassThrough;
        }

        var unknown = SwapchainChain.FirstUnknown(info->pNext);
        var request = new SwapchainRequest(
            info->imageFormat.ToPixelFormat(),
            info->imageColorSpace.ToSurfaceColorSpace(),
            (int)Math.Min(info->imageExtent.width, int.MaxValue),
            (int)Math.Min(info->imageExtent.height, int.MaxValue),
            (int)Math.Min(info->imageArrayLayers, int.MaxValue),
            ((uint)info->flags & ~(MutableFormatFlag | DeferredAllocationFlag | PassedFlags)) != 0
                || info->presentMode is VkPresentModeKHR.SharedDemandRefresh or VkPresentModeKHR.SharedContinuousRefresh,
            unknown != 0,
            ((uint)info->compositeAlpha & BlendedAlpha) != 0);
        var refusal = ConversionRefusals.OfRequest(request);
        if (refusal != ConversionRefusal.None)
        {
            if (refusal == ConversionRefusal.UnknownStructure)
            {
                detail = unknown == SwapchainChain.TooLong ? "a pNext chain too long to look through" : $"sType {(int)unknown}";
            }

            return refusal;
        }

        var instance = state.Instance;
        if (instance is null || !instance.HasColorSpaceExtension)
        {
            return ConversionRefusal.NoColorSpaceExtension;
        }

        var vk = instance.Dispatch;
        var physical = state.PhysicalDevice;
        if (physical.Handle == 0
            || vk.GetPhysicalDeviceSurfaceFormatsKHR == null || vk.GetPhysicalDeviceSurfaceCapabilitiesKHR == null
            || vk.GetPhysicalDeviceSurfaceSupportKHR == null || vk.GetPhysicalDeviceImageFormatProperties == null
            || vk.GetPhysicalDeviceQueueFamilyProperties == null || vk.GetPhysicalDeviceMemoryProperties == null
            || state.Dispatch.GetDeviceQueue == null)
        {
            return ConversionRefusal.SurfaceQueryFailed;
        }

        plan.Surface = instance.Surfaces.Find((nint)info->surface.Handle)?.WindowSystem ?? WindowSystem.Unknown;

        // Does the surface take HDR10?
        uint formatCount = 0;
        if (vk.GetPhysicalDeviceSurfaceFormatsKHR(physical, info->surface, &formatCount, null) != VkResult.Success || formatCount > 4096)
        {
            return ConversionRefusal.SurfaceQueryFailed;
        }

        var offered = false;
        if (formatCount != 0)
        {
            var formats = (VkSurfaceFormatKHR*)NativeMemory.AllocZeroed(formatCount, (nuint)sizeof(VkSurfaceFormatKHR));
            try
            {
                if (vk.GetPhysicalDeviceSurfaceFormatsKHR(physical, info->surface, &formatCount, formats) is not (VkResult.Success or VkResult.Incomplete))
                {
                    return ConversionRefusal.SurfaceQueryFailed;
                }

                for (var i = 0u; i < formatCount; i++)
                {
                    offered |= formats[i].format == VkFormat.A2B10G10R10UnormPack32 && formats[i].colorSpace == VkColorSpaceKHR.Hdr10St2084EXT;
                }
            }
            finally
            {
                NativeMemory.Free(formats);
            }
        }

        if (!offered)
        {
            return ConversionRefusal.NoHdrFormat;
        }

        VkSurfaceCapabilitiesKHR capabilities = default;
        if (vk.GetPhysicalDeviceSurfaceCapabilitiesKHR(physical, info->surface, &capabilities) < VkResult.Success)
        {
            return ConversionRefusal.SurfaceQueryFailed;
        }

        if ((capabilities.supportedUsageFlags & VkImageUsageFlags.ColorAttachment) == 0)
        {
            return ConversionRefusal.NoColorAttachment;
        }

        // Asked for whenever the surface allows it, so that a frame can be dumped on request from outside the game
        // (nvhdr ctl dump-frame) and not only when a variable said so before it started. It costs a usage flag.
        plan.Capture = (capabilities.supportedUsageFlags & VkImageUsageFlags.TransferSrc) != 0;

        // Can an ordinary image be what the game asked its swapchain's images to be? With the read-back if that can
        // be had, and without it if not: a game is not left unconverted for the sake of a frame nobody may ask for.
        while (!ProxySupported(instance, physical, info, plan.Capture))
        {
            if (!plan.Capture)
            {
                return ConversionRefusal.ProxyUnsupported;
            }

            plan.Capture = false;
        }

        // Whichever queue the game presents with has to run the conversion.
        var resources = EnsureResources(state);
        var families = new List<uint>();
        foreach (var asked in state.QueueRequests)
        {
            if (asked.Flags != 0)
            {
                // A protected queue: the layer's own work could not be submitted on it.
                return ConversionRefusal.PresentQueueCannotDraw;
            }

            if (families.Contains(asked.Family))
            {
                continue;
            }

            uint presents = 0;
            if (vk.GetPhysicalDeviceSurfaceSupportKHR(physical, asked.Family, info->surface, (VkBool32*)&presents) < VkResult.Success)
            {
                return ConversionRefusal.SurfaceQueryFailed;
            }

            if (presents == 0)
            {
                continue;
            }

            if (asked.Family >= (uint)resources.FamilyFlags.Length || (resources.FamilyFlags[asked.Family] & VkQueueFlags.Graphics) == 0)
            {
                // A family that could present and cannot draw (a compute or transfer family a translation layer asks
                // for alongside its graphics one). Games present from the family they draw with; a present from
                // this one would fail.
                continue;
            }

            families.Add(asked.Family);
        }

        if (families.Count == 0)
        {
            return ConversionRefusal.PresentQueueCannotDraw;
        }

        plan.Families = [.. families];
        plan.Resources = resources;
        return ConversionRefusal.None;
    }

    /// <summary>
    /// The flags of the images the game draws to. Mutable where the format has an sRGB or UNORM sibling, so that the
    /// converter reads the stored values through the UNORM one whichever the game chose, and where the game asked
    /// for a mutable swapchain. Ten bits have no sibling: the image is viewed as what it is.
    /// </summary>
    private static VkImageCreateFlags ProxyFlags(VkSwapchainCreateInfoKHR* info) =>
        info->imageFormat.Sibling() != VkFormat.Undefined || ((uint)info->flags & MutableFormatFlag) != 0 ? VkImageCreateFlags.MutableFormat : 0;

    /// <summary>An ordinary image can be what the game asked its swapchain's images to be, at their size.</summary>
    private static bool ProxySupported(InstanceState instance, VkPhysicalDevice physical, VkSwapchainCreateInfoKHR* info, bool capture)
    {
        VkImageFormatProperties properties = default;
        return instance.Dispatch.GetPhysicalDeviceImageFormatProperties(physical, info->imageFormat, VkImageType.Image2D, VkImageTiling.Optimal, ProxyUsage(info, capture), ProxyFlags(info), &properties) == VkResult.Success
            && properties.maxExtent.width >= info->imageExtent.width && properties.maxExtent.height >= info->imageExtent.height;
    }

    private static VkImageUsageFlags ProxyUsage(VkSwapchainCreateInfoKHR* info, bool capture) =>
        info->imageUsage | VkImageUsageFlags.Sampled | (capture ? VkImageUsageFlags.TransferSrc : 0);

    /// <summary>The device-wide things converting needs, made the first time a swapchain is to be converted.</summary>
    internal static DeviceResources EnsureResources(DeviceState state)
    {
        lock (state.SetupLock)
        {
            if (state.Resources is { } existing)
            {
                return existing;
            }

            var instance = state.Instance!.Dispatch;
            var physical = state.PhysicalDevice;
            var device = state.Device;

            VkPhysicalDeviceMemoryProperties memory = default;
            instance.GetPhysicalDeviceMemoryProperties(physical, &memory);

            uint familyCount = 0;
            instance.GetPhysicalDeviceQueueFamilyProperties(physical, &familyCount, null);
            familyCount = Math.Min(familyCount, 64);
            var families = stackalloc VkQueueFamilyProperties[(int)familyCount];
            new Span<VkQueueFamilyProperties>(families, (int)familyCount).Clear();
            instance.GetPhysicalDeviceQueueFamilyProperties(physical, &familyCount, families);
            var flags = new VkQueueFlags[familyCount];
            for (var i = 0; i < flags.Length; i++)
            {
                flags[i] = families[i].queueFlags;
            }

            // Every queue the game can ever hold, so that a present's queue tells its family. A queue fetched down the
            // chain by a layer has to be shown to the loader before anything below will take it.
            var setLoaderData = (delegate* unmanaged<VkDevice, void*, VkResult>)state.SetLoaderData;
            var queues = new List<nint>();
            var queueFamilies = new List<uint>();
            foreach (var request in state.QueueRequests)
            {
                for (var index = 0u; request.Flags == 0 && index < Math.Min(request.Count, 256); index++)
                {
                    VkQueue queue = default;
                    state.Dispatch.GetDeviceQueue(device, request.Family, index, &queue);
                    if (queue.Handle == 0)
                    {
                        continue;
                    }

                    if (setLoaderData != null)
                    {
                        setLoaderData(device, (void*)queue.Handle);
                    }

                    queues.Add(queue.Handle);
                    queueFamilies.Add(request.Family);
                }
            }

            // TrueHDR is a 3D texture of the HDR10 format, which every desktop driver has; asked all the same.
            VkImageFormatProperties tableFormat = default;
            var tablesSupported = instance.GetPhysicalDeviceImageFormatProperties(physical, LookupTable.Format, VkImageType.Image3D, VkImageTiling.Optimal, LookupTable.Usage, 0, &tableFormat) == VkResult.Success
                && tableFormat.maxExtent.width >= LookupTable.Side && tableFormat.maxExtent.height >= LookupTable.Side && tableFormat.maxExtent.depth >= LookupTable.Side;

            if (!tablesSupported)
            {
                LayerLog.Buffer.Write(LogLevel.Info, $"device {state.Number}: no TrueHDR on this device, which cannot have a 256x256x256 texture of the HDR10 format: SDR is shown inside HDR as it is");
            }

            var vulkanDevice = new ChainDevice(device, state.Dispatch, memory);
            var pipeline = new HdrPipeline(vulkanDevice, new HdrPipelineOptions { SetLoaderData = setLoaderData });
            var resources = new DeviceResources(vulkanDevice, state.SetLoaderData, pipeline, new DeviceTables(state, pipeline, tablesSupported), [.. queues], [.. queueFamilies], flags);
            state.Resources = resources;
            return resources;
        }
    }

    /// <summary>
    /// Makes the HDR10 swapchain, the images the game gets in place of its images, and what converts one into the other.
    /// False when any of it failed; <paramref name="retire"/> is then the HDR10 swapchain if that much was made.
    /// </summary>
    private static bool CreateConverted(DeviceState state, VkSwapchainCreateInfoKHR* info, VkAllocationCallbacks* allocator, in ConversionPlan plan, int number, VkSwapchainKHR* swapchain, out bool attempted, out VkSwapchainKHR retire, out string? detail)
    {
        attempted = false;
        retire = default;
        detail = null;
        var device = state.Device;
        var vk = state.Dispatch;

        // The game's request with the format, colour space and use replaced, and without its list of view formats,
        // which is about the images the game gets. The rest of its pNext chain is kept.
        var chainStorage = stackalloc byte[SwapchainChain.StorageBytes];
        var real = *info;
        real.pNext = SwapchainChain.WithoutFormatList(info->pNext, chainStorage);
        real.flags = (VkSwapchainCreateFlagsKHR)((uint)info->flags & ~(MutableFormatFlag | DeferredAllocationFlag));
        real.imageFormat = VkFormat.A2B10G10R10UnormPack32;
        real.imageColorSpace = VkColorSpaceKHR.Hdr10St2084EXT;
        real.imageUsage = VkImageUsageFlags.ColorAttachment | (plan.Capture ? VkImageUsageFlags.TransferSrc : 0);

        VkSwapchainKHR created = default;
        attempted = true;
        var result = vk.CreateSwapchainKHR(device, &real, allocator, &created);
        if (result != VkResult.Success || created.Handle == 0)
        {
            detail = $"vkCreateSwapchainKHR for HDR10 returned {result}";
            return false;
        }

        DeviceImage[] proxies = [];
        SwapchainBinding? binding = null;
        try
        {
            uint count = 0;
            Check(vk.GetSwapchainImagesKHR(device, created, &count, null), "vkGetSwapchainImagesKHR");
            if (count is 0 or > 256)
            {
                throw new InvalidOperationException($"the HDR10 swapchain has {count} images");
            }

            var realImages = new VkImage[count];
            fixed (VkImage* p = realImages)
            {
                Check(vk.GetSwapchainImagesKHR(device, created, &count, p), "vkGetSwapchainImagesKHR");
            }

            // What the game draws to (ProxyFlags): with both formats of a pair named where the device lets a list be
            // given, unless the game gave a list of its own, which may name others.
            var sibling = info->imageFormat.Sibling();
            var viewFormats = stackalloc VkFormat[2] { info->imageFormat, sibling };
            var list = new VkImageFormatListCreateInfo { viewFormatCount = 2, pViewFormats = viewFormats };
            var image = new VkImageCreateInfo
            {
                pNext = sibling != VkFormat.Undefined && state.HasImageFormatList && !SwapchainChain.HasFormatList(info->pNext) ? &list : null,
                flags = ProxyFlags(info),
                imageType = VkImageType.Image2D,
                format = info->imageFormat,
                extent = new VkExtent3D(info->imageExtent.width, info->imageExtent.height, 1),
                mipLevels = 1,
                arrayLayers = 1,
                samples = VkSampleCountFlags.Count1,
                tiling = VkImageTiling.Optimal,
                usage = ProxyUsage(info, plan.Capture),
                sharingMode = info->imageSharingMode,
                queueFamilyIndexCount = info->imageSharingMode == VkSharingMode.Concurrent ? info->queueFamilyIndexCount : 0,
                pQueueFamilyIndices = info->imageSharingMode == VkSharingMode.Concurrent ? info->pQueueFamilyIndices : null,
                initialLayout = VkImageLayout.Undefined,
            };

            var made = new List<DeviceImage>((int)count);
            try
            {
                for (var i = 0; i < count; i++)
                {
                    made.Add(DeviceImage.Create(plan.Resources.Device, &image));
                }
            }
            finally
            {
                proxies = [.. made];
            }

            var bindingInfo = new SwapchainBindingInfo(
                (int)info->imageExtent.width,
                (int)info->imageExtent.height,
                info->imageFormat.ToPixelFormat(),
                VkImageLayout.PresentSrcKHR,
                real.imageFormat,
                VkImageLayout.PresentSrcKHR,
                plan.Capture);
            var snapshot = LayerRuntime.Settings.Current;
            var settings = snapshot.Value.Hdr;
            binding = plan.Resources.Pipeline.Bind(bindingInfo, Array.ConvertAll(proxies, static p => p.Image), realImages, plan.Families, settings);

            var surface = state.Instance?.Surfaces.Find((nint)info->surface.Handle);
            var converted = new SwapchainState(created, number, proxies, binding) { SettingsVersion = snapshot.Version, Surface = surface };
            SetMetadata(state, converted, settings, false);
            if (settings.Enabled && plan.Resources.Tables.Supported)
            {
                // Here and not at the first present: it starts the layer's helper thread.
                plan.Resources.Tables.EnsureWorker();
            }

            state.Swapchains.Add((nint)created.Handle, converted);
            *swapchain = created;

            // From here on there is something to ask about and to change while the game runs.
            LayerControl.OnSwapchain(surface);
            LogDecision(state, info, number, ConversionRefusal.None, $"{count} images, {SurfaceName(plan.Surface)} surface, {(state.HasHdrMetadata ? $"metadata for {converted.Metadata.MaxContentLightLevel:0} nits" : "no VK_EXT_hdr_metadata")}{(plan.Capture ? ", frames can be dumped" : "")}");
            return true;
        }
#pragma warning disable CA1031 // Whatever failed, what was made is unmade and the swapchain is created as the game asked.
        catch (Exception e)
#pragma warning restore CA1031
        {
            binding?.Dispose();
            foreach (var proxy in proxies)
            {
                proxy.Dispose();
            }

            retire = created;
            detail = e.Message;
            return false;
        }
    }

    private static void Check(VkResult result, string call)
    {
        if (result != VkResult.Success)
        {
            throw new VulkanException(result, call);
        }
    }

    internal static string SurfaceName(WindowSystem windowSystem) => windowSystem switch
    {
        WindowSystem.Wayland => "Wayland",
        WindowSystem.Xcb => "X11 (xcb)",
        WindowSystem.Xlib => "X11 (Xlib)",
        _ => "unknown",
    };

    /// <summary>
    /// Tells the compositor what the pictures of a swapchain go up to, when the device has
    /// <c>VK_EXT_hdr_metadata</c> and the metadata differs from what the swapchain was last given: with TrueHDR
    /// converting (<paramref name="trueHdr"/>), the peak its table was built for, which is where the table puts white
    /// (while a table for new settings is on its way that is still the peak from before); otherwise the paper white,
    /// which SDR shown inside HDR does not go above. A compositor may shape its tone curve on it: one told more than
    /// the picture goes to would compress it for nothing, and one told less may cut it off.
    /// </summary>
    private static void SetMetadata(DeviceState state, SwapchainState swapchain, in HdrSettings settings, bool trueHdr)
    {
        if (!state.HasHdrMetadata || state.Dispatch.SetHdrMetadataEXT == null)
        {
            return;
        }

        // While the menu's peak pattern is drawn the picture goes up to the pattern's field, whatever converts.
        var pattern = LayerMenu.Instance.PatternOn(swapchain) == CalibrationPattern.Peak;
        swapchain.StatesPattern = pattern;
        var metadata = pattern ? Hdr10Metadata.ForPeak((int)HdrMenu.PatternFieldNits)
            : trueHdr ? Hdr10Metadata.ForPeak(swapchain.TablePeakNits)
            : Hdr10Metadata.ForSdrInsideHdr(settings);
        if (metadata == swapchain.Metadata)
        {
            return;
        }

        var native = new VkHdrMetadataEXT
        {
            displayPrimaryRed = new VkXYColorEXT { x = (float)metadata.Red.X, y = (float)metadata.Red.Y },
            displayPrimaryGreen = new VkXYColorEXT { x = (float)metadata.Green.X, y = (float)metadata.Green.Y },
            displayPrimaryBlue = new VkXYColorEXT { x = (float)metadata.Blue.X, y = (float)metadata.Blue.Y },
            whitePoint = new VkXYColorEXT { x = (float)metadata.White.X, y = (float)metadata.White.Y },
            maxLuminance = metadata.MaxLuminanceNits,
            minLuminance = metadata.MinLuminanceNits,
            maxContentLightLevel = metadata.MaxContentLightLevel,
            maxFrameAverageLightLevel = metadata.MaxFrameAverageLightLevel,
        };
        var handle = swapchain.Swapchain;
        state.Dispatch.SetHdrMetadataEXT(state.Device, 1, &handle, &native);
        swapchain.Metadata = metadata;
    }

    /// <summary>
    /// One line for a swapchain's creation: what the game asked for and what became of it. A resize makes a swapchain
    /// for every size the window passes through, so after the first few only one whose outcome differs from the one
    /// before is logged; the rest are counted.
    /// </summary>
    private static void LogDecision(DeviceState state, VkSwapchainCreateInfoKHR* info, int number, ConversionRefusal refusal, string? detail)
    {
        try
        {
            bool logged;
            lock (state.SetupLock)
            {
                if (refusal == ConversionRefusal.None)
                {
                    state.SwapchainsConverted++;
                }

                logged = number <= AlwaysLogged || state.LastDecision != refusal;
                state.LastDecision = refusal;
                state.LastDetail = detail;
                if (!logged)
                {
                    state.SwapchainsNotLogged++;
                }
            }

            if (!logged)
            {
                return;
            }

            var asked = $"{info->imageExtent.width}x{info->imageExtent.height} {info->imageFormat} {info->imageColorSpace}";
            if (refusal == ConversionRefusal.None)
            {
                LayerLog.Buffer.Write(LogLevel.Info, $"device {state.Number} swapchain {number}: {asked} converted to HDR10 ({detail})");
            }
            else
            {
                // A line holds 240 bytes: the reason's sentence always fits after what the swapchain is, the detail
                // (a structure's number, a Vulkan error) only sometimes, and then it has a line of its own.
                var level = refusal == ConversionRefusal.SetupFailed ? LogLevel.Warning : LogLevel.Info;
                var left = $"device {state.Number} swapchain {number}: {asked} left as it is, reason={refusal.Code()}: {refusal.Why()}";
                if (detail is null)
                {
                    LayerLog.Buffer.Write(level, $"{left}");
                }
                else if (System.Text.Encoding.UTF8.GetByteCount(left) + System.Text.Encoding.UTF8.GetByteCount(detail) + 3 <= LogMessage.Capacity)
                {
                    LayerLog.Buffer.Write(level, $"{left} ({detail})");
                }
                else
                {
                    LayerLog.Buffer.Write(level, $"{left}");
                    LayerLog.Buffer.Write(level, $"device {state.Number} swapchain {number}: {detail}");
                }
                if (refusal.Advice() is { Length: > 0 } advice)
                {
                    // A line of its own: a line holds 240 bytes, and after the reason there is no room for what to do.
                    LayerLog.Buffer.Write(LogLevel.Info, $"device {state.Number} swapchain {number}: {advice}");
                }
            }

            LayerLog.Flush();
        }
#pragma warning disable CA1031 // A line in the log is never worth a swapchain.
        catch (Exception)
#pragma warning restore CA1031
        {
        }
    }

    private static bool WantsDump(SwapchainState swapchain) =>
        swapchain.Binding.Info.CanCapture
        && swapchain.Presents <= int.MaxValue
        && Array.BinarySearch(LayerRuntime.DumpAt, (int)swapchain.Presents) >= 0
        && LayerState.TakeDump();

    /// <summary>
    /// Writes the frame just presented: the game's picture as stored and the HDR10 picture made of it. Waits for the
    /// GPU and writes two files, on the present thread: a debugging and testing aid, off unless asked for. The files
    /// are written straight from the read-back buffers: copies of a frame (64 MB of them at 3840 by 2160) would be
    /// garbage that a game whose presents allocate nothing might never have collected.
    /// </summary>
    private static void WriteDump(DeviceState state, SwapchainState swapchain, string prefix, bool asked)
    {
        try
        {
            var info = swapchain.Binding.Info;
            if (!swapchain.Binding.TryTakeCapture(DumpWaitNs, out var source, out var target))
            {
                LayerLog.Buffer.Write(LogLevel.Warning, $"device {state.Number} swapchain {swapchain.Number}: present {swapchain.Presents} could not be read back for the dump");
                LayerLog.Flush();
                if (asked)
                {
                    LayerRuntime.RequestedDumpFailure = "the frame could not be read back from the GPU";
                }

                return;
            }

            var name = $"{prefix}d{state.Number}-s{swapchain.Number}-f{swapchain.Presents}-{info.Width}x{info.Height}";
            File.WriteAllBytes($"{name}.{info.SourceFormat.RawExtension()}", MemoryMarshal.AsBytes(source));
            File.WriteAllBytes($"{name}.r10", MemoryMarshal.AsBytes(target));
            if (asked)
            {
                // Asked for once, by a person: the read-back buffers go back. NV_HDR_VK_DUMP names its frames ahead
                // and keeps them.
                swapchain.Binding.ReleaseCapture();
                LayerRuntime.LastRequestedDump = name;
            }

            LayerLog.Buffer.Write(LogLevel.Info, $"device {state.Number} swapchain {swapchain.Number}: present {swapchain.Presents} dumped to {name}.r10 and its source beside it ({info.SourceFormat.ToString()})");
            LayerLog.Flush();
        }
#pragma warning disable CA1031
        catch (Exception e)
#pragma warning restore CA1031
        {
            if (asked)
            {
                LayerRuntime.RequestedDumpFailure = e.Message;
            }

            try
            {
                LayerLog.Buffer.Write(LogLevel.Warning, $"device {state.Number} swapchain {swapchain.Number}: the frame dump failed: {e.Message}");
                LayerLog.Flush();
            }
#pragma warning disable CA1031
            catch (Exception)
#pragma warning restore CA1031
            {
            }
        }
    }
}
