using NvHdrVk.Core.Color;
using NvHdrVk.Core.Settings;
using NvHdrVk.Vfx.Tests.Support;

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

        foreach (var (name, picture) in Pictures.All(Width, Height))
        {
            rig.Stream.CopyImageFromHost(picture, rig.Input.AsImage());
            effect.Enqueue(rig.Input.AsImage(), rig.Output.AsImage());
            var output = rig.ReadOutput();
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
