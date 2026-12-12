using System.Runtime.InteropServices;
using NvHdrVk.Core.Conversion;
using NvHdrVk.Core.Settings;
using NvHdrVk.Core.TrueHdr;
using NvHdrVk.Cuda;
using NvHdrVk.Vfx.Interop;

namespace NvHdrVk.Vfx;

/// <summary>
/// TrueHDR's five tunables as the SDK takes them (nvVFXTrueHDR.h): unsigned integers, with debanding expressed as its
/// absence, and contrast and saturation <see cref="HdrLimits.TrueHdrNeutral"/> more than the settings' percentages.
/// Always made from clamped settings, so no value the SDK would refuse is ever handed to it (it refuses
/// rather than clamps). The peak is never more than the 1,000 nits the effect writes: for a higher one it is given
/// 1,000 and a middle grey lower in proportion, and its picture is for the caller to multiply up
/// (<see cref="TrueHdrScale"/>).
/// </summary>
public readonly record struct TrueHdrParameters(uint Contrast, uint Saturation, uint MiddleGray, uint Luminance, uint DebandingOff)
{
    public static TrueHdrParameters From(in HdrSettings settings)
    {
        var clamped = settings.Clamped(null);
        var scale = TrueHdrScale.Of(clamped);
        return new TrueHdrParameters(
            (uint)(clamped.Contrast + HdrLimits.TrueHdrNeutral),
            (uint)(clamped.Saturation + HdrLimits.TrueHdrNeutral),
            (uint)scale.EffectMiddleGrey,
            (uint)scale.EffectPeakNits,
            clamped.Debanding ? 0u : 1u);
    }
}

/// <summary>
/// One TrueHDR effect instance (<c>NvVFX_Handle</c>): an RGBA8 SDR picture in CUDA memory in, an RGB10A2 picture in
/// BT.2020 PQ out, on the caller's stream. This is level 1 of the project's libraries: for an application
/// that already has its frames in CUDA. Nothing is copied: the SDK reads and writes the caller's memory.
/// Not thread-safe; create, run and dispose it on one thread at a time.
/// <para>
/// <b>Loaded once, for pictures of any size.</b> <see cref="Enqueue"/> may be given different memory each time (the
/// images of a swapchain), and memory of a different size (a swapchain made again after a resize): a descriptor is
/// handed to the SDK again only when its memory or shape changed, and nothing is loaded again. The first run at a
/// new size gives exactly what an effect loaded at that size gives.
/// </para>
/// <para>
/// <b>That first run at a new size synchronises the CUDA context</b>, as <see cref="Load"/> does: inside the call the
/// effect frees and allocates its own working memory on the GPU (which follows the picture's size up and down), and
/// that waits for everything queued in the context, on any stream. Measured: 0.02 to 0.33 ms on an idle context, 102
/// to 112 ms behind 100 ms of queued copies. So after a resize the first run belongs where <see cref="Load"/>
/// belongs: at a point where nothing is flowing, not on a thread that presents frames.
/// </para>
/// <para>
/// <b>Not every shape.</b> The SDK fails on a picture that is nearly a line: wider than about 242.7 times its height
/// or taller than about 121.4 times its width (measured with sides from 1 to 16 pixels; the run returns
/// <c>NVCV_ERR_GENERAL</c> and the instance is then unusable). <see cref="TakesSize"/> says which sizes are inside
/// that, and anything else is refused with an <see cref="ArgumentException"/> before the SDK sees it. Otherwise
/// sizes from 1x1 to 16384x16384 were converted correctly.
/// </para>
/// <para>
/// <b>Descriptor lifetime.</b> <c>NvVFX_SetImage</c> keeps the pointer to the <c>NvCVImage</c> it is given and reads
/// it at every run, so the two descriptors live in native memory allocated with the effect and freed only after
/// <c>NvVFX_DestroyEffect</c>, and are rewritten only between runs.
/// </para>
/// <para>
/// <b>The stream must be a blocking one</b> (<see cref="CudaStream.IsNonBlocking"/> false, the kind the SDK creates
/// for itself). The effect does part of each run on CUDA's legacy default stream, which is ordered only against
/// blocking streams. On a non-blocking stream nothing fails, but each run writes the result of the frame before it
/// and the first run writes black, so <see cref="Load"/> refuses one.
/// </para>
/// <para>
/// <b>What blocks</b> (measured). <see cref="Load"/> and <see cref="Dispose"/>
/// wait for everything queued anywhere in the CUDA context, on every stream; neither belongs on a thread that
/// presents frames. <see cref="Load"/> takes about 130 ms when no other instance exists in the process and about
/// 10 ms while one does; a new size needs neither, but its first run waits in the same way (above).
/// <see cref="Enqueue"/>, at the size of the run before, and <see cref="Apply"/> return at once and allocate
/// nothing; a run waits only for work on other blocking streams (through the default stream), not for non-blocking
/// ones.
/// </para>
/// <para>
/// <b>What the conversion is.</b> With SDK 1.3.0 the output pixel depends on the input pixel's colour and the five
/// tunables and on nothing else: not on its neighbours, not on the rest of the picture, not on earlier frames
/// (<see cref="TrueHdrTable"/> and its tests). Input alpha is ignored; output alpha is all ones.
/// </para>
/// <para>
/// <b>No brighter than 1,000 nits.</b> With a peak above that in the settings, the picture written here is the one
/// for 1,000 nits and a middle grey lower in proportion: <see cref="TrueHdrScale.Gain"/> times darker than asked for.
/// <see cref="TrueHdrTable"/> and <see cref="TrueHdrPictureConverter"/> multiply it up; an application that runs the
/// effect itself does so in its own shader, or keeps to 1,000.
/// </para>
/// </summary>
public sealed unsafe class TrueHdrEffect : IDisposable
{
    /// <summary>The widest picture the effect takes, in heights: beyond it the SDK fails (measured at about 242.7).</summary>
    public const int MaxWidthPerHeight = 242;

    /// <summary>The tallest picture the effect takes, in widths: beyond it the SDK fails (measured at about 121.4).</summary>
    public const int MaxHeightPerWidth = 121;

    private const int Input = 0;
    private const int Output = 1;

    private readonly NvCVImage* _images;
    private nint _handle;
    private ulong _inputAddress;
    private ulong _outputAddress;
    private (int Width, int Height, int Pitch) _inputShape;
    private (int Width, int Height, int Pitch) _outputShape;
    private TrueHdrParameters _applied;
    private bool _faulted;

    private TrueHdrEffect(nint handle, NvCVImage* images, CudaStream stream)
    {
        _handle = handle;
        _images = images;
        Stream = stream;
    }

    /// <summary>The stream every run is enqueued on. Fixed when the effect is loaded.</summary>
    public CudaStream Stream { get; }

    /// <summary>The width of the pictures of the latest run (of the images given to <see cref="Load"/> before any).</summary>
    public int Width => _inputShape.Width;

    public int Height => _inputShape.Height;

    /// <summary>The tunables the SDK currently has.</summary>
    public TrueHdrParameters Parameters => _applied;

    /// <summary>Runs enqueued so far.</summary>
    public long Runs { get; private set; }

    /// <summary>Times a descriptor was handed to the SDK again because its memory changed (diagnostics).</summary>
    public long Rebinds { get; private set; }

    /// <summary>
    /// True once a call into the SDK failed after loading: the instance's state is then unknown and it refuses further
    /// runs. Dispose it and load another. Read by other threads (volatile).
    /// </summary>
    public bool IsFaulted => Volatile.Read(ref _faulted);

    /// <summary>Whether TrueHDR converts pictures of this size: any that is not nearly a line (see the class remarks).</summary>
    public static bool TakesSize(int width, int height) =>
        width > 0 && height > 0 && width <= (long)height * MaxWidthPerHeight && height <= (long)width * MaxHeightPerWidth;

    /// <summary>
    /// Creates the effect, binds the two images, sets the tunables from <paramref name="settings"/> and loads it. Needs
    /// the SDK loaded (<see cref="VfxSdk.TryLoad(out string?, string?, string?)"/>). Throws <see cref="VfxException"/>
    /// when the SDK refuses, <see cref="VfxUnavailableException"/> when it is not loaded.
    /// </summary>
    /// <param name="stream">
    /// The CUDA stream runs are enqueued on. The effect keeps it alive until it is itself disposed, and refuses to run
    /// once the stream has been disposed.
    /// </param>
    /// <param name="input">The SDR picture: <see cref="PixelFormat.Rgba8Unorm"/> (the SDK refuses BGRA).</param>
    /// <param name="output">Where the HDR picture is written: <see cref="PixelFormat.A2B10G10R10Unorm"/>, the same size.</param>
    /// <param name="settings">The tunables; clamped to the SDK's ranges here.</param>
    public static TrueHdrEffect Load(CudaStream stream, in CudaImage input, in CudaImage output, in HdrSettings settings)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (stream.IsNonBlocking)
        {
            throw new ArgumentException(
                "TrueHDR needs a blocking CUDA stream (CudaStream.Create with nonBlocking false): on a non-blocking stream each run returns the frame before.",
                nameof(stream));
        }

        ValidateShapes(input, output);
        VfxSdk.EnsureLoaded();
        stream.Context.EnsureCurrent();

        // The SDK is handed the native stream and uses it at every run: it stays alive while the effect does.
        stream.AddReference();
        nint handle = 0;
        NvCVImage* images = null;
        TrueHdrEffect? effect = null;
        try
        {
            var mark = VfxLog.Count;
            Nv.Check(VfxNative.NvVFX_CreateEffect(VfxSelectors.TrueHdr, &handle), nameof(VfxNative.NvVFX_CreateEffect), mark);
            images = (NvCVImage*)NativeMemory.AllocZeroed(2, (nuint)sizeof(NvCVImage));
            effect = new TrueHdrEffect(handle, images, stream);
            Nv.Check(VfxNative.NvVFX_SetCudaStream(handle, VfxSelectors.CudaStream, stream.Handle), nameof(VfxNative.NvVFX_SetCudaStream), mark);
            effect.Bind(Input, input);
            effect.Bind(Output, output);
            effect.Set(TrueHdrParameters.From(settings), all: true);
            Nv.Check(VfxNative.NvVFX_Load(handle), nameof(VfxNative.NvVFX_Load), mark);
            effect.Rebinds = 0;
            return effect;
        }
        catch
        {
            if (effect is not null)
            {
                effect.Dispose();
            }
            else
            {
                // Nothing owns these yet.
                if (handle != 0)
                {
                    VfxNative.NvVFX_DestroyEffect(handle);
                }

                NativeMemory.Free(images);
                stream.Release();
            }

            throw;
        }
    }

    /// <summary>
    /// Hands the SDK the tunables that differ from what it has; nothing when none do. Takes effect from the next
    /// <see cref="Enqueue"/>. Cheap (measured: no cost to the run that follows) and allocation-free.
    /// </summary>
    public void Apply(in HdrSettings settings)
    {
        ThrowIfUnusable();
        var wanted = TrueHdrParameters.From(settings);
        if (wanted == _applied)
        {
            return;
        }

        try
        {
            Set(wanted, all: false);
        }
        catch
        {
            Volatile.Write(ref _faulted, true);
            throw;
        }
    }

    /// <summary>
    /// Enqueues one conversion of <paramref name="input"/> into <paramref name="output"/> on <see cref="Stream"/> and
    /// returns at once: the work runs after whatever the stream already holds, and what is enqueued next waits for it.
    /// The two images are of one size and stay alive until the run has finished. With a size other than the run
    /// before's, the call does not return at once: it waits for everything queued in the context (see the class
    /// remarks).
    /// </summary>
    public void Enqueue(in CudaImage input, in CudaImage output) => Run(input, output, asynchronous: true);

    /// <summary>
    /// The same conversion, but the call returns only when the picture has been written (<c>NvVFX_Run</c> without its
    /// asynchronous flag): the calling thread waits for the GPU. For tools and tests; a frame loop uses
    /// <see cref="Enqueue"/>.
    /// </summary>
    public void Convert(in CudaImage input, in CudaImage output) => Run(input, output, asynchronous: false);

    private void Run(in CudaImage input, in CudaImage output, bool asynchronous)
    {
        ThrowIfUnusable();
        ValidateShapes(input, output);
        Stream.Context.EnsureCurrent();
        try
        {
            Bind(Input, input);
            Bind(Output, output);
            var mark = VfxLog.Count;
            Nv.Check(VfxFrameCalls.Run(_handle, asynchronous ? 1 : 0), nameof(VfxNative.NvVFX_Run), mark);
            Runs++;
        }
        catch
        {
            Volatile.Write(ref _faulted, true);
            throw;
        }
    }

    /// <summary>
    /// <c>NvVFX_DestroyEffect</c>. Frees the effect's CUDA memory, which may wait for everything queued in the context:
    /// not on a thread that presents frames, and not while a run that names this effect's images is still queued.
    /// </summary>
    public void Dispose()
    {
        var handle = Interlocked.Exchange(ref _handle, 0);
        if (handle == 0)
        {
            return;
        }

        // The release path must not throw: a context already gone leaves the SDK to free what it can.
        try
        {
            Stream.Context.EnsureCurrent();
        }
        catch (Exception e) when (e is CudaException or ObjectDisposedException)
        {
        }

        VfxNative.NvVFX_DestroyEffect(handle);
        NativeMemory.Free(_images);
        Stream.Release();
    }

    /// <summary>
    /// The descriptor the SDK holds for the input (0) or output (1) image. The SDK keeps the pointer it is given and
    /// reads the descriptor at every run (the header calls <c>NvVFX_SetImage</c> a shallow copy; it is not one), which
    /// is why the descriptors are native memory that lives as long as the effect. A test holds the SDK to that.
    /// </summary>
    internal NvCVImage* Descriptor(int which) => _images + which;

    private static void ValidateShapes(in CudaImage input, in CudaImage output)
    {
        CudaImage.Validate(input, nameof(input));
        CudaImage.Validate(output, nameof(output));
        if (input.Format != PixelFormat.Rgba8Unorm)
        {
            throw new ArgumentException($"TrueHDR takes {PixelFormat.Rgba8Unorm} (red first); the input is {input.Format}.", nameof(input));
        }

        if (output.Format != PixelFormat.A2B10G10R10Unorm)
        {
            throw new ArgumentException($"TrueHDR writes {PixelFormat.A2B10G10R10Unorm}; the output is {output.Format}.", nameof(output));
        }

        if (input.Width != output.Width || input.Height != output.Height)
        {
            throw new ArgumentException($"The output ({output.Width}x{output.Height}) must be the input's size ({input.Width}x{input.Height}).", nameof(output));
        }

        if (!TakesSize(input.Width, input.Height))
        {
            throw new ArgumentException(
                $"TrueHDR does not take a picture of {input.Width}x{input.Height}: none wider than {MaxWidthPerHeight} times its height or taller than {MaxHeightPerWidth} times its width.",
                nameof(input));
        }
    }

    /// <summary>Rewrites a descriptor in place and hands it to the SDK again, only when its memory or shape changed.</summary>
    private void Bind(int which, in CudaImage image)
    {
        ref var address = ref which == Input ? ref _inputAddress : ref _outputAddress;
        ref var shape = ref which == Input ? ref _inputShape : ref _outputShape;
        if (address == image.Address && shape == (image.Width, image.Height, image.PitchBytes))
        {
            return;
        }

        var descriptor = _images + which;
        var (format, type) = which == Input
            ? (NvCVImagePixelFormat.Rgba, NvCVImageComponentType.U8)
            : (NvCVImagePixelFormat.Rgb10A2, NvCVImageComponentType.P32);
        var mark = VfxLog.Count;
        Nv.Check(
            VfxFrameCalls.ImageInit(descriptor, (uint)image.Width, (uint)image.Height, image.PitchBytes, (void*)image.Address, format, type, NvCVConstants.Chunky, NvCVConstants.Gpu),
            nameof(VfxNative.NvCVImage_Init), mark);
        Nv.Check(
            VfxFrameCalls.SetImage(_handle, which == Input ? VfxSelectors.InputImage : VfxSelectors.OutputImage, descriptor),
            nameof(VfxNative.NvVFX_SetImage), mark);
        address = image.Address;
        shape = (image.Width, image.Height, image.PitchBytes);
        Rebinds++;
    }

    private void Set(in TrueHdrParameters wanted, bool all)
    {
        var mark = VfxLog.Count;
        var handle = _handle;
        if (all || wanted.Contrast != _applied.Contrast)
        {
            Nv.Check(VfxFrameCalls.SetU32(handle, VfxSelectors.Contrast, wanted.Contrast), nameof(VfxNative.NvVFX_SetU32), mark, "Contrast");
        }

        if (all || wanted.Saturation != _applied.Saturation)
        {
            Nv.Check(VfxFrameCalls.SetU32(handle, VfxSelectors.Saturation, wanted.Saturation), nameof(VfxNative.NvVFX_SetU32), mark, "Saturation");
        }

        if (all || wanted.MiddleGray != _applied.MiddleGray)
        {
            Nv.Check(VfxFrameCalls.SetU32(handle, VfxSelectors.MiddleGray, wanted.MiddleGray), nameof(VfxNative.NvVFX_SetU32), mark, "MiddleGray");
        }

        if (all || wanted.Luminance != _applied.Luminance)
        {
            Nv.Check(VfxFrameCalls.SetU32(handle, VfxSelectors.Luminance, wanted.Luminance), nameof(VfxNative.NvVFX_SetU32), mark, "Luminance");
        }

        if (all || wanted.DebandingOff != _applied.DebandingOff)
        {
            Nv.Check(VfxFrameCalls.SetU32(handle, VfxSelectors.DebandingOff, wanted.DebandingOff), nameof(VfxNative.NvVFX_SetU32), mark, "DebandingOff");
        }

        _applied = wanted;
    }

    private void ThrowIfUnusable()
    {
        ObjectDisposedException.ThrowIf(_handle == 0, this);
        Stream.ThrowIfDisposed();
        if (Volatile.Read(ref _faulted))
        {
            throw new InvalidOperationException("This TrueHDR instance failed earlier and cannot be used again: dispose it and load another.");
        }
    }
}
