using NvHdrVk.Core.Color;
using NvHdrVk.Core.Conversion;
using NvHdrVk.Core.Settings;
using NvHdrVk.Cuda;
using NvHdrVk.Vfx.Interop;
using NvHdrVk.Vfx.Tests.Support;
using NvVkCommon.Core.Color;

namespace NvHdrVk.Vfx.Tests;

/// <summary>
/// TrueHDR through <see cref="TrueHdrEffect"/>, on the GPU with the SDK. Everything here is skipped, with the reason,
/// on a machine without an NVIDIA GPU or without the SDK.
/// </summary>
[Trait("Category", "Gpu")]
[Trait("Category", "Vfx")]
[Collection(GpuSerialDefinition.Name)]
public unsafe class TrueHdrEffectTests
{
    private const int Width = 1280;
    private const int Height = 720;

    /// <summary>Nits of the picture's middle pixel, from its green channel.</summary>
    private static double MiddleNits(uint[] pixels, int width, int height) =>
        TransferFunctions.PqDecode(Rgb10A2.Dequantize((pixels[(height / 2 * width) + (width / 2)] >> 10) & 1023));

    private static (uint R, uint G, uint B) Middle(uint[] pixels, int width, int height)
    {
        Rgb10A2.Unpack(pixels[(height / 2 * width) + (width / 2)], out var r, out var g, out var b, out _);
        return (r, g, b);
    }

    private static uint[] Flat(byte red, byte green, byte blue)
    {
        var pixels = new uint[Width * Height];
        Array.Fill(pixels, 0xFF000000u | red | ((uint)green << 8) | ((uint)blue << 16));
        return pixels;
    }

    private static uint[] Flat(byte level) => Flat(level, level, level);

    /// <summary>
    /// The rule the whole pipeline rests on: what a run writes is the conversion of the picture it was given, not of an
    /// earlier one, also when nothing waits between the upload, the run and the read. (On a non-blocking stream every
    /// run returned the frame before, and the first returned black.)
    /// </summary>
    [Fact]
    public void Each_run_writes_the_conversion_of_its_own_input()
    {
        Hardware.Need();
        using var rig = new Rig(Width, Height);
        using var effect = TrueHdrEffect.Load(rig.Stream, rig.Input.AsImage(), rig.Output.AsImage(), HdrSettings.Default);
        byte[] levels = [64, 128, 192, 255, 0, 64, 64, 200, 10, 250, 128];
        var seen = new Dictionary<byte, uint>();
        foreach (var level in levels)
        {
            rig.Stream.CopyImageFromHost(Flat(level), rig.Input.AsImage());
            rig.Stream.FillImageAsync(rig.Output.AsImage(), 0x2AAAAAAA);
            effect.Enqueue(rig.Input.AsImage(), rig.Output.AsImage());
            var pixels = rig.ReadOutput();
            var middle = pixels[(Height / 2 * Width) + (Width / 2)];

            // The same input gives the same output wherever it comes in the sequence...
            if (seen.TryGetValue(level, out var before))
            {
                Assert.Equal(before, middle);
            }

            seen[level] = middle;

            // ...and a flat picture comes out flat.
            Assert.All(pixels, p => Assert.Equal(middle, p));
        }

        // Brighter in, brighter out, and black stays black: each result belongs to its own level.
        var byLevel = seen.OrderBy(p => p.Key).Select(p => (p.Value >> 10) & 1023).ToArray();
        Assert.Equal(0u, byLevel[0]);
        Assert.Equal(byLevel.Order(), byLevel);
        Assert.Equal(byLevel.Length, byLevel.Distinct().Count());
        Assert.Equal(levels.Length, effect.Runs);
        Assert.False(effect.IsFaulted);
    }

    [Fact]
    public void A_non_blocking_stream_is_refused()
    {
        Hardware.Need();
        using var rig = new Rig(Width, Height);
        using var stream = CudaStream.Create(rig.Context, nonBlocking: true);
        var error = Assert.Throws<ArgumentException>(() => TrueHdrEffect.Load(stream, rig.Input.AsImage(), rig.Output.AsImage(), HdrSettings.Default));
        Assert.Contains("blocking", error.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// What a swapchain made again after a resize needs: pictures of another size through the effect that is already
    /// loaded. Each comes out exactly as an effect loaded for that size writes it, bigger, smaller and back again.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void One_loaded_effect_converts_pictures_of_any_size(bool debanding)
    {
        Hardware.Need();
        var settings = HdrSettings.Default with { Debanding = debanding };
        using var rig = new Rig(Width, Height);
        using var effect = TrueHdrEffect.Load(rig.Stream, rig.Input.AsImage(), rig.Output.AsImage(), settings);
        effect.Convert(rig.Input.AsImage(), rig.Output.AsImage());
        foreach (var (width, height) in ((int, int)[])[(640, 360), (1920, 1080), (3840, 2160), (1366, 768), (Width, Height), (64, 48)])
        {
            var picture = ProbeFrame.Rgba(width, height);
            var expected = new uint[picture.Length];
            using (var loadedForIt = TrueHdrPictureConverter.Create(rig.Context, width, height, settings))
            {
                loadedForIt.Convert(picture, expected);
            }

            using var input = CudaDeviceBuffer.AllocateImage(rig.Context, width, height, PixelFormat.Rgba8Unorm);
            using var output = CudaDeviceBuffer.AllocateImage(rig.Context, width, height, PixelFormat.A2B10G10R10Unorm);
            rig.Stream.CopyImageFromHost(picture, input.AsImage());
            var actual = new uint[picture.Length];
            for (var run = 0; run < 2; run++)
            {
                effect.Enqueue(input.AsImage(), output.AsImage());
                rig.Stream.CopyImageToHost(output.AsImage(), actual);
                Assert.True(expected.AsSpan().SequenceEqual(actual), $"{width}x{height}, run {run}: not what an effect loaded for that size writes");
            }

            Assert.Equal((width, height), (effect.Width, effect.Height));
        }

        Assert.False(effect.IsFaulted);
    }

    /// <summary>
    /// The first run at a new size is not like the others: inside the call the effect frees and allocates its own
    /// memory, which waits for everything queued in the context, on any stream. A run at the size of the one before
    /// returns at once behind the same queue. Whoever resizes has to do that first run where nothing is flowing.
    /// </summary>
    [Fact]
    public void The_first_run_at_a_new_size_waits_for_everything_queued_in_the_context()
    {
        Hardware.Need();
        const long BlockBytes = 64L << 20;
        const int Blocks = 100;

        // No link carries a block faster than this (128 GB/s, twice PCIe 5.0 x16), so the queue lasts at least so long.
        var leastQueued = TimeSpan.FromSeconds(Blocks * BlockBytes / 128e9);
        using var rig = new Rig(Width, Height);
        using var smallIn = CudaDeviceBuffer.AllocateImage(rig.Context, 640, 360, PixelFormat.Rgba8Unorm);
        using var smallOut = CudaDeviceBuffer.AllocateImage(rig.Context, 640, 360, PixelFormat.A2B10G10R10Unorm);
        using var busy = CudaStream.Create(rig.Context, nonBlocking: true);
        using var host = CudaPinnedBuffer.Allocate(rig.Context, BlockBytes);
        using var device = CudaDeviceBuffer.Allocate(rig.Context, BlockBytes);
        using var effect = TrueHdrEffect.Load(rig.Stream, rig.Input.AsImage(), rig.Output.AsImage(), HdrSettings.Default);
        effect.Convert(rig.Input.AsImage(), rig.Output.AsImage());

        TimeSpan Behind(in CudaImage input, in CudaImage output)
        {
            for (var i = 0; i < Blocks; i++)
            {
                busy.CopyFromHostAsync(device.Address, host.HostPointer, BlockBytes);
            }

            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            effect.Enqueue(input, output);
            var took = System.Diagnostics.Stopwatch.GetElapsedTime(started);
            busy.Synchronize();
            rig.Stream.Synchronize();
            return took;
        }

        var same = Behind(rig.Input.AsImage(), rig.Output.AsImage());
        var resized = Behind(smallIn.AsImage(), smallOut.AsImage());
        var sameAgain = Behind(smallIn.AsImage(), smallOut.AsImage());
        Assert.True(same < leastQueued / 4, $"a run at the same size took {same.TotalMilliseconds:F1} ms to enqueue behind at least {leastQueued.TotalMilliseconds:F0} ms of work");
        Assert.True(sameAgain < leastQueued / 4, $"the second run at the new size took {sameAgain.TotalMilliseconds:F1} ms to enqueue");
        Assert.True(resized > leastQueued * 0.9, $"the first run at a new size took {resized.TotalMilliseconds:F1} ms to enqueue behind at least {leastQueued.TotalMilliseconds:F0} ms of work: it did not wait for it");
        Assert.False(effect.IsFaulted);
    }

    /// <summary>
    /// The SDK fails on a picture that is nearly a line, and the instance is then unusable; such a picture is refused
    /// before the SDK sees it, and the instance stays usable. The limits are where the SDK was measured to stop.
    /// </summary>
    [Fact]
    public void A_picture_that_is_nearly_a_line_is_refused_and_the_effect_stays_usable()
    {
        Hardware.Need();
        Assert.True(TrueHdrEffect.TakesSize(1, 1));
        Assert.True(TrueHdrEffect.TakesSize(242, 1));
        Assert.False(TrueHdrEffect.TakesSize(243, 1));
        Assert.True(TrueHdrEffect.TakesSize(1, 121));
        Assert.False(TrueHdrEffect.TakesSize(1, 122));
        Assert.True(TrueHdrEffect.TakesSize(16384, 16384));
        Assert.False(TrueHdrEffect.TakesSize(0, 4));
        Assert.False(TrueHdrEffect.TakesSize(4, -1));

        using var rig = new Rig(Width, Height);
        using var effect = TrueHdrEffect.Load(rig.Stream, rig.Input.AsImage(), rig.Output.AsImage(), HdrSettings.Default);
        foreach (var (width, height, taken) in ((int, int, bool)[])[(1936, 8, true), (1944, 8, false), (8, 968, true), (8, 976, false), (242, 1, true), (1, 121, true), (1, 1, true)])
        {
            using var input = CudaDeviceBuffer.AllocateImage(rig.Context, width, height, PixelFormat.Rgba8Unorm);
            using var output = CudaDeviceBuffer.AllocateImage(rig.Context, width, height, PixelFormat.A2B10G10R10Unorm);
            var picture = new uint[width * height];
            picture.AsSpan().Fill(0xFF80_8080u);
            rig.Stream.CopyImageFromHost(picture, input.AsImage());
            if (taken)
            {
                effect.Convert(input.AsImage(), output.AsImage());
                var hdr = new uint[picture.Length];
                rig.Stream.CopyImageToHost(output.AsImage(), hdr);
                Assert.InRange(Hdr10Picture.LuminanceOf(hdr[^1]), 45, 60);
            }
            else
            {
                var error = Assert.Throws<ArgumentException>(() => effect.Enqueue(input.AsImage(), output.AsImage()));
                Assert.Contains($"TrueHDR does not take a picture of {width}x{height}", error.Message, StringComparison.Ordinal);
                Assert.Throws<ArgumentException>(() => TrueHdrEffect.Load(rig.Stream, input.AsImage(), output.AsImage(), HdrSettings.Default));
            }

            Assert.False(effect.IsFaulted);
        }
    }

    /// <summary>
    /// A run the SDK fails leaves the instance refusing further runs, and a new one loads and works. Provoked with
    /// the one failing run known: a picture that is nearly a line, written into the descriptor behind the check.
    /// </summary>
    [Fact]
    public void A_failed_run_faults_the_instance_and_another_can_be_loaded()
    {
        Hardware.Need();
        using var rig = new Rig(Width, Height);
        rig.Stream.CopyImageFromHost(Flat(128), rig.Input.AsImage());
        var effect = TrueHdrEffect.Load(rig.Stream, rig.Input.AsImage(), rig.Output.AsImage(), HdrSettings.Default);
        effect.Convert(rig.Input.AsImage(), rig.Output.AsImage());

        // The SDK reads the descriptor at every run: a picture 4 rows high and 1,024 wide, inside the same memory.
        Assert.True(Width >= 1024 || Height >= 4);
        var thinWidth = Math.Min(Width, 1024);
        var thinHeight = Math.Max(1, thinWidth / 256);
        foreach (var which in (int[])[0, 1])
        {
            effect.Descriptor(which)->Width = (uint)thinWidth;
            effect.Descriptor(which)->Height = (uint)thinHeight;
        }

        var error = Assert.Throws<VfxException>(() => effect.Convert(rig.Input.AsImage(), rig.Output.AsImage()));
        Assert.Equal(NvCVStatus.ErrGeneral, error.Status);
        Assert.True(effect.IsFaulted);
        Assert.Throws<InvalidOperationException>(() => effect.Enqueue(rig.Input.AsImage(), rig.Output.AsImage()));
        Assert.Throws<InvalidOperationException>(() => effect.Apply(HdrSettings.Default with { PeakNits = 600 }));
        effect.Dispose();

        using var again = TrueHdrEffect.Load(rig.Stream, rig.Input.AsImage(), rig.Output.AsImage(), HdrSettings.Default);
        again.Convert(rig.Input.AsImage(), rig.Output.AsImage());
        Assert.InRange(MiddleNits(rig.ReadOutput(), Width, Height), 45, 60);
    }

    /// <summary>
    /// The SDK keeps the pointer to a descriptor it is given and reads it again at every run (its header says
    /// otherwise), so the descriptors must live as long as the effect: changing where one points, without telling
    /// the SDK, moves the next run's output.
    /// </summary>
    [Fact]
    public void The_sdk_reads_the_image_descriptors_at_every_run()
    {
        Hardware.Need();
        using var rig = new Rig(Width, Height);
        using var elsewhere = CudaDeviceBuffer.AllocateImage(rig.Context, Width, Height, PixelFormat.A2B10G10R10Unorm);
        rig.Stream.CopyImageFromHost(Flat(128), rig.Input.AsImage());
        rig.Stream.FillImageAsync(elsewhere.AsImage(), 0);
        using var effect = TrueHdrEffect.Load(rig.Stream, rig.Input.AsImage(), rig.Output.AsImage(), HdrSettings.Default);
        effect.Convert(rig.Input.AsImage(), rig.Output.AsImage());
        var expected = rig.ReadOutput();

        rig.Stream.FillImageAsync(rig.Output.AsImage(), 0);
        effect.Descriptor(1)->Pixels = (void*)elsewhere.Address;
        effect.Convert(rig.Input.AsImage(), rig.Output.AsImage()); // the same images: nothing is handed to the SDK again
        Assert.Equal(0, effect.Rebinds);
        var moved = new uint[expected.Length];
        rig.Stream.CopyImageToHost(elsewhere.AsImage(), moved);
        Assert.True(expected.AsSpan().SequenceEqual(moved), "the run did not write where the descriptor pointed");
        Assert.All(rig.ReadOutput(), word => Assert.Equal(0u, word));
    }

    /// <summary>
    /// The SDK is handed the native stream and uses it at every run. An effect whose stream has been disposed refuses
    /// to run (it used to take the process down), and the native stream lives until the effect has let go of it.
    /// </summary>
    [Fact]
    public void An_effect_whose_stream_was_disposed_refuses_to_run_and_is_disposed_cleanly()
    {
        Hardware.Need();
        using var rig = new Rig(Width, Height);
        var references = rig.Context.ReferenceCount;
        var stream = CudaStream.Create(rig.Context);
        var effect = TrueHdrEffect.Load(stream, rig.Input.AsImage(), rig.Output.AsImage(), HdrSettings.Default);
        effect.Convert(rig.Input.AsImage(), rig.Output.AsImage());
        stream.Dispose();
        Assert.Throws<ObjectDisposedException>(() => effect.Enqueue(rig.Input.AsImage(), rig.Output.AsImage()));
        Assert.Throws<ObjectDisposedException>(() => effect.Apply(HdrSettings.Default with { PeakNits = 600 }));
        Assert.False(effect.IsFaulted);
        Assert.True(rig.Context.ReferenceCount > references, "the stream was released while the effect still names it");
        effect.Dispose();
        Assert.Equal(references, rig.Context.ReferenceCount);

        // And a load that fails gives the stream back too.
        using var other = CudaStream.Create(rig.Context);
        var before = rig.Context.ReferenceCount;
        Assert.Throws<ArgumentException>(() => TrueHdrEffect.Load(other, rig.Input.AsImage() with { Format = PixelFormat.Bgra8Unorm }, rig.Output.AsImage(), HdrSettings.Default));
        Assert.Equal(before, rig.Context.ReferenceCount);
    }

    /// <summary>What a swapchain needs: different memory of the same shape for every frame, with nothing loaded again.</summary>
    [Fact]
    public void Other_memory_of_the_same_shape_can_be_given_for_each_run()
    {
        Hardware.Need();
        using var rig = new Rig(Width, Height);
        using var input2 = CudaDeviceBuffer.AllocateImage(rig.Context, Width, Height, PixelFormat.Rgba8Unorm);
        using var output2 = CudaDeviceBuffer.AllocateImage(rig.Context, Width, Height, PixelFormat.A2B10G10R10Unorm);
        rig.Stream.CopyImageFromHost(Flat(64), rig.Input.AsImage());
        rig.Stream.CopyImageFromHost(Flat(200), input2.AsImage());
        using var effect = TrueHdrEffect.Load(rig.Stream, rig.Input.AsImage(), rig.Output.AsImage(), HdrSettings.Default);

        effect.Enqueue(rig.Input.AsImage(), rig.Output.AsImage());
        var dark = MiddleNits(rig.ReadOutput(), Width, Height);
        Assert.Equal(0, effect.Rebinds);

        rig.Stream.FillImageAsync(rig.Output.AsImage(), 0x2AAAAAAA);
        effect.Enqueue(input2.AsImage(), output2.AsImage());
        var pixels = new uint[Width * Height];
        rig.Stream.CopyImageToHost(output2.AsImage(), pixels);
        Assert.True(MiddleNits(pixels, Width, Height) > dark * 4, "the second input's picture was not what came out");
        Assert.Equal(2, effect.Rebinds);
        Assert.All(rig.ReadOutput(), p => Assert.Equal(0x2AAAAAAAu, p)); // the first output was not written again

        // Back to the first pair, and crosswise: each combination is a rebind of what changed only.
        effect.Enqueue(rig.Input.AsImage(), output2.AsImage());
        rig.Stream.CopyImageToHost(output2.AsImage(), pixels);
        Assert.Equal(dark, MiddleNits(pixels, Width, Height), 3);
        Assert.Equal(3, effect.Rebinds);
        effect.Enqueue(rig.Input.AsImage(), output2.AsImage());
        Assert.Equal(3, effect.Rebinds);
        rig.Stream.Synchronize();
    }

    [Fact]
    public void Each_tunable_moves_the_picture_the_way_its_name_says()
    {
        Hardware.Need();
        using var rig = new Rig(Width, Height);
        using var effect = TrueHdrEffect.Load(rig.Stream, rig.Input.AsImage(), rig.Output.AsImage(), HdrSettings.Default);

        uint[] Run(uint[] picture, HdrSettings settings)
        {
            rig.Stream.CopyImageFromHost(picture, rig.Input.AsImage());
            effect.Apply(settings);
            effect.Enqueue(rig.Input.AsImage(), rig.Output.AsImage());
            return rig.ReadOutput();
        }

        double Nits(uint[] picture, HdrSettings settings) => MiddleNits(Run(picture, settings), Width, Height);
        var d = HdrSettings.Default;

        // Peak: white lands on it, up to 1,000 nits. Mid tones do not move with the peak.
        Assert.InRange(Nits(Flat(255), d with { PeakNits = 400 }), 390, 410);
        Assert.InRange(Nits(Flat(255), d with { PeakNits = 650 }), 635, 665);
        Assert.InRange(Nits(Flat(255), d with { PeakNits = 1000 }), 980, 1020);
        Assert.Equal(Nits(Flat(128), d with { PeakNits = 400 }), Nits(Flat(128), d with { PeakNits = 1000 }), 1.0);

        // Above 1,000 the effect is given 1,000 and a middle grey lower in proportion: its picture is the one asked
        // for, darker by the factor it is then multiplied by (TrueHdrScale).
        Assert.InRange(Nits(Flat(255), d with { PeakNits = 2000 }), 980, 1020);
        Assert.Equal((1000u, 25u), (effect.Parameters.Luminance, effect.Parameters.MiddleGray));
        Assert.Equal(Nits(Flat(128), d with { PeakNits = 1000, MiddleGrey = 25 }), Nits(Flat(128), d with { PeakNits = 2000 }), 6);

        // Middle grey is the nits that code 128 comes out at; white stays on the peak.
        Assert.InRange(Nits(Flat(128), d with { MiddleGrey = 10 }), 9, 11);
        Assert.InRange(Nits(Flat(128), d with { MiddleGrey = 50 }), 49, 53);
        Assert.InRange(Nits(Flat(128), d with { MiddleGrey = 100 }), 98, 106);
        Assert.InRange(Nits(Flat(255), d with { MiddleGrey = 10 }), 980, 1020);
        var mid = Nits(Flat(128), d);

        // Contrast turns about that middle: dark tones get darker and bright ones brighter as it goes up.
        var darkLow = Nits(Flat(48), d with { Contrast = -100 });
        var darkHigh = Nits(Flat(48), d with { Contrast = 100 });
        var brightLow = Nits(Flat(220), d with { Contrast = -100 });
        var brightHigh = Nits(Flat(220), d with { Contrast = 100 });
        Assert.True(darkHigh < darkLow / 2, $"contrast -100/100 on a dark tone gave {darkLow:0.00}/{darkHigh:0.00} nits");
        Assert.True(brightHigh > brightLow * 1.2, $"contrast -100/100 on a bright tone gave {brightLow:0.0}/{brightHigh:0.0} nits");
        Assert.Equal(Nits(Flat(128), d with { Contrast = -100 }), Nits(Flat(128), d with { Contrast = 100 }), 2.0);

        // Saturation spreads a colour's channels further apart as it goes up (-100 is less colour, not none) and
        // leaves grey alone.
        static int Spread((uint R, uint G, uint B) p) => (int)p.R - (int)p.B;
        var pale = Spread(Middle(Run(Flat(200, 60, 60), d with { Saturation = -100 }), Width, Height));
        var normal = Spread(Middle(Run(Flat(200, 60, 60), d), Width, Height));
        var vivid = Spread(Middle(Run(Flat(200, 60, 60), d with { Saturation = 100 }), Width, Height));
        Assert.True(pale > 50 && normal > pale + 20 && vivid > normal + 20, $"saturation -100/0/100 gave R-B {pale}/{normal}/{vivid}");
        Assert.Equal(Middle(Run(Flat(128), d with { Saturation = -100 }), Width, Height), Middle(Run(Flat(128), d with { Saturation = 100 }), Width, Height));

        // Debanding can be turned off and on between frames; a flat picture is the same either way.
        var with = Run(Flat(128), d with { Debanding = true });
        Assert.Equal(0u, effect.Parameters.DebandingOff);
        var without = Run(Flat(128), d with { Debanding = false });
        Assert.Equal(1u, effect.Parameters.DebandingOff);
        Assert.Equal(Middle(with, Width, Height), Middle(without, Width, Height));
        Assert.Equal(Nits(Flat(128), d), mid, 6);
        Assert.False(effect.IsFaulted);
    }

    /// <summary>
    /// The SDK refuses a value outside its range (<c>NVCV_ERR_PARAMETER</c>, keeping the value it had), and this class
    /// takes any refusal for a fault; so no such value is ever passed on.
    /// </summary>
    [Fact]
    public void Settings_outside_the_ranges_are_clamped_before_the_sdk_sees_them()
    {
        Hardware.Need();
        using var rig = new Rig(Width, Height);
        rig.Stream.CopyImageFromHost(Flat(128), rig.Input.AsImage());
        var wild = HdrSettings.Default with { PeakNits = 1_000_000, MiddleGrey = -5, Contrast = 9999, Saturation = int.MinValue, Debanding = true };
        using var effect = TrueHdrEffect.Load(rig.Stream, rig.Input.AsImage(), rig.Output.AsImage(), wild);
        Assert.Equal(new TrueHdrParameters(Contrast: 200, Saturation: 0, MiddleGray: 10, Luminance: 1000, DebandingOff: 0), effect.Parameters);
        effect.Enqueue(rig.Input.AsImage(), rig.Output.AsImage());

        effect.Apply(HdrSettings.Default with { PeakNits = 1, MiddleGrey = 1000, Contrast = -101, Saturation = 101, Debanding = false });
        Assert.Equal(new TrueHdrParameters(Contrast: 0, Saturation: 200, MiddleGray: 100, Luminance: 400, DebandingOff: 1), effect.Parameters);
        effect.Enqueue(rig.Input.AsImage(), rig.Output.AsImage());
        Assert.True(MiddleNits(rig.ReadOutput(), Width, Height) > 0);
        Assert.False(effect.IsFaulted);
    }

    [Fact]
    public void Pictures_the_effect_cannot_take_are_refused_before_anything_reaches_the_gpu()
    {
        Hardware.Need();
        using var rig = new Rig(Width, Height);
        var input = rig.Input.AsImage();
        var output = rig.Output.AsImage();
        var d = HdrSettings.Default;
        Assert.Throws<ArgumentException>(() => TrueHdrEffect.Load(rig.Stream, input with { Format = PixelFormat.Bgra8Unorm }, output, d));
        Assert.Throws<ArgumentException>(() => TrueHdrEffect.Load(rig.Stream, input, output with { Format = PixelFormat.A2R10G10B10Unorm }, d));
        Assert.Throws<ArgumentException>(() => TrueHdrEffect.Load(rig.Stream, input, output with { Width = Width - 1 }, d));
        Assert.Throws<ArgumentException>(() => TrueHdrEffect.Load(rig.Stream, input with { Address = 0 }, output, d));
        Assert.Throws<ArgumentException>(() => TrueHdrEffect.Load(rig.Stream, input, output with { PitchBytes = (Width * 4) - 4 }, d));
        Assert.Throws<ArgumentNullException>(() => TrueHdrEffect.Load(null!, input, output, d));

        using var effect = TrueHdrEffect.Load(rig.Stream, input, output, d);
        using var small = CudaDeviceBuffer.AllocateImage(rig.Context, Width / 2, Height / 2, PixelFormat.Rgba8Unorm);
        Assert.Throws<ArgumentException>(() => effect.Enqueue(small.AsImage(), output)); // the two are of one size
        Assert.Throws<ArgumentException>(() => effect.Enqueue(input, output with { Format = PixelFormat.Rgba8Unorm }));
        Assert.False(effect.IsFaulted); // a refused argument is not a failed run
        effect.Enqueue(input, output);
        rig.Stream.Synchronize();

        effect.Dispose();
        effect.Dispose();
        Assert.Throws<ObjectDisposedException>(() => effect.Enqueue(input, output));
        Assert.Throws<ObjectDisposedException>(() => effect.Apply(d));
    }

    /// <summary>The per-frame path: binding other memory, changing every tunable and enqueueing a run allocate nothing.</summary>
    [Fact]
    public void Enqueueing_and_applying_settings_allocate_nothing()
    {
        Hardware.Need();
        using var rig = new Rig(Width, Height);
        using var input2 = CudaDeviceBuffer.AllocateImage(rig.Context, Width, Height, PixelFormat.Rgba8Unorm);
        using var output2 = CudaDeviceBuffer.AllocateImage(rig.Context, Width, Height, PixelFormat.A2B10G10R10Unorm);
        rig.Stream.CopyImageFromHost(Flat(128), rig.Input.AsImage());
        rig.Stream.CopyImageFromHost(Flat(64), input2.AsImage());
        using var effect = TrueHdrEffect.Load(rig.Stream, rig.Input.AsImage(), rig.Output.AsImage(), HdrSettings.Default);
        var a = (rig.Input.AsImage(), rig.Output.AsImage());
        var b = (input2.AsImage(), output2.AsImage());
        var settings = HdrSettings.Default;

        void Frames(int count)
        {
            for (var i = 0; i < count; i++)
            {
                effect.Apply(settings with { PeakNits = 400 + (i % 1600), MiddleGrey = 10 + (i % 90), Contrast = (i % 200) - 100, Saturation = ((i * 7) % 200) - 100, Debanding = i % 2 == 0 });
                var (input, output) = i % 2 == 0 ? a : b;
                effect.Enqueue(input, output);
                if (i % 64 == 63)
                {
                    rig.Stream.Synchronize();
                }
            }

            rig.Stream.Synchronize();
        }

        Frames(300);
        var total = 0L;
        for (var window = 0; window < 3; window++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            Frames(1000);
            total += GC.GetAllocatedBytesForCurrentThread() - before;
        }

        Assert.Equal(0, total);
        Assert.Equal(3300, effect.Runs);
    }
}
