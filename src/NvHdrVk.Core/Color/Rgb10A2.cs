namespace NvHdrVk.Core.Color;

/// <summary>
/// Packed 10-bit RGB with 2-bit alpha, red in the low bits: <c>VK_FORMAT_A2B10G10R10_UNORM_PACK32</c>, the VFX SDK's
/// <c>NVCV_RGB10A2</c> and FFmpeg's <c>x2bgr10le</c>. It is what TrueHDR writes and what an HDR10 swapchain takes.
/// </summary>
public static class Rgb10A2
{
    public const uint MaxCode = 1023;

    public const uint OpaqueAlpha = 3;

    public static uint Pack(uint red, uint green, uint blue, uint alpha = OpaqueAlpha) =>
        (red & MaxCode) | ((green & MaxCode) << 10) | ((blue & MaxCode) << 20) | ((alpha & 3) << 30);

    public static void Unpack(uint packed, out uint red, out uint green, out uint blue, out uint alpha)
    {
        red = packed & MaxCode;
        green = (packed >> 10) & MaxCode;
        blue = (packed >> 20) & MaxCode;
        alpha = packed >> 30;
    }

    /// <summary>A 0 to 1 signal to the nearest full-range 10-bit code (halves round up, as a UNORM render target does).</summary>
    public static uint Quantize(double signal) => (uint)Math.Floor((Math.Clamp(signal, 0.0, 1.0) * MaxCode) + 0.5);

    public static double Dequantize(uint code) => (code & MaxCode) / (double)MaxCode;
}
