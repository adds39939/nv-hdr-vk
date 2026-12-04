using NvHdrVk.Core.Conversion;
using NvHdrVk.Cuda.Tests.Support;

namespace NvHdrVk.Cuda.Tests;

[Collection(GpuSerialDefinition.Name)]
[Trait("Category", "Gpu")]
public class DisposalTests
{
    [Fact]
    public void Disposing_the_context_first_keeps_children_usable_until_they_are_disposed()
    {
        Hardware.Need();
        var context = CudaContext.RetainPrimary(0);
        var stream = CudaStream.Create(context);
        var buffer = CudaDeviceBuffer.AllocateImage(context, 64, 32, PixelFormat.Rgba8Unorm);
        var e = CudaEvent.Create(context);
        var timer = CudaSpanTimer.Create(context);
        var pinned = CudaPinnedBuffer.Allocate(context, 4096);
        Assert.Equal(7, context.ReferenceCount); // its own, and one each for the stream, buffer, event, two timer events and pinned buffer

        context.Dispose();
        Assert.True(context.IsDisposed);
        Assert.NotEqual(0, context.Handle); // still retained by its children
        Assert.Throws<ObjectDisposedException>(() => CudaStream.Create(context));

        timer.Begin(stream);
        stream.FillImageAsync(buffer.AsImage(), 0x04040404);
        timer.End(stream);
        e.Record(stream);
        e.Synchronize();
        var pixels = new uint[64 * 32];
        stream.CopyImageToHost(buffer.AsImage(), pixels);
        Assert.All(pixels, p => Assert.Equal(0x04040404u, p));
        Assert.True(timer.TryGetElapsedNanoseconds(out _));

        timer.Dispose();
        buffer.Dispose();
        e.Dispose();
        stream.Dispose();
        Assert.NotEqual(0, context.Handle);
        pinned.Dispose();
        Assert.Equal(0, context.Handle); // the last child released the primary context reference
        Assert.Equal(0, context.ReferenceCount);
        Assert.Throws<ObjectDisposedException>(context.MakeCurrent);
        Assert.Throws<ObjectDisposedException>(context.EnsureCurrent);
        Assert.False(context.IsCurrent);
    }

    [Fact]
    public void Children_disposed_in_any_order_twice_is_harmless()
    {
        Hardware.Need();
        using var context = CudaContext.RetainPrimary(0);
        var objects = new List<IDisposable>
        {
            CudaStream.Create(context),
            CudaEvent.CreateForTiming(context),
            CudaDeviceBuffer.Allocate(context, 1024),
            CudaPinnedBuffer.Allocate(context, 1024),
            CudaSpanTimer.Create(context),
            CudaSpanTimerRing.Create(context, 4),
        };
        objects.Reverse();
        foreach (var o in objects)
        {
            o.Dispose();
            o.Dispose();
        }

        Assert.NotEqual(0, context.Handle);
        Assert.Equal(1, context.ReferenceCount);
        context.Dispose();
        context.Dispose();
        Assert.Equal(0, context.ReferenceCount);
    }
}
