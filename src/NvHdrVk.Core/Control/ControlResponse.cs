using System.Text;
using NvVkCommon.Core.Control;

namespace NvHdrVk.Core.Control;

/// <summary>
/// The answer to requests, as the bytes that go to the client: data lines, each beginning with a space, and one final
/// line, <c>ok</c> or <c>error</c>. The buffer is kept between requests, so answering allocates only when an answer
/// is longer than any before it.
/// </summary>
public sealed class ControlResponse
{
    private byte[] _bytes = new byte[1024];

    /// <summary>Everything written since <see cref="Clear"/>.</summary>
    public ReadOnlySpan<byte> Bytes => _bytes.AsSpan(0, Length);

    public int Length { get; private set; }

    public void Clear() => Length = 0;

    /// <summary>One line of data: a space, then the text.</summary>
    public void Data(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        Append((byte)' ');
        Append(text);
        Append((byte)'\n');
    }

    /// <summary>The final line of a request that was carried out: <c>ok</c>, or <c>ok</c> and what there is to tell.</summary>
    public void Ok(string? text = null) => Final("ok", text);

    /// <summary>The final line of a request that was not: <c>error</c> and why.</summary>
    public void Error(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        Final("error", text);
    }

    /// <summary>The final line for <paramref name="result"/>.</summary>
    public void Finish(ControlResult result)
    {
        if (result.Succeeded)
        {
            Ok(result.Text);
        }
        else
        {
            Error(string.IsNullOrEmpty(result.Text) ? "refused" : result.Text);
        }
    }

    /// <summary>Drops what was written after the first <paramref name="length"/> bytes.</summary>
    internal void Truncate(int length) => Length = Math.Min(Length, Math.Max(0, length));

    private void Final(string word, string? text)
    {
        Append(word);
        if (!string.IsNullOrEmpty(text))
        {
            Append((byte)' ');
            Append(text);
        }

        Append((byte)'\n');
    }

    private void Append(byte value)
    {
        Reserve(1);
        _bytes[Length++] = value;
    }

    /// <summary>
    /// The text as UTF-8, with anything that would end the line or cannot be shown (control characters) replaced by a
    /// space: one line stays one line whatever a message, a path or a game's name holds.
    /// </summary>
    private void Append(string text)
    {
        Reserve(Encoding.UTF8.GetMaxByteCount(text.Length));
        var written = Encoding.UTF8.GetBytes(text, _bytes.AsSpan(Length));
        var added = _bytes.AsSpan(Length, written);
        for (var i = 0; i < added.Length; i++)
        {
            if (added[i] < 0x20 || added[i] == 0x7F)
            {
                added[i] = (byte)' ';
            }
        }

        Length += written;
    }

    private void Reserve(int more)
    {
        if (Length + more > _bytes.Length)
        {
            Array.Resize(ref _bytes, Math.Max(_bytes.Length * 2, Length + more));
        }
    }
}
