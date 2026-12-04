using System.Diagnostics;
using NvHdrVk.Cuda.Tests.Support;

namespace NvHdrVk.Cuda.Tests;

/// <summary>
/// Events and span timers. A span starts when the stream reaches <c>Begin</c>; on an idle stream that is at once, so
/// host time spent enqueueing the work would count. Each measured span therefore starts behind <see cref="Busy"/>
/// blocks of <see cref="GpuLoad"/>, which keep the stream busy until the host has enqueued everything. A span is
/// expected to take at least what its blocks must (<see cref="GpuLoad.MinimumNanoseconds"/>) and at most the host time
/// of the whole test less what the blocks in front of it must.
/// </summary>
[Collection(GpuSerialDefinition.Name)]
[Trait("Category", "Gpu")]
public class EventTests
{
    /// <summary>Blocks in front of a span: 20 ms at the very least, about 45 ms on an RTX 5090.</summary>
    private const int Busy = 40;

    private static long Nanoseconds(long from, long to) => (long)Stopwatch.GetElapsedTime(from, to).TotalNanoseconds;

    [Fact]
    public void Events_report_completion_and_elapsed_gpu_time()
    {
        var context = Hardware.Need();
        const int Blocks = 40;
        using var load = new GpuLoad(context);
        using var stream = CudaStream.Create(context);
        using var start = CudaEvent.CreateForTiming(context);
        using var end = CudaEvent.CreateForTiming(context);
        Assert.True(start.TimingEnabled);

        var began = Stopwatch.GetTimestamp();
        load.Enqueue(stream, Busy);
        start.Record(stream);
        load.Enqueue(stream, Blocks);
        end.Record(stream);
        Assert.False(end.IsComplete);
        Assert.False(CudaEvent.TryGetElapsedNanoseconds(start, end, out _));
        Assert.Equal(CudaResult.ErrorNotReady, Assert.Throws<CudaException>(() => CudaEvent.ElapsedNanoseconds(start, end)).Result);

        end.Synchronize();
        var whole = Nanoseconds(began, Stopwatch.GetTimestamp());
        Assert.True(end.IsComplete);
        Assert.True(start.IsComplete);
        Assert.InRange(CudaEvent.ElapsedNanoseconds(start, end), GpuLoad.MinimumNanoseconds(Blocks), whole - GpuLoad.MinimumNanoseconds(Busy));
    }

    /// <summary>
    /// The one duration the host knows exactly without a kernel: on an idle stream an event completes as soon as it is
    /// recorded, so the time between two of them is the time the host let pass between the records.
    /// </summary>
    [Fact]
    public void Elapsed_time_on_an_idle_stream_is_the_host_time_between_the_records()
    {
        var context = Hardware.Need();
        const long Tolerance = 200_000;
        using var stream = CudaStream.Create(context);
        using var start = CudaEvent.CreateForTiming(context);
        using var end = CudaEvent.CreateForTiming(context);

        var before = Stopwatch.GetTimestamp();
        start.Record(stream);
        start.Synchronize();
        var started = Stopwatch.GetTimestamp();
        Thread.Sleep(20);
        var ending = Stopwatch.GetTimestamp();
        end.Record(stream);
        end.Synchronize();
        var after = Stopwatch.GetTimestamp();

        Assert.True(CudaEvent.TryGetElapsedNanoseconds(start, end, out var elapsed));
        Assert.InRange(elapsed, Nanoseconds(started, ending) - Tolerance, Nanoseconds(before, after) + Tolerance);
        Assert.Equal(elapsed, CudaEvent.ElapsedNanoseconds(start, end));
    }

    [Fact]
    public void Synchronisation_events_have_no_timing()
    {
        var context = Hardware.Need();
        using var stream = CudaStream.Create(context);
        using var a = CudaEvent.Create(context);
        using var b = CudaEvent.Create(context);
        Assert.False(a.TimingEnabled);
        Assert.True(a.IsComplete); // never recorded
        Assert.NotEqual(a.Handle, b.Handle);

        a.Record(stream);
        b.Record(stream);
        stream.Synchronize();
        Assert.True(b.IsComplete);
        var error = Assert.Throws<CudaException>(() => CudaEvent.ElapsedNanoseconds(a, b));
        Assert.Equal(CudaResult.ErrorInvalidHandle, error.Result);
        Assert.Equal("cuEventElapsedTime", error.Function);
    }

    [Fact]
    public void A_span_timer_reads_nothing_until_its_span_has_finished()
    {
        var context = Hardware.Need();
        const int Blocks = 30;
        using var load = new GpuLoad(context);
        using var stream = CudaStream.Create(context);
        using var timer = CudaSpanTimer.Create(context);
        Assert.False(timer.TryGetElapsedNanoseconds(out _));
        Assert.Throws<InvalidOperationException>(() => timer.End(stream));
        Assert.Throws<InvalidOperationException>(() => timer.WaitElapsedNanoseconds());

        var began = Stopwatch.GetTimestamp();
        load.Enqueue(stream, Busy);
        timer.Begin(stream);
        Assert.Throws<InvalidOperationException>(() => timer.WaitElapsedNanoseconds());
        load.Enqueue(stream, Blocks);
        timer.End(stream);
        Assert.False(stream.IsIdle);
        Assert.False(timer.TryGetElapsedNanoseconds(out _));
        var ns = timer.WaitElapsedNanoseconds();
        var whole = Nanoseconds(began, Stopwatch.GetTimestamp());
        Assert.InRange(ns, GpuLoad.MinimumNanoseconds(Blocks), whole - GpuLoad.MinimumNanoseconds(Busy));
        Assert.True(timer.TryGetElapsedNanoseconds(out var again));
        Assert.Equal(ns, again);
        Assert.True(stream.IsIdle);
    }

    [Fact]
    public void Span_timer_ring_reads_spans_in_order_and_counts_drops()
    {
        var context = Hardware.Need();
        using var load = new GpuLoad(context);
        using var stream = CudaStream.Create(context);
        using var ring = CudaSpanTimerRing.Create(context, 4);
        Assert.Equal(4, ring.Capacity);
        Assert.False(ring.TryRead(out _));

        // Spans far enough apart (2 : 12 : 6) that their order shows in their lengths.
        int[] blocks = [2, 12, 6];
        load.Enqueue(stream, Busy);
        foreach (var count in blocks)
        {
            ring.Begin(stream);
            load.Enqueue(stream, count);
            ring.End(stream);
        }

        Assert.False(ring.TryRead(out _));
        stream.Synchronize();
        var spans = new long[blocks.Length];
        for (var i = 0; i < blocks.Length; i++)
        {
            Assert.True(ring.TryRead(out spans[i]));
            Assert.True(spans[i] >= GpuLoad.MinimumNanoseconds(blocks[i]), $"span {i} of {blocks[i]} blocks took {spans[i]} ns");
        }

        Assert.True(spans[0] < spans[2] && spans[2] < spans[1], $"spans of 2, 12 and 6 blocks took {spans[0]}, {spans[1]} and {spans[2]} ns");
        Assert.False(ring.TryRead(out _));

        for (var i = 0; i < 6; i++)
        {
            ring.Begin(stream);
            ring.End(stream);
        }

        stream.Synchronize();
        Assert.Equal(2, ring.Dropped);
        var read = 0;
        while (ring.TryRead(out _))
        {
            read++;
        }

        Assert.Equal(4, read);
        Assert.Throws<InvalidOperationException>(() => ring.End(stream));
        ring.Begin(stream);
        Assert.Throws<InvalidOperationException>(() => ring.Begin(stream));
        ring.Abort();
        ring.Begin(stream);
        ring.End(stream);
        stream.Synchronize();
        Assert.True(ring.TryRead(out _));
        Assert.False(ring.TryRead(out _));
        Assert.Equal(2, ring.Dropped);
    }

    [Fact]
    public void Span_timer_ring_keeps_unread_spans_and_drops_new_ones_when_full()
    {
        var context = Hardware.Need();
        using var load = new GpuLoad(context);
        using var stream = CudaStream.Create(context);
        using var ring = CudaSpanTimerRing.Create(context, 2);

        // The third span has nothing in it: had it replaced either of the first two, that one would read far too short.
        int[] blocks = [4, 12, 0];
        load.Enqueue(stream, Busy);
        foreach (var count in blocks)
        {
            ring.Begin(stream);
            load.Enqueue(stream, count);
            ring.End(stream);
        }

        stream.Synchronize();
        Assert.Equal(1, ring.Dropped);
        Assert.True(ring.TryRead(out var first));
        Assert.True(ring.TryRead(out var second));
        Assert.False(ring.TryRead(out _));
        Assert.True(first >= GpuLoad.MinimumNanoseconds(blocks[0]), $"the first span took {first} ns");
        Assert.True(second >= GpuLoad.MinimumNanoseconds(blocks[1]), $"the second span took {second} ns");
        Assert.True(first < second, $"spans of 4 and 12 blocks took {first} and {second} ns");
    }

    [Fact]
    public void Span_timer_ring_refuses_fewer_than_two_spans()
    {
        var context = Hardware.Need();
        Assert.Throws<ArgumentOutOfRangeException>(() => CudaSpanTimerRing.Create(context, 1));
        using var ring = CudaSpanTimerRing.Create(context);
        Assert.Equal(16, ring.Capacity);
    }

    [Fact]
    public void Span_timer_ring_is_safe_with_a_writer_and_a_reader_thread()
    {
        var context = Hardware.Need();
        const int Spans = 20_000;
        using var stream = CudaStream.Create(context);
        using var ring = CudaSpanTimerRing.Create(context, 8);
        long read = 0;
        var writing = 1;
        Exception? failure = null;
        var reader = new Thread(() =>
        {
            try
            {
                while (true)
                {
                    if (ring.TryRead(out var ns))
                    {
                        Assert.InRange(ns, 0, 1_000_000_000);
                        read++;
                    }
                    else if (Volatile.Read(ref writing) == 0)
                    {
                        // The writer has finished and synchronised: whatever is left is complete.
                        while (ring.TryRead(out _))
                        {
                            read++;
                        }

                        return;
                    }
                    else
                    {
                        Thread.Yield();
                    }
                }
            }
            catch (Exception e)
            {
                failure = e;
            }
        });
        reader.Start();
        for (var i = 0; i < Spans; i++)
        {
            ring.Begin(stream);
            ring.End(stream);
            if (i % 512 == 0)
            {
                stream.Synchronize();
            }
        }

        stream.Synchronize();
        Volatile.Write(ref writing, 0);
        reader.Join();
        Assert.Null(failure);
        Assert.Equal(Spans, read + ring.Dropped);
        Assert.True(read > 0);
    }
}
