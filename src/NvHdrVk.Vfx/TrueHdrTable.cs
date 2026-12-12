using NvHdrVk.Core.Conversion;
using NvHdrVk.Core.Settings;
using NvHdrVk.Core.TrueHdr;
using NvHdrVk.Cuda;

namespace NvHdrVk.Vfx;

/// <summary>
/// TrueHDR's whole conversion for one set of tunables, as a table: the output word for each of the 16,777,216 SDR
/// colours. With SDK 1.3.0 the effect's output for a pixel depends only on that pixel's colour (measured on noise,
/// flat pictures, gradients and photographs, with debanding on and off), so
/// looking a picture up in this table gives exactly what running the effect on it gives. The tests hold the SDK to
/// that; an SDK whose effect looks at more than the pixel would fail them.
/// </summary>
public static class TrueHdrTable
{
    /// <summary>Colours in the table: one for each 8-bit red, green and blue.</summary>
    public const int Entries = 1 << 24;

    /// <summary>The table is made in one run over a square picture of this side holding every colour once.</summary>
    private const int Side = 4096;

    /// <summary>Where colour (<paramref name="red"/>, <paramref name="green"/>, <paramref name="blue"/>) is in the table.</summary>
    public static int IndexOf(byte red, byte green, byte blue) => red | (green << 8) | (blue << 16);

    /// <summary>Where an RGBA8 pixel (red in the low byte) is in the table; its alpha is not part of it.</summary>
    public static int IndexOf(uint rgba) => (int)(rgba & 0x00FF_FFFF);

    /// <summary>
    /// Fills <paramref name="destination"/> (<see cref="Entries"/> words) with the conversion under
    /// <paramref name="settings"/>: entry <see cref="IndexOf(byte, byte, byte)"/> is the
    /// <c>A2B10G10R10</c> word TrueHDR writes for that colour, in BT.2020 PQ. For a peak above 1,000 nits, which the
    /// effect does not write, it is the effect's picture for 1,000 multiplied up (<see cref="TrueHdrScale"/>).
    /// <para>
    /// One load, one run and two copies of 64 MB: about 150 ms when no other instance is loaded. It allocates and
    /// frees device memory and loads and destroys an effect, all of which wait for the whole CUDA context, so it is
    /// not for a thread that presents frames.
    /// </para>
    /// </summary>
    public static void Build(CudaContext context, in HdrSettings settings, Span<uint> destination)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (destination.Length != Entries)
        {
            throw new ArgumentException($"The table has {Entries} entries; the destination has {destination.Length}.", nameof(destination));
        }

        VfxSdk.EnsureLoaded();
        context.EnsureCurrent();

        // The destination is first the picture of every colour, then what came back for it.
        for (var i = 0; i < destination.Length; i++)
        {
            destination[i] = (uint)i | 0xFF00_0000u;
        }

        using var stream = CudaStream.Create(context);
        using var input = CudaDeviceBuffer.AllocateImage(context, Side, Side, PixelFormat.Rgba8Unorm);
        using var output = CudaDeviceBuffer.AllocateImage(context, Side, Side, PixelFormat.A2B10G10R10Unorm);
        stream.CopyImageFromHost(destination, input.AsImage());
        using var effect = TrueHdrEffect.Load(stream, input.AsImage(), output.AsImage(), settings);
        effect.Convert(input.AsImage(), output.AsImage());
        stream.CopyImageToHost(output.AsImage(), destination);
        TrueHdrScale.Of(settings).Apply(destination);
    }
}
