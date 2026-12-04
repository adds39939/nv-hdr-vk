using NvHdrVk.Core.Color;

namespace NvHdrVk.Vulkan.Tests.Support;

/// <summary>
/// An SDR picture on the CPU. A pixel is red in the low byte, then green, blue and alpha: the bytes of an
/// <c>R8G8B8A8</c> image in memory order. Alpha is noise unless a pattern says otherwise: the converter must ignore it.
/// </summary>
internal sealed record Picture(string Name, int Width, int Height, uint[] Pixels)
{
    public static uint Rgba(int red, int green, int blue, int alpha = 0xFF) =>
        (uint)((red & 0xFF) | ((green & 0xFF) << 8) | ((blue & 0xFF) << 16) | ((alpha & 0xFF) << 24));

    public static Picture Make(string name, int width, int height, Func<int, int, uint> pixel)
    {
        var pixels = new uint[width * height];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                pixels[(y * width) + x] = pixel(x, y);
            }
        }

        return new Picture(name, width, height, pixels);
    }
}

/// <summary>The test pictures.</summary>
internal static class Patterns
{
    /// <summary>Every code 0 to 255 across, in bands of grey, red, green and blue. Wants a width of 256 to hold them all.</summary>
    public static Picture HorizontalRamp(int width, int height) => Picture.Make("horizontal ramp", width, height, (x, y) =>
    {
        var v = width == 1 ? 255 : x * 255 / (width - 1);
        return ((y * 4) / height) switch
        {
            0 => Picture.Rgba(v, v, v),
            1 => Picture.Rgba(v, 0, 0),
            2 => Picture.Rgba(0, v, 0),
            _ => Picture.Rgba(0, 0, v),
        };
    });

    /// <summary>Black at the top to full at the bottom, in columns of grey, yellow, cyan and magenta.</summary>
    public static Picture VerticalRamp(int width, int height) => Picture.Make("vertical ramp", width, height, (x, y) =>
    {
        var v = height == 1 ? 255 : y * 255 / (height - 1);
        return ((x * 4) / width) switch
        {
            0 => Picture.Rgba(v, v, v),
            1 => Picture.Rgba(v, v, 0),
            2 => Picture.Rgba(0, v, v),
            _ => Picture.Rgba(v, 0, v),
        };
    });

    /// <summary>The eight bars at 100% over the same at 75%.</summary>
    public static Picture ColourBars(int width, int height) => Picture.Make("colour bars", width, height, (x, y) =>
    {
        var bar = 7 - (x * 8 / width); // white, yellow, cyan, green, magenta, red, blue, black
        var level = y < height / 2 ? 255 : 191;
        return Picture.Rgba((bar & 2) != 0 ? level : 0, (bar & 4) != 0 ? level : 0, (bar & 1) != 0 ? level : 0);
    });

    /// <summary>Uniformly random red, green, blue and alpha.</summary>
    public static Picture Random(int width, int height, int seed)
    {
        var random = new Random(seed);
        var pixels = new uint[width * height];
        for (var i = 0; i < pixels.Length; i++)
        {
            pixels[i] = (uint)random.NextInt64(0, 1L << 32);
        }

        return new Picture($"random {seed}", width, height, pixels);
    }

    /// <summary>All 256 greys, one after another, with every alpha.</summary>
    public static Picture Greys(int width, int height) => Picture.Make("greys", width, height, (x, y) =>
    {
        var v = ((y * width) + x) & 0xFF;
        return Picture.Rgba(v, v, v, (y * 37) + x);
    });

    /// <summary>The three primaries and three secondaries alone, at every level.</summary>
    public static Picture Primaries(int width, int height) => Picture.Make("primaries", width, height, (x, y) =>
    {
        var v = 255 - (x & 0xFF);
        return (y % 6) switch
        {
            0 => Picture.Rgba(v, 0, 0),
            1 => Picture.Rgba(0, v, 0),
            2 => Picture.Rgba(0, 0, v),
            3 => Picture.Rgba(v, v, 0),
            4 => Picture.Rgba(0, v, v),
            _ => Picture.Rgba(v, 0, v),
        };
    });

    /// <summary>Black and white pixels in a checkerboard, then whole rows of each.</summary>
    public static Picture BlackAndWhite(int width, int height) => Picture.Make("black and white", width, height, (x, y) =>
    {
        var white = y < height / 2 ? ((x + y) & 1) == 0 : (y & 1) == 0;
        return white ? Picture.Rgba(255, 255, 255, x) : Picture.Rgba(0, 0, 0, x);
    });

    /// <summary>One colour everywhere.</summary>
    public static Picture Solid(int width, int height, uint pixel) => Picture.Make($"solid {pixel:x8}", width, height, (_, _) => pixel);

    /// <summary>All 16,777,216 colours once each, 4096 by 4096.</summary>
    public static Picture EveryColour()
    {
        var pixels = new uint[1 << 24];
        for (var i = 0; i < pixels.Length; i++)
        {
            pixels[i] = (uint)i | ((uint)(i * 31) << 24);
        }

        return new Picture("every colour", 4096, 4096, pixels);
    }

    /// <summary>The pictures the conformance tests run over, all one size.</summary>
    public static Picture[] All(int width, int height) =>
    [
        HorizontalRamp(width, height),
        VerticalRamp(width, height),
        ColourBars(width, height),
        Random(width, height, 20261202),
        Greys(width, height),
        Primaries(width, height),
        BlackAndWhite(width, height),
    ];
}

/// <summary>How a converted picture differs from what was expected, in 10-bit codes.</summary>
internal readonly record struct Difference(long Pixels, long OffByOne, long OffByMore, int Largest, long WrongAlpha, int FirstWorstIndex)
{
    public static Difference None { get; } = new(0, 0, 0, 0, 0, -1);

    public Difference Plus(Difference other) => new(
        Pixels + other.Pixels,
        OffByOne + other.OffByOne,
        OffByMore + other.OffByMore,
        Math.Max(Largest, other.Largest),
        WrongAlpha + other.WrongAlpha,
        Largest >= other.Largest ? FirstWorstIndex : other.FirstWorstIndex);

    public override string ToString() =>
        $"{Pixels} pixels: largest difference {Largest} code(s); {OffByOne} off by one ({(Pixels == 0 ? 0 : 100.0 * OffByOne / Pixels):0.###}%), {OffByMore} off by more; {WrongAlpha} with alpha other than 3";
}

/// <summary>The CPU side of a comparison: what <see cref="ShaderReference"/> says a picture converts to.</summary>
internal static class Expected
{
    /// <summary><see cref="ShaderReference.ConvertPixel"/> for every pixel, packed as <c>A2B10G10R10</c>.</summary>
    public static uint[] Convert(Picture picture, ShaderTransferParameters parameters)
    {
        var source = picture.Pixels;
        var result = new uint[source.Length];
        if (source.Length < 1 << 16)
        {
            for (var i = 0; i < source.Length; i++)
            {
                result[i] = One(source[i], parameters);
            }
        }
        else
        {
            // The reference is nine pow calls a pixel in double precision: worth every core for the large pictures.
            Parallel.For(0, picture.Height, y =>
            {
                for (int i = y * picture.Width, end = i + picture.Width; i < end; i++)
                {
                    result[i] = One(source[i], parameters);
                }
            });
        }

        return result;
    }

    public static uint One(uint rgba, in ShaderTransferParameters parameters) =>
        ShaderReference.ConvertPixel((byte)rgba, (byte)(rgba >> 8), (byte)(rgba >> 16), parameters);

    /// <summary>Compares two <c>A2B10G10R10</c> pictures channel by channel.</summary>
    public static Difference Compare(ReadOnlySpan<uint> expected, ReadOnlySpan<uint> actual)
    {
        Assert.Equal(expected.Length, actual.Length);
        long one = 0, more = 0, alpha = 0;
        var largest = 0;
        var worst = -1;
        for (var i = 0; i < expected.Length; i++)
        {
            var e = expected[i];
            var a = actual[i];
            if (e == a)
            {
                continue;
            }

            var d = Math.Max(
                Math.Abs((int)(e & 1023) - (int)(a & 1023)),
                Math.Max(Math.Abs((int)((e >> 10) & 1023) - (int)((a >> 10) & 1023)), Math.Abs((int)((e >> 20) & 1023) - (int)((a >> 20) & 1023))));
            if (d == 1)
            {
                one++;
            }
            else if (d > 1)
            {
                more++;
            }

            if (d > largest)
            {
                largest = d;
                worst = i;
            }

            if (a >> 30 != Rgb10A2.OpaqueAlpha)
            {
                alpha++;
            }
        }

        return new Difference(expected.Length, one, more, largest, alpha, worst);
    }

    /// <summary>Red and blue exchanged: an <c>A2R10G10B10</c> pixel as <c>A2B10G10R10</c> and back.</summary>
    public static void SwapRedAndBlue(Span<uint> pixels)
    {
        for (var i = 0; i < pixels.Length; i++)
        {
            var p = pixels[i];
            pixels[i] = (p & 0xC00FFC00) | ((p & 1023) << 20) | ((p >> 20) & 1023);
        }
    }
}
