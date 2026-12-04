using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using NvHdrVk.Core.Conversion;

namespace NvHdrVk.Cuda;

/// <summary>
/// A picture in CUDA device memory, or in host memory mapped into the device's address space: where its first pixel
/// is and what shape it has. A view: it owns nothing, and whoever made it keeps the memory alive while GPU work that
/// names it is queued. Every format here is four bytes a pixel.
/// <para>
/// It carries how much memory there is from its first pixel on, and is usable only while its rows fit in that: an
/// image made larger with <c>with</c> than the buffer it came from is refused wherever it is used, before a copy or
/// an SDK effect can write outside the allocation.
/// </para>
/// </summary>
/// <param name="Address">The <c>CUdeviceptr</c> of the first pixel.</param>
/// <param name="Width">Pixels across.</param>
/// <param name="Height">Rows.</param>
/// <param name="PitchBytes">Bytes from one row to the next: at least <c>Width * 4</c>, a multiple of 4.</param>
/// <param name="Format">The pixels' layout.</param>
/// <param name="AvailableBytes">Bytes of the allocation from <paramref name="Address"/> to its end.</param>
public readonly record struct CudaImage(ulong Address, int Width, int Height, int PitchBytes, PixelFormat Format, long AvailableBytes)
{
    /// <summary>Bytes of pixels in one row.</summary>
    public long RowBytes => (long)Width * 4;

    /// <summary>Bytes from the first pixel to the end of the last: <c>(Height - 1) * PitchBytes + Width * 4</c>.</summary>
    public long SpanBytes => Height <= 0 ? 0 : ((long)(Height - 1) * PitchBytes) + RowBytes;

    /// <summary>
    /// A usable image: an address, a real size, a four-byte format, a 4-byte aligned start, a pitch that holds a row,
    /// and every row inside <see cref="AvailableBytes"/>.
    /// </summary>
    public bool IsValid =>
        Address != 0 && (Address & 3) == 0 && Width > 0 && Height > 0 && Format.BytesPerPixel() == 4 && PitchBytes >= RowBytes && (PitchBytes & 3) == 0
        && SpanBytes <= AvailableBytes;

    /// <summary>
    /// Throws unless the image is usable. A kernel or an SDK effect that writes out of bounds corrupts the context for
    /// the whole process, so images are checked on the host first. Allocation-free when valid.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void Validate(in CudaImage image, string paramName)
    {
        if (!image.IsValid)
        {
            ThrowInvalid(image, paramName);
        }
    }

    /// <summary>
    /// The image of the given shape that starts <paramref name="offset"/> bytes into an allocation of
    /// <paramref name="sizeBytes"/> at <paramref name="address"/>, checked to lie inside it.
    /// </summary>
    internal static CudaImage Within(ulong address, long sizeBytes, long offset, int width, int height, int pitchBytes, PixelFormat format, string paramName)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        var image = new CudaImage(address + (ulong)offset, width, height, pitchBytes, format, sizeBytes - offset);
        if (!image.IsValid)
        {
            ThrowOutside(image, sizeBytes, offset, paramName);
        }

        return image;
    }

    [DoesNotReturn]
    private static void ThrowInvalid(in CudaImage image, string paramName) =>
        throw new ArgumentException(
            $"Not a usable CUDA image: address 0x{image.Address:x}, {image.Width}x{image.Height} {image.Format}, pitch {image.PitchBytes}, " +
            $"in {image.AvailableBytes} bytes. It needs an address aligned to 4 bytes, a four-byte pixel format, a pitch of at least " +
            "width x 4 and every row inside its memory.",
            paramName);

    [DoesNotReturn]
    private static void ThrowOutside(in CudaImage image, long sizeBytes, long offset, string paramName) =>
        throw new ArgumentException(
            $"Not a usable CUDA image: {image.Width}x{image.Height} {image.Format} with pitch {image.PitchBytes} at offset {offset} " +
            $"of an allocation of {sizeBytes} bytes. It needs a four-byte pixel format, a start aligned to 4 bytes, a pitch of at " +
            "least width x 4 and every row inside the allocation.",
            paramName);
}
