using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using NvHdrVk.Core.Time;

namespace NvHdrVk.Core.Diagnostics;

/// <summary>One log line as it waits to be written out.</summary>
public struct LogEntry
{
    private LogText _text;
    private int _length;

    /// <summary>When it was logged, ns on CLOCK_MONOTONIC.</summary>
    public long TimestampNs { get; private set; }

    public LogLevel Level { get; private set; }

    /// <summary>The message's length in UTF-8 bytes.</summary>
    public readonly int Length => _length;

    /// <summary>Copies the message's UTF-8 bytes; returns how many (never more than <see cref="LogMessage.Capacity"/>).</summary>
    public readonly int CopyTo(Span<byte> destination)
    {
        var text = ((ReadOnlySpan<byte>)_text)[.._length];
        text.CopyTo(destination);
        return text.Length;
    }

    public override readonly string ToString() => Encoding.UTF8.GetString(((ReadOnlySpan<byte>)_text)[.._length]);

    internal void Set(long timestampNs, LogLevel level, in LogMessage message)
    {
        TimestampNs = timestampNs;
        Level = level;
        message.CopyTo(ref _text, out _length);
    }

    internal void Set(long timestampNs, LogLevel level, ReadOnlySpan<byte> utf8)
    {
        TimestampNs = timestampNs;
        Level = level;
        var length = Math.Min(utf8.Length, LogMessage.Capacity);
        if (length < utf8.Length)
        {
            // Cut at the start of a UTF-8 sequence, not inside one.
            while (length > 0 && (utf8[length] & 0xC0) == 0x80)
            {
                length--;
            }
        }

        _length = length;
        utf8[..length].CopyTo(_text);
    }
}

/// <summary>
/// Where log lines wait between being written and being put in a file. Writing one, from any thread, formats into a
/// fixed buffer and copies it into a preallocated ring: no allocation, no system call, and the only waiting is for
/// another thread's copy of a few hundred bytes to finish, and that wait is bounded: a writer that cannot get in after
/// a short spin (the holder was descheduled, say) drops its line rather than hold up a frame. A line that finds the
/// ring full is dropped too. Both are counted in <see cref="Dropped"/>. Reading (<see cref="TryRead"/>,
/// <see cref="DrainTo"/>) is for a moment that is not the hot path, and waits as long as it must.
/// </summary>
public sealed class LogBuffer
{
    /// <summary>How often a writer tries for the lock before it gives its line up. Past about ten tries each one yields the processor.</summary>
    private const int MaxWriterSpins = 64;

    private readonly LogEntry[] _entries;
    private readonly int _mask;
    private int _lock;
    private long _head;
    private long _tail;
    private long _dropped;
    private int _minimumLevel;

    /// <param name="capacity">Lines held before the oldest must have been read; a power of two.</param>
    /// <param name="minimumLevel">Lines below this level are not kept, and their arguments are not formatted.</param>
    public LogBuffer(int capacity = 256, LogLevel minimumLevel = LogLevel.Info)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 2);
        if ((capacity & (capacity - 1)) != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), capacity, "Capacity must be a power of two.");
        }

        _entries = new LogEntry[capacity];
        _mask = capacity - 1;
        _minimumLevel = (int)minimumLevel;
    }

    public int Capacity => _entries.Length;

    public LogLevel MinimumLevel
    {
        get => (LogLevel)Volatile.Read(ref _minimumLevel);
        set => Volatile.Write(ref _minimumLevel, (int)value);
    }

    /// <summary>Lines lost because the ring was full or another thread held it for too long.</summary>
    public long Dropped => Interlocked.Read(ref _dropped);

    /// <summary>Lines waiting to be read.</summary>
    public int Count
    {
        get
        {
            Enter();
            var count = (int)(_tail - _head);
            Exit();
            return count;
        }
    }

    public bool IsEnabled(LogLevel level) => (int)level >= Volatile.Read(ref _minimumLevel);

    /// <summary>
    /// For the child of a <c>fork</c>, before it reads: gives the buffer's lock up, whoever held it. A thread that
    /// held it in the parent does not exist in the child, where it would otherwise stay held for ever. Only for a
    /// moment when no other thread of this process can be in the buffer.
    /// </summary>
    public void ReleaseAfterFork() => Volatile.Write(ref _lock, 0);

    /// <summary>Logs an interpolated string: <c>log.Write(LogLevel.Info, $"loaded in {ms} ms")</c>.</summary>
    public void Write(LogLevel level, [InterpolatedStringHandlerArgument("", nameof(level))] ref LogMessage message)
    {
        if (!IsEnabled(level))
        {
            return;
        }

        var now = MonotonicClock.NowNs;
        if (!TryEnter())
        {
            Interlocked.Increment(ref _dropped);
            return;
        }

        if (_tail - _head >= _entries.Length)
        {
            Interlocked.Increment(ref _dropped);
        }
        else
        {
            _entries[_tail++ & _mask].Set(now, level, message);
        }

        Exit();
    }

    /// <summary>Logs UTF-8 text as it is (cut at <see cref="LogMessage.Capacity"/> bytes).</summary>
    public void Write(LogLevel level, ReadOnlySpan<byte> utf8)
    {
        if (!IsEnabled(level))
        {
            return;
        }

        var now = MonotonicClock.NowNs;
        if (!TryEnter())
        {
            Interlocked.Increment(ref _dropped);
            return;
        }

        if (_tail - _head >= _entries.Length)
        {
            Interlocked.Increment(ref _dropped);
        }
        else
        {
            _entries[_tail++ & _mask].Set(now, level, utf8);
        }

        Exit();
    }

    /// <summary>Takes the oldest waiting line.</summary>
    public bool TryRead(out LogEntry entry)
    {
        Enter();
        var any = _head < _tail;
        entry = any ? _entries[_head++ & _mask] : default;
        Exit();
        return any;
    }

    /// <summary>
    /// Writes every waiting line to <paramref name="stream"/> as <c>[seconds.microseconds] level message</c> and returns
    /// how many. The stream is written outside the lock, so a slow file never holds up a thread that is logging.
    /// </summary>
    public int DrainTo(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        Span<byte> line = stackalloc byte[LogMessage.Capacity + 48];
        var n = 0;
        while (TryRead(out var entry))
        {
            var pos = 0;
            line[pos++] = (byte)'[';
            var seconds = Math.DivRem(entry.TimestampNs, 1_000_000_000, out var remainder);
            seconds.TryFormat(line[pos..], out var written, "0", CultureInfo.InvariantCulture);
            pos += written;
            line[pos++] = (byte)'.';
            (remainder / 1000).TryFormat(line[pos..], out written, "000000", CultureInfo.InvariantCulture);
            pos += written;
            line[pos++] = (byte)']';
            line[pos++] = (byte)' ';
            var level = LevelName(entry.Level);
            level.CopyTo(line[pos..]);
            pos += level.Length;
            var text = line.Slice(pos, entry.CopyTo(line[pos..]));

            // One entry is one line: a line break or other control character inside a message becomes a space.
            foreach (ref var b in text)
            {
                if (b < 0x20)
                {
                    b = (byte)' ';
                }
            }

            pos += text.Length;
            line[pos++] = (byte)'\n';
            stream.Write(line[..pos]);
            n++;
        }

        return n;
    }

    internal static ReadOnlySpan<byte> LevelName(LogLevel level) => level switch
    {
        LogLevel.Debug => "debug "u8,
        LogLevel.Info => "info  "u8,
        LogLevel.Warning => "warn  "u8,
        LogLevel.Error => "error "u8,
        _ => "      "u8,
    };

    // A spin lock held only for the copy of one entry. Logging threads are few and the hold is some tens of
    // nanoseconds, so a waiter spins briefly and then yields; nothing sleeps on a kernel object.
    private bool TryEnter()
    {
        var spinner = default(SpinWait);
        for (var attempt = 0; attempt < MaxWriterSpins; attempt++)
        {
            if (Interlocked.CompareExchange(ref _lock, 1, 0) == 0)
            {
                return true;
            }

            spinner.SpinOnce(sleep1Threshold: -1);
        }

        return false;
    }

    private void Enter()
    {
        var spinner = default(SpinWait);
        while (Interlocked.CompareExchange(ref _lock, 1, 0) != 0)
        {
            spinner.SpinOnce(sleep1Threshold: -1);
        }
    }

    private void Exit() => Volatile.Write(ref _lock, 0);
}
