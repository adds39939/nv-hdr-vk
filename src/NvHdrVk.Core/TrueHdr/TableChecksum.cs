using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;

namespace NvHdrVk.Core.TrueHdr;

/// <summary>
/// The checksum of a table file: 64 bits over the bytes taken as little-endian 64-bit words, four words at a time in
/// four lanes that do not depend on one another (so a processor works on all four at once), each lane mixed with
/// xxHash64's round and the lanes then folded together with the number of bytes.
/// <para>
/// Every step a word goes through is one to one: a lane's round is for a given word before it, and so is the fold for
/// a given value of the other lanes. So two inputs of one length that differ in a single word, and therefore any
/// single flipped bit or byte, never have the same checksum. Anything else (bytes moved, a run of bytes replaced,
/// another length) has it with a chance of one in 2^64. It is no defence against someone who means to deceive.
/// </para>
/// </summary>
internal struct TableChecksum
{
    /// <summary><see cref="Add"/> takes whole blocks of this many bytes.</summary>
    public const int BlockBytes = 32;

    private const ulong Prime1 = 0x9E37_79B1_85EB_CA87;
    private const ulong Prime2 = 0xC2B2_AE3D_27D4_EB4F;
    private const ulong Prime3 = 0x1656_67B1_9E37_79F9;

    private ulong _a;
    private ulong _b;
    private ulong _c;
    private ulong _d;
    private ulong _bytes;

    /// <summary>The state before any byte.</summary>
    public static TableChecksum Start() => new()
    {
        _a = unchecked(Prime1 + Prime2),
        _b = Prime2,
        _c = 0,
        _d = unchecked(0 - Prime1),
    };

    /// <summary>The checksum of <paramref name="data"/>, of any length.</summary>
    public static ulong Of(ReadOnlySpan<byte> data)
    {
        var checksum = Start();
        var whole = data.Length - (data.Length % BlockBytes);
        checksum.Add(data[..whole]);
        return checksum.Finish(data[whole..]);
    }

    /// <summary>Takes the next bytes, which must be whole blocks: a multiple of <see cref="BlockBytes"/>.</summary>
    public void Add(ReadOnlySpan<byte> blocks)
    {
        if (blocks.Length % BlockBytes != 0)
        {
            throw new ArgumentException($"{blocks.Length} bytes are not whole blocks of {BlockBytes}.", nameof(blocks));
        }

        var words = MemoryMarshal.Cast<byte, ulong>(blocks);
        var (a, b, c, d) = (_a, _b, _c, _d);
        while (words.Length >= 4)
        {
            // The last first: one check of the length then covers all four.
            var w3 = Word(words[3]);
            a = Round(a, Word(words[0]));
            b = Round(b, Word(words[1]));
            c = Round(c, Word(words[2]));
            d = Round(d, w3);
            words = words[4..];
        }

        (_a, _b, _c, _d) = (a, b, c, d);
        _bytes += (ulong)blocks.Length;
    }

    /// <summary>The checksum of everything added, followed by <paramref name="tail"/>: the last bytes, fewer than a block.</summary>
    public readonly ulong Finish(ReadOnlySpan<byte> tail)
    {
        if (tail.Length >= BlockBytes)
        {
            throw new ArgumentException($"The last {tail.Length} bytes hold a whole block of {BlockBytes}.", nameof(tail));
        }

        // The last words go to the lanes in order, and what is left of a word is filled with zeros: the length, which
        // is folded in below, says how much of it was there.
        Span<byte> padded = stackalloc byte[BlockBytes];
        padded.Clear();
        tail.CopyTo(padded);
        Span<ulong> lanes = [_a, _b, _c, _d];
        for (var i = 0; i * sizeof(ulong) < tail.Length; i++)
        {
            lanes[i] = Round(lanes[i], BinaryPrimitives.ReadUInt64LittleEndian(padded[(i * sizeof(ulong))..]));
        }

        var hash = Prime3;
        foreach (var lane in lanes)
        {
            hash = Mix(hash + lane);
        }

        return Mix(hash + _bytes + (ulong)tail.Length);
    }

    private static ulong Word(ulong asStored) => BitConverter.IsLittleEndian ? asStored : BinaryPrimitives.ReverseEndianness(asStored);

    private static ulong Round(ulong lane, ulong word) => BitOperations.RotateLeft(lane + (word * Prime2), 31) * Prime1;

    private static ulong Mix(ulong value)
    {
        value ^= value >> 33;
        value *= Prime2;
        value ^= value >> 29;
        value *= Prime3;
        value ^= value >> 32;
        return value;
    }
}
