using System.Text;
using NvHdrVk.Core.Telemetry;
using NvHdrVk.Core.Time;

namespace NvHdrVk.Core.Tests.Telemetry;

public class TelemetryTests
{
    private static FrameRecord Record(long frame) => new()
    {
        Frame = frame,
        PresentNs = 1_000_000_000 + (frame * 16_666_667),
        LayerCpuNs = 41_250,
        ConvertGpuNs = 570_000,
        TrueHdr = true,
        Width = 3840,
        Height = 2160,
    };

    [Fact]
    public void Csv_has_one_column_per_header_name()
    {
        using var stream = new MemoryStream();
        using (var writer = new TelemetryCsvWriter(stream, leaveOpen: true))
        {
            writer.WriteHeader();
            writer.Write(Record(7));
            writer.Write(Record(8) with { TrueHdr = false, Events = FrameEvents.FellBack | FrameEvents.MenuOpen });
            writer.Write(Record(9) with { TrueHdr = false, Events = FrameEvents.SettingsChanged, ConvertGpuNs = 0 });
            Assert.Equal(3, writer.RecordsWritten);
        }

        var lines = Encoding.UTF8.GetString(stream.ToArray()).Split('\n');
        Assert.Equal(5, lines.Length);
        Assert.Equal("", lines[4]);
        Assert.Equal("frame,present_ns,layer_cpu_ns,convert_gpu_ns,truehdr,width,height,fell_back,settings_changed,menu_open", lines[0]);
        Assert.Equal("7,1116666669,41250,570000,1,3840,2160,0,0,0", lines[1]);
        Assert.Equal("8,1133333336,41250,570000,0,3840,2160,1,0,1", lines[2]);
        Assert.Equal("9,1150000003,41250,0,0,3840,2160,0,1,0", lines[3]);
        Assert.All(lines[..4], line => Assert.Equal(10, line.Split(',').Length));
    }

    [Fact]
    public void The_longest_possible_record_fits_and_many_records_flush_through_a_small_buffer()
    {
        using var stream = new MemoryStream();
        using (var writer = new TelemetryCsvWriter(stream, leaveOpen: true, bufferSize: 256))
        {
            var worst = new FrameRecord
            {
                Frame = long.MinValue,
                PresentNs = long.MinValue,
                LayerCpuNs = long.MinValue,
                ConvertGpuNs = long.MinValue,
                TrueHdr = true,
                Width = int.MinValue,
                Height = int.MinValue,
                Events = FrameEvents.FellBack | FrameEvents.SettingsChanged | FrameEvents.MenuOpen,
            };
            for (var i = 0; i < 1000; i++)
            {
                writer.Write(worst);
            }
        }

        var lines = Encoding.UTF8.GetString(stream.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(1000, lines.Length);
        Assert.All(lines, line => Assert.Equal("-9223372036854775808,-9223372036854775808,-9223372036854775808,-9223372036854775808,1,-2147483648,-2147483648,1,1,1", line));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TelemetryCsvWriter(new MemoryStream(), bufferSize: 100));
    }

    [Fact]
    public void Writer_closes_the_stream_unless_told_not_to_and_refuses_use_after_dispose()
    {
        var owned = new MemoryStream();
        var writer = new TelemetryCsvWriter(owned);
        writer.Write(Record(1));
        writer.Dispose();
        writer.Dispose();
        Assert.False(owned.CanWrite);
        Assert.Throws<ObjectDisposedException>(() => writer.Write(Record(2)));
        Assert.Throws<ObjectDisposedException>(writer.Flush);
    }

    [Fact]
    public void Ring_hands_records_over_in_order_and_counts_what_it_drops()
    {
        var ring = new TelemetryRing(4);
        Assert.Equal(4, ring.Capacity);
        for (var i = 0; i < 4; i++)
        {
            Assert.True(ring.TryWrite(Record(i)));
        }

        Assert.False(ring.TryWrite(Record(4)));
        ring.Write(Record(5)); // the sink interface: never throws, never waits
        Assert.Equal(2, ring.Dropped);
        Assert.Equal(4, ring.Count);

        Assert.True(ring.TryRead(out var first));
        Assert.Equal(0, first.Frame);

        using var stream = new MemoryStream();
        using var writer = new TelemetryCsvWriter(stream, leaveOpen: true);
        Assert.Equal(3, ring.DrainTo(writer));
        writer.Flush();
        Assert.Equal(["1", "2", "3"], Encoding.UTF8.GetString(stream.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split(',')[0]));
        Assert.False(ring.TryRead(out _));
        Assert.Equal(0, ring.DrainTo(writer));
    }

    [Fact]
    public void The_clock_is_monotonic_and_in_nanoseconds()
    {
        var a = MonotonicClock.NowNs;
        Thread.Sleep(20);
        var b = MonotonicClock.NowNs;
        Assert.InRange(b - a, 5_000_000, 5_000_000_000); // well under the 20 ms slept: a timer tick on Windows is 15.6 ms

        var previous = MonotonicClock.NowNs;
        for (var i = 0; i < 100_000; i++)
        {
            var now = MonotonicClock.NowNs;
            Assert.True(now >= previous);
            previous = now;
        }
    }
}
