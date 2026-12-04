using System.Text;
using NvHdrVk.Core.Diagnostics;

namespace NvHdrVk.Core.Tests.Diagnostics;

public class LogBufferTests
{
    private static string Only(LogBuffer log)
    {
        Assert.True(log.TryRead(out var entry));
        Assert.False(log.TryRead(out _));
        return entry.ToString();
    }

    [Fact]
    public void Formats_numbers_text_and_booleans_invariantly()
    {
        var log = new LogBuffer();
        var width = 3840;
        var name = "DP-3";
        var before = System.Globalization.CultureInfo.CurrentCulture;
        var comma = (System.Globalization.CultureInfo)System.Globalization.CultureInfo.InvariantCulture.Clone();
        comma.NumberFormat.NumberDecimalSeparator = ",";
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = comma;
            log.Write(LogLevel.Info, $"swapchain {width}x{2160} on {name}: {0.57:0.00} ms, hdr {true}, {1234567.5f}, {"utf8"u8}, {name.AsSpan(0, 2)}, {(string?)null}|");
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = before;
        }

        Assert.Equal("swapchain 3840x2160 on DP-3: 0.57 ms, hdr true, 1234567.5, utf8, DP, |", Only(log));
    }

    [Fact]
    public void Entries_carry_level_and_time_and_come_out_in_order()
    {
        var log = new LogBuffer(minimumLevel: LogLevel.Debug);
        var start = NvHdrVk.Core.Time.MonotonicClock.NowNs;
        log.Write(LogLevel.Debug, $"one");
        log.Write(LogLevel.Error, $"two");
        log.Write(LogLevel.Warning, "three"u8);
        Assert.Equal(3, log.Count);

        Assert.True(log.TryRead(out var a));
        Assert.True(log.TryRead(out var b));
        Assert.True(log.TryRead(out var c));
        Assert.Equal(("one", LogLevel.Debug), (a.ToString(), a.Level));
        Assert.Equal(("two", LogLevel.Error), (b.ToString(), b.Level));
        Assert.Equal(("three", LogLevel.Warning), (c.ToString(), c.Level));
        Assert.InRange(a.TimestampNs, start, NvHdrVk.Core.Time.MonotonicClock.NowNs);
        Assert.True(b.TimestampNs >= a.TimestampNs);
        Assert.Equal(0, log.Count);
    }

    private sealed class Counter : IUtf8SpanFormattable
    {
        public int Formatted { get; private set; }

        public bool TryFormat(Span<byte> utf8Destination, out int bytesWritten, ReadOnlySpan<char> format, IFormatProvider? provider)
        {
            Formatted++;
            utf8Destination[0] = (byte)'#';
            bytesWritten = 1;
            return true;
        }
    }

    [Fact]
    public void A_level_that_is_off_costs_no_formatting_and_keeps_nothing()
    {
        var log = new LogBuffer(minimumLevel: LogLevel.Warning);
        var counter = new Counter();
        log.Write(LogLevel.Info, $"value {counter}");
        log.Write(LogLevel.Debug, "quiet"u8);
        Assert.Equal(0, counter.Formatted);
        Assert.Equal(0, log.Count);
        Assert.False(log.IsEnabled(LogLevel.Info));
        Assert.True(log.IsEnabled(LogLevel.Warning));

        log.MinimumLevel = LogLevel.Debug;
        log.Write(LogLevel.Info, $"value {counter}");
        Assert.Equal(1, counter.Formatted);
        Assert.Equal("value #", Only(log));
    }

    [Fact]
    public void A_full_ring_drops_the_new_line_and_counts_it()
    {
        var log = new LogBuffer(capacity: 4);
        for (var i = 0; i < 6; i++)
        {
            log.Write(LogLevel.Info, $"line {i}");
        }

        Assert.Equal(4, log.Count);
        Assert.Equal(2, log.Dropped);
        Assert.True(log.TryRead(out var first));
        Assert.Equal("line 0", first.ToString());
        log.Write(LogLevel.Info, $"line 6");
        Assert.Equal(4, log.Count);
        Assert.Equal(2, log.Dropped);
    }

    [Fact]
    public void Long_lines_are_cut_at_the_capacity_on_a_character_boundary()
    {
        var log = new LogBuffer();
        var longText = new string('x', 500);
        log.Write(LogLevel.Info, $"{longText}");
        Assert.Equal(new string('x', LogMessage.Capacity), Only(log));

        // 'é' is two bytes: 239 x then é would need 241 bytes, so the é is left out whole, and so is what follows.
        var edge = new string('x', LogMessage.Capacity - 1) + "é";
        log.Write(LogLevel.Info, $"{edge}tail{42}");
        Assert.Equal(new string('x', LogMessage.Capacity - 1), Only(log));

        // The same through the UTF-8 paths.
        log.Write(LogLevel.Info, Encoding.UTF8.GetBytes(edge + "tail"));
        Assert.Equal(new string('x', LogMessage.Capacity - 1), Only(log));
        log.Write(LogLevel.Info, Encoding.UTF8.GetBytes(new string('x', LogMessage.Capacity - 2) + "é"));
        Assert.Equal(new string('x', LogMessage.Capacity - 2) + "é", Only(log)); // exactly full is not cut
        log.Write(LogLevel.Info, $"{Encoding.UTF8.GetBytes(edge).AsSpan()}!");
        Assert.Equal(new string('x', LogMessage.Capacity - 1), Only(log));

        // A number that does not fit is left out, not half-written.
        var almost = new string('y', LogMessage.Capacity - 3);
        log.Write(LogLevel.Info, $"{almost}{123456}");
        Assert.Equal(almost, Only(log));
    }

    [Fact]
    public void Drains_to_a_stream_as_timestamped_lines()
    {
        var log = new LogBuffer();
        log.Write(LogLevel.Info, $"loaded in {135} ms");
        log.Write(LogLevel.Warning, $"TrueHDR not ready; using shader");
        log.Write(LogLevel.Error, $"{new string('z', 400)}");
        using var stream = new MemoryStream();
        Assert.Equal(3, log.DrainTo(stream));
        Assert.Equal(0, log.DrainTo(stream));

        var lines = Encoding.UTF8.GetString(stream.ToArray()).Split('\n');
        Assert.Equal(4, lines.Length);
        Assert.Matches(@"^\[\d+\.\d{6}\] info  loaded in 135 ms$", lines[0]);
        Assert.Matches(@"^\[\d+\.\d{6}\] warn  TrueHDR not ready; using shader$", lines[1]);
        Assert.Matches(@"^\[\d+\.\d{6}\] error z{240}$", lines[2]);
    }

    /// <summary>One entry is one line in the file, whatever the message holds (an SDK's error text, say).</summary>
    [Fact]
    public void A_line_break_inside_a_message_does_not_split_the_line()
    {
        var log = new LogBuffer();
        var text = "first\nsecond\r\nthird\ttab";
        log.Write(LogLevel.Error, $"sdk said: {text}");
        log.Write(LogLevel.Error, "raw\nbytes"u8);
        using var stream = new MemoryStream();
        log.DrainTo(stream);
        var lines = Encoding.UTF8.GetString(stream.ToArray()).Split('\n');
        Assert.Equal(3, lines.Length);
        Assert.EndsWith("error sdk said: first second  third tab", lines[0], StringComparison.Ordinal);
        Assert.EndsWith("error raw bytes", lines[1], StringComparison.Ordinal);
    }

    [Fact]
    public void Off_keeps_nothing()
    {
        var log = new LogBuffer(minimumLevel: LogLevel.Off);
        log.Write(LogLevel.Error, $"lost");
        log.Write(LogLevel.Error, "lost"u8);
        Assert.Equal(0, log.Count);
        Assert.Equal(0, log.Dropped);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(100)]
    public void Capacity_must_be_a_power_of_two(int capacity) => Assert.Throws<ArgumentOutOfRangeException>(() => new LogBuffer(capacity));

    /// <summary>Several threads log at once while another drains: every line arrives whole, none twice, none lost uncounted.</summary>
    [Fact]
    public void Concurrent_writers_never_tear_or_lose_a_line_uncounted()
    {
        const int Writers = 4;
        const int PerWriter = 20_000;
        var log = new LogBuffer(capacity: 1024);
        var seen = new int[Writers];
        var stop = 0;
        string? failure = null;

        void Take(LogEntry entry)
        {
            // "w<writer> n<sequence> <sequence repeated>": a torn copy would break the repetition.
            var parts = entry.ToString().Split(' ');
            if (parts.Length != 3 || parts[1][1..] != parts[2])
            {
                failure ??= $"torn line '{entry}'";
                return;
            }

            var writer = int.Parse(parts[0][1..], System.Globalization.CultureInfo.InvariantCulture);
            var sequence = int.Parse(parts[2], System.Globalization.CultureInfo.InvariantCulture);
            if (sequence < seen[writer])
            {
                failure ??= $"writer {writer}: {sequence} after {seen[writer]}";
            }

            seen[writer] = sequence + 1;
            Interlocked.Increment(ref _taken);
        }

        _taken = 0;
        var reader = new Thread(() =>
        {
            while (Volatile.Read(ref stop) == 0)
            {
                while (log.TryRead(out var entry))
                {
                    Take(entry);
                }
            }

            while (log.TryRead(out var entry))
            {
                Take(entry);
            }
        });

        var writers = Enumerable.Range(0, Writers).Select(w => new Thread(() =>
        {
            for (var i = 0; i < PerWriter; i++)
            {
                log.Write(LogLevel.Info, $"w{w} n{i} {i}");
            }
        })).ToArray();

        reader.Start();
        foreach (var writer in writers)
        {
            writer.Start();
        }

        foreach (var writer in writers)
        {
            Assert.True(writer.Join(TimeSpan.FromSeconds(60)), "a writer did not finish");
        }

        Volatile.Write(ref stop, 1);
        Assert.True(reader.Join(TimeSpan.FromSeconds(60)), "the reader did not stop");

        Assert.Null(failure);
        Assert.Equal(Writers * PerWriter, Volatile.Read(ref _taken) + log.Dropped);
        Assert.True(_taken > 0);
    }

    private static int _taken;
}
