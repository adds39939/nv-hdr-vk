using System.Runtime.InteropServices;
using System.Text;

namespace NvHdrVk.Vfx.Interop;

/// <summary>
/// The effect and parameter selector strings (nvVideoEffects.h, nvVFXTrueHDR.h), encoded once as null-terminated UTF-8
/// in native memory that lives for the process, so a per-frame call passes a pointer and marshals nothing.
/// StructLayoutTests compares each with the header's definition.
/// </summary>
internal static unsafe class VfxSelectors
{
    // nvVFXTrueHDR.h
    internal static readonly byte* TrueHdr = Encode("TrueHDR");
    internal static readonly byte* Contrast = Encode("Contrast");
    internal static readonly byte* Saturation = Encode("Saturation");
    internal static readonly byte* MiddleGray = Encode("MiddleGray");
    internal static readonly byte* Luminance = Encode("Luminance");
    internal static readonly byte* DebandingOff = Encode("DebandingOff");

    // nvVideoEffects.h
    internal static readonly byte* InputImage = Encode("SrcImage0");
    internal static readonly byte* OutputImage = Encode("DstImage0");
    internal static readonly byte* CudaStream = Encode("CudaStream");

    /// <summary>Selector name for messages (the pointer's text).</summary>
    internal static string Name(byte* selector) => Marshal.PtrToStringUTF8((nint)selector) ?? string.Empty;

    private static byte* Encode(string text)
    {
        var count = Encoding.UTF8.GetByteCount(text);
        var memory = (byte*)NativeMemory.Alloc((nuint)count + 1);
        Encoding.UTF8.GetBytes(text, new Span<byte>(memory, count));
        memory[count] = 0;
        return memory;
    }
}
