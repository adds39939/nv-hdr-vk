using System.Diagnostics;
using NvHdrVk.Cuda.Tests.Support;

namespace NvHdrVk.Cuda.Tests;

/// <summary>
/// A disposed stream's handle is zero, which the driver reads as the legacy default stream: work enqueued through a
/// disposed stream would silently run there. Every call that takes a stream must throw instead. A destroyed event is
/// worse: the driver was seen to spin for about a minute on one and then crash the process.
/// </summary>
[Collection(GpuSerialDefinition.Name)]
[Trait("Category", "Gpu")]
public class DisposedStreamTests
{
    private const int Width = 64;
    private const int Height = 40;

    [Fact]
    public unsafe void Every_call_that_takes_a_disposed_stream_throws_and_nothing_runs_on_the_default_stream()
    {
        var context = Hardware.Need();
        using var target = Hardware.Image(context, Width, Height);
        using var other = Hardware.Image(context, Width, Height);
        using var pinned = CudaPinnedBuffer.Allocate(context, Width * Height * 4);
        using var e = CudaEvent.Create(context);
        using var timer = CudaSpanTimer.Create(context);
        using var ring = CudaSpanTimerRing.Create(context, 4);
        var image = target.AsImage();
        var host = new uint[Width * Height];
        var stream = CudaStream.Create(context);
        stream.Dispose();
        Assert.True(stream.IsDisposed);

        Assert.Throws<ObjectDisposedException>(() => stream.Handle);
        Assert.Throws<ObjectDisposedException>(() => e.Record(stream));
        Assert.Throws<ObjectDisposedException>(() => timer.Begin(stream));
        Assert.Throws<ObjectDisposedException>(() => ring.Begin(stream));
        Assert.Throws<ObjectDisposedException>(() => stream.Wait(e));
        Assert.Throws<ObjectDisposedException>(() => stream.Synchronize());
        Assert.Throws<ObjectDisposedException>(() => stream.IsIdle);
        Assert.Throws<ObjectDisposedException>(() => stream.CopyAsync(other.Address, target.Address, 4));
        Assert.Throws<ObjectDisposedException>(() => stream.CopyImageAsync(image, other.AsImage()));
        Assert.Throws<ObjectDisposedException>(() => stream.Copy2DAsync(other.Address, 256, target.Address, 256, 256, 2));
        Assert.Throws<ObjectDisposedException>(() => stream.CopyImageToHost(image, host));
        Assert.Throws<ObjectDisposedException>(() => stream.CopyImageFromHost(host, image));
        Assert.Throws<ObjectDisposedException>(() => stream.CopyFromHost<uint>(host, target.Address));
        Assert.Throws<ObjectDisposedException>(() => stream.CopyToHost<uint>(target.Address, host));
        Assert.Throws<ObjectDisposedException>(() => stream.CopyFromHostAsync(target.Address, pinned.HostPointer, 4));
        Assert.Throws<ObjectDisposedException>(() => stream.CopyToHostAsync(pinned.HostPointer, target.Address, 4));
        Assert.Throws<ObjectDisposedException>(() => stream.Copy2DFromHostAsync(target.Address, 256, pinned.HostPointer, 256, 256, 2));
        Assert.Throws<ObjectDisposedException>(() => stream.Copy2DToHostAsync(pinned.HostPointer, 256, target.Address, 256, 256, 2));
        Assert.Throws<ObjectDisposedException>(() => stream.MemsetAsync(target.Address, 1, 4));
        Assert.Throws<ObjectDisposedException>(() => stream.FillImageAsync(image, 1));
        Assert.Throws<ObjectDisposedException>(() => CudaExternalSemaphore.SignalMany(stream, new CudaExternalSemaphore[1], [1ul]));
        Assert.Throws<ObjectDisposedException>(() => CudaExternalSemaphore.WaitMany(stream, new CudaExternalSemaphore[1], [1ul]));

        // The failed calls left the timers usable, and nothing reached the default stream.
        using var live = CudaStream.Create(context);
        ring.Begin(live);
        ring.End(live);
        timer.Begin(live);
        timer.End(live);
        context.Synchronize();
        Assert.All(Hardware.Read(live, image), p => Assert.Equal(0u, p));
        Assert.All(Hardware.Read(live, other.AsImage()), p => Assert.Equal(0u, p));
        Assert.True(e.IsComplete);
        Assert.True(ring.TryRead(out _));
        Assert.True(timer.TryGetElapsedNanoseconds(out _));

        // A full ring times nothing, and still refuses a disposed stream rather than counting a span on it.
        for (var i = 0; i < ring.Capacity; i++)
        {
            ring.Begin(live);
            ring.End(live);
        }

        Assert.Throws<ObjectDisposedException>(() => ring.Begin(stream));
        Assert.Throws<ArgumentNullException>(() => ring.Begin(null!));
        ring.Begin(live);
        ring.End(live);
        Assert.Equal(1, ring.Dropped);
    }

    [Fact]
    public void A_disposed_event_is_refused_wherever_it_is_taken_before_it_reaches_the_driver()
    {
        var context = Hardware.Need();
        using var stream = CudaStream.Create(context);
        using var other = CudaEvent.CreateForTiming(context);
        var e = CudaEvent.CreateForTiming(context);
        e.Dispose();

        var clock = Stopwatch.StartNew();
        Assert.Throws<ObjectDisposedException>(() => e.Handle);
        Assert.Throws<ObjectDisposedException>(() => stream.Wait(e));
        Assert.Throws<ObjectDisposedException>(() => e.Record(stream));
        Assert.Throws<ObjectDisposedException>(() => e.IsComplete);
        Assert.Throws<ObjectDisposedException>(() => e.Synchronize());
        Assert.Throws<ObjectDisposedException>(() => CudaEvent.TryGetElapsedNanoseconds(e, other, out _));
        Assert.Throws<ObjectDisposedException>(() => CudaEvent.TryGetElapsedNanoseconds(other, e, out _));
        Assert.Throws<ObjectDisposedException>(() => CudaEvent.ElapsedNanoseconds(other, e));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(1), $"took {clock.Elapsed}");
        Assert.Equal(0, stream.EventWaits);
        stream.Synchronize();
    }
}
