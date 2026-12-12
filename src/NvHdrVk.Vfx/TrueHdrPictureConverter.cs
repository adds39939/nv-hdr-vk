using NvHdrVk.Core.Conversion;
using NvHdrVk.Core.Settings;
using NvHdrVk.Core.TrueHdr;
using NvHdrVk.Cuda;

namespace NvHdrVk.Vfx;

/// <summary>
/// TrueHDR for pictures in ordinary memory: an RGBA8 picture in, the HDR10 picture out, with the upload, the run and
/// the read-back done here. For tools, tests and applications whose frames are not on the GPU; an application that
/// has its frames in CUDA uses <see cref="TrueHdrEffect"/> directly and copies nothing. A peak above the 1,000 nits
/// the effect writes is had here by multiplying its picture up (<see cref="TrueHdrScale"/>), as the table's is.
/// <para>One size, fixed when it is created. Not thread-safe. Every call waits for the GPU.</para>
/// </summary>
public sealed class TrueHdrPictureConverter : IDisposable
{
    private readonly CudaStream _stream;
    private readonly CudaDeviceBuffer _input;
    private readonly CudaDeviceBuffer _output;
    private readonly CudaSpanTimer _timer;
    private readonly TrueHdrEffect _effect;
    private TrueHdrScale _scale;
    private bool _disposed;

    private TrueHdrPictureConverter(CudaStream stream, CudaDeviceBuffer input, CudaDeviceBuffer output, CudaSpanTimer timer, TrueHdrEffect effect, TrueHdrScale scale)
    {
        _stream = stream;
        _input = input;
        _output = output;
        _timer = timer;
        _effect = effect;
        _scale = scale;
    }

    public int Width => _effect.Width;

    public int Height => _effect.Height;

    /// <summary>Pixels in a picture: the length of both spans given to <see cref="Convert"/>.</summary>
    public int PixelCount => Width * Height;

    /// <summary>The tunables the SDK currently has: with a peak above 1,000 nits, not the settings' own (<see cref="Scale"/>).</summary>
    public TrueHdrParameters Parameters => _effect.Parameters;

    /// <summary>What the effect's picture is multiplied by to give the settings' peak.</summary>
    public TrueHdrScale Scale => _scale;

    /// <summary>The GPU time of the last run alone (no upload, no read-back), from CUDA events.</summary>
    public long LastRunNanoseconds { get; private set; }

    /// <summary>
    /// Allocates the two device images, loads the effect and runs it once on them, so that the first picture
    /// converted is timed like every later one (a first run takes several times longer). Needs the SDK loaded. Throws
    /// what <see cref="TrueHdrEffect.Load"/> and the CUDA allocations throw.
    /// </summary>
    public static TrueHdrPictureConverter Create(CudaContext context, int width, int height, in HdrSettings settings)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        VfxSdk.EnsureLoaded();
        context.EnsureCurrent();
        CudaStream? stream = null;
        CudaDeviceBuffer? input = null;
        CudaDeviceBuffer? output = null;
        CudaSpanTimer? timer = null;
        try
        {
            stream = CudaStream.Create(context);
            input = CudaDeviceBuffer.AllocateImage(context, width, height, PixelFormat.Rgba8Unorm);
            output = CudaDeviceBuffer.AllocateImage(context, width, height, PixelFormat.A2B10G10R10Unorm);
            timer = CudaSpanTimer.Create(context);
            stream.MemsetAsync(input.Address, 0, input.SizeBytes);
            var effect = TrueHdrEffect.Load(stream, input.AsImage(), output.AsImage(), settings);
            try
            {
                effect.Convert(input.AsImage(), output.AsImage());
            }
            catch
            {
                effect.Dispose();
                throw;
            }

            return new TrueHdrPictureConverter(stream, input, output, timer, effect, TrueHdrScale.Of(settings));
        }
        catch
        {
            timer?.Dispose();
            output?.Dispose();
            input?.Dispose();
            stream?.Dispose();
            throw;
        }
    }

    /// <summary>Changes the tunables for the pictures that follow; nothing is handed to the SDK when none changed.</summary>
    public void Apply(in HdrSettings settings)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _effect.Apply(settings);
        _scale = TrueHdrScale.Of(settings);
    }

    /// <summary>
    /// Converts one picture. <paramref name="rgba"/> is <see cref="PixelCount"/> RGBA8 words, red in the low byte, rows
    /// top to bottom; alpha is ignored. <paramref name="hdr"/> receives as many <c>A2B10G10R10</c> words in BT.2020
    /// PQ. The two may be the same memory.
    /// </summary>
    public void Convert(ReadOnlySpan<uint> rgba, Span<uint> hdr)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (rgba.Length != PixelCount)
        {
            throw new ArgumentException($"A {Width}x{Height} picture has {PixelCount} pixels; {rgba.Length} were given.", nameof(rgba));
        }

        if (hdr.Length != PixelCount)
        {
            throw new ArgumentException($"A {Width}x{Height} picture has {PixelCount} pixels; there is room for {hdr.Length}.", nameof(hdr));
        }

        _stream.CopyImageFromHost(rgba, _input.AsImage());
        _timer.Begin(_stream);
        _effect.Enqueue(_input.AsImage(), _output.AsImage());
        _timer.End(_stream);
        _stream.CopyImageToHost(_output.AsImage(), hdr);
        LastRunNanoseconds = _timer.WaitElapsedNanoseconds();
        _scale.Apply(hdr);
    }

    /// <summary>Destroys the effect and frees the device memory; both wait for the whole CUDA context.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            _stream.Synchronize();
        }
        catch (CudaException)
        {
        }

        _effect.Dispose();
        _timer.Dispose();
        _output.Dispose();
        _input.Dispose();
        _stream.Dispose();
    }
}
