using System.Buffers.Binary;
using System.IO.Compression;

namespace NvHdrVk.Core.Imaging;

/// <summary>A PNG file that cannot be read, with the reason as a sentence for the user.</summary>
public sealed class PngException : Exception
{
    public PngException(string message)
        : base(message)
    {
    }

    public PngException()
    {
    }

    public PngException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// How a PNG's samples are to be understood (its <c>cICP</c> chunk, PNG third edition): code points of ITU-T H.273.
/// </summary>
/// <param name="Primaries">1 is BT.709 (sRGB's), 9 is BT.2020.</param>
/// <param name="Transfer">13 is sRGB, 16 is PQ (SMPTE ST 2084).</param>
/// <param name="FullRange">True for full-range samples, which is what RGB pictures are.</param>
public readonly record struct PngColour(byte Primaries, byte Transfer, bool FullRange)
{
    /// <summary>HDR10's signal: BT.2020 primaries, PQ, full range.</summary>
    public static PngColour Bt2020Pq => new(9, 16, true);
}

/// <summary>A decoded picture: 16 bits a sample, four samples a pixel (red, green, blue, alpha), rows top to bottom.</summary>
/// <param name="Samples">Width x height x 4 values. Pictures stored with fewer bits are scaled to the full 16.</param>
/// <param name="BitDepth">The bits a sample had in the file (palette pictures count as 8).</param>
/// <param name="Colour">The file's <c>cICP</c> chunk, when it has one.</param>
public sealed record PngImage(int Width, int Height, ushort[] Samples, int BitDepth, PngColour? Colour)
{
    /// <summary>The picture as RGBA8 words with red in the low byte, as a game's SDR frame is.</summary>
    public uint[] ToRgba8()
    {
        var pixels = new uint[Width * Height];
        for (var i = 0; i < pixels.Length; i++)
        {
            pixels[i] = To8(Samples[i * 4]) | (To8(Samples[(i * 4) + 1]) << 8) | (To8(Samples[(i * 4) + 2]) << 16) | (To8(Samples[(i * 4) + 3]) << 24);
        }

        return pixels;
    }

    private static uint To8(ushort sample) => (uint)(((sample * 255) + 32767) / 65535);
}

/// <summary>
/// Reads and writes PNG files, for <c>nvhdr convert</c>: SDR pictures in, HDR pictures out. Only what that needs:
/// every colour type and bit depth of a non-interlaced file is read; 8-bit and 16-bit RGB are written. Colour
/// management chunks other than <c>cICP</c> are not interpreted.
/// </summary>
public static class Png
{
    /// <summary>The largest width or height read: more than any display, small enough that sizes cannot overflow.</summary>
    public const int MaxDimension = 16384;

    /// <summary>
    /// The most pixels read or written: an 8K picture (7680 x 4320) fits. It bounds what a file can make this
    /// allocate, however small the file is: about 12 bytes a pixel while reading, so some 400 MiB at the limit.
    /// </summary>
    public const int MaxPixels = 1 << 25;

    private static ReadOnlySpan<byte> Signature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private static readonly uint[] CrcTable = MakeCrcTable();

    /// <summary>Whether <paramref name="data"/> begins as a PNG file does.</summary>
    public static bool IsPng(ReadOnlySpan<byte> data) => data.Length >= Signature.Length && data[..Signature.Length].SequenceEqual(Signature);

    /// <summary>Decodes a whole PNG file. Throws <see cref="PngException"/> with the reason when it cannot.</summary>
    public static PngImage Read(ReadOnlySpan<byte> file)
    {
        if (!IsPng(file))
        {
            throw new PngException("not a PNG file");
        }

        int width = 0, height = 0, bitDepth = 0, colourType = -1;
        PngColour? colour = null;
        byte[]? palette = null;
        byte[]? transparency = null;
        using var compressed = new MemoryStream();
        var position = Signature.Length;
        var ended = false;
        while (!ended)
        {
            if (file.Length - position < 12)
            {
                throw new PngException("the file ends in the middle of a chunk");
            }

            var length = BinaryPrimitives.ReadUInt32BigEndian(file[position..]);
            if (length > (uint)(file.Length - position - 12))
            {
                throw new PngException("the file ends in the middle of a chunk");
            }

            var typeAndData = file.Slice(position + 4, 4 + (int)length);
            var type = typeAndData[..4];
            var data = typeAndData[4..];
            if (Crc(typeAndData) != BinaryPrimitives.ReadUInt32BigEndian(file[(position + 8 + (int)length)..]))
            {
                throw new PngException("a chunk's checksum is wrong: the file is damaged");
            }

            position += 12 + (int)length;
            if (colourType < 0 && !type.SequenceEqual("IHDR"u8))
            {
                throw new PngException("the file does not begin with a header chunk");
            }

            if (type.SequenceEqual("IHDR"u8))
            {
                if (colourType >= 0 || data.Length != 13)
                {
                    throw new PngException("the header chunk is malformed");
                }

                var w = BinaryPrimitives.ReadUInt32BigEndian(data);
                var h = BinaryPrimitives.ReadUInt32BigEndian(data[4..]);
                if (w == 0 || h == 0 || w > MaxDimension || h > MaxDimension)
                {
                    throw new PngException($"a picture of {w} x {h} is outside what is read (1 to {MaxDimension} each way)");
                }

                if ((long)w * h > MaxPixels)
                {
                    throw new PngException($"a picture of {w} x {h} has more pixels than are read ({MaxPixels})");
                }

                (width, height, bitDepth, colourType) = ((int)w, (int)h, data[8], data[9]);
                var depthOk = colourType switch
                {
                    0 => bitDepth is 1 or 2 or 4 or 8 or 16,
                    3 => bitDepth is 1 or 2 or 4 or 8,
                    2 or 4 or 6 => bitDepth is 8 or 16,
                    _ => false,
                };
                if (!depthOk)
                {
                    throw new PngException($"colour type {data[9]} with {bitDepth} bits is not a PNG format");
                }

                if (data[10] != 0 || data[11] != 0)
                {
                    throw new PngException($"compression method {data[10]} with filter method {data[11]} is not PNG's (both are 0)");
                }

                if (data[12] != 0)
                {
                    throw new PngException("interlaced PNG files are not read: save it without interlacing");
                }
            }
            else if (type.SequenceEqual("PLTE"u8))
            {
                if (data.Length == 0 || data.Length % 3 != 0 || data.Length > 768)
                {
                    throw new PngException("the palette is malformed");
                }

                palette = data.ToArray();
            }
            else if (type.SequenceEqual("tRNS"u8))
            {
                transparency = data.ToArray();
            }
            else if (type.SequenceEqual("cICP"u8) && data.Length == 4)
            {
                colour = new PngColour(data[0], data[1], data[3] != 0);
            }
            else if (type.SequenceEqual("IDAT"u8))
            {
                compressed.Write(data);
            }
            else if (type.SequenceEqual("IEND"u8))
            {
                ended = true;
            }
        }

        if (colourType == 3 && palette is null)
        {
            throw new PngException("a palette picture without a palette");
        }

        var channels = colourType switch { 0 => 1, 2 => 3, 3 => 1, 4 => 2, _ => 4 };
        var bitsPerPixel = channels * bitDepth;
        var stride = ((width * bitsPerPixel) + 7) / 8;
        var raw = Inflate(compressed, (stride + 1) * height);
        Unfilter(raw, stride, height, Math.Max(1, bitsPerPixel / 8));

        var samples = new ushort[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            var row = raw.AsSpan((y * (stride + 1)) + 1, stride);
            var target = samples.AsSpan(y * width * 4, width * 4);
            for (var x = 0; x < width; x++)
            {
                ushort r, g, b, a = ushort.MaxValue;
                switch (colourType)
                {
                    case 0:
                        {
                            var value = Sample(row, x, bitDepth);
                            r = g = b = Scale(value, bitDepth);

                            // tRNS names one grey level that is fully transparent.
                            if (transparency is { Length: >= 2 } && value == BinaryPrimitives.ReadUInt16BigEndian(transparency))
                            {
                                a = 0;
                            }

                            break;
                        }

                    case 3:
                        {
                            var index = Sample(row, x, bitDepth);
                            if (index * 3 >= palette!.Length)
                            {
                                throw new PngException("a pixel names a colour the palette does not have");
                            }

                            r = (ushort)(palette[index * 3] * 257);
                            g = (ushort)(palette[(index * 3) + 1] * 257);
                            b = (ushort)(palette[(index * 3) + 2] * 257);
                            if (transparency is not null && index < transparency.Length)
                            {
                                a = (ushort)(transparency[index] * 257);
                            }

                            break;
                        }

                    case 4:
                        r = g = b = Scale(Sample(row, x * 2, bitDepth), bitDepth);
                        a = Scale(Sample(row, (x * 2) + 1, bitDepth), bitDepth);
                        break;
                    default:
                        {
                            var red = Sample(row, x * channels, bitDepth);
                            var green = Sample(row, (x * channels) + 1, bitDepth);
                            var blue = Sample(row, (x * channels) + 2, bitDepth);
                            r = Scale(red, bitDepth);
                            g = Scale(green, bitDepth);
                            b = Scale(blue, bitDepth);
                            if (channels == 4)
                            {
                                a = Scale(Sample(row, (x * channels) + 3, bitDepth), bitDepth);
                            }
                            else if (transparency is { Length: >= 6 }
                                && red == BinaryPrimitives.ReadUInt16BigEndian(transparency)
                                && green == BinaryPrimitives.ReadUInt16BigEndian(transparency.AsSpan(2))
                                && blue == BinaryPrimitives.ReadUInt16BigEndian(transparency.AsSpan(4)))
                            {
                                // tRNS names one colour that is fully transparent.
                                a = 0;
                            }

                            break;
                        }
                }

                target[x * 4] = r;
                target[(x * 4) + 1] = g;
                target[(x * 4) + 2] = b;
                target[(x * 4) + 3] = a;
            }
        }

        return new PngImage(width, height, samples, colourType == 3 ? 8 : bitDepth, colour);
    }

    /// <summary>
    /// Writes an RGB picture of 16 bits a sample: <paramref name="rgb"/> is width x height x 3 values, rows top to
    /// bottom. With <paramref name="colour"/> the file says how its samples are to be understood (<c>cICP</c>), which
    /// is what makes a viewer show a PQ picture as HDR.
    /// </summary>
    public static void WriteRgb16(Stream destination, int width, int height, ReadOnlySpan<ushort> rgb, PngColour? colour = null)
    {
        ArgumentNullException.ThrowIfNull(destination);
        CheckSize(width, height, rgb.Length, 3);
        var rows = new byte[((width * 6) + 1) * height];
        for (var y = 0; y < height; y++)
        {
            var row = rows.AsSpan(y * ((width * 6) + 1), (width * 6) + 1);
            row[0] = 0; // filter: none (set below)
            var source = rgb.Slice(y * width * 3, width * 3);
            for (var i = 0; i < source.Length; i++)
            {
                BinaryPrimitives.WriteUInt16BigEndian(row[(1 + (i * 2))..], source[i]);
            }
        }

        Write(destination, width, height, bitDepth: 16, rows, (width * 6) + 1, bytesPerPixel: 6, colour);
    }

    /// <summary>Writes an RGB picture of 8 bits a sample from RGBA8 words (red in the low byte); alpha is dropped.</summary>
    public static void WriteRgb8(Stream destination, int width, int height, ReadOnlySpan<uint> rgba, PngColour? colour = null)
    {
        ArgumentNullException.ThrowIfNull(destination);
        CheckSize(width, height, rgba.Length, 1);
        var rows = new byte[((width * 3) + 1) * height];
        for (var y = 0; y < height; y++)
        {
            var row = rows.AsSpan(y * ((width * 3) + 1), (width * 3) + 1);
            for (var x = 0; x < width; x++)
            {
                var pixel = rgba[(y * width) + x];
                row[1 + (x * 3)] = (byte)pixel;
                row[2 + (x * 3)] = (byte)(pixel >> 8);
                row[3 + (x * 3)] = (byte)(pixel >> 16);
            }
        }

        Write(destination, width, height, bitDepth: 8, rows, (width * 3) + 1, bytesPerPixel: 3, colour);
    }

    private static void CheckSize(int width, int height, int length, int perPixel)
    {
        if (width is < 1 or > MaxDimension || height is < 1 or > MaxDimension)
        {
            throw new ArgumentOutOfRangeException(nameof(width), $"A picture of {width} x {height} cannot be written (1 to {MaxDimension} each way).");
        }

        if ((long)width * height > MaxPixels)
        {
            throw new ArgumentOutOfRangeException(nameof(width), $"A picture of {width} x {height} has more pixels than are written ({MaxPixels}).");
        }

        if (length != (long)width * height * perPixel)
        {
            throw new ArgumentException($"A {width} x {height} picture has {(long)width * height * perPixel} values; {length} were given.");
        }
    }

    private static void Write(Stream destination, int width, int height, int bitDepth, byte[] rows, int rowLength, int bytesPerPixel, PngColour? colour)
    {
        // The Sub filter (each byte minus the one a pixel to its left) on every row: smooth pictures compress far
        // better with it than unfiltered. Right to left, so each byte still has its original neighbour.
        for (var y = 0; y < height; y++)
        {
            var row = rows.AsSpan(y * rowLength, rowLength);
            row[0] = 1;
            for (var i = rowLength - 1; i > bytesPerPixel; i--)
            {
                row[i] -= row[i - bytesPerPixel];
            }
        }

        destination.Write(Signature);
        Span<byte> header = stackalloc byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(header, (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(header[4..], (uint)height);
        header[8] = (byte)bitDepth;
        header[9] = 2; // RGB
        WriteChunk(destination, "IHDR"u8, header);
        if (colour is { } c)
        {
            // cICP comes before the picture data: primaries, transfer, matrix (0: RGB), full range.
            WriteChunk(destination, "cICP"u8, [c.Primaries, c.Transfer, 0, (byte)(c.FullRange ? 1 : 0)]);
        }

        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
        {
            zlib.Write(rows);
        }

        // One IDAT chunk for every 1 MiB, so no chunk's length is ever near the format's limit.
        var data = compressed.GetBuffer().AsSpan(0, (int)compressed.Length);
        for (var offset = 0; offset < data.Length; offset += 1 << 20)
        {
            WriteChunk(destination, "IDAT"u8, data.Slice(offset, Math.Min(1 << 20, data.Length - offset)));
        }

        WriteChunk(destination, "IEND"u8, []);
    }

    private static void WriteChunk(Stream destination, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> word = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(word, (uint)data.Length);
        destination.Write(word);
        destination.Write(type);
        destination.Write(data);
        BinaryPrimitives.WriteUInt32BigEndian(word, Crc(data, Crc(type, 0xFFFF_FFFFu, finish: false), finish: true));
        destination.Write(word);
    }

    private static byte[] Inflate(MemoryStream compressed, int expected)
    {
        var raw = new byte[expected];
        compressed.Position = 0;
        try
        {
            using var zlib = new ZLibStream(compressed, CompressionMode.Decompress, leaveOpen: true);
            var read = 0;
            while (read < expected)
            {
                var n = zlib.Read(raw, read, expected - read);
                if (n == 0)
                {
                    throw new PngException("the picture data ends before the last row");
                }

                read += n;
            }
        }
        catch (Exception e) when (e is InvalidDataException or IOException)
        {
            // zlib's own failures (a stream that asks for a preset dictionary, for one) come as an IOException.
            throw new PngException("the picture data is damaged", e);
        }

        return raw;
    }

    private static void Unfilter(byte[] raw, int stride, int height, int bytesPerPixel)
    {
        for (var y = 0; y < height; y++)
        {
            var start = y * (stride + 1);
            var filter = raw[start];
            var row = raw.AsSpan(start + 1, stride);
            var above = y == 0 ? default : raw.AsSpan(start - stride, stride);
            switch (filter)
            {
                case 0:
                    break;
                case 1:
                    for (var i = bytesPerPixel; i < stride; i++)
                    {
                        row[i] += row[i - bytesPerPixel];
                    }

                    break;
                case 2:
                    for (var i = 0; i < stride && y > 0; i++)
                    {
                        row[i] += above[i];
                    }

                    break;
                case 3:
                    for (var i = 0; i < stride; i++)
                    {
                        var left = i >= bytesPerPixel ? row[i - bytesPerPixel] : 0;
                        var up = y > 0 ? above[i] : 0;
                        row[i] += (byte)((left + up) / 2);
                    }

                    break;
                case 4:
                    for (var i = 0; i < stride; i++)
                    {
                        var left = i >= bytesPerPixel ? row[i - bytesPerPixel] : 0;
                        var up = y > 0 ? above[i] : 0;
                        var upLeft = y > 0 && i >= bytesPerPixel ? above[i - bytesPerPixel] : 0;
                        var estimate = left + up - upLeft;
                        var dLeft = Math.Abs(estimate - left);
                        var dUp = Math.Abs(estimate - up);
                        var dUpLeft = Math.Abs(estimate - upLeft);
                        row[i] += (byte)(dLeft <= dUp && dLeft <= dUpLeft ? left : dUp <= dUpLeft ? up : upLeft);
                    }

                    break;
                default:
                    throw new PngException($"row {y} uses filter {filter}, which PNG does not have");
            }
        }
    }

    /// <summary>Sample <paramref name="index"/> of a row whose samples are <paramref name="bitDepth"/> bits each.</summary>
    private static int Sample(ReadOnlySpan<byte> row, int index, int bitDepth) => bitDepth switch
    {
        8 => row[index],
        16 => BinaryPrimitives.ReadUInt16BigEndian(row[(index * 2)..]),
        _ => (row[index * bitDepth / 8] >> (8 - bitDepth - (index * bitDepth % 8))) & ((1 << bitDepth) - 1),
    };

    private static ushort Scale(int value, int bitDepth) => (ushort)((long)value * 65535 / ((1 << bitDepth) - 1));

    private static uint[] MakeCrcTable()
    {
        var table = new uint[256];
        for (var n = 0u; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB8_8320u ^ (c >> 1) : c >> 1;
            }

            table[n] = c;
        }

        return table;
    }

    private static uint Crc(ReadOnlySpan<byte> data, uint state = 0xFFFF_FFFFu, bool finish = true)
    {
        foreach (var b in data)
        {
            state = CrcTable[(state ^ b) & 0xFF] ^ (state >> 8);
        }

        return finish ? ~state : state;
    }
}
