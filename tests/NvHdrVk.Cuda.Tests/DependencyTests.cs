using NvHdrVk.Cuda.Tests.Support;

namespace NvHdrVk.Cuda.Tests;

/// <summary>
/// The dependency mechanism between streams: one stream records a CUDA event after its work, another waits on it
/// GPU-side (<see cref="CudaStream.Wait(CudaEvent)"/>) and nothing blocks on the host. Each test makes the other
/// stream slow on purpose (<see cref="GpuLoad"/>), so that without the dependency the waiting stream would run first;
/// the control runs prove that it really does. Serial: with many streams alive in parallel tests, two streams can
/// share one of the GPU's hardware work queues, which orders them as a side effect and hides the race in the controls.
/// </summary>
[Collection(GpuSerialDefinition.Name)]
[Trait("Category", "Gpu")]
public class DependencyTests
{
    private const int Width = 256;
    private const int Height = 144;

    /// <summary>Blocks that hold a stream up for 25 ms at the very least, about 55 ms on an RTX 5090.</summary>
    private const int Slow = 48;

    private const uint Old = 0x11111111;
    private const uint New = 0x22222222;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_reader_waits_for_what_another_stream_is_still_writing(bool withWait)
    {
        var context = Hardware.Need();
        using var load = new GpuLoad(context);
        using var producer = CudaStream.Create(context);
        using var consumer = CudaStream.Create(context);
        using var input = Hardware.Image(context, Width, Height);
        using var output = Hardware.Image(context, Width, Height);
        using var written = CudaEvent.Create(context);

        // Producer: slow, then writes the input and records the event, as an upload would.
        load.Enqueue(producer, Slow);
        producer.FillImageAsync(input.AsImage(), New);
        written.Record(producer);

        if (withWait)
        {
            consumer.Wait(written);
        }

        consumer.CopyImageAsync(input.AsImage(), output.AsImage());
        var seen = Hardware.Read(consumer, output.AsImage());
        producer.Synchronize();

        // Control: without the dependency the consumer copied the still-empty input.
        var expected = withWait ? New : 0u;
        Assert.True(seen.All(p => p == expected), $"the consumer saw 0x{seen.FirstOrDefault(p => p != expected):x8}, not 0x{expected:x8}");
        Assert.Equal(withWait ? 1 : 0, consumer.EventWaits);
        Assert.All(Hardware.Read(producer, input.AsImage()), p => Assert.Equal(New, p));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_writer_waits_for_the_reader_to_release_its_target(bool withWait)
    {
        var context = Hardware.Need();
        using var load = new GpuLoad(context);
        using var writer = CudaStream.Create(context);
        using var consumer = CudaStream.Create(context);
        using var slot = Hardware.Image(context, Width, Height);
        using var shown = Hardware.Image(context, Width, Height);
        using var released = CudaEvent.Create(context);
        using var done = CudaEvent.Create(context);
        writer.FillImageAsync(slot.AsImage(), Old); // the picture the consumer is about to show
        writer.Synchronize();

        // Consumer: slow, then reads the slot (as a present pass would) and releases it.
        load.Enqueue(consumer, Slow);
        consumer.CopyImageAsync(slot.AsImage(), shown.AsImage());
        released.Record(consumer);

        if (withWait)
        {
            writer.Wait(released);
        }

        writer.FillImageAsync(slot.AsImage(), New);
        done.Record(writer);
        done.Synchronize();
        consumer.Synchronize();

        Assert.All(Hardware.Read(writer, slot.AsImage()), p => Assert.Equal(New, p));

        // Control: without the dependency the writer overwrote the slot before the consumer read it.
        var expected = withWait ? Old : New;
        var seen = Hardware.Read(writer, shown.AsImage());
        Assert.True(seen.All(p => p == expected), $"the consumer saw 0x{seen.FirstOrDefault(p => p != expected):x8}, not 0x{expected:x8}");
    }

    /// <summary>
    /// A pipelined run with no host waits between frames: a source stream writes frame i into history slot i % 3 and
    /// records that slot's event; a worker stream waits for the slots of frames i - 1 and i and copies both into
    /// output i. The source in turn waits on the worker's event before it reuses a history slot (the write-after-read
    /// direction).
    /// </summary>
    [Fact]
    public void Pipelined_frames_with_per_slot_events_all_come_out_right()
    {
        var context = Hardware.Need();
        const int Frames = 12;
        using var load = new GpuLoad(context);
        using var source = CudaStream.Create(context);
        using var worker = CudaStream.Create(context, CudaStreamPriority.High);
        var history = new CudaDeviceBuffer[3];
        var written = new CudaEvent[3];
        var outputs = new CudaDeviceBuffer[Frames];
        var consumed = new CudaEvent[Frames];
        try
        {
            for (var i = 0; i < 3; i++)
            {
                history[i] = Hardware.Image(context, Width, Height);
                written[i] = CudaEvent.Create(context);
            }

            for (var i = 0; i < Frames; i++)
            {
                outputs[i] = Hardware.Image(context, Width, Height * 2); // frame i - 1 above frame i
                consumed[i] = CudaEvent.Create(context);
            }

            for (var i = 0; i < Frames; i++)
            {
                var slot = i % 3;
                if (i >= 3)
                {
                    // The slot was last read for output i - 2 (frames i - 3 and i - 2).
                    source.Wait(consumed[i - 2]);
                }

                load.Enqueue(source, 2);
                source.FillImageAsync(history[slot].AsImage(), Pixel(i));
                written[slot].Record(source);
                if (i == 0)
                {
                    continue;
                }

                var previousSlot = (i - 1) % 3;
                var output = outputs[i];
                worker.Wait(written[previousSlot]);
                worker.Wait(written[slot]);
                worker.CopyImageAsync(history[previousSlot].AsImage(), output.AsImage(Width, Height, output.Format, output.PitchBytes));
                worker.CopyImageAsync(history[slot].AsImage(), output.AsImage(Width, Height, output.Format, output.PitchBytes, offset: (long)Height * output.PitchBytes));
                consumed[i].Record(worker);
            }

            worker.Synchronize();
            source.Synchronize();
            for (var i = 1; i < Frames; i++)
            {
                var pixels = Hardware.Read(source, outputs[i].AsImage());
                var upper = pixels.AsSpan(0, Width * Height);
                var lower = pixels.AsSpan(Width * Height);
                Assert.True(upper.Count(Pixel(i - 1)) == upper.Length, $"output {i}: the upper half starts with 0x{upper[0]:x8}, not frame {i - 1}");
                Assert.True(lower.Count(Pixel(i)) == lower.Length, $"output {i}: the lower half starts with 0x{lower[0]:x8}, not frame {i}");
            }
        }
        finally
        {
            foreach (var buffer in history.Concat(outputs))
            {
                buffer?.Dispose();
            }

            foreach (var e in written.Concat(consumed))
            {
                e?.Dispose();
            }
        }

        static uint Pixel(int frame) => 0x01010101u * (uint)(frame + 1);
    }
}
