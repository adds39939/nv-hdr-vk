using NvHdrVk.Core.Conversion;
using NvHdrVk.Core.Sdk;
using NvHdrVk.Cuda;

namespace NvHdrVk.Vfx.Tests.Support;

/// <summary>
/// What the hardware tests need: an NVIDIA GPU with CUDA, and the VFX SDK with TrueHDR (found as the program finds it:
/// <c>NV_HDR_VK_SDK</c>, else the checkout's <c>lib/</c>). A test on a machine without one of them is skipped and says which.
/// </summary>
internal static class Hardware
{
    private static readonly Lazy<string?> _missing = new(Probe);

    /// <summary>The checkout these tests were built from.</summary>
    public static string RepositoryRoot { get; } = FindRoot();

    private static string FindRoot()
    {
        for (var directory = AppContext.BaseDirectory; !string.IsNullOrEmpty(directory); directory = Path.GetDirectoryName(directory))
        {
            if (File.Exists(Path.Combine(directory, "NvHdrVk.slnx")))
            {
                return directory;
            }
        }

        throw new InvalidOperationException("The tests are not running from inside the repository.");
    }

    /// <summary>Where the SDK was found; null when it was not.</summary>
    public static SdkLocation? Sdk { get; private set; }

    /// <summary>Skips the calling test unless CUDA and the SDK are usable here.</summary>
    public static void Need()
    {
        if (_missing.Value is { } why)
        {
            Assert.Skip(why);
        }
    }

    private static string? Probe()
    {
        if (!OperatingSystem.IsLinux())
        {
            return "TrueHDR is only used on Linux";
        }

        if (!CudaDriver.TryInitialize(out var reason))
        {
            return $"no CUDA: {reason}";
        }

        if (CudaDriver.DeviceCount == 0)
        {
            return "no CUDA device";
        }

        var search = SdkLocator.Find(Environment.GetEnvironmentVariable("NV_HDR_VK_SDK"), null, null, AppContext.BaseDirectory, File.Exists);
        if (search.Location is null)
        {
            return VfxSdk.Describe(search);
        }

        Sdk = search.Location;
        return VfxSdk.TryLoad(search.Location, out reason) ? null : reason;
    }
}

/// <summary>The SDK probe's picture (tools/sdk-probe/truehdr_probe.c, <c>fill</c>), so results can be compared with it.</summary>
internal static class ProbeFrame
{
    public const int Patches = 8;

    private static readonly byte[,] Patch = { { 0, 0, 0 }, { 64, 64, 64 }, { 128, 128, 128 }, { 192, 192, 192 }, { 255, 255, 255 }, { 255, 0, 0 }, { 0, 255, 0 }, { 0, 0, 255 } };

    /// <summary>RGBA8 pixels, red in the low byte: a grey ramp, a row of flat patches, a busy texture.</summary>
    public static uint[] Rgba(int width, int height)
    {
        var pixels = new uint[width * height];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                byte r, g, b;
                if (y > height / 3 && y < 2 * height / 3)
                {
                    var p = x * Patches / width;
                    (r, g, b) = (Patch[p, 0], Patch[p, 1], Patch[p, 2]);
                }
                else if (y <= height / 3)
                {
                    r = g = b = (byte)(x * 255 / (width - 1));
                }
                else
                {
                    var v = (uint)((x * 7) + (y * 13)) & 0xff;
                    (r, g, b) = ((byte)v, (byte)(255 - v), (byte)((v * 3) & 0xff));
                }

                pixels[(y * width) + x] = r | ((uint)g << 8) | ((uint)b << 16) | 0xFF000000u;
            }
        }

        return pixels;
    }

    /// <summary>The output pixel in the middle of patch <paramref name="patch"/>.</summary>
    public static uint Sample(uint[] output, int width, int height, int patch) =>
        output[(height / 2 * width) + (int)((patch + 0.5) * width / Patches)];
}

/// <summary>A context, a stream and a pair of device images of one size, for a test.</summary>
internal sealed class Rig : IDisposable
{
    public Rig(int width, int height)
    {
        Context = CudaContext.RetainPrimary();
        Stream = CudaStream.Create(Context);
        Input = CudaDeviceBuffer.AllocateImage(Context, width, height, PixelFormat.Rgba8Unorm);
        Output = CudaDeviceBuffer.AllocateImage(Context, width, height, PixelFormat.A2B10G10R10Unorm);
        Width = width;
        Height = height;
    }

    public CudaContext Context { get; }

    public CudaStream Stream { get; }

    public CudaDeviceBuffer Input { get; }

    public CudaDeviceBuffer Output { get; }

    public int Width { get; }

    public int Height { get; }

    public uint[] ReadOutput()
    {
        var pixels = new uint[Width * Height];
        Stream.CopyImageToHost(Output.AsImage(), pixels);
        return pixels;
    }

    public void Dispose()
    {
        Stream.Synchronize();
        Input.Dispose();
        Output.Dispose();
        Stream.Dispose();
        Context.Dispose();
    }
}

/// <summary>
/// The hardware tests of this assembly run one at a time, and not while another test project is on the GPU: they
/// share it and time things on it.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class GpuSerialDefinition : ICollectionFixture<NvHdrVk.Tests.Shared.GpuMachineLock>
{
    public const string Name = "GPU (serial)";
}
