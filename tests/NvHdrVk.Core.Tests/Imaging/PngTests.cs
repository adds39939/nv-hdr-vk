using System.Buffers.Binary;
using System.IO.Compression;
using NvHdrVk.Core.Imaging;

namespace NvHdrVk.Core.Tests.Imaging;

public class PngTests
{
    private const int ReferenceWidth = 7;
    private const int ReferenceHeight = 5;

    /// <summary>The sample the reference files hold at pixel (x, y), channel c, before scaling.</summary>
    private static int Reference(int x, int y, int channel, int depth) => ((x * 37) + (y * 91) + (channel * 53) + 11) % (1 << depth);

    private static ushort Scaled(int value, int depth) => (ushort)((long)value * 65535 / ((1 << depth) - 1));

    /// <summary>
    /// Files of every colour type and bit depth PNG has, made with Python's zlib and nothing of this project's (and
    /// checked there against FFmpeg's decoder): 7 x 5 pixels, a different row filter on each of the five rows, the
    /// picture data split over two chunks, a text chunk to step over. The palette has 13 colours, three with
    /// transparency; the 8-bit grey file names one grey level as transparent.
    /// </summary>
    [Theory]
    [InlineData(0, 1, "iVBORw0KGgoAAAANSUhEUgAAAAcAAAAFAQAAAACh4ct1AAAAEXRFWHRDb21tZW50AHJlZmVyZW5jZRjn9NIAAAAJSURBVHjaY1jFGMIUxl3PjI0AAAAJSURBVPyfJQwADXkCtJplb9UAAAAASUVORK5CYII=")]
    [InlineData(0, 2, "iVBORw0KGgoAAAANSUhEUgAAAAcAAAAFAgAAAADmQbGlAAAAEXRFWHRDb21tZW50AHJlZmVyZW5jZRjn9NIAAAAMSURBVHjaYzh2hHHjf6bde463y+AAAAAMSURBVJifXmVZ/Q8AO8EIH5epYGQAAAAASUVORK5CYII=")]
    [InlineData(0, 4, "iVBORw0KGgoAAAANSUhEUgAAAAcAAAAFBAAAAABpAUQFAAAAEXRFWHRDb21tZW50AHJlZmVyZW5jZRjn9NIAAAASSURBVHjaARkA5v8AsFr0kAFrmqqRAi2h+KQAAAASSURBVKurq7ADtrOjJgS7q6ugmtEMbXLUjLwAAAAASUVORK5CYII=")]
    [InlineData(0, 8, "iVBORw0KGgoAAAANSUhEUgAAAAcAAAAFCAAAAACs8akEAAAAAnRSTlMAMFBK/ZQAAAARdEVYdENvbW1lbnQAcmVmZXJlbmNlGOf00gAAABFJREFUeNpj4DYIrZp/5CVjmioYMEUmg2kvAAAAEUlEQVRDAPOeAw4gwBINEQcA85ULF2j/X98AAAAASUVORK5CYII=")]
    [InlineData(0, 16, "iVBORw0KGgoAAAANSUhEUgAAAAcAAAAFEAAAAAD8YXVHAAAAEXRFWHRDb21tZW50AHJlZmVyZW5jZRjn9NIAAAAcSURBVHjaY2DgZjBgCGWoYpjPcIThJSNDGoMqBDICMRMVlz6WAAAAHUlEQVRDNEM0IxiCWMyMexgPMDjAIAtQDK6UQRUAxBsLHq3FReoAAAAASUVORK5CYII=")]
    [InlineData(2, 8, "iVBORw0KGgoAAAANSUhEUgAAAAcAAAAFCAIAAAAG+GGPAAAAEXRFWHRDb21tZW50AHJlZmVyZW5jZRjn9NIAAAAeSURBVHjaY+B2KDVInRXatb9q/ZP5VziP/NR7KRfMmDb7gglYYnwAAAAfSURBVCoGYIrGBpj3XCs84IAMDgAhC1AGSWu0KpgHADVhImJx95qwAAAAAElFTkSuQmCC")]
    [InlineData(2, 16, "iVBORw0KGgoAAAANSUhEUgAAAAcAAAAFEAIAAABWaL3MAAAAEXRFWHRDb21tZW50AHJlZmVyZW5jZRjn9NIAAAA5SURBVHjaY2DgZnBgKGUwYEhlmMUQytDFsJ+himE9wxOG+QxXGDkZjjD8ZNRjeMkoxxjMyJDGMJvhAoMqDJk8Jp0AAAA5SURBVDJCMYIHg0wM0QzRjGAMgRAejERAxmhmxj2M1xgLGQ8AnYEBGcEYJAfCLFBdGNaCedFQDIYABR0ifJWZZ3AAAAAASUVORK5CYII=")]
    [InlineData(3, 1, "iVBORw0KGgoAAAANSUhEUgAAAAcAAAAFAQMAAACzVGSbAAAAJ1BMVEUA/wAT7gEm3QQ5zAlMuxBfqhlymSSFiDGYd0CrZlG+VWTRRHnkM5CNrPjRAAAAA3RSTlP/AICpVnMTAAAAEXRFWHRDb21tZW50AHJlZmVyZW5jZRjn9NIAAAAJSURBVHjaY1jFGMIUxl3PjI0AAAAJSURBVPyfJQwADXkCtJplb9UAAAAASUVORK5CYII=")]
    [InlineData(3, 2, "iVBORw0KGgoAAAANSUhEUgAAAAcAAAAFAgMAAAD09B5LAAAAJ1BMVEUA/wAT7gEm3QQ5zAlMuxBfqhlymSSFiDGYd0CrZlG+VWTRRHnkM5CNrPjRAAAAA3RSTlP/AICpVnMTAAAAEXRFWHRDb21tZW50AHJlZmVyZW5jZRjn9NIAAAAMSURBVHjaYzh2hHHjf6bde463y+AAAAAMSURBVJifXmVZ/Q8AO8EIH5epYGQAAAAASUVORK5CYII=")]
    [InlineData(3, 4, "iVBORw0KGgoAAAANSUhEUgAAAAcAAAAFBAMAAAB7tOvrAAAAJ1BMVEUA/wAT7gEm3QQ5zAlMuxBfqhlymSSFiDGYd0CrZlG+VWTRRHnkM5CNrPjRAAAAA3RSTlP/AICpVnMTAAAAEXRFWHRDb21tZW50AHJlZmVyZW5jZRjn9NIAAAASSURBVHjaARkA5v8AsFokkAFrmp2eAo0AYWIAAAASSURBVKuruOADtrOjjgS7q6ugjgAMQnHMClEAAAAASUVORK5CYII=")]
    [InlineData(3, 8, "iVBORw0KGgoAAAANSUhEUgAAAAcAAAAFCAMAAAC+RAbqAAAAJ1BMVEUA/wAT7gEm3QQ5zAlMuxBfqhlymSSFiDGYd0CrZlG+VWTRRHnkM5CNrPjRAAAAA3RSTlP/AICpVnMTAAAAEXRFWHRDb21tZW50AHJlZmVyZW5jZRjn9NIAAAAVSURBVHjaY+DmZGdlZuRh5P4HBEz/mBgYWNcWi6AAAAAWSURBVFhYGBiY//5m+w8EQCZQ5N8/AN2zDUTNje60AAAAAElFTkSuQmCC")]
    [InlineData(4, 8, "iVBORw0KGgoAAAANSUhEUgAAAAcAAAAFCAQAAAAjkz5TAAAAEXRFWHRDb21tZW50AHJlZmVyZW5jZRjn9NIAAAAYSURBVHjaY+B2MEgN7apaP//KkZ8v5RjTZqsiAXixdHkAAAAYSURBVKZoFMC859oBBzg4wBIdDVcJZAEAvq0XG219Y9cAAAAASUVORK5CYII=")]
    [InlineData(4, 16, "iVBORw0KGgoAAAANSUhEUgAAAAcAAAAFEAQAAABzA+IQAAAAEXRFWHRDb21tZW50AHJlZmVyZW5jZRjn9NIAAAArSURBVHjaY2DgZnBgMGBIZQhl6GKoYljPMJ/hCsMRhp8MLxnlGBnSGGYzqMIgIxIEY1RjAAAAK0lEQVTJoMrEEA2CjFDIAMYwyMy4h/Ea4wGg0SiQEYQPsIDVIBkLNRIsBgA1vBcqn6Aa8AAAAABJRU5ErkJggg==")]
    [InlineData(6, 8, "iVBORw0KGgoAAAANSUhEUgAAAAcAAAAFCAYAAACJmvbYAAAAEXRFWHRDb21tZW50AHJlZmVyZW5jZRjn9NIAAAAkSURBVHjaY+B2KF1lkDrrfGjX/i9V659Izr/CaXfkp17yS7ngDsa02dU/0L4AAAAkSURBVBdYVXEApmg8gHnPtcLuAw5wcACCIYgFpAJqSjScgrIAZdIt6/9dMy8AAAAASUVORK5CYII=")]
    [InlineData(6, 16, "iVBORw0KGgoAAAANSUhEUgAAAAcAAAAFEAYAAADZCiqbAAAAEXRFWHRDb21tZW50AHJlZmVyZW5jZRjn9NIAAABISURBVHjaY2DgZnBgKGVYxWDAkMowi+E8QyhDF8N+hi8MVQzrGZ4wSjLMZ7jCyMlox3CE4SejHmMyw0tGOcZgxg5GhjSG2QwXGFkZVHlQ5DwAAABISURBVBGQEYlEFUNAJoZohmjGaAjJCCdhYggamQdSw8y4h/EaYyFjN+MBoJPhkBFGH4DwQDQjjAcmWeAmoTonGsXB0QwIEgoBS7MuEQgoKOsAAAAASUVORK5CYII=")]
    public void Every_colour_type_bit_depth_and_row_filter_is_read(int colourType, int depth, string file)
    {
        var picture = Png.Read(Convert.FromBase64String(file));
        Assert.Equal((ReferenceWidth, ReferenceHeight), (picture.Width, picture.Height));
        Assert.Equal(colourType == 3 ? 8 : depth, picture.BitDepth);
        Assert.Null(picture.Colour);
        for (var y = 0; y < ReferenceHeight; y++)
        {
            for (var x = 0; x < ReferenceWidth; x++)
            {
                (ushort R, ushort G, ushort B, ushort A) expected;
                var first = Reference(x, y, 0, depth);
                switch (colourType)
                {
                    case 0:
                        var transparent = depth == 8 && first == Reference(3, 2, 0, 8);
                        expected = (Scaled(first, depth), Scaled(first, depth), Scaled(first, depth), transparent ? (ushort)0 : ushort.MaxValue);
                        break;
                    case 3:
                        var index = first % 13;
                        byte[] alpha = [255, 0, 128];
                        expected = ((ushort)(index * 19 % 256 * 257), (ushort)((255 - (index * 17)) * 257), (ushort)(index * index % 256 * 257), (ushort)((index < 3 ? alpha[index] : 255) * 257));
                        break;
                    case 4:
                        expected = (Scaled(first, depth), Scaled(first, depth), Scaled(first, depth), Scaled(Reference(x, y, 1, depth), depth));
                        break;
                    default:
                        expected = (Scaled(first, depth), Scaled(Reference(x, y, 1, depth), depth), Scaled(Reference(x, y, 2, depth), depth),
                            colourType == 6 ? Scaled(Reference(x, y, 3, depth), depth) : ushort.MaxValue);
                        break;
                }

                var at = ((y * ReferenceWidth) + x) * 4;
                Assert.Equal(expected, (picture.Samples[at], picture.Samples[at + 1], picture.Samples[at + 2], picture.Samples[at + 3]));
            }
        }
    }

    [Fact]
    public void A_sixteen_bit_picture_written_is_read_back_sample_for_sample_with_its_colour_description()
    {
        const int Width = 301, Height = 47;
        var rgb = new ushort[Width * Height * 3];
        var random = new Random(7);
        for (var i = 0; i < rgb.Length; i++)
        {
            // Smooth in places, noisy in others, with both ends of the range present.
            rgb[i] = i % 5 == 0 ? (ushort)random.Next(65536) : (ushort)(i * 13);
        }

        rgb[0] = 0;
        rgb[1] = 65535;
        using var file = new MemoryStream();
        Png.WriteRgb16(file, Width, Height, rgb, PngColour.Bt2020Pq);
        Assert.True(Png.IsPng(file.ToArray()));

        var picture = Png.Read(file.ToArray());
        Assert.Equal((Width, Height, 16), (picture.Width, picture.Height, picture.BitDepth));
        Assert.Equal(new PngColour(9, 16, true), picture.Colour);
        for (var i = 0; i < Width * Height; i++)
        {
            Assert.Equal((rgb[i * 3], rgb[(i * 3) + 1], rgb[(i * 3) + 2], ushort.MaxValue),
                (picture.Samples[i * 4], picture.Samples[(i * 4) + 1], picture.Samples[(i * 4) + 2], picture.Samples[(i * 4) + 3]));
        }
    }

    [Fact]
    public void An_eight_bit_picture_written_is_read_back_and_alpha_is_dropped()
    {
        const int Width = 33, Height = 9;
        var rgba = new uint[Width * Height];
        for (var i = 0; i < rgba.Length; i++)
        {
            rgba[i] = (uint)(i * 2654435761u);
        }

        using var file = new MemoryStream();
        Png.WriteRgb8(file, Width, Height, rgba);
        var picture = Png.Read(file.ToArray());
        Assert.Equal((Width, Height, 8), (picture.Width, picture.Height, picture.BitDepth));
        Assert.Null(picture.Colour);
        Assert.Equal(rgba.Select(p => p | 0xFF00_0000u), picture.ToRgba8());
    }

    /// <summary>A picture data stream larger than one chunk is split, and the pieces are put together again.</summary>
    [Fact]
    public void A_picture_too_large_for_one_chunk_is_written_as_several()
    {
        const int Width = 1024, Height = 600;
        var rgb = new ushort[Width * Height * 3];
        new Random(3).NextBytes(System.Runtime.InteropServices.MemoryMarshal.AsBytes(rgb.AsSpan()));
        using var file = new MemoryStream();
        Png.WriteRgb16(file, Width, Height, rgb);
        var bytes = file.ToArray();
        Assert.True(CountChunks(bytes, "IDAT") >= 3, "noise of 3.6 MB cannot fit in fewer than three 1 MiB chunks");
        var picture = Png.Read(bytes);
        Assert.Equal(rgb[^1], picture.Samples[^2]);
        Assert.Equal(rgb[12345 * 3], picture.Samples[12345 * 4]);
    }

    [Fact]
    public void Sixteen_bit_samples_become_eight_by_rounding()
    {
        // An 8-bit value v is 257 v in 16 bits, so the halfway points are at 257 (v + 0.5): 32767.5 and 65406.5 here.
        var picture = new PngImage(3, 1, [0, 128, 65535, 65535, 32767, 32768, 65406, 0, 129, 65407, 257, 256], 16, null);
        Assert.Equal([0xFFFF_0000u, 0x00FE_807Fu, 0x0101_FF01u], picture.ToRgba8());
    }

    public static TheoryData<string, string> DamagedFiles()
    {
        using var stream = new MemoryStream();
        Png.WriteRgb8(stream, 4, 4, new uint[16]);
        var good = stream.ToArray();
        var data = new TheoryData<string, string>();
        void Add(string what, string message, Action<List<byte>> damage)
        {
            var bytes = good.ToList();
            damage(bytes);
            data.Add(Convert.ToBase64String([.. bytes]), message);
            _ = what;
        }

        Add("not a PNG", "not a PNG file", b => b[0] = 0x88);
        Add("cut short", "the file ends in the middle of a chunk", b => b.RemoveRange(b.Count - 5, 5));
        Add("no end chunk", "the file ends in the middle of a chunk", b => b.RemoveRange(b.Count - 12, 12));
        Add("a flipped bit in the header", "a chunk's checksum is wrong: the file is damaged", b => b[17] ^= 1);
        Add("a length that runs past the end", "the file ends in the middle of a chunk", b => b[8] = 0x7F);
        return data;
    }

    [Theory]
    [MemberData(nameof(DamagedFiles))]
    public void A_damaged_file_is_refused_with_the_reason(string file, string message)
    {
        var e = Assert.Throws<PngException>(() => Png.Read(Convert.FromBase64String(file)));
        Assert.Equal(message, e.Message);
    }

    [Fact]
    public void What_is_not_a_png_is_told_apart_before_reading()
    {
        Assert.False(Png.IsPng([]));
        Assert.False(Png.IsPng("GIF89a"u8));
        Assert.False(Png.IsPng([0x89, 0x50, 0x4E, 0x47]));
        Assert.True(Png.IsPng([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]));
        Assert.Equal("the file ends in the middle of a chunk", Assert.Throws<PngException>(() => Png.Read([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A])).Message);
    }

    /// <summary>Files put together chunk by chunk here, to say things the writer never says.</summary>
    [Fact]
    public void Headers_that_ask_for_what_is_not_read_are_refused()
    {
        static byte[] Header(uint width, uint height, byte depth, byte colourType, byte interlace = 0)
        {
            var header = new byte[13];
            BinaryPrimitives.WriteUInt32BigEndian(header, width);
            BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4), height);
            (header[8], header[9], header[12]) = (depth, colourType, interlace);
            return header;
        }

        var rows = Zlib(new byte[(1 + 3) * 1]);
        Assert.Equal("interlaced PNG files are not read: save it without interlacing",
            Assert.Throws<PngException>(() => Png.Read(File(("IHDR", Header(1, 1, 8, 2, interlace: 1)), ("IDAT", rows), ("IEND", [])))).Message);
        Assert.Equal("colour type 2 with 4 bits is not a PNG format",
            Assert.Throws<PngException>(() => Png.Read(File(("IHDR", Header(1, 1, 4, 2)), ("IDAT", rows), ("IEND", [])))).Message);
        Assert.Equal("colour type 5 with 8 bits is not a PNG format",
            Assert.Throws<PngException>(() => Png.Read(File(("IHDR", Header(1, 1, 8, 5)), ("IDAT", rows), ("IEND", [])))).Message);

        // A format PNG has, with a compression or filter method it does not: said as that.
        var odd = Header(1, 1, 16, 0);
        odd[11] = 1;
        Assert.Equal("compression method 0 with filter method 1 is not PNG's (both are 0)",
            Assert.Throws<PngException>(() => Png.Read(File(("IHDR", odd), ("IDAT", rows), ("IEND", [])))).Message);
        Assert.Equal("a picture of 0 x 1 is outside what is read (1 to 16384 each way)",
            Assert.Throws<PngException>(() => Png.Read(File(("IHDR", Header(0, 1, 8, 2)), ("IDAT", rows), ("IEND", [])))).Message);
        Assert.Equal("a picture of 16385 x 1 is outside what is read (1 to 16384 each way)",
            Assert.Throws<PngException>(() => Png.Read(File(("IHDR", Header(16385, 1, 8, 2)), ("IDAT", rows), ("IEND", [])))).Message);
        Assert.Equal("a picture of 4294967295 x 4294967295 is outside what is read (1 to 16384 each way)",
            Assert.Throws<PngException>(() => Png.Read(File(("IHDR", Header(uint.MaxValue, uint.MaxValue, 8, 2)), ("IDAT", rows), ("IEND", [])))).Message);

        // Each way within the limit, but more pixels than are read: nothing that size is allocated first.
        Assert.Equal("a picture of 16384 x 16384 has more pixels than are read (33554432)",
            Assert.Throws<PngException>(() => Png.Read(File(("IHDR", Header(16384, 16384, 16, 6)), ("IDAT", rows), ("IEND", [])))).Message);
        Assert.Equal("the file does not begin with a header chunk",
            Assert.Throws<PngException>(() => Png.Read(File(("IDAT", rows), ("IEND", [])))).Message);
        Assert.Equal("the header chunk is malformed",
            Assert.Throws<PngException>(() => Png.Read(File(("IHDR", Header(1, 1, 8, 2)), ("IHDR", Header(1, 1, 8, 2)), ("IEND", [])))).Message);
        Assert.Equal("a palette picture without a palette",
            Assert.Throws<PngException>(() => Png.Read(File(("IHDR", Header(1, 1, 8, 3)), ("IDAT", Zlib(new byte[2])), ("IEND", [])))).Message);
        Assert.Equal("the palette is malformed",
            Assert.Throws<PngException>(() => Png.Read(File(("IHDR", Header(1, 1, 8, 3)), ("PLTE", [1, 2]), ("IEND", [])))).Message);
        Assert.Equal("a pixel names a colour the palette does not have",
            Assert.Throws<PngException>(() => Png.Read(File(("IHDR", Header(1, 1, 8, 3)), ("PLTE", [1, 2, 3]), ("IDAT", Zlib([0, 1])), ("IEND", [])))).Message);
    }

    [Fact]
    public void Picture_data_that_is_short_damaged_or_wrongly_filtered_is_refused()
    {
        static byte[] Header()
        {
            var header = new byte[13];
            header[3] = 2;
            header[7] = 2;
            (header[8], header[9]) = (8, 2);
            return header;
        }

        // 2 x 2 RGB: two rows of a filter byte and six bytes.
        Assert.Equal("the picture data ends before the last row",
            Assert.Throws<PngException>(() => Png.Read(File(("IHDR", Header()), ("IDAT", Zlib(new byte[7])), ("IEND", [])))).Message);
        Assert.Equal("the picture data ends before the last row",
            Assert.Throws<PngException>(() => Png.Read(File(("IHDR", Header()), ("IEND", [])))).Message);
        Assert.Equal("the picture data is damaged",
            Assert.Throws<PngException>(() => Png.Read(File(("IHDR", Header()), ("IDAT", [0x78, 0x9C, 0xFF, 0xFF, 0xFF, 0xFF]), ("IEND", [])))).Message);

        // A zlib stream that asks for a preset dictionary: zlib's own kind of failure, reported like any other damage.
        Assert.Equal("the picture data is damaged",
            Assert.Throws<PngException>(() => Png.Read(File(("IHDR", Header()), ("IDAT", [0x78, 0xBB, 0x00, 0x00, 0x00, 0x00, 0x01, 0x02]), ("IEND", [])))).Message);
        var rows = new byte[14];
        rows[7] = 5;
        Assert.Equal("row 1 uses filter 5, which PNG does not have",
            Assert.Throws<PngException>(() => Png.Read(File(("IHDR", Header()), ("IDAT", Zlib(rows)), ("IEND", [])))).Message);
    }

    /// <summary>
    /// The first row has no row above it, which each filter but None and Sub has to allow for. The rows are filtered
    /// here as the PNG specification says, not by anything of the reader's.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void Every_filter_is_undone_on_a_first_row(int filter)
    {
        // 3 x 2 RGB, 8 bits. Row 0 uses the filter under test; row 1 uses it too, with row 0 above.
        byte[][] picture = [[10, 200, 30, 250, 5, 60, 7, 80, 255], [0, 100, 20, 30, 240, 50, 60, 70, 128]];
        var rows = new List<byte>();
        for (var y = 0; y < 2; y++)
        {
            rows.Add((byte)filter);
            for (var i = 0; i < 9; i++)
            {
                int left = i >= 3 ? picture[y][i - 3] : 0;
                int up = y > 0 ? picture[y - 1][i] : 0;
                int upLeft = y > 0 && i >= 3 ? picture[y - 1][i - 3] : 0;
                var predicted = filter switch
                {
                    1 => left,
                    2 => up,
                    3 => (left + up) / 2,
                    _ => Paeth(left, up, upLeft),
                };
                rows.Add((byte)(picture[y][i] - predicted));
            }
        }

        var header = new byte[13];
        header[3] = 3;
        header[7] = 2;
        (header[8], header[9]) = (8, 2);
        var read = Png.Read(File(("IHDR", header), ("IDAT", Zlib([.. rows])), ("IEND", []))).ToRgba8();
        for (var y = 0; y < 2; y++)
        {
            for (var x = 0; x < 3; x++)
            {
                var expected = 0xFF00_0000u | picture[y][x * 3] | ((uint)picture[y][(x * 3) + 1] << 8) | ((uint)picture[y][(x * 3) + 2] << 16);
                Assert.Equal(expected, read[(y * 3) + x]);
            }
        }

        static int Paeth(int a, int b, int c)
        {
            var p = a + b - c;
            var (pa, pb, pc) = (Math.Abs(p - a), Math.Abs(p - b), Math.Abs(p - c));
            return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
        }
    }

    /// <summary>A <c>tRNS</c> chunk of a picture without an alpha channel names the one colour that is transparent.</summary>
    [Fact]
    public void A_transparent_colour_of_a_truecolour_or_grey_picture_is_read_as_alpha()
    {
        var header = new byte[13];
        header[3] = 2;
        header[7] = 1;
        (header[8], header[9]) = (8, 2);
        byte[] rows = [0, 1, 2, 3, 9, 8, 7];
        var rgb = Png.Read(File(("IHDR", header), ("tRNS", [0, 9, 0, 8, 0, 7]), ("IDAT", Zlib(rows)), ("IEND", []))).ToRgba8();
        Assert.Equal([0xFF03_0201u, 0x0007_0809u], rgb);

        // Without the chunk, and with a chunk too short to name a colour, everything is opaque.
        Assert.Equal([0xFF03_0201u, 0xFF07_0809u], Png.Read(File(("IHDR", header), ("IDAT", Zlib(rows)), ("IEND", []))).ToRgba8());
        Assert.Equal([0xFF03_0201u, 0xFF07_0809u], Png.Read(File(("IHDR", header), ("tRNS", [0, 9]), ("IDAT", Zlib(rows)), ("IEND", []))).ToRgba8());

        (header[8], header[9]) = (8, 0);
        var grey = Png.Read(File(("IHDR", header), ("tRNS", [0, 200]), ("IDAT", Zlib([0, 100, 200])), ("IEND", []))).ToRgba8();
        Assert.Equal([0xFF64_6464u, 0x00C8_C8C8u], grey);
    }

    /// <summary>
    /// The writer checked without the reader: the file is taken apart here (chunks, checksums, zlib, the Sub filter)
    /// and must hold the samples given, big-endian, and say it is BT.2020 PQ at full range.
    /// </summary>
    [Fact]
    public void A_written_sixteen_bit_picture_is_what_the_png_specification_says()
    {
        const int Width = 5;
        const int Height = 3;
        var samples = new ushort[Width * Height * 3];
        for (var i = 0; i < samples.Length; i++)
        {
            samples[i] = (ushort)((i * 4099) + 257);
        }

        using var written = new MemoryStream();
        Png.WriteRgb16(written, Width, Height, samples, PngColour.Bt2020Pq);
        var file = written.ToArray();
        Assert.True(file.AsSpan(0, 8).SequenceEqual<byte>([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]));

        var chunks = new List<(string Type, byte[] Data)>();
        for (var position = 8; position < file.Length;)
        {
            var length = (int)BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(position));
            var typeAndData = file.AsSpan(position + 4, 4 + length).ToArray();
            Assert.Equal(Crc32(typeAndData), BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(position + 8 + length)));
            chunks.Add((System.Text.Encoding.ASCII.GetString(typeAndData, 0, 4), typeAndData[4..]));
            position += 12 + length;
        }

        Assert.Equal(["IHDR", "cICP", "IDAT", "IEND"], chunks.Select(c => c.Type));
        byte[] header = [0, 0, 0, Width, 0, 0, 0, Height, 16, 2, 0, 0, 0];
        Assert.Equal(header, chunks[0].Data);
        Assert.Equal([9, 16, 0, 1], chunks[1].Data); // BT.2020 primaries, PQ, RGB, full range
        Assert.Empty(chunks[3].Data);

        using var zlib = new ZLibStream(new MemoryStream(chunks[2].Data), CompressionMode.Decompress);
        using var inflated = new MemoryStream();
        zlib.CopyTo(inflated);
        var rows = inflated.ToArray();
        const int Stride = Width * 6;
        Assert.Equal((Stride + 1) * Height, rows.Length);
        for (var y = 0; y < Height; y++)
        {
            var row = rows.AsSpan(y * (Stride + 1), Stride + 1);
            Assert.InRange(row[0], (byte)0, (byte)1); // None or Sub: the two that need no row above
            for (var i = 0; i < Stride; i++)
            {
                if (row[0] == 1 && i >= 6)
                {
                    row[1 + i] += row[1 + i - 6];
                }
            }

            for (var i = 0; i < Width * 3; i++)
            {
                Assert.Equal(samples[(y * Width * 3) + i], BinaryPrimitives.ReadUInt16BigEndian(row[(1 + (i * 2))..]));
            }
        }
    }

    [Fact]
    public void Pictures_that_cannot_be_written_are_refused()
    {
        using var file = new MemoryStream();
        Assert.Throws<ArgumentOutOfRangeException>(() => Png.WriteRgb8(file, 0, 4, []));
        Assert.Throws<ArgumentOutOfRangeException>(() => Png.WriteRgb16(file, 4, 16385, new ushort[12]));
        Assert.Throws<ArgumentException>(() => Png.WriteRgb8(file, 4, 4, new uint[15]));
        Assert.Throws<ArgumentException>(() => Png.WriteRgb16(file, 4, 4, new ushort[16]));
        Assert.Equal(0, file.Length);
    }

    private static byte[] Zlib(byte[] data)
    {
        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
        {
            zlib.Write(data);
        }

        return compressed.ToArray();
    }

    /// <summary>A PNG file of the given chunks, each with its right checksum.</summary>
    private static byte[] File(params (string Type, byte[] Data)[] chunks)
    {
        using var file = new MemoryStream();
        file.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        Span<byte> word = stackalloc byte[4];
        foreach (var (type, data) in chunks)
        {
            BinaryPrimitives.WriteUInt32BigEndian(word, (uint)data.Length);
            file.Write(word);
            var typeAndData = System.Text.Encoding.ASCII.GetBytes(type).Concat(data).ToArray();
            file.Write(typeAndData);
            BinaryPrimitives.WriteUInt32BigEndian(word, Crc32(typeAndData));
            file.Write(word);
        }

        return file.ToArray();
    }

    /// <summary>The checksum PNG uses, bit by bit: not the reader's table.</summary>
    private static uint Crc32(byte[] data)
    {
        var crc = 0xFFFF_FFFFu;
        foreach (var b in data)
        {
            crc ^= b;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB8_8320u : crc >> 1;
            }
        }

        return ~crc;
    }

    private static int CountChunks(byte[] file, string type)
    {
        var count = 0;
        for (var position = 8; position + 12 <= file.Length;)
        {
            var length = (int)BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(position));
            if (System.Text.Encoding.ASCII.GetString(file, position + 4, 4) == type)
            {
                count++;
            }

            position += 12 + length;
        }

        return count;
    }
}
