using NvHdrVk.Core.Conversion;
using NvHdrVk.Cuda.Tests.Support;

namespace NvHdrVk.Cuda.Tests;

/// <summary>
/// Hot-path rule: per-frame calls allocate nothing. The measurement runs in the serial collection, after every
/// parallel test, so nothing else in the process allocates (and triggers collections) while it reads the thread's
/// allocation counter. With non-concurrent GC in this test project (see <see cref="GcConfigurationTests"/>)
/// <see cref="GC.GetAllocatedBytesForCurrentThread"/> is exact.
/// </summary>
[Collection(GpuSerialDefinition.Name)]
[Trait("Category", "Gpu")]
public class AllocationTests
{
    private const int Windows = 3;
    private const int CallsPerWindow = 500;
    private const int Width = 640;
    private const int Height = 360;

    private static long _sink;

    /// <summary>
    /// Bytes this thread allocates over <see cref="Windows"/> calls of <paramref name="window"/> after a warm-up call:
    /// the total, so an allocation in any one window counts.
    /// </summary>
    private static long Measure(Action window)
    {
        window();
        long total = 0;
        for (var k = 0; k < Windows; k++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            window();
            total += GC.GetAllocatedBytesForCurrentThread() - before;
        }

        return total;
    }

    /// <summary>The measurement itself must be able to see an allocation, or the zero below means nothing. Needs no GPU.</summary>
    [Fact]
    public void The_measurement_sees_an_allocation()
    {
        Assert.True(Measure(static () => GC.KeepAlive(new byte[64])) >= Windows * 64);
        Assert.Equal(0, Measure(static () => _sink++));
    }

    /// <summary>
    /// Everything a frame may call. Signals and waits on external semaphores are missing: they need a semaphore a
    /// Vulkan device exported, and InteropValidationTests has them.
    /// </summary>
    [Fact]
    public unsafe void Copies_fills_events_and_timers_allocate_nothing()
    {
        var context = Hardware.Need();
        using var stream = CudaStream.Create(context);
        using var other = CudaStream.Create(context, CudaStreamPriority.High);
        using var a = Hardware.Image(context, Width, Height, PixelFormat.A2B10G10R10Unorm);
        using var b = Hardware.Image(context, Width, Height, PixelFormat.A2B10G10R10Unorm);
        using var c = Hardware.Image(context, Width, Height);
        using var pinned = CudaPinnedBuffer.Allocate(context, 4096);
        using var e = CudaEvent.Create(context);
        using var ring = CudaSpanTimerRing.Create(context, 8);
        using var timer = CudaSpanTimer.Create(context);
        var ia = a.AsImage();
        var ib = b.AsImage();
        var ic = c.AsImage();
        var waitsBefore = other.EventWaits;
        long spans = 0;

        var allocated = Measure(() =>
        {
            for (var i = 0; i < CallsPerWindow; i++)
            {
                timer.Begin(stream);
                ring.Begin(stream);
                stream.CopyImageAsync(ia, ib);
                stream.FillImageAsync(ic, (uint)i);
                stream.CopyAsync(b.Address, a.Address, 4096);
                stream.MemsetAsync(c.Address, 0, 4096);
                stream.CopyFromHostAsync(a.Address, pinned.HostPointer, pinned.SizeBytes);
                stream.CopyToHostAsync(pinned.HostPointer, a.Address, pinned.SizeBytes);
                ring.End(stream);
                timer.End(stream);
                e.Record(stream);
                other.Wait(e);
                e.Record(other);
                _sink += (e.IsComplete ? 1 : 0) + (stream.IsIdle ? 1 : 0) + (context.IsCurrent ? 1 : 0);
                _ = timer.TryGetElapsedNanoseconds(out _);
                if (ring.TryRead(out _))
                {
                    spans++;
                }

                context.EnsureCurrent();
            }

            other.Synchronize();
            stream.Synchronize();
            while (ring.TryRead(out _))
            {
                spans++;
            }
        });

        Assert.True(spans > 0);
        Assert.Equal(0, allocated);
        Assert.Equal((Windows + 1) * CallsPerWindow, other.EventWaits - waitsBefore);
    }
}
