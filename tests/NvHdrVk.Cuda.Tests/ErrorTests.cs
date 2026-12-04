using NvHdrVk.Core.Conversion;
using NvHdrVk.Cuda.Tests.Support;

namespace NvHdrVk.Cuda.Tests;

/// <summary>Failures surface as clear exceptions and leave the context usable (none of these is a sticky error).</summary>
[Collection(GpuSerialDefinition.Name)]
[Trait("Category", "Gpu")]
public class ErrorTests
{
    [Fact]
    public void Invalid_sizes_are_rejected_before_or_by_the_driver()
    {
        var context = Hardware.Need();
        Assert.Throws<ArgumentOutOfRangeException>(() => CudaDeviceBuffer.Allocate(context, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => CudaDeviceBuffer.Allocate(context, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => CudaDeviceBuffer.AllocateImage(context, 0, 10, PixelFormat.Rgba8Unorm));
        Assert.Throws<ArgumentOutOfRangeException>(() => CudaDeviceBuffer.AllocateImage(context, 10, -10, PixelFormat.Rgba8Unorm));
        Assert.Throws<ArgumentOutOfRangeException>(() => CudaDeviceBuffer.AllocateImage(context, 10, 10, PixelFormat.Unknown));
        Assert.Throws<ArgumentOutOfRangeException>(() => CudaPinnedBuffer.Allocate(context, 0));
        var oom = Assert.Throws<CudaException>(() => CudaDeviceBuffer.Allocate(context, 1L << 50));
        Assert.Equal(CudaResult.ErrorOutOfMemory, oom.Result);
        Assert.Equal("cuMemAlloc_v2", oom.Function);
        Assert.StartsWith("cuMemAlloc_v2: CUDA_ERROR_OUT_OF_MEMORY", oom.Message, StringComparison.Ordinal);

        using var buffer = CudaDeviceBuffer.Allocate(context, 64 * 64 * 4);
        Assert.Equal(buffer.Address + 256, buffer.AsImage(64, 63, PixelFormat.Rgba8Unorm, 256, offset: 256).Address);
        Assert.Throws<ArgumentException>(() => buffer.AsImage(64, 65, PixelFormat.Rgba8Unorm, 256)); // past the end
        Assert.Throws<ArgumentException>(() => buffer.AsImage(64, 64, PixelFormat.Rgba8Unorm, 252)); // pitch below a row
        Assert.Throws<ArgumentException>(() => buffer.AsImage(64, 63, PixelFormat.Rgba8Unorm, 256, offset: 2)); // misaligned
        Assert.Throws<ArgumentException>(() => buffer.AsImage(64, 64, PixelFormat.Rgba8Unorm, 256, offset: 4)); // shifted past the end
        Assert.Throws<ArgumentOutOfRangeException>(() => buffer.AsImage(64, 63, PixelFormat.Rgba8Unorm, 256, offset: -4));
        Assert.Throws<InvalidOperationException>(() => buffer.AsImage()); // a linear buffer has no shape of its own

        using var stream = CudaStream.Create(context);
        Assert.Throws<ArgumentException>(() => stream.CopyAsync(buffer.Address, buffer.Address, 0));
        Assert.Throws<ArgumentException>(() => stream.CopyAsync(0, buffer.Address, 4));
        Assert.Throws<ArgumentException>(() => stream.MemsetAsync(0, 1, 4));
        Assert.Throws<ArgumentException>(() => stream.MemsetAsync(buffer.Address, 1, 0));
        Assert.Throws<ArgumentException>(() => stream.Copy2DAsync(buffer.Address, 16, buffer.Address, 256, 32, 4)); // pitch below the row
        Assert.Throws<ArgumentException>(() => stream.Copy2DAsync(buffer.Address, 256, 0, 256, 32, 4));
        Assert.Throws<ArgumentException>(() => stream.Copy2DAsync(buffer.Address, 256, buffer.Address, 256, 32, 0));
        var invalidCopy = Assert.Throws<CudaException>(() => stream.CopyAsync(buffer.Address, buffer.Address, buffer.SizeBytes * 4));
        Assert.Equal(CudaResult.ErrorInvalidValue, invalidCopy.Result);
        Assert.Equal("cuMemcpyAsync", invalidCopy.Function);
        Hardware.AssertStillWorks(context);
    }

    [Fact]
    public void Disposed_objects_throw_object_disposed()
    {
        var context = Hardware.Need();
        var stream = CudaStream.Create(context);
        var e = CudaEvent.Create(context);
        var buffer = CudaDeviceBuffer.AllocateImage(context, 16, 16, PixelFormat.Rgba8Unorm);
        var pinned = CudaPinnedBuffer.Allocate(context, 4096);
        stream.Dispose();
        e.Dispose();
        buffer.Dispose();
        pinned.Dispose();
        stream.Dispose();
        Assert.True(stream.IsDisposed);
        Assert.True(buffer.IsDisposed);
        Assert.Throws<ObjectDisposedException>(() => stream.Synchronize());
        Assert.Throws<ObjectDisposedException>(() => _ = e.IsComplete);
        Assert.Throws<ObjectDisposedException>(() => buffer.AsImage());
        Assert.Throws<ObjectDisposedException>(() => buffer.AsImage(16, 16, PixelFormat.Rgba8Unorm, 64));
        Assert.Throws<ObjectDisposedException>(() => pinned.AsImage(16, 16, PixelFormat.Rgba8Unorm, 64));
        Assert.Throws<ObjectDisposedException>(() => pinned.AsSpan<byte>().Length);
        Assert.Throws<ObjectDisposedException>(() => CudaStream.Create(DisposedContext()));
        Assert.Throws<ObjectDisposedException>(() => CudaEvent.Create(DisposedContext()));
        Assert.Throws<ObjectDisposedException>(() => DisposedContext().Synchronize());
        Assert.Throws<ObjectDisposedException>(() => DisposedContext().MemoryInfo);
        Assert.Throws<ObjectDisposedException>(() => DisposedContext().StreamPriorityRange);
    }

    private static CudaContext DisposedContext()
    {
        var context = CudaContext.RetainPrimary(0);
        context.Dispose();
        return context;
    }
}
