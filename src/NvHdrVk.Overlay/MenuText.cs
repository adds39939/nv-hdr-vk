using System.Buffers;
using System.Buffers.Text;
using System.Text;
using System.Text.Unicode;

namespace NvHdrVk.Overlay;

/// <summary>The menu's text as toolkits written in C take it: UTF-8 with a zero after it.</summary>
internal static class MenuText
{
    /// <summary><paramref name="text"/> as UTF-8 followed by one zero byte.</summary>
    public static byte[] Terminated(string text)
    {
        var bytes = new byte[Encoding.UTF8.GetByteCount(text) + 1];
        Encoding.UTF8.GetBytes(text, bytes);
        return bytes;
    }
}

/// <summary>
/// A line of the menu that the host words: the game's name, a format, why the picture is not converted, what a save
/// did. A buffer of fixed size, written in place, so that a line can change while the game runs without a string
/// being made: text that does not fit is cut at a character.
/// </summary>
public sealed class MenuLine
{
    /// <summary>The most bytes of UTF-8 a line holds.</summary>
    public const int Capacity = 255;

    private readonly byte[] _bytes = new byte[Capacity + 1];
    private int _length;

    /// <summary>The text: UTF-8, followed in memory by a zero that the span does not count.</summary>
    public ReadOnlySpan<byte> Text => _bytes.AsSpan(0, _length);

    public bool IsEmpty => _length == 0;

    /// <summary>Replaces the text. Allocates nothing.</summary>
    public void Set(ReadOnlySpan<char> text)
    {
        // Whole characters only: the encoder stops before one that does not fit.
        Utf8.FromUtf16(text, _bytes.AsSpan(0, Capacity), out _, out var written, replaceInvalidSequences: true, isFinalBlock: true);
        _length = written;
        _bytes[written] = 0;
    }

    public void Clear()
    {
        _length = 0;
        _bytes[0] = 0;
    }
}

/// <summary>Writes a line of numbers and words into a buffer on the stack, for text that changes every frame.</summary>
internal ref struct LineWriter(Span<byte> buffer)
{
    private readonly Span<byte> _buffer = buffer;
    private int _length;

    /// <summary>What has been written. Followed in memory by a zero when <see cref="Terminate"/> has been called.</summary>
    public readonly ReadOnlySpan<byte> Written => _buffer[.._length];

    public void Add(ReadOnlySpan<byte> text)
    {
        var count = Math.Min(text.Length, Room);
        text[..count].CopyTo(_buffer[_length..]);
        _length += count;
    }

    public void Add(long number)
    {
        if (Utf8Formatter.TryFormat(number, _buffer[_length..^1], out var written))
        {
            _length += written;
        }
    }

    public void Add(double number, byte decimals)
    {
        if (Utf8Formatter.TryFormat(number, _buffer[_length..^1], out var written, new StandardFormat('F', decimals)))
        {
            _length += written;
        }
    }

    /// <summary>Puts the zero after the text. There is always room for it.</summary>
    public readonly void Terminate() => _buffer[_length] = 0;

    private readonly int Room => _buffer.Length - 1 - _length;
}
