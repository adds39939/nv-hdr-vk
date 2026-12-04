using NvHdrVk.Core.Conversion;

namespace NvHdrVk.Cuda.Tests;

/// <summary>
/// Arguments that are refused before any driver call. These run everywhere, on a machine without the driver library
/// too: reaching the driver there would fail differently.
/// </summary>
public unsafe class ArgumentTests
{
    [Fact]
    public void A_null_context_is_refused_before_anything_is_created()
    {
        Assert.Throws<ArgumentNullException>(() => CudaStream.Create(null!));
        Assert.Throws<ArgumentNullException>(() => CudaStream.CreateWithPriority(null!, 0));
        Assert.Throws<ArgumentNullException>(() => CudaEvent.Create(null!));
        Assert.Throws<ArgumentNullException>(() => CudaEvent.CreateForTiming(null!));
        Assert.Throws<ArgumentNullException>(() => CudaSpanTimer.Create(null!));
        Assert.Throws<ArgumentNullException>(() => CudaSpanTimerRing.Create(null!));
        Assert.Throws<ArgumentNullException>(() => CudaDeviceBuffer.Allocate(null!, 4096));
        Assert.Throws<ArgumentNullException>(() => CudaDeviceBuffer.AllocateImage(null!, 16, 16, PixelFormat.Rgba8Unorm));
        Assert.Throws<ArgumentNullException>(() => CudaPinnedBuffer.Allocate(null!, 4096));
        Assert.Throws<ArgumentNullException>(() => CudaHostRegistration.Register(null!, (void*)4096, 4096));
    }

    [Fact]
    public void Imports_refuse_a_null_context_before_they_touch_the_descriptor()
    {
        Assert.Throws<ArgumentNullException>(() => CudaExternalMemory.ImportOpaqueFd(null!, 3, 4096, dedicated: false));
        Assert.Throws<ArgumentNullException>(() => CudaExternalMemory.ImportOpaqueWin32(null!, 1, 4096, dedicated: true));
        Assert.Throws<ArgumentNullException>(() => CudaExternalSemaphore.ImportTimelineFd(null!, 3));
        Assert.Throws<ArgumentNullException>(() => CudaExternalSemaphore.ImportBinaryFd(null!, 3));
        Assert.Throws<ArgumentNullException>(() => CudaExternalSemaphore.ImportTimelineWin32(null!, 1));
    }

    [Fact]
    public void A_null_stream_or_event_is_refused()
    {
        Assert.Throws<ArgumentNullException>(() => CudaExternalSemaphore.SignalMany(null!, new CudaExternalSemaphore[1], [1ul]));
        Assert.Throws<ArgumentNullException>(() => CudaExternalSemaphore.WaitMany(null!, new CudaExternalSemaphore[1], [1ul]));
        Assert.Throws<ArgumentNullException>(() => CudaEvent.TryGetElapsedNanoseconds(null!, null!, out _));
        Assert.Throws<ArgumentNullException>(() => CudaEvent.ElapsedNanoseconds(null!, null!));
    }

    [Fact]
    public void A_device_uuid_needs_sixteen_bytes()
    {
        var error = Assert.Throws<ArgumentOutOfRangeException>(() => default(CudaDevice).CopyUuid(new byte[15]));
        Assert.Equal("destination", error.ParamName);
    }
}
