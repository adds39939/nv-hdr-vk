using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using NvHdrVk.Vfx.Interop;
using NvHdrVk.Vfx.Tests.Support;

namespace NvHdrVk.Vfx.Tests;

/// <summary>
/// The interop declarations against the SDK's headers. Two checks: the image descriptor's layout against the numbers
/// a C compiler gave for the 1.3.0 headers on a 64-bit target, written down here so that the check runs everywhere,
/// and (where a C compiler and the headers in <c>lib/</c> are present) every size, offset, enum value, constant and
/// selector string against the headers themselves. Nothing here needs a GPU.
/// </summary>
public unsafe class StructLayoutTests
{
    [Fact]
    public void The_image_descriptor_is_laid_out_as_the_header_lays_it_out()
    {
        Assert.Equal(64, sizeof(NvCVImage));
        var expected = new (string Member, long Offset)[]
        {
            ("width", 0), ("height", 4), ("pitch", 8), ("pixelFormat", 12), ("componentType", 16), ("pixelBytes", 20),
            ("componentBytes", 21), ("numComponents", 22), ("planar", 23), ("gpuMem", 24), ("colorspace", 25), ("reserved", 26),
            ("pixels", 32), ("deletePtr", 40), ("deleteProc", 48), ("bufferBytes", 56),
        };
        var actual = Layout().Where(c => c.Label.StartsWith("offsetof", StringComparison.Ordinal)).ToDictionary(c => c.Label, c => c.CSharp);
        Assert.Equal(expected.Length, actual.Count);
        Assert.All(expected, e => Assert.Equal(e.Offset, actual[$"offsetof(NvCVImage,{e.Member})"]));
        Assert.Equal(4, sizeof(NvCVStatus));
    }

    [Fact]
    public void Interop_declarations_match_the_sdk_headers()
    {
        var core = Path.Combine(Hardware.RepositoryRoot, "lib", "VideoFX", "include");
        var feature = Path.Combine(Hardware.RepositoryRoot, "lib", "nvvfxtruehdr", "include");
        var compiler = Which("cc") ?? Which("gcc");
        if (OperatingSystem.IsWindows() || compiler is null || !File.Exists(Path.Combine(core, "nvCVImage.h")) || !File.Exists(Path.Combine(feature, "nvVFXTrueHDR.h")))
        {
            Assert.Skip($"Comparing with the SDK's headers needs a C compiler and the SDK in lib/ (compiler: {compiler ?? "missing"}, headers under {core}).");
        }

        List<(string Label, string Expression, long CSharp)> numbers = [.. Layout(), .. Constants()];
        var strings = Selectors();
        var directory = Path.Combine(Path.GetTempPath(), $"nvhdr-vfx-layout-{Environment.ProcessId}");
        Directory.CreateDirectory(directory);
        try
        {
            var source = new StringBuilder();
            source.AppendLine("#include <stdio.h>\n#include <stddef.h>\n#include \"nvCVStatus.h\"\n#include \"nvCVImage.h\"\n#include \"nvVideoEffects.h\"\n#include \"nvVFXTrueHDR.h\"\nint main(void)\n{");
            foreach (var (label, expression, _) in numbers)
            {
                source.Append(CultureInfo.InvariantCulture, $"    printf(\"%s=%lld\\n\", \"{label}\", (long long)({expression}));\n");
            }

            foreach (var (macro, _) in strings)
            {
                source.Append(CultureInfo.InvariantCulture, $"    printf(\"%s=%s\\n\", \"{macro}\", {macro});\n");
            }

            source.AppendLine("    return 0;\n}");
            File.WriteAllText(Path.Combine(directory, "layout.c"), source.ToString());
            var (compileExit, compileOutput) = Run(compiler, ["-std=c11", "-I", core, "-I", feature, "-o", "layout", "layout.c"], directory);
            Assert.True(compileExit == 0, compileOutput);
            var (runExit, output) = Run(Path.Combine(directory, "layout"), [], directory);
            Assert.Equal(0, runExit);

            var fromC = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(line => line.Split('=', 2))
                .ToDictionary(parts => parts[0], parts => parts[1]);
            var mismatches = numbers
                .Where(c => fromC[c.Label] != c.CSharp.ToString(CultureInfo.InvariantCulture))
                .Select(c => $"{c.Label}: C {fromC[c.Label]}, C# {c.CSharp}")
                .Concat(strings.Where(s => fromC[s.Macro] != s.CSharp).Select(s => $"{s.Macro}: C \"{fromC[s.Macro]}\", C# \"{s.CSharp}\""))
                .ToList();
            Assert.True(mismatches.Count == 0, string.Join("\n", mismatches));
            Assert.True(numbers.Count > 90, $"only {numbers.Count} checks");
            Assert.Equal(9, strings.Count);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>The descriptor's size and the offset of every member: the C expression and what the C# struct has.</summary>
    private static List<(string Label, string Expression, long CSharp)> Layout()
    {
        var list = new List<(string, string, long)>();
        NvCVImage image = default;
        var start = (byte*)&image;
        void Offset(string member, void* field) => list.Add(($"offsetof(NvCVImage,{member})", $"offsetof(NvCVImage, {member})", (byte*)field - start));

        list.Add(("sizeof(NvCVImage)", "sizeof(NvCVImage)", sizeof(NvCVImage)));
        list.Add(("sizeof(NvCV_Status)", "sizeof(NvCV_Status)", sizeof(NvCVStatus)));
        list.Add(("sizeof(NvCVImage_PixelFormat)", "sizeof(NvCVImage_PixelFormat)", sizeof(NvCVImagePixelFormat)));
        list.Add(("sizeof(NvCVImage_ComponentType)", "sizeof(NvCVImage_ComponentType)", sizeof(NvCVImageComponentType)));
        Offset("width", &image.Width);
        Offset("height", &image.Height);
        Offset("pitch", &image.Pitch);
        Offset("pixelFormat", &image.PixelFormat);
        Offset("componentType", &image.ComponentType);
        Offset("pixelBytes", &image.PixelBytes);
        Offset("componentBytes", &image.ComponentBytes);
        Offset("numComponents", &image.NumComponents);
        Offset("planar", &image.Planar);
        Offset("gpuMem", &image.GpuMem);
        Offset("colorspace", &image.Colorspace);
        Offset("reserved", image.Reserved);
        Offset("pixels", &image.Pixels);
        Offset("deletePtr", &image.DeletePtr);
        Offset("deleteProc", &image.DeleteProc);
        Offset("bufferBytes", &image.BufferBytes);
        return list;
    }

    /// <summary>Every enum value and constant: the name the headers give it and the value the C# declaration has.</summary>
    private static List<(string Label, string Expression, long CSharp)> Constants()
    {
        var list = new List<(string, string, long)>();
        void Value(string cName, long csharp) => list.Add((cName, cName, csharp));

        foreach (var value in Enum.GetValues<NvCVStatus>())
        {
            Value("NVCV_" + Snake(value.ToString()), (long)value);
        }

        foreach (var value in Enum.GetValues<NvCVImagePixelFormat>())
        {
            Value("NVCV_" + value.ToString().ToUpperInvariant().Replace("FORMATUNKNOWN", "FORMAT_UNKNOWN", StringComparison.Ordinal), (long)value);
        }

        foreach (var value in Enum.GetValues<NvCVImageComponentType>())
        {
            Value("NVCV_" + value.ToString().ToUpperInvariant().Replace("TYPEUNKNOWN", "TYPE_UNKNOWN", StringComparison.Ordinal), (long)value);
        }

        Value("NVCV_CHUNKY", NvCVConstants.Chunky);
        Value("NVCV_CPU", NvCVConstants.Cpu);
        Value("NVCV_GPU", NvCVConstants.Gpu);
        Value("NVCV_CPU_PINNED", NvCVConstants.CpuPinned);
        Value("NVCV_LOG_ERROR", NvCVConstants.LogError);
        Value("NVCV_LOG_WARNING", NvCVConstants.LogWarning);
        return list;
    }

    /// <summary>The selector strings: the header's macro and the text the C# side passes.</summary>
    private static List<(string Macro, string CSharp)> Selectors() =>
    [
        ("NVVFX_FX_TRUE_HDR", VfxSelectors.Name(VfxSelectors.TrueHdr)),
        ("NVVFXTRUEHDR_CONTRAST", VfxSelectors.Name(VfxSelectors.Contrast)),
        ("NVVFXTRUEHDR_SATURATION", VfxSelectors.Name(VfxSelectors.Saturation)),
        ("NVVFXTRUEHDR_MIDDLE_GRAY", VfxSelectors.Name(VfxSelectors.MiddleGray)),
        ("NVVFXTRUEHDR_LUMINANCE", VfxSelectors.Name(VfxSelectors.Luminance)),
        ("NVVFXTRUEHDR_DEBANDING_OFF", VfxSelectors.Name(VfxSelectors.DebandingOff)),
        ("NVVFX_INPUT_IMAGE", VfxSelectors.Name(VfxSelectors.InputImage)),
        ("NVVFX_OUTPUT_IMAGE", VfxSelectors.Name(VfxSelectors.OutputImage)),
        ("NVVFX_CUDA_STREAM", VfxSelectors.Name(VfxSelectors.CudaStream)),
    ];

    private static string Snake(string name)
    {
        var builder = new StringBuilder();
        for (var i = 0; i < name.Length; i++)
        {
            if (i > 0 && char.IsUpper(name[i]) && char.IsLower(name[i - 1]))
            {
                builder.Append('_');
            }

            builder.Append(char.ToUpperInvariant(name[i]));
        }

        return builder.ToString();
    }

    private static string? Which(string program) =>
        (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(directory => Path.Combine(directory, program))
            .FirstOrDefault(File.Exists);

    private static (int ExitCode, string Output) Run(string program, string[] arguments, string directory)
    {
        var start = new ProcessStartInfo(program) { WorkingDirectory = directory, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output + error.Result);
    }
}
