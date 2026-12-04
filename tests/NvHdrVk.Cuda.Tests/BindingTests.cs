using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using NvHdrVk.Cuda.Interop;
using NvHdrVk.Cuda.Tests.Support;

namespace NvHdrVk.Cuda.Tests;

/// <summary>Every bound entry point is the versioned name cuda.h maps to. Nothing here needs a GPU.</summary>
public partial class BindingTests
{
    /// <summary>The exported names the bindings ask the driver library for.</summary>
    internal static IReadOnlyList<string> BoundNames { get; } =
    [
        .. typeof(CuNative).GetMethods(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
            .Select(m => (Method: m, Import: m.GetCustomAttribute<LibraryImportAttribute>()))
            .Where(x => x.Import is not null)
            .Select(x => x.Import!.EntryPoint ?? x.Method.Name)
            .Order(StringComparer.Ordinal),
    ];

    [Fact]
    public void Bindings_cover_what_the_wrappers_call()
    {
        string[] required =
        [
            "cuInit", "cuGetErrorName", "cuDeviceGetUuid_v2", "cuDevicePrimaryCtxRetain", "cuDevicePrimaryCtxRelease_v2",
            "cuCtxSetCurrent", "cuStreamCreateWithPriority", "cuMemAlloc_v2", "cuMemAllocPitch_v2", "cuMemHostAlloc",
            "cuMemHostRegister_v2", "cuMemcpy2DAsync_v2", "cuMemsetD2D32Async", "cuEventElapsedTime", "cuStreamWaitEvent",
            "cuImportExternalMemory", "cuExternalMemoryGetMappedBuffer", "cuImportExternalSemaphore",
            "cuSignalExternalSemaphoresAsync", "cuWaitExternalSemaphoresAsync",
        ];
        Assert.Empty(required.Except(BoundNames));
        Assert.True(BoundNames.Count >= 50, $"{BoundNames.Count} bindings");
        Assert.Equal(BoundNames.Count, BoundNames.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void Every_bound_symbol_is_the_name_cuda_h_maps_to()
    {
        var toolkit = Repo.CudaToolkit;
        if (toolkit is null)
        {
            Assert.Skip("Comparing the bindings with cuda.h needs the CUDA headers: set CUDA_PATH, or put the VFX SDK under lib/.");
        }

        var header = File.ReadAllText(Path.Combine(toolkit, "include", "cuda.h"));
        var declared = DeclarationPattern().Matches(header).Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);
        var mapped = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match match in DefinePattern().Matches(header))
        {
            mapped.TryAdd(match.Groups[1].Value, match.Groups[2].Value);
        }

        // Declarations use the plain names; the defines rename them to the exported symbols.
        declared.UnionWith(declared.Where(mapped.ContainsKey).Select(d => mapped[d]).ToList());

        var problems = new List<string>();
        foreach (var name in BoundNames)
        {
            if (!declared.Contains(name))
            {
                problems.Add($"{name} is not declared in cuda.h");
            }

            // A plain name the header redirects (cuMemAlloc to cuMemAlloc_v2) must not be bound directly.
            if (mapped.TryGetValue(name, out var target) && target != name)
            {
                problems.Add($"cuda.h maps {name} to {target}");
            }

            // A versioned name must be what the header maps the plain name to, where it maps it at all.
            var plain = VersionSuffix().Replace(name, string.Empty);
            if (plain != name && mapped.TryGetValue(plain, out var plainTarget) && plainTarget != name)
            {
                problems.Add($"bound {name} but cuda.h maps {plain} to {plainTarget}");
            }
        }

        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    /// <summary>On a machine without the driver this is the whole story: the library's name and a reason, no exception.</summary>
    [Fact]
    public void The_driver_names_its_library_and_says_why_when_it_cannot_be_used()
    {
        Assert.Equal(OperatingSystem.IsWindows() ? "nvcuda.dll" : "libcuda.so.1", CudaDriver.LibraryName);
        var available = CudaDriver.TryInitialize(out var reason);
        Assert.Equal(available, reason is null);
        if (!available)
        {
            Assert.False(CudaDriver.IsAvailable);
            Assert.NotEqual(string.Empty, reason);
            Assert.Throws<CudaException>(CudaDriver.Initialize);
        }
    }

    [GeneratedRegex(@"CUresult\s+CUDAAPI\s+(\w+)\s*\(")]
    private static partial Regex DeclarationPattern();

    [GeneratedRegex(@"^\s*#define\s+(cu\w+)\s+(?:__CUDA_API_PT[DS][SZ]\()?(cu\w+)\)?\s*$", RegexOptions.Multiline)]
    private static partial Regex DefinePattern();

    [GeneratedRegex(@"_v\d+$")]
    private static partial Regex VersionSuffix();
}

/// <summary>The bindings against the driver that is installed.</summary>
[Collection(GpuSerialDefinition.Name)]
[Trait("Category", "Gpu")]
public class DriverBindingTests
{
    [Fact]
    public void Every_bound_symbol_is_exported_by_the_installed_driver()
    {
        Hardware.Need();
        Assert.True(CudaLibrary.TryLoad(out var handle));
        var missing = BindingTests.BoundNames.Where(name => !NativeLibrary.TryGetExport(handle, name, out _)).ToList();
        Assert.True(missing.Count == 0, $"not exported by {CudaDriver.LibraryName}: {string.Join(", ", missing)}");
    }
}
