using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using NvHdrVk.Core.Conversion;
using NvHdrVk.Cuda.Interop;

namespace NvHdrVk.Cuda;

public enum CudaStreamPriority
{
    /// <summary>The context's least (default) priority.</summary>
    Normal = 0,

    /// <summary>The context's greatest priority, for latency-critical work.</summary>
    High = 1,
}

/// <summary>
/// A CUDA stream (<c>CUstream</c>). Everything here only enqueues and returns, except <see cref="Synchronize"/> and the
/// copies to or from pageable (ordinary managed) memory, which the driver completes before returning.
/// Addresses are device pointers or, under unified addressing, pinned/mapped host pointers.
/// </summary>
[SuppressMessage("Naming", "CA1711:Identifiers should not have incorrect suffix", Justification = "CUDA's own term for a CUstream; not a System.IO.Stream.")]
public sealed unsafe class CudaStream : CudaObject
{
    private nint _handle;

    private CudaStream(CudaContext context, nint handle, int priority, bool nonBlocking)
        : base(context)
    {
        _handle = handle;
        Priority = priority;
        IsNonBlocking = nonBlocking;
    }

    /// <summary>
    /// The <c>CUstream</c>. Throws <see cref="ObjectDisposedException"/> once disposed: a zero handle would mean the
    /// legacy default stream to the driver, so work would silently run there instead of failing.
    /// </summary>
    public nint Handle
    {
        get
        {
            ThrowIfDisposed();
            return _handle;
        }
    }

    /// <summary>The driver priority value; numerically lower runs first.</summary>
    public int Priority { get; }

    /// <summary>
    /// True for a stream created with <c>CU_STREAM_NON_BLOCKING</c>: work on the legacy default stream and work on
    /// this one do not wait for each other. False for a blocking stream, which the default stream synchronises with.
    /// </summary>
    public bool IsNonBlocking { get; }

    /// <summary>Signals waited on through this stream, per kind (diagnostics for tests: which paths ran).</summary>
    internal long EventWaits { get; private set; }

    internal long SemaphoreWaits { get; private set; }

    internal long SemaphoreSignals { get; private set; }

    /// <summary>
    /// Creates a stream. By default it is a blocking one, which is what the VFX SDK needs: TrueHDR does part of each
    /// run on the legacy default stream, and only a blocking stream is ordered against that (with a non-blocking
    /// stream every run returned the result of the frame before).
    /// <paramref name="nonBlocking"/> is for work that has nothing to do with the SDK and must not wait for it.
    /// </summary>
    public static CudaStream Create(CudaContext context, CudaStreamPriority priority = CudaStreamPriority.Normal, bool nonBlocking = false)
    {
        ArgumentNullException.ThrowIfNull(context);
        ObjectDisposedException.ThrowIf(context.IsDisposed, context);
        var (least, greatest) = context.StreamPriorityRange;
        return CreateWithPriority(context, priority == CudaStreamPriority.High ? greatest : least, nonBlocking);
    }

    /// <summary><c>cuStreamCreateWithPriority</c>; the driver clamps <paramref name="priority"/> to the context's range.</summary>
    public static CudaStream CreateWithPriority(CudaContext context, int priority, bool nonBlocking = false)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.AddReference();
        try
        {
            context.EnsureCurrent();
            nint handle;
            Cu.Check(
                CuNative.cuStreamCreateWithPriority(&handle, nonBlocking ? CuConstants.StreamNonBlocking : CuConstants.StreamDefault, priority),
                nameof(CuNative.cuStreamCreateWithPriority));
            int actual;
            var result = CuNative.cuStreamGetPriority(handle, &actual);
            if (result != CudaResult.Success)
            {
                _ = CuNative.cuStreamDestroy_v2(handle);
                Cu.Throw(result, nameof(CuNative.cuStreamGetPriority));
            }

            return new CudaStream(context, handle, actual, nonBlocking);
        }
        catch
        {
            context.Release();
            throw;
        }
    }

    /// <summary>Blocks the calling thread until all work on the stream is done. Not for the hot path.</summary>
    public void Synchronize()
    {
        Enter();
        Cu.Check(CuNative.cuStreamSynchronize(_handle), nameof(CuNative.cuStreamSynchronize));
    }

    /// <summary>Non-blocking: true when all enqueued work has finished.</summary>
    public bool IsIdle
    {
        get
        {
            Enter();
            var result = CuNative.cuStreamQuery(_handle);
            if (result == CudaResult.ErrorNotReady)
            {
                return false;
            }

            Cu.Check(result, nameof(CuNative.cuStreamQuery));
            return true;
        }
    }

    /// <summary>Later work on this stream waits, GPU-side, for <paramref name="cudaEvent"/>'s most recent record.</summary>
    public void Wait(CudaEvent cudaEvent)
    {
        ArgumentNullException.ThrowIfNull(cudaEvent);
        Enter();
        Cu.Check(CuNative.cuStreamWaitEvent(_handle, cudaEvent.Handle, 0), nameof(CuNative.cuStreamWaitEvent));
        EventWaits++;
    }

    /// <summary>
    /// Later work on this stream waits, GPU-side, until <paramref name="semaphore"/>'s timeline reaches
    /// <paramref name="value"/>. Enqueues and returns.
    /// </summary>
    public void Wait(CudaExternalSemaphore semaphore, ulong value)
    {
        ArgumentNullException.ThrowIfNull(semaphore);
        var handle = HandleOf(semaphore);
        Enter();
        CuExternalSemaphoreWaitParams parameters = default;
        parameters.FenceValue = value;
        Cu.Check(CuNative.cuWaitExternalSemaphoresAsync(&handle, &parameters, 1, _handle), nameof(CuNative.cuWaitExternalSemaphoresAsync));
        SemaphoreWaits++;
    }

    /// <summary>
    /// Sets <paramref name="semaphore"/>'s timeline to <paramref name="value"/> once the work enqueued on this stream
    /// so far has finished. Enqueues and returns.
    /// </summary>
    public void Signal(CudaExternalSemaphore semaphore, ulong value)
    {
        ArgumentNullException.ThrowIfNull(semaphore);
        var handle = HandleOf(semaphore);
        Enter();
        CuExternalSemaphoreSignalParams parameters = default;
        parameters.FenceValue = value;
        Cu.Check(CuNative.cuSignalExternalSemaphoresAsync(&handle, &parameters, 1, _handle), nameof(CuNative.cuSignalExternalSemaphoresAsync));
        SemaphoreSignals++;
    }

    /// <summary>The semaphore's handle, once it is known to belong to this stream's context: the driver does not check.</summary>
    private nint HandleOf(CudaExternalSemaphore semaphore)
    {
        var handle = semaphore.Handle;
        if (semaphore.Context.Handle != Context.Handle)
        {
            throw new ArgumentException("The semaphore must belong to the stream's context.", nameof(semaphore));
        }

        return handle;
    }

    /// <summary>Counts a batch made by <see cref="CudaExternalSemaphore.SignalMany"/> or <see cref="CudaExternalSemaphore.WaitMany"/>.</summary>
    internal void CountSemaphores(int signals, int waits)
    {
        SemaphoreSignals += signals;
        SemaphoreWaits += waits;
    }

    /// <summary>Copies <paramref name="bytes"/> between device or pinned host addresses (<c>cuMemcpyAsync</c>).</summary>
    public void CopyAsync(ulong destination, ulong source, long bytes)
    {
        Enter();
        ValidateCopy(destination, source, bytes);
        Cu.Check(CuNative.cuMemcpyAsync(destination, source, (nuint)bytes, _handle), nameof(CuNative.cuMemcpyAsync));
    }

    /// <summary>Host to device. Asynchronous for pinned <paramref name="source"/>; staged before returning for pageable.</summary>
    public void CopyFromHostAsync(ulong destination, void* source, long bytes)
    {
        Enter();
        ValidateCopy(destination, (ulong)source, bytes);
        Cu.Check(CuNative.cuMemcpyHtoDAsync_v2(destination, source, (nuint)bytes, _handle), nameof(CuNative.cuMemcpyHtoDAsync_v2));
    }

    /// <summary>Device to host. Asynchronous for pinned <paramref name="destination"/>; complete on return for pageable.</summary>
    public void CopyToHostAsync(void* destination, ulong source, long bytes)
    {
        Enter();
        ValidateCopy((ulong)destination, source, bytes);
        Cu.Check(CuNative.cuMemcpyDtoHAsync_v2(destination, source, (nuint)bytes, _handle), nameof(CuNative.cuMemcpyDtoHAsync_v2));
    }

    /// <summary>Copies from managed memory, which is pageable: the data is staged before this returns.</summary>
    public void CopyFromHost<T>(ReadOnlySpan<T> source, ulong destination)
        where T : unmanaged
    {
        fixed (T* p = source)
        {
            CopyFromHostAsync(destination, p, (long)source.Length * sizeof(T));
        }
    }

    /// <summary>
    /// Copies into managed memory, which is pageable: the copy has finished (after all earlier work on the stream)
    /// when this returns.
    /// </summary>
    public void CopyToHost<T>(ulong source, Span<T> destination)
        where T : unmanaged
    {
        fixed (T* p = destination)
        {
            CopyToHostAsync(p, source, (long)destination.Length * sizeof(T));
        }

        Synchronize();
    }

    /// <summary>
    /// Pitched 2D copy between device or pinned/mapped host addresses (<c>cuMemcpy2DAsync</c>, unified addressing):
    /// <paramref name="height"/> rows of <paramref name="widthBytes"/> bytes.
    /// </summary>
    public void Copy2DAsync(ulong destination, long destinationPitch, ulong source, long sourcePitch, long widthBytes, long height)
    {
        Enter();
        Validate2D(destination, destinationPitch, source, sourcePitch, widthBytes, height);
        CuMemcpy2D copy = default;
        copy.SrcMemoryType = CuMemoryType.Unified;
        copy.SrcDevice = source;
        copy.SrcPitch = (nuint)sourcePitch;
        copy.DstMemoryType = CuMemoryType.Unified;
        copy.DstDevice = destination;
        copy.DstPitch = (nuint)destinationPitch;
        copy.WidthInBytes = (nuint)widthBytes;
        copy.Height = (nuint)height;
        Cu.Check(CuNative.cuMemcpy2DAsync_v2(&copy, _handle), nameof(CuNative.cuMemcpy2DAsync_v2));
    }

    /// <summary>Pitched 2D copy from any host memory (pageable or pinned) to a device or pinned address.</summary>
    public void Copy2DFromHostAsync(ulong destination, long destinationPitch, void* source, long sourcePitch, long widthBytes, long height)
    {
        Enter();
        Validate2D(destination, destinationPitch, (ulong)source, sourcePitch, widthBytes, height);
        CuMemcpy2D copy = default;
        copy.SrcMemoryType = CuMemoryType.Host;
        copy.SrcHost = source;
        copy.SrcPitch = (nuint)sourcePitch;
        copy.DstMemoryType = CuMemoryType.Unified;
        copy.DstDevice = destination;
        copy.DstPitch = (nuint)destinationPitch;
        copy.WidthInBytes = (nuint)widthBytes;
        copy.Height = (nuint)height;
        Cu.Check(CuNative.cuMemcpy2DAsync_v2(&copy, _handle), nameof(CuNative.cuMemcpy2DAsync_v2));
    }

    /// <summary>Pitched 2D copy from a device or pinned address to any host memory (pageable or pinned).</summary>
    public void Copy2DToHostAsync(void* destination, long destinationPitch, ulong source, long sourcePitch, long widthBytes, long height)
    {
        Enter();
        Validate2D((ulong)destination, destinationPitch, source, sourcePitch, widthBytes, height);
        CuMemcpy2D copy = default;
        copy.SrcMemoryType = CuMemoryType.Unified;
        copy.SrcDevice = source;
        copy.SrcPitch = (nuint)sourcePitch;
        copy.DstMemoryType = CuMemoryType.Host;
        copy.DstHost = destination;
        copy.DstPitch = (nuint)destinationPitch;
        copy.WidthInBytes = (nuint)widthBytes;
        copy.Height = (nuint)height;
        Cu.Check(CuNative.cuMemcpy2DAsync_v2(&copy, _handle), nameof(CuNative.cuMemcpy2DAsync_v2));
    }

    /// <summary>Copies the pixels of <paramref name="source"/> into <paramref name="destination"/> (same size and format).</summary>
    public void CopyImageAsync(in CudaImage source, in CudaImage destination)
    {
        CudaImage.Validate(source, nameof(source));
        CudaImage.Validate(destination, nameof(destination));
        if (source.Width != destination.Width || source.Height != destination.Height || source.Format != destination.Format)
        {
            ThrowShapeMismatch();
        }

        Copy2DAsync(destination.Address, destination.PitchBytes, source.Address, source.PitchBytes, source.RowBytes, source.Height);
    }

    /// <summary>Reads <paramref name="source"/> back into tightly packed pixels; complete on return.</summary>
    public void CopyImageToHost(in CudaImage source, Span<uint> destination)
    {
        CudaImage.Validate(source, nameof(source));
        var count = (long)source.Width * source.Height;
        ArgumentOutOfRangeException.ThrowIfLessThan(destination.Length, count, nameof(destination));
        fixed (uint* p = destination)
        {
            Copy2DToHostAsync(p, source.RowBytes, source.Address, source.PitchBytes, source.RowBytes, source.Height);
        }

        Synchronize();
    }

    /// <summary>Writes tightly packed pixels into <paramref name="destination"/>; the data is staged on return.</summary>
    public void CopyImageFromHost(ReadOnlySpan<uint> source, in CudaImage destination)
    {
        CudaImage.Validate(destination, nameof(destination));
        var count = (long)destination.Width * destination.Height;
        ArgumentOutOfRangeException.ThrowIfLessThan(source.Length, count, nameof(source));
        fixed (uint* p = source)
        {
            Copy2DFromHostAsync(destination.Address, destination.PitchBytes, p, destination.RowBytes, destination.RowBytes, destination.Height);
        }
    }

    public void MemsetAsync(ulong destination, byte value, long bytes)
    {
        Enter();
        ValidateCopy(destination, destination, bytes);
        Cu.Check(CuNative.cuMemsetD8Async(destination, value, (nuint)bytes, _handle), nameof(CuNative.cuMemsetD8Async));
    }

    /// <summary>Sets every pixel of <paramref name="image"/> to the packed 32-bit <paramref name="pixel"/>.</summary>
    public void FillImageAsync(in CudaImage image, uint pixel)
    {
        CudaImage.Validate(image, nameof(image));
        Enter();
        Cu.Check(
            CuNative.cuMemsetD2D32Async(image.Address, (nuint)image.PitchBytes, pixel, (nuint)image.Width, (nuint)image.Height, _handle),
            nameof(CuNative.cuMemsetD2D32Async));
    }

    private protected override void ReleaseNative()
    {
        _ = CuNative.cuStreamDestroy_v2(_handle);
        _handle = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Enter()
    {
        ThrowIfDisposed();
        Context.EnsureCurrent();
    }

    private static void ValidateCopy(ulong destination, ulong source, long bytes)
    {
        if (destination == 0 || source == 0 || bytes <= 0)
        {
            ThrowInvalidCopy(destination, source, bytes);
        }
    }

    private static void Validate2D(ulong destination, long destinationPitch, ulong source, long sourcePitch, long widthBytes, long height)
    {
        if (destination == 0 || source == 0 || widthBytes <= 0 || height <= 0 || destinationPitch < widthBytes || sourcePitch < widthBytes)
        {
            ThrowInvalid2D(destinationPitch, sourcePitch, widthBytes, height);
        }
    }

    [DoesNotReturn]
    private static void ThrowInvalidCopy(ulong destination, ulong source, long bytes) =>
        throw new ArgumentException($"Invalid copy: destination 0x{destination:x}, source 0x{source:x}, {bytes} bytes.");

    [DoesNotReturn]
    private static void ThrowInvalid2D(long destinationPitch, long sourcePitch, long widthBytes, long height) =>
        throw new ArgumentException(
            $"Invalid 2D copy: {widthBytes} bytes x {height} rows with pitches {sourcePitch} (source) and {destinationPitch} (destination); " +
            "both addresses must be set and each pitch must be at least the row width.");

    [DoesNotReturn]
    private static void ThrowShapeMismatch() =>
        throw new ArgumentException("Source and destination images must have the same size and pixel format.");
}
