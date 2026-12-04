using NvHdrVk.Core.Conversion;

namespace NvHdrVk.Cuda.Tests.Support;

/// <summary>
/// What the hardware tests need: an NVIDIA GPU with CUDA. A test calls <see cref="Need"/> first and is reported
/// skipped, never failed, on a machine without one (hosted CI has no GPU, and Windows CI has no driver library).
/// </summary>
internal static class Hardware
{
    private static readonly Lazy<(CudaContext? Context, string? Missing)> _shared = new(Probe);

    /// <summary>Guard rows above and below a <see cref="PaddedImage"/>.</summary>
    public const int GuardRows = 2;

    /// <summary>Guard bytes before each row of a <see cref="PaddedImage"/> (the image starts this far into a row).</summary>
    public const int GuardLeadBytes = 16;

    /// <summary>What every byte of a <see cref="PaddedImage"/>'s allocation holds until something writes it.</summary>
    public const byte Guard = 0xA5;

    /// <summary>
    /// The primary context of device 0, shared by the whole test run and never disposed (the process exit releases
    /// it), so the primary context stays active whatever a test retains and releases. Skips the calling test, saying
    /// why, when CUDA is not usable here.
    /// </summary>
    public static CudaContext Need()
    {
        var (context, missing) = _shared.Value;
        if (context is null)
        {
            Assert.Skip(missing ?? "These tests need an NVIDIA GPU with CUDA.");
        }

        return context;
    }

    private static (CudaContext?, string?) Probe()
    {
        if (!CudaDriver.TryInitialize(out var reason))
        {
            return (null, $"These tests need an NVIDIA GPU with CUDA: {reason}.");
        }

        if (CudaDriver.DeviceCount == 0)
        {
            return (null, "These tests need an NVIDIA GPU with CUDA: the driver reports no device.");
        }

        return (CudaContext.RetainPrimary(), null);
    }

    /// <summary>A device image filled with zero.</summary>
    public static CudaDeviceBuffer Image(CudaContext context, int width, int height, PixelFormat format = PixelFormat.Rgba8Unorm)
    {
        var buffer = CudaDeviceBuffer.AllocateImage(context, width, height, format);
        using var stream = CudaStream.Create(context);
        stream.MemsetAsync(buffer.Address, 0, buffer.SizeBytes);
        stream.Synchronize();
        return buffer;
    }

    /// <summary>The pixels of <paramref name="image"/>, tightly packed, after everything queued on <paramref name="stream"/>.</summary>
    public static uint[] Read(CudaStream stream, in CudaImage image)
    {
        var pixels = new uint[image.Width * image.Height];
        stream.CopyImageToHost(image, pixels);
        return pixels;
    }

    /// <summary>
    /// A device image inside a larger allocation, to catch copies that ignore the pitch or write outside the image:
    /// <see cref="GuardRows"/> rows above and below, <see cref="GuardLeadBytes"/> before each row and
    /// <paramref name="extraPitchBytes"/> after it, all filled with <see cref="Guard"/>, as is the image itself until
    /// something writes it. <see cref="AssertGuardsIntact"/> checks the guards.
    /// </summary>
    public static CudaDeviceBuffer PaddedImage(CudaContext context, int width, int height, int extraPitchBytes, out CudaImage image)
    {
        var pitch = GuardLeadBytes + (width * 4) + extraPitchBytes;
        var buffer = CudaDeviceBuffer.Allocate(context, (long)pitch * (height + (2 * GuardRows)));
        image = buffer.AsImage(width, height, PixelFormat.Rgba8Unorm, pitch, offset: ((long)GuardRows * pitch) + GuardLeadBytes);
        using var stream = CudaStream.Create(context);
        stream.MemsetAsync(buffer.Address, Guard, buffer.SizeBytes);
        stream.Synchronize();
        return buffer;
    }

    /// <summary>Every byte of <paramref name="buffer"/> outside <paramref name="image"/>'s pixels still holds <see cref="Guard"/>.</summary>
    public static void AssertGuardsIntact(CudaStream stream, CudaDeviceBuffer buffer, in CudaImage image)
    {
        var raw = new byte[buffer.SizeBytes];
        stream.CopyToHost<byte>(buffer.Address, raw);
        var rowBytes = image.Width * 4;
        var start = (long)(image.Address - buffer.Address);
        for (long i = 0; i < raw.Length; i++)
        {
            var inside = i >= start && (i - start) / image.PitchBytes < image.Height && (i - start) % image.PitchBytes < rowBytes;
            if (!inside && raw[i] != Guard)
            {
                var row = Math.Floor((double)(i - start) / image.PitchBytes);
                Assert.Fail($"guard byte {i} (image row {row}, byte {(i - start) - ((long)row * image.PitchBytes)} of the row) was written: 0x{raw[i]:x2}");
            }
        }
    }

    /// <summary>The context still does real work: nothing a test provoked left it with a sticky error.</summary>
    public static void AssertStillWorks(CudaContext context)
    {
        using var stream = CudaStream.Create(context);
        using var buffer = Image(context, 32, 32);
        stream.FillImageAsync(buffer.AsImage(), 0x04030201);
        Assert.All(Read(stream, buffer.AsImage()), pixel => Assert.Equal(0x04030201u, pixel));
    }

    /// <summary>Deterministic pseudo-random pixels covering every value of every byte.</summary>
    public static uint[] Noise(int count, int seed)
    {
        var random = new Random(seed);
        var pixels = new uint[count];
        for (var i = 0; i < count; i++)
        {
            pixels[i] = (uint)random.NextInt64(0, 1L << 32);
        }

        return pixels;
    }
}

/// <summary>
/// Work that keeps a stream busy for a time the host can count on, without a kernel: copies of pinned host memory to
/// device memory. Every block crosses the PCIe link, so <see cref="MinimumNanoseconds"/> is a lower bound that needs
/// no measurement: it assumes 128 GB/s, twice what a PCIe 5.0 x16 link carries (63 GB/s; an RTX 5090 on one was
/// measured at 58 GB/s, 1.16 ms a block).
/// </summary>
internal sealed unsafe class GpuLoad : IDisposable
{
    /// <summary>Bytes one block copies.</summary>
    public const long BlockBytes = 64L << 20;

    private const long LinkBytesPerSecond = 128_000_000_000;

    private readonly CudaPinnedBuffer _host;
    private readonly CudaDeviceBuffer _device;

    public GpuLoad(CudaContext context)
    {
        _host = CudaPinnedBuffer.Allocate(context, BlockBytes);
        try
        {
            _device = CudaDeviceBuffer.Allocate(context, BlockBytes);
        }
        catch
        {
            _host.Dispose();
            throw;
        }
    }

    /// <summary>The least GPU time <paramref name="blocks"/> blocks can take.</summary>
    public static long MinimumNanoseconds(int blocks) => blocks * BlockBytes * 1_000_000_000 / LinkBytesPerSecond;

    /// <summary>Enqueues <paramref name="blocks"/> blocks on <paramref name="stream"/> and returns at once.</summary>
    public void Enqueue(CudaStream stream, int blocks)
    {
        for (var i = 0; i < blocks; i++)
        {
            stream.CopyFromHostAsync(_device.Address, _host.HostPointer, BlockBytes);
        }
    }

    public void Dispose()
    {
        _device.Dispose();
        _host.Dispose();
    }
}

/// <summary>
/// The hardware tests of this assembly run one at a time, and not while another test project's are running: they
/// share one GPU, time things on it and watch its free memory.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class GpuSerialDefinition : ICollectionFixture<NvHdrVk.Tests.Shared.GpuMachineLock>
{
    public const string Name = "GPU (serial)";
}
