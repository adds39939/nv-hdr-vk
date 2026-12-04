using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Unicode;

namespace NvHdrVk.Core.Diagnostics;

public enum LogLevel
{
    Debug = 0,
    Info = 1,
    Warning = 2,
    Error = 3,

    /// <summary>As a minimum level: keep nothing.</summary>
    Off = 4,
}

/// <summary>The bytes of one log line, held inline so a message is a value with no heap part.</summary>
[InlineArray(LogMessage.Capacity)]
internal struct LogText
{
    private byte _first;
}

/// <summary>
/// A log line being built: what <c>log.Write(LogLevel.Info, $"swapchain {width}x{height}")</c> compiles to. It formats
/// straight into a fixed inline UTF-8 buffer, so writing a log line allocates nothing, and when the level is switched
/// off the arguments are not formatted at all. Text beyond <see cref="Capacity"/> bytes is cut off.
/// <para>
/// Arguments must format themselves as UTF-8 (<see cref="IUtf8SpanFormattable"/>: the numeric types and the like), or be
/// strings, spans of text or booleans. An enum is not accepted: pass its name.
/// </para>
/// </summary>
[InterpolatedStringHandler]
public ref struct LogMessage
{
    /// <summary>The longest log line, in UTF-8 bytes.</summary>
    public const int Capacity = 240;

    private LogText _text;
    private int _length;
    private bool _full;

    public LogMessage(int literalLength, int formattedCount, LogBuffer log, LogLevel level, out bool enabled)
    {
        ArgumentNullException.ThrowIfNull(log);
        _ = literalLength;
        _ = formattedCount;
        enabled = log.IsEnabled(level);
    }

    /// <summary>The number of bytes written so far.</summary>
    public readonly int Length => _length;

    public void AppendLiteral(string value) => AppendFormatted(value.AsSpan());

    public void AppendFormatted(string? value) => AppendFormatted(value.AsSpan());

    public void AppendFormatted(ReadOnlySpan<char> value)
    {
        if (_full)
        {
            return;
        }

        // Whole code points only: what does not fit is left out, never half of a sequence.
        var status = Utf8.FromUtf16(value, Remaining(), out _, out var written);
        _length += written;
        _full = status != System.Buffers.OperationStatus.Done;
    }

    /// <summary>UTF-8 text, as from a <c>"..."u8</c> literal.</summary>
    public void AppendFormatted(ReadOnlySpan<byte> utf8)
    {
        if (_full)
        {
            return;
        }

        var destination = Remaining();
        if (utf8.Length > destination.Length)
        {
            // Cut at the start of a sequence, not inside one.
            var cut = destination.Length;
            while (cut > 0 && (utf8[cut] & 0xC0) == 0x80)
            {
                cut--;
            }

            utf8 = utf8[..cut];
            _full = true;
        }

        utf8.CopyTo(destination);
        _length += utf8.Length;
    }

    public void AppendFormatted(bool value) => AppendFormatted(value ? "true"u8 : "false"u8);

    public void AppendFormatted<T>(T value)
        where T : IUtf8SpanFormattable => AppendFormatted(value, null);

    public void AppendFormatted<T>(T value, string? format)
        where T : IUtf8SpanFormattable
    {
        if (_full)
        {
            return;
        }

        if (value.TryFormat(Remaining(), out var written, format, CultureInfo.InvariantCulture))
        {
            _length += written;
        }
        else
        {
            _full = true;
        }
    }

    internal readonly void CopyTo(ref LogText destination, out int length)
    {
        destination = _text;
        length = _length;
    }

    [UnscopedRef]
    private Span<byte> Remaining() => ((Span<byte>)_text)[_length..];
}
