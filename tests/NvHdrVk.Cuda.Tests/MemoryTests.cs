using System.Runtime.InteropServices;
using NvHdrVk.Core.Conversion;
using NvHdrVk.Cuda.Tests.Support;

namespace NvHdrVk.Cuda.Tests;

[Collection(GpuSerialDefinition.Name)]
[Trait("Category", "Gpu")]
public class MemoryTests
{
    [Fact]
    public void Device_memory_round_trip()
    {
        var context = Hardware.Need();
        using var stream = CudaStream.Create(context);
        using var a = CudaDeviceBuffer.Allocate(context, 1 << 20);
        using var b = CudaDeviceBuffer.Allocate(context, 1 << 20);
        Assert.Equal(1 << 20, a.SizeBytes);
        Assert.Equal(0, a.Width);
        Assert.Equal(PixelFormat.Unknown, a.Format);
        var data = Hardware.Noise(1 << 18, 1);
        stream.CopyFromHost<uint>(data, a.Address);
        stream.CopyAsync(b.Address, a.Address, a.SizeBytes);
        var back = new uint[data.Length];
        stream.CopyToHost<uint>(b.Address, back);
        Assert.Equal(data, back);

        stream.MemsetAsync(b.Address + 16, 0x7F, 8);
        stream.CopyToHost<uint>(b.Address, back.AsSpan(0, 8));
        Assert.Equal([data[0], data[1], data[2], data[3], 0x7F7F7F7Fu, 0x7F7F7F7Fu, data[6], data[7]], back[..8]);
    }

    [Fact]
    public unsafe void Pinned_memory_round_trip_is_asynchronous_and_mapped()
    {
        var context = Hardware.Need();
        using var stream = CudaStream.Create(context);
        using var pinned = CudaPinnedBuffer.Allocate(context, 1 << 20);
        using var device = CudaDeviceBuffer.Allocate(context, 1 << 20);
        Assert.NotEqual(0ul, pinned.DeviceAddress);

        var span = pinned.AsSpan<uint>();
        Assert.Equal(1 << 18, span.Length);
        Hardware.Noise(span.Length, 2).CopyTo(span);
        var expected = span.ToArray();
        stream.CopyFromHostAsync(device.Address, pinned.HostPointer, pinned.SizeBytes);
        stream.MemsetAsync(pinned.DeviceAddress, 0, pinned.SizeBytes); // through the mapping, ordered after the upload
        stream.CopyToHostAsync(pinned.HostPointer, device.Address, pinned.SizeBytes);
        stream.Synchronize();
        Assert.Equal(expected, pinned.AsSpan<uint>().ToArray());

        using var writeCombined = CudaPinnedBuffer.Allocate(context, 4096, CudaHostAllocOptions.WriteCombined);
        Assert.Equal(0ul, writeCombined.DeviceAddress);
        Assert.Throws<InvalidOperationException>(() => writeCombined.AsImage(16, 16, PixelFormat.Rgba8Unorm, 64));
    }

    [Fact]
    public unsafe void Pinned_memory_is_page_aligned_on_request()
    {
        // The driver sub-allocates pinned memory, so plain allocations are often not page aligned once small ones are
        // interleaved. With an alignment the pointer always is, and the mapping and copies use the aligned bytes.
        var context = Hardware.Need();
        var page = Environment.SystemPageSize;
        using var stream = CudaStream.Create(context);
        var small = new List<CudaPinnedBuffer>();
        try
        {
            for (var i = 0; i < 64; i++)
            {
                small.Add(CudaPinnedBuffer.Allocate(context, 100 + (i * 37)));
                using var aligned = CudaPinnedBuffer.Allocate(context, (1 << 16) + i, alignment: page);
                Assert.Equal(0, (long)aligned.HostPointer % page);
                Assert.Equal((ulong)aligned.HostPointer, aligned.DeviceAddress); // unified addressing
                aligned.AsSpan<byte>().Fill((byte)i);
                stream.MemsetAsync(aligned.DeviceAddress + 1, 0xEE, 1);
                stream.Synchronize();
                Assert.Equal((byte)i, aligned.AsSpan<byte>()[0]);
                Assert.Equal(0xEE, aligned.AsSpan<byte>()[1]);
                Assert.Equal((byte)i, aligned.AsSpan<byte>()[^1]);
            }
        }
        finally
        {
            small.ForEach(b => b.Dispose());
        }

        Assert.Throws<ArgumentOutOfRangeException>(() => CudaPinnedBuffer.Allocate(context, 4096, alignment: 3000));
        Assert.Throws<ArgumentOutOfRangeException>(() => CudaPinnedBuffer.Allocate(context, 4096, alignment: -4096));
    }

    [Fact]
    public unsafe void Registered_host_memory_round_trip()
    {
        var context = Hardware.Need();
        const int Bytes = 1 << 20;
        var host = NativeMemory.AlignedAlloc(Bytes, 4096);
        try
        {
            var span = new Span<uint>(host, Bytes / 4);
            Hardware.Noise(span.Length, 3).CopyTo(span);
            var expected = span.ToArray();
            using (var registration = CudaHostRegistration.Register(context, host, Bytes))
            using (var stream = CudaStream.Create(context))
            using (var device = CudaDeviceBuffer.Allocate(context, Bytes))
            {
                Assert.NotEqual(0ul, registration.DeviceAddress);
                Assert.Equal((nint)host, (nint)registration.HostPointer);
                Assert.Equal(Bytes, registration.SizeBytes);
                stream.CopyAsync(device.Address, registration.DeviceAddress, Bytes);
                stream.MemsetAsync(registration.DeviceAddress, 0, Bytes);
                stream.CopyAsync(registration.DeviceAddress, device.Address, Bytes);
                stream.Synchronize();
            }

            Assert.Equal(expected, span.ToArray());
            var again = Assert.Throws<CudaException>(() =>
            {
                using var first = CudaHostRegistration.Register(context, host, Bytes);
                using var second = CudaHostRegistration.Register(context, host, Bytes);
            });
            Assert.Equal(CudaResult.ErrorHostMemoryAlreadyRegistered, again.Result);
            Assert.Throws<ArgumentNullException>(() => CudaHostRegistration.Register(context, null, Bytes));
            Assert.Throws<ArgumentOutOfRangeException>(() => CudaHostRegistration.Register(context, host, 0));
        }
        finally
        {
            NativeMemory.AlignedFree(host);
        }
    }

    [Fact]
    public unsafe void Pitched_2d_copies_respect_pitch_offsets_and_padding()
    {
        var context = Hardware.Need();
        using var stream = CudaStream.Create(context);
        const int Width = 333, Height = 77;
        using var buffer = CudaDeviceBuffer.AllocateImage(context, Width, Height, PixelFormat.Rgba8Unorm);
        Assert.True(buffer.PitchBytes >= Width * 4);
        Assert.Equal(0, buffer.PitchBytes % 4);
        Assert.Equal((long)buffer.PitchBytes * Height, buffer.SizeBytes);
        var image = buffer.AsImage();
        Assert.Equal(new CudaImage(buffer.Address, Width, Height, buffer.PitchBytes, PixelFormat.Rgba8Unorm, buffer.SizeBytes), image);

        // Upload from a padded host layout, read back packed: the padding must not leak through.
        const int HostPitch = (Width * 4) + 52;
        var host = new byte[HostPitch * Height];
        var expected = Hardware.Noise(Width * Height, 4);
        for (var y = 0; y < Height; y++)
        {
            MemoryMarshal.AsBytes(expected.AsSpan(y * Width, Width)).CopyTo(host.AsSpan(y * HostPitch));
            host.AsSpan((y * HostPitch) + (Width * 4), 52).Fill(0xEE);
        }

        fixed (byte* p = host)
        {
            stream.Copy2DFromHostAsync(buffer.Address, buffer.PitchBytes, p, HostPitch, Width * 4, Height);
        }

        Assert.Equal(expected, Hardware.Read(stream, image));

        // And back into a padded host layout: the padding there stays as it was.
        Array.Fill(host, (byte)0x55);
        fixed (byte* p = host)
        {
            stream.Copy2DToHostAsync(p, HostPitch, buffer.Address, buffer.PitchBytes, Width * 4, Height);
            stream.Synchronize();
        }

        for (var y = 0; y < Height; y++)
        {
            Assert.True(MemoryMarshal.AsBytes(expected.AsSpan(y * Width, Width)).SequenceEqual(host.AsSpan(y * HostPitch, Width * 4)), $"row {y}");
            Assert.Equal(52, host.AsSpan((y * HostPitch) + (Width * 4), 52).Count((byte)0x55));
        }

        // Device to device into a sub-rectangle of a larger padded image.
        using var big = Hardware.PaddedImage(context, 400, 100, 36, out var bigImage);
        var target = bigImage with { Address = bigImage.Address + (ulong)((10 * bigImage.PitchBytes) + (20 * 4)), Width = Width, Height = Height };
        stream.CopyImageAsync(image, target);
        var whole = Hardware.Read(stream, bigImage);
        Hardware.AssertGuardsIntact(stream, big, bigImage);
        for (var y = 0; y < 100; y++)
        {
            for (var x = 0; x < 400; x++)
            {
                var inside = x >= 20 && x < 20 + Width && y >= 10 && y < 10 + Height;
                var want = inside ? expected[((y - 10) * Width) + (x - 20)] : 0xA5A5A5A5u;
                Assert.True(want == whole[(y * 400) + x], $"({x}, {y}): expected 0x{want:x8}, got 0x{whole[(y * 400) + x]:x8}");
            }
        }

        // Fill and the image-level helpers.
        stream.FillImageAsync(image, 0x01020304);
        Assert.All(Hardware.Read(stream, image), p => Assert.Equal(0x01020304u, p));
        stream.CopyImageFromHost(expected, image);
        Assert.Equal(expected, Hardware.Read(stream, image));

        // A fill stays inside its image too.
        stream.FillImageAsync(target, 0x0A0B0C0D);
        Hardware.AssertGuardsIntact(stream, big, bigImage);
        Assert.Equal(Width * Height, Hardware.Read(stream, bigImage).Count(p => p == 0x0A0B0C0Du));
    }

    [Fact]
    public void Image_copies_refuse_images_that_differ_or_spans_that_are_too_short()
    {
        var context = Hardware.Need();
        using var stream = CudaStream.Create(context);
        using var a = Hardware.Image(context, 64, 32);
        using var b = Hardware.Image(context, 64, 32);
        using var wider = Hardware.Image(context, 68, 32);
        using var tenBit = Hardware.Image(context, 64, 32, PixelFormat.A2B10G10R10Unorm);
        Assert.Throws<ArgumentException>(() => stream.CopyImageAsync(a.AsImage(), wider.AsImage()));
        Assert.Throws<ArgumentException>(() => stream.CopyImageAsync(a.AsImage(), tenBit.AsImage()));
        Assert.Throws<ArgumentException>(() => stream.CopyImageAsync(a.AsImage(), b.AsImage() with { Height = 31 }));
        Assert.Throws<ArgumentException>(() => stream.CopyImageAsync(default, b.AsImage()));

        // Taller than the memory it was made in: refused before the driver is asked to write there.
        Assert.Throws<ArgumentException>(() => stream.FillImageAsync(a.AsImage() with { Height = 320 }, 1));
        Assert.Throws<ArgumentException>(() => stream.CopyImageAsync(a.AsImage() with { Height = 320 }, b.AsImage() with { Height = 320 }));
        Assert.Throws<ArgumentException>(() => stream.FillImageAsync(default, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => stream.CopyImageToHost(a.AsImage(), new uint[(64 * 32) - 1]));
        Assert.Throws<ArgumentOutOfRangeException>(() => stream.CopyImageFromHost(new uint[(64 * 32) - 1], a.AsImage()));

        // Nothing of that was enqueued.
        stream.Synchronize();
        Assert.All(Hardware.Read(stream, b.AsImage()), p => Assert.Equal(0u, p));
    }

    /// <summary>
    /// GPU work can name host memory by its device address: a fill and a copy land in the pinned buffer with no
    /// download. (The VFX SDK is not asked to; this is what the mapping is for.)
    /// </summary>
    [Fact]
    public void Gpu_work_writes_directly_into_mapped_pinned_memory()
    {
        var context = Hardware.Need();
        using var stream = CudaStream.Create(context);
        const int Width = 96, Height = 60;
        using var pinned = CudaPinnedBuffer.Allocate(context, Width * Height * 4);
        using var device = Hardware.Image(context, Width, Height / 2);
        var image = pinned.AsImage(Width, Height, PixelFormat.Rgba8Unorm, Width * 4);
        Assert.Equal(pinned.DeviceAddress, image.Address);
        var lowerHalf = pinned.AsImage(Width, Height / 2, PixelFormat.Rgba8Unorm, Width * 4, offset: Width * 4 * (Height / 2));
        Assert.Throws<ArgumentException>(() => pinned.AsImage(Width, Height + 1, PixelFormat.Rgba8Unorm, Width * 4));

        var noise = Hardware.Noise(Width * (Height / 2), 5);
        stream.CopyImageFromHost(noise, device.AsImage());
        stream.FillImageAsync(image, 0x11223344);
        stream.CopyImageAsync(device.AsImage(), lowerHalf);
        stream.Synchronize();

        var pixels = pinned.AsSpan<uint>();
        Assert.Equal(Width * Height / 2, pixels[..(Width * Height / 2)].Count(0x11223344u));
        Assert.Equal(noise, pixels[(Width * Height / 2)..].ToArray());
    }
}
