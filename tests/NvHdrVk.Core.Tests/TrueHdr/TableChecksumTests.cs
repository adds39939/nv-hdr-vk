using NvHdrVk.Core.TrueHdr;

namespace NvHdrVk.Core.Tests.TrueHdr;

public class TableChecksumTests
{
    private static byte[] Noise(int length, int seed)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    /// <summary>The promise a table file rests on: no single flipped bit, anywhere, leaves the checksum as it was.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(31)]
    [InlineData(32)]
    [InlineData(33)]
    [InlineData(64)]
    [InlineData(257)]
    [InlineData(4096)]
    public void Every_single_flipped_bit_changes_the_checksum(int length)
    {
        var data = Noise(length, length);
        var whole = TableChecksum.Of(data);
        var seen = new HashSet<ulong> { whole };
        for (var bit = 0; bit < length * 8; bit++)
        {
            data[bit / 8] ^= (byte)(1 << (bit % 8));
            var flipped = TableChecksum.Of(data);
            Assert.True(flipped != whole, $"bit {bit} of {length} bytes can be flipped unseen");
            seen.Add(flipped);
            data[bit / 8] ^= (byte)(1 << (bit % 8));
        }

        // And no two of them gave the same one: the bits of the checksum are all in use.
        Assert.Equal((length * 8) + 1, seen.Count);
        Assert.Equal(whole, TableChecksum.Of(data));
    }

    [Fact]
    public void Data_cut_short_lengthened_or_moved_along_has_another_checksum()
    {
        var data = Noise(1024, 1);
        var whole = TableChecksum.Of(data);
        var seen = new HashSet<ulong> { whole };

        // Shorter by any number of bytes, and the same bytes with zeros in place of the end.
        for (var length = 0; length < data.Length; length++)
        {
            Assert.True(seen.Add(TableChecksum.Of(data.AsSpan(0, length))), $"the first {length} bytes pass for another length");
            var zeroed = data.ToArray();
            zeroed.AsSpan(length).Clear();
            Assert.NotEqual(whole, TableChecksum.Of(zeroed));
        }

        // The same bytes one to sixty-four places further on, the gap filled with zeros or with what was there.
        for (var shift = 1; shift <= 64; shift++)
        {
            var moved = new byte[data.Length];
            data.AsSpan(0, data.Length - shift).CopyTo(moved.AsSpan(shift));
            Assert.NotEqual(whole, TableChecksum.Of(moved));
            data.AsSpan(0, shift).CopyTo(moved);
            Assert.NotEqual(whole, TableChecksum.Of(moved));
        }

        // Two blocks, or two words, in each other's place.
        var swapped = data.ToArray();
        data.AsSpan(0, 32).CopyTo(swapped.AsSpan(32));
        data.AsSpan(32, 32).CopyTo(swapped);
        Assert.NotEqual(whole, TableChecksum.Of(swapped));
        swapped = data.ToArray();
        data.AsSpan(0, 8).CopyTo(swapped.AsSpan(8));
        data.AsSpan(8, 8).CopyTo(swapped);
        Assert.NotEqual(whole, TableChecksum.Of(swapped));

        // Zeros, which a file with a hole in it is made of, are not all one checksum either.
        Assert.NotEqual(TableChecksum.Of(new byte[64]), TableChecksum.Of(new byte[96]));
        Assert.NotEqual(0ul, TableChecksum.Of([]));
    }

    /// <summary>A file is checked as it is read, a piece at a time: the pieces give what the whole gives.</summary>
    [Fact]
    public void Data_given_in_pieces_has_the_checksum_of_the_whole()
    {
        var data = Noise((32 * 40) + 19, 2);
        var whole = TableChecksum.Of(data);
        foreach (var piece in new[] { 32, 64, 96, 320 })
        {
            var checksum = TableChecksum.Start();
            var done = 0;
            for (; data.Length - done >= piece; done += piece)
            {
                checksum.Add(data.AsSpan(done, piece));
            }

            var rest = data.AsSpan(done);
            checksum.Add(rest[..(rest.Length - (rest.Length % 32))]);
            Assert.Equal(whole, checksum.Finish(rest[(rest.Length - (rest.Length % 32))..]));
        }

        Assert.Throws<ArgumentException>(() => TableChecksum.Start().Add(new byte[33]));
        Assert.Throws<ArgumentException>(() => TableChecksum.Start().Finish(new byte[32]));
    }

    /// <summary>The value is part of the file format: a table written by one build is read by the next.</summary>
    [Fact]
    public void The_checksum_of_known_bytes_stays_what_it_is()
    {
        var bytes = new byte[100];
        for (var i = 0; i < bytes.Length; i++)
        {
            bytes[i] = (byte)((i * 7) + 1);
        }

        // Worked out apart from this code, from the description of the checksum alone.
        Assert.Equal(0xC2EE_5C59_0C0B_3B23ul, TableChecksum.Of([]));
        Assert.Equal(0xA695_C21D_3A70_694Cul, TableChecksum.Of(bytes));
    }

}
