namespace NvHdrVk.Core.Control;

/// <summary>
/// One client's bytes on their way to being requests: a fixed buffer of <see cref="ControlProtocol.MaxLineBytes"/>
/// that is filled as bytes arrive, in whatever pieces, and emptied a line at a time. Nothing here allocates after
/// construction.
/// </summary>
internal sealed class ControlLineBuffer
{
    private readonly byte[] _bytes = new byte[ControlProtocol.MaxLineBytes];

    /// <summary>The first byte not yet given out as part of a line.</summary>
    private int _start;

    /// <summary>One past the last byte received.</summary>
    private int _end;

    /// <summary>Up to here the bytes from <see cref="_start"/> are known to hold no line feed.</summary>
    private int _searched;

    /// <summary>Bytes received and not yet given out.</summary>
    public int Count => _end - _start;

    /// <summary>
    /// True when the buffer is full: either of lines not yet read, or, when <see cref="TryRead"/> finds none, of a
    /// line longer than a line may be.
    /// </summary>
    public bool IsFull => Count == _bytes.Length;

    /// <summary>
    /// Where the next bytes go; empty when the buffer is full. A line from <see cref="TryRead"/> is no longer valid
    /// after this: what is left is moved to the front to make the room.
    /// </summary>
    public Span<byte> Free()
    {
        if (_start > 0)
        {
            _bytes.AsSpan(_start, Count).CopyTo(_bytes);
            _end -= _start;
            _searched -= _start;
            _start = 0;
        }

        return _bytes.AsSpan(_end);
    }

    /// <summary>Says that <paramref name="count"/> bytes were written to <see cref="Free"/>.</summary>
    public void Filled(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(count, _bytes.Length - _end);
        _end += count;
    }

    /// <summary>
    /// The next complete line, without its line feed and without a carriage return before that. False when the
    /// bytes so far end in the middle of a line.
    /// </summary>
    public bool TryRead(out ReadOnlySpan<byte> line)
    {
        var feed = _bytes.AsSpan(_searched, _end - _searched).IndexOf((byte)'\n');
        if (feed < 0)
        {
            _searched = _end;
            line = default;
            return false;
        }

        var length = _searched + feed - _start;
        if (length > 0 && _bytes[_start + length - 1] == (byte)'\r')
        {
            line = _bytes.AsSpan(_start, length - 1);
        }
        else
        {
            line = _bytes.AsSpan(_start, length);
        }

        _start += length + 1;
        _searched = _start;
        return true;
    }

    public void Clear() => _start = _end = _searched = 0;
}
