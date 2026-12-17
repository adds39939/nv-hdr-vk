using NvHdrVk.Core.Color;
using NvHdrVk.Core.Settings;
using NvHdrVk.Core.TrueHdr;
using NvHdrVk.Vfx.Tests.Support;
using NvVkCommon.Core.Color;

namespace NvHdrVk.Vfx.Tests;

/// <summary>
/// What TrueHDR is, held as tests: a function of the pixel's colour and the tunables only. If an SDK update makes the
/// effect look at a pixel's surroundings or at earlier frames, these fail, and every design decision resting on
/// "per pixel" has to be looked at again.
/// </summary>
[Trait("Category", "Gpu")]
[Trait("Category", "Vfx")]
[Collection(GpuSerialDefinition.Name)]
public class TrueHdrTableTests
{
    private const int Width = 1920;
    private const int Height = 1080;

    public static TheoryData<bool, int, int, int, int> Settings => new()
    {
        { true, 1000, 50, 0, 0 },
        { false, 1000, 50, 0, 0 },
        { true, 650, 30, 40, 60 },
        { true, 2000, 100, -100, -100 },
        { false, 1350, 80, 10, 75 },
    };

    [Theory]
    [MemberData(nameof(Settings))]
    public void The_table_gives_what_the_effect_gives_for_every_pixel_of_every_picture(bool debanding, int peak, int grey, int contrast, int saturation)
    {
        Hardware.Need();
        var settings = HdrSettings.Default with { Debanding = debanding, PeakNits = peak, MiddleGrey = grey, Contrast = contrast, Saturation = saturation };
        using var rig = new Rig(Width, Height);
        var table = new uint[TrueHdrTable.Entries];
        TrueHdrTable.Build(rig.Context, settings, table);
        using var effect = TrueHdrEffect.Load(rig.Stream, rig.Input.AsImage(), rig.Output.AsImage(), settings);

        // Above 1,000 nits the table is the effect's picture multiplied up, and so is what it is compared with.
        var scale = TrueHdrScale.Of(settings);
        foreach (var (name, picture) in Pictures.All(Width, Height))
        {
            rig.Stream.CopyImageFromHost(picture, rig.Input.AsImage());
            effect.Enqueue(rig.Input.AsImage(), rig.Output.AsImage());
            var output = rig.ReadOutput();
            scale.Apply(output);
            var differing = 0;
            var first = -1;
            for (var i = 0; i < output.Length; i++)
            {
                if (output[i] != table[TrueHdrTable.IndexOf(picture[i])])
                {
                    differing++;
                    first = first < 0 ? i : first;
                }
            }

            Assert.True(
                differing == 0,
                differing == 0 ? "" : $"{name}: {differing} pixels are not what the table has for their colour; the first at ({first % Width}, {first / Width}): input {picture[first]:x8}, effect {output[first]:x8}, table {table[TrueHdrTable.IndexOf(picture[first])]:x8}");
        }
    }

    [Fact]
    public void The_table_is_ordered_by_colour_and_opaque()
    {
        Hardware.Need();
        using var rig = new Rig(64, 64);
        var table = new uint[TrueHdrTable.Entries];
        TrueHdrTable.Build(rig.Context, HdrSettings.Default, table);

        Assert.Equal(Rgb10A2.Pack(0, 0, 0), table[TrueHdrTable.IndexOf(0, 0, 0)]);
        Assert.All(table.Where((_, i) => i % 4099 == 0), word => Assert.Equal(3u, word >> 30));

        // White is the brightest grey and about the peak; greys rise with their level.
        static double Nits(uint word) => TransferFunctions.PqDecode(Rgb10A2.Dequantize((word >> 10) & 1023));
        Assert.InRange(Nits(table[TrueHdrTable.IndexOf(255, 255, 255)]), 980, 1020);
        Assert.InRange(Nits(table[TrueHdrTable.IndexOf(128, 128, 128)]), 49, 53);
        for (var level = 1; level < 256; level++)
        {
            var below = table[TrueHdrTable.IndexOf((byte)(level - 1), (byte)(level - 1), (byte)(level - 1))];
            var here = table[TrueHdrTable.IndexOf((byte)level, (byte)level, (byte)level)];
            Assert.True(((here >> 10) & 1023) > ((below >> 10) & 1023), $"grey {level} is not brighter than grey {level - 1}");
        }

        // Red in the low byte: pure red comes out with more red than blue, pure blue the other way round.
        Rgb10A2.Unpack(table[TrueHdrTable.IndexOf(255, 0, 0)], out var r1, out _, out var b1, out _);
        Rgb10A2.Unpack(table[TrueHdrTable.IndexOf(0, 0, 255)], out var r2, out _, out var b2, out _);
        Assert.True(r1 > b1 && b2 > r2);

        Assert.Throws<ArgumentException>(() => TrueHdrTable.Build(rig.Context, HdrSettings.Default, new uint[100]));
    }

    /// <summary>
    /// What <see cref="TrueHdrScale"/> rests on: the effect's picture scales with its peak and middle grey. For half
    /// of both it writes half the light for every colour, to within a 10-bit code, so a peak the effect does not write
    /// can be had by multiplying the picture of one it does. (Away from neutral saturation a few saturated colours
    /// differ by more, which is why this is held at neutral.)
    /// </summary>
    [Theory]
    [InlineData(1000, 50, 500, 25, 0)]
    [InlineData(1000, 100, 400, 40, 60)]
    [InlineData(1000, 20, 500, 10, -60)]
    public void Half_the_peak_and_half_the_middle_grey_is_half_the_light_for_every_colour(int peak, int grey, int lowerPeak, int lowerGrey, int contrast)
    {
        Hardware.Need();
        using var rig = new Rig(64, 64);
        var d = HdrSettings.Default with { Contrast = contrast };
        var whole = new uint[TrueHdrTable.Entries];
        var part = new uint[TrueHdrTable.Entries];
        TrueHdrTable.Build(rig.Context, d with { PeakNits = peak, MiddleGrey = grey }, whole);
        TrueHdrTable.Build(rig.Context, d with { PeakNits = lowerPeak, MiddleGrey = lowerGrey }, part);
        new TrueHdrScale(lowerPeak, lowerGrey, peak / (double)lowerPeak).Apply(part);

        var worst = 0;
        var at = 0;
        for (var i = 0; i < whole.Length; i++)
        {
            Rgb10A2.Unpack(whole[i], out var r1, out var g1, out var b1, out _);
            Rgb10A2.Unpack(part[i], out var r2, out var g2, out var b2, out _);
            var off = Math.Max(Math.Abs((int)r1 - (int)r2), Math.Max(Math.Abs((int)g1 - (int)g2), Math.Abs((int)b1 - (int)b2)));
            if (off > worst)
            {
                (worst, at) = (off, i);
            }
        }

        Assert.True(worst <= 1, $"colour {at:x6}: {whole[at]:x8} at the whole peak, {part[at]:x8} multiplied up, {worst} codes apart");
    }

    /// <summary>
    /// A table for a peak above the 1,000 nits the effect writes goes up to that peak, and its brightest greys are
    /// still apart: asked for 2,000 itself, the effect writes every grey from 247 up as the same 1,000 nits.
    /// </summary>
    [Fact]
    public void A_table_for_a_peak_above_what_the_effect_writes_reaches_it_without_flattening_the_highlights()
    {
        Hardware.Need();
        using var rig = new Rig(64, 64);
        var table = new uint[TrueHdrTable.Entries];
        TrueHdrTable.Build(rig.Context, HdrSettings.Default with { PeakNits = 2000 }, table);

        static uint Green(uint word) => (word >> 10) & 1023;
        static double Nits(uint word) => TransferFunctions.PqDecode(Rgb10A2.Dequantize(Green(word)));
        Assert.InRange(Nits(table[TrueHdrTable.IndexOf(255, 255, 255)]), 1960, 2040);
        Assert.InRange(Nits(table[TrueHdrTable.IndexOf(128, 128, 128)]), 48, 54);
        for (var level = 201; level < 256; level++)
        {
            var below = table[TrueHdrTable.IndexOf((byte)(level - 1), (byte)(level - 1), (byte)(level - 1))];
            var here = table[TrueHdrTable.IndexOf((byte)level, (byte)level, (byte)level)];
            Assert.True(Green(here) > Green(below), $"grey {level} is not brighter than grey {level - 1}");
        }

        Assert.All(table.Where((_, i) => i % 4099 == 0), word => Assert.Equal(3u, word >> 30));
    }

    /// <summary>
    /// Debanding changes nothing in the output with SDK 1.3.0 (and costs time): the two tables are the same and so is
    /// every picture. When this fails, an SDK has started to deband, and the setting's default wants another look.
    /// </summary>
    [Fact]
    public void Debanding_changes_no_pixel_of_any_picture()
    {
        Hardware.Need();
        using var rig = new Rig(Width, Height);
        using var effect = TrueHdrEffect.Load(rig.Stream, rig.Input.AsImage(), rig.Output.AsImage(), HdrSettings.Default);
        foreach (var (name, picture) in Pictures.All(Width, Height))
        {
            rig.Stream.CopyImageFromHost(picture, rig.Input.AsImage());
            effect.Apply(HdrSettings.Default with { Debanding = true });
            effect.Enqueue(rig.Input.AsImage(), rig.Output.AsImage());
            var with = rig.ReadOutput();
            effect.Apply(HdrSettings.Default with { Debanding = false });
            effect.Enqueue(rig.Input.AsImage(), rig.Output.AsImage());
            var without = rig.ReadOutput();
            Assert.True(with.AsSpan().SequenceEqual(without), $"{name}: debanding changed the picture");
        }
    }
}

/// <summary>Pictures made to catch an effect that looks beyond the pixel: noise, bands, smooth fields, small highlights.</summary>
internal static class Pictures
{
    public static IEnumerable<(string Name, uint[] Pixels)> All(int width, int height)
    {
        yield return ("the probe's frame", ProbeFrame.Rgba(width, height));

        var random = new Random(20261202);
        var noise = new uint[width * height];
        for (var i = 0; i < noise.Length; i++)
        {
            noise[i] = (uint)random.Next() | ((uint)random.Next(4) << 30); // any alpha
        }

        yield return ("noise", noise);

        // Wide bands of neighbouring greys: what a debanding filter exists for.
        var bands = new uint[width * height];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var c = (uint)(40 + (x / 96) + (y / 270 * 60));
                bands[(y * width) + x] = 0xFF000000u | c | (c << 8) | (c << 16);
            }
        }

        yield return ("wide grey bands", bands);

        // A sky: a slow two-way colour gradient with a little noise, and a small sun.
        var sky = new uint[width * height];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var t = (double)y / height;
                var u = (double)x / width;
                var r = (uint)Math.Clamp((40 + (120 * t) + (20 * u)) + random.Next(-1, 2), 0, 255);
                var g = (uint)Math.Clamp((80 + (100 * t)) + random.Next(-1, 2), 0, 255);
                var b = (uint)Math.Clamp((200 - (40 * t) + (10 * u)) + random.Next(-1, 2), 0, 255);
                var dx = x - (width * 3 / 4);
                var dy = y - (height / 4);
                sky[(y * width) + x] = (dx * dx) + (dy * dy) < 24 * 24 ? 0xFFFFFFFFu : 0xFF000000u | r | (g << 8) | (b << 16);
            }
        }

        yield return ("a sky with a small sun", sky);

        // Night: almost black with single bright pixels and a few saturated lights.
        var night = new uint[width * height];
        Array.Fill(night, 0xFF040302u);
        for (var i = 0; i < 4000; i++)
        {
            night[random.Next(night.Length)] = i % 3 == 0 ? 0xFFFFFFFFu : 0xFF000000u | (uint)random.Next(1 << 24);
        }

        yield return ("night with points of light", night);
    }
}
