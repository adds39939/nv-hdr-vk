using NvHdrVk.Cuda.Interop;
using NvHdrVk.Cuda.Tests.Support;

namespace NvHdrVk.Cuda.Tests;

[Collection(GpuSerialDefinition.Name)]
[Trait("Category", "Gpu")]
public class DriverTests
{
    [Fact]
    public void Devices_are_enumerated_with_name_memory_and_compute_capability()
    {
        Hardware.Need();
        Assert.True(CudaDriver.IsAvailable);
        Assert.True(CudaDriver.DriverVersion >= 12000, $"driver CUDA version {CudaDriver.DriverVersion}");
        Assert.True(CudaDriver.DeviceCount >= 1);
        var device = CudaDriver.GetDevice(0);
        Assert.Equal(0, device.Ordinal);
        Assert.Contains("NVIDIA", device.Name, StringComparison.Ordinal);
        Assert.True(device.TotalMemoryBytes > 1L << 30);
        var (major, minor) = device.ComputeCapability;
        Assert.True(major >= 7, $"compute capability {major}.{minor}");
        Assert.Matches("^[0-9A-Fa-f]{4,8}:[0-9A-Fa-f]{2}:[0-9A-Fa-f]{2}\\.[0-9]$", device.PciBusId);
        Assert.Equal(1, device.GetAttribute(CudaDeviceAttribute.UnifiedAddressing));
        Assert.Equal(1, device.GetAttribute(CudaDeviceAttribute.StreamPrioritiesSupported));
        Assert.Throws<CudaException>(() => CudaDriver.GetDevice(CudaDriver.DeviceCount));
        Assert.Throws<ArgumentOutOfRangeException>(() => CudaDriver.GetDevice(-1));
    }

    [Fact]
    public void Device_uuid_matches_nvidia_smi_and_finds_the_device()
    {
        Hardware.Need();
        var device = CudaDriver.GetDevice(0);
        var uuid = device.Uuid;
        Assert.NotEqual(Guid.Empty, uuid);

        Span<byte> raw = stackalloc byte[16];
        device.CopyUuid(raw);
        Span<byte> fromGuid = stackalloc byte[16];
        Assert.True(uuid.TryWriteBytes(fromGuid, bigEndian: true, out _));
        Assert.True(raw.SequenceEqual(fromGuid), "Guid must preserve the driver's byte order (as Vulkan's deviceUUID)");

        Assert.True(CudaDriver.TryFindDevice(uuid, out var found));
        Assert.Equal(device, found);
        Assert.False(CudaDriver.TryFindDevice(Guid.NewGuid(), out _));

        var smi = Tools.Which("nvidia-smi");
        if (smi is not null)
        {
            // Every GPU's UUID, one a line: nvidia-smi orders devices by bus, CUDA by speed, so the indices need not agree.
            var (exit, output) = Tools.Run(smi, ["--query-gpu=uuid", "--format=csv,noheader"]);
            Assert.Equal(0, exit);
            Assert.Contains($"GPU-{uuid}", output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
        }
    }

    [Fact]
    public unsafe void Primary_context_is_shared_and_current_after_retain()
    {
        var shared = Hardware.Need();
        using var second = CudaContext.RetainPrimary(0);
        Assert.Equal(shared.Handle, second.Handle);
        Assert.Equal(shared.Device, second.Device);
        Assert.True(second.IsCurrent);

        uint flags;
        int active;
        Assert.Equal(CudaResult.Success, CuNative.cuDevicePrimaryCtxGetState(second.Device.Handle, &flags, &active));
        Assert.Equal(1, active);

        // Another thread starts with no context; any wrapper call binds it there.
        var otherThreadWasCurrent = true;
        var otherThreadAfterUse = false;
        var thread = new Thread(() =>
        {
            otherThreadWasCurrent = second.IsCurrent;
            using var stream = CudaStream.Create(second);
            stream.Synchronize();
            otherThreadAfterUse = second.IsCurrent;
        });
        thread.Start();
        thread.Join();
        Assert.False(otherThreadWasCurrent);
        Assert.True(otherThreadAfterUse);

        var (free, total) = second.MemoryInfo;
        Assert.InRange(free, 1, total);
        Assert.InRange(total, 1, second.Device.TotalMemoryBytes);
    }

    [Fact]
    public unsafe void A_scheduling_mode_given_on_retain_reaches_the_primary_context()
    {
        var shared = Hardware.Need();
        uint before;
        int active;
        Assert.Equal(CudaResult.Success, CuNative.cuDevicePrimaryCtxGetState(shared.Device.Handle, &before, &active));
        try
        {
            foreach (var mode in new[] { CudaSchedulingMode.BlockingSync, CudaSchedulingMode.Yield, CudaSchedulingMode.Spin, CudaSchedulingMode.Auto })
            {
                using var context = CudaContext.RetainPrimary(shared.Device, mode);
                Assert.Equal(shared.Handle, context.Handle);
                uint flags;
                Assert.Equal(CudaResult.Success, CuNative.cuDevicePrimaryCtxGetState(shared.Device.Handle, &flags, &active));
                Assert.Equal((uint)mode, flags);
            }

            // Without a mode the flags are left as they are.
            using (CudaContext.RetainPrimary(shared.Device, CudaSchedulingMode.Yield))
            using (CudaContext.RetainPrimary(shared.Device))
            {
                uint flags;
                Assert.Equal(CudaResult.Success, CuNative.cuDevicePrimaryCtxGetState(shared.Device.Handle, &flags, &active));
                Assert.Equal((uint)CudaSchedulingMode.Yield, flags);
            }
        }
        finally
        {
            // The other tests run with the scheduling the context had.
            _ = CuNative.cuDevicePrimaryCtxSetFlags_v2(shared.Device.Handle, before);
        }
    }

    [Fact]
    public void Stream_priorities_cover_the_context_range_and_clamp()
    {
        var context = Hardware.Need();
        var (least, greatest) = context.StreamPriorityRange;
        Assert.True(greatest < least, $"range least {least}, greatest {greatest}");

        using var normal = CudaStream.Create(context);
        using var high = CudaStream.Create(context, CudaStreamPriority.High);
        using var clamped = CudaStream.CreateWithPriority(context, greatest - 100);
        Assert.Equal(least, normal.Priority);
        Assert.Equal(greatest, high.Priority);
        Assert.Equal(greatest, clamped.Priority);
        Assert.True(high.IsIdle);
        Assert.NotEqual(0, normal.Handle);
        Assert.NotEqual(normal.Handle, high.Handle);
    }

    /// <summary>
    /// The default is a blocking stream here (the VFX SDK needs one), unlike in the library this one came from, so the
    /// flag the driver holds is checked against what the stream says of itself.
    /// </summary>
    [Fact]
    public unsafe void Streams_are_blocking_unless_asked_otherwise()
    {
        var context = Hardware.Need();
        using var byDefault = CudaStream.Create(context);
        using var blocking = CudaStream.Create(context, CudaStreamPriority.High, nonBlocking: false);
        using var nonBlocking = CudaStream.Create(context, CudaStreamPriority.Normal, nonBlocking: true);
        using var nonBlockingWithPriority = CudaStream.CreateWithPriority(context, 0, nonBlocking: true);
        Assert.False(byDefault.IsNonBlocking);
        Assert.False(blocking.IsNonBlocking);
        Assert.True(nonBlocking.IsNonBlocking);
        Assert.True(nonBlockingWithPriority.IsNonBlocking);

        foreach (var stream in new[] { byDefault, blocking, nonBlocking, nonBlockingWithPriority })
        {
            uint flags;
            Assert.Equal(CudaResult.Success, CuNative.cuStreamGetFlags(stream.Handle, &flags));
            Assert.Equal(stream.IsNonBlocking ? CuConstants.StreamNonBlocking : CuConstants.StreamDefault, flags);
        }
    }
}
