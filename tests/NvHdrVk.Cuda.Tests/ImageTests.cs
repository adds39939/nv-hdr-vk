using System.Runtime.CompilerServices;
using NvHdrVk.Core.Conversion;

namespace NvHdrVk.Cuda.Tests;

/// <summary>
/// <see cref="CudaImage"/> is checked on the host before any GPU work names it: an out-of-bounds write on the device
/// corrupts the context for the whole process. The checks are plain arithmetic, so nothing here needs a GPU.
/// </summary>
public class ImageTests
{
    private const ulong Address = 0x2_0000_0000;
    private const PixelFormat Format = PixelFormat.Rgba8Unorm;

    /// <summary>Memory without end, for the tests that are about something else.</summary>
    private const long Plenty = long.MaxValue;

    [Fact]
    public void An_image_is_a_plain_value_without_references()
    {
        Assert.False(RuntimeHelpers.IsReferenceOrContainsReferences<CudaImage>());
        var image = new CudaImage(Address, 64, 32, 256, Format, Plenty);
        Assert.Equal(image, new CudaImage(Address, 64, 32, 256, Format, Plenty));
        Assert.NotEqual(image, image with { PitchBytes = 260 });
        Assert.NotEqual(image, image with { Format = PixelFormat.Bgra8Unorm });
        Assert.NotEqual(image, image with { AvailableBytes = 64 * 32 * 4 });
        Assert.False(default(CudaImage).IsValid);
    }

    [Fact]
    public void Row_and_span_bytes_follow_the_shape()
    {
        var image = new CudaImage(Address, 100, 10, 512, Format, Plenty);
        Assert.Equal(400, image.RowBytes);
        Assert.Equal((9 * 512) + 400, image.SpanBytes); // the last row ends with its pixels, not its pitch
        Assert.Equal(400, (image with { Height = 1 }).SpanBytes);
        Assert.Equal(0, (image with { Height = 0 }).SpanBytes);
        Assert.Equal(0, (image with { Height = -3 }).SpanBytes);

        // Sizes whose byte counts do not fit an int.
        var huge = new CudaImage(Address, int.MaxValue, int.MaxValue, int.MaxValue, Format, Plenty);
        Assert.Equal(4L * int.MaxValue, huge.RowBytes);
        Assert.Equal(((long)(int.MaxValue - 1) * int.MaxValue) + (4L * int.MaxValue), huge.SpanBytes);
    }

    [Fact]
    public void Every_real_format_is_four_bytes_and_usable()
    {
        foreach (var format in Enum.GetValues<PixelFormat>())
        {
            Assert.Equal(format != PixelFormat.Unknown, new CudaImage(Address, 64, 32, 256, format, Plenty).IsValid);
        }
    }

    [Theory]
    [InlineData(64, 32, 256, 0, true)]
    [InlineData(64, 32, 260, 0, true)] // a pitch with padding
    [InlineData(1, 1, 4, 0, true)]
    [InlineData(64, 32, 252, 0, false)] // pitch below a row
    [InlineData(64, 32, 258, 0, false)] // pitch not a multiple of 4
    [InlineData(0, 32, 256, 0, false)]
    [InlineData(64, 0, 256, 0, false)]
    [InlineData(-64, 32, 256, 0, false)]
    [InlineData(64, -32, 256, 0, false)]
    [InlineData(64, 32, -256, 0, false)]
    [InlineData(64, 32, 256, 2, false)] // start not aligned to a pixel
    [InlineData(64, 32, 256, 4, true)]
    public void Only_an_aligned_image_whose_pitch_holds_a_row_is_usable(int width, int height, int pitch, int addressOffset, bool valid)
    {
        var image = new CudaImage(Address + (ulong)addressOffset, width, height, pitch, Format, Plenty);
        Assert.Equal(valid, image.IsValid);
        if (valid)
        {
            CudaImage.Validate(image, nameof(image));
        }
        else
        {
            var error = Assert.Throws<ArgumentException>(() => CudaImage.Validate(image, "picture"));
            Assert.Equal("picture", error.ParamName);
            Assert.Contains($"{width}x{height}", error.Message, StringComparison.Ordinal);
        }

        Assert.False((image with { Address = 0 }).IsValid);
    }

    /// <summary>
    /// An image keeps the size of the memory it was made in, so one altered afterwards cannot name memory that is not
    /// there: a copy or an SDK effect writing past an allocation corrupts the context for the whole process.
    /// </summary>
    [Fact]
    public void An_image_made_larger_than_its_memory_is_refused()
    {
        const long Size = 64 * 64 * 4;
        var image = CudaImage.Within(Address, Size, 0, 64, 64, 256, Format, "width");
        Assert.True(image.IsValid);
        Assert.True((image with { Height = 32 }).IsValid);
        Assert.True((image with { Width = 32 }).IsValid);
        Assert.False((image with { Height = 65 }).IsValid);
        Assert.False((image with { PitchBytes = 260 }).IsValid);
        Assert.False((image with { Width = 65, PitchBytes = 260, Height = 64 }).IsValid);
        Assert.False((image with { AvailableBytes = Size - 1 }).IsValid);
        Assert.False(new CudaImage(Address, 64, 64, 256, Format, 0).IsValid);
        var error = Assert.Throws<ArgumentException>(() => CudaImage.Validate(image with { Height = 640 }, "picture"));
        Assert.Contains($"in {Size} bytes", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_image_within_an_allocation_must_lie_inside_it()
    {
        const long Size = 64 * 64 * 4;
        Assert.Equal(new CudaImage(Address, 64, 64, 256, Format, Size), CudaImage.Within(Address, Size, 0, 64, 64, 256, Format, "width"));

        // A part of it: one row down and two pixels in, ending exactly with the allocation.
        var part = CudaImage.Within(Address, Size, 256 + 8, 62, 63, 256, Format, "width");
        Assert.Equal(new CudaImage(Address + 264, 62, 63, 256, Format, Size - 264), part);
        Assert.Equal(Size, 264 + part.SpanBytes);

        // The last row needs its pixels only, not a whole pitch.
        Assert.True(CudaImage.Within(Address, Size, 0, 64, 63, 260, Format, "width").IsValid);
        Assert.True(CudaImage.Within(Address, Size, Size - 4, 1, 1, 4, Format, "width").IsValid);

        Refused(0, 64, 65, 256); // past the end
        Refused(0, 64, 64, 260); // the padding pushes the last row out
        Refused(0, 64, 64, 252); // pitch below a row
        Refused(2, 64, 63, 256); // misaligned
        Refused(4, 64, 64, 256); // shifted past the end
        Refused(Size, 1, 1, 4); // starts at the end
        Refused(Size + 4, 1, 1, 4); // starts beyond it
        Refused(0, 0, 64, 256);
        Refused(0, 64, 64, 256, PixelFormat.Unknown);
        Assert.Throws<ArgumentException>(() => CudaImage.Within(0, Size, 0, 64, 64, 256, Format, "width"));
        Assert.Throws<ArgumentOutOfRangeException>(() => CudaImage.Within(Address, Size, -4, 64, 63, 256, Format, "width"));

        static void Refused(long offset, int width, int height, int pitch, PixelFormat format = Format)
        {
            var error = Assert.Throws<ArgumentException>(() => CudaImage.Within(Address, Size, offset, width, height, pitch, format, nameof(width)));
            Assert.Equal(nameof(width), error.ParamName);
            Assert.Contains($"{Size} bytes", error.Message, StringComparison.Ordinal);
        }
    }
}
