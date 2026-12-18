namespace NvHdrVk.TestHost;

/// <summary>
/// The test pictures, as 8-bit BGRA with sRGB-encoded values: what an SDR game puts in its swapchain. A game doing its own
/// HDR in scRGB has them as half floats (<see cref="ToScRgb"/>).
/// </summary>
internal static class Patterns
{
    /// <summary>The side of the white square at the top left of <see cref="Bars"/>, which the host moves around the picture.</summary>
    public const int BoxSize = 64;

    /// <summary>
    /// The top two thirds: eight vertical bars (white, yellow, cyan, green, magenta, red, blue, black) at full level.
    /// The bottom third: a horizontal grey ramp, 0 at the left to 255 at the right. A white square at the top left.
    /// </summary>
    public static void Bars(Span<byte> bgra, int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(bgra.Length, width * height * 4);
        ReadOnlySpan<byte> bars =
        [
            255, 255, 255,
            0, 255, 255,
            255, 255, 0,
            0, 255, 0,
            255, 0, 255,
            0, 0, 255,
            255, 0, 0,
            0, 0, 0,
        ];
        var rampFrom = height * 2 / 3;
        for (var y = 0; y < height; y++)
        {
            var row = bgra.Slice(y * width * 4, width * 4);
            for (var x = 0; x < width; x++)
            {
                byte b, g, r;
                if (x < BoxSize && y < BoxSize)
                {
                    b = g = r = 255;
                }
                else if (y >= rampFrom)
                {
                    b = g = r = (byte)(x * 255 / Math.Max(1, width - 1));
                }
                else
                {
                    var bar = Math.Min(7, x * 8 / width) * 3;
                    (b, g, r) = (bars[bar], bars[bar + 1], bars[bar + 2]);
                }

                row[x * 4] = b;
                row[(x * 4) + 1] = g;
                row[(x * 4) + 2] = r;
                row[(x * 4) + 3] = 255;
            }
        }
    }

    /// <summary>The colour the <see cref="Pattern.Clear"/> pattern shows for a frame: a slow walk round the hues.</summary>
    public static (float R, float G, float B) ClearColor(long frame)
    {
        var phase = frame % 360 / 60.0f;
        var rising = phase - MathF.Floor(phase);
        return (int)phase switch
        {
            0 => (1, rising, 0),
            1 => (1 - rising, 1, 0),
            2 => (0, 1, rising),
            3 => (0, 1 - rising, 1),
            4 => (rising, 0, 1),
            _ => (1, 0, 1 - rising),
        };
    }

    /// <summary>The white of <see cref="ToScRgb"/>: BT.2408's reference white, 203 nits, at scRGB's 80 nits to 1.0.</summary>
    public const double ScRgbWhite = 203.0 / 80.0;

    /// <summary>
    /// An 8-bit BGRA picture of sRGB-encoded values as scRGB half floats (R, G, B, A from the low bits up): linear
    /// light with BT.709's primaries, white at <see cref="ScRgbWhite"/>, as a game doing its own HDR in scRGB makes it.
    /// </summary>
    public static void ToScRgb(ReadOnlySpan<byte> bgra, Span<ulong> pixels)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(bgra.Length, pixels.Length * 4);
        Span<ulong> levels = stackalloc ulong[256];
        for (var i = 0; i < levels.Length; i++)
        {
            var v = i / 255.0;
            var linear = v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
            levels[i] = BitConverter.HalfToUInt16Bits((Half)(linear * ScRgbWhite));
        }

        var one = (ulong)BitConverter.HalfToUInt16Bits((Half)1.0);
        for (var i = 0; i < pixels.Length; i++)
        {
            pixels[i] = levels[bgra[(i * 4) + 2]] | (levels[bgra[(i * 4) + 1]] << 16) | (levels[bgra[i * 4]] << 32) | (one << 48);
        }
    }
}
