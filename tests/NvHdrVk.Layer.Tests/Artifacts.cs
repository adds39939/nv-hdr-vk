using System.Diagnostics;
using NvHdrVk.Core.Install;
using NvHdrVk.Tests.Shared;

namespace NvHdrVk.Layer.Tests;

/// <summary>
/// The built things the hardware and harness tests need: the layer and the test host published with NativeAOT
/// (<c>dotnet publish src/NvHdrVk.Layer -c Release -r linux-x64</c>, likewise <c>src/NvHdrVk.TestHost</c>) and the C
/// harness (<c>tools/layer-harness/build.sh</c>). A test whose files are not there is skipped with the command that
/// makes them, unless <c>NV_HDR_VK_TEST_REQUIRE_ARTIFACTS=1</c> says they must be there (CI's NativeAOT job).
/// </summary>
internal static class Artifacts
{
    public static string RepositoryRoot { get; } = FindRoot();

    public static string Layer => Path.Combine(RepositoryRoot, "artifacts", "publish", "NvHdrVk.Layer", "release_linux-x64", LayerInstall.LibraryFileName);

    public static string TestHost => Path.Combine(RepositoryRoot, "artifacts", "publish", "NvHdrVk.TestHost", "release_linux-x64", "nvhdr-testhost");

    /// <summary>The published <c>nvhdr</c>.</summary>
    public static string Cli => Path.Combine(RepositoryRoot, "artifacts", "publish", "NvHdrVk.Cli", "release_linux-x64", "nvhdr");

    public static void NeedCli()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "the published nvhdr these tests run is the Linux one");
        Need(Cli, "dotnet publish src/NvHdrVk.Cli -c Release -r linux-x64", "src/NvHdrVk.Cli", "src/NvHdrVk.Core", "external/nv-vk-common/src/NvVkCommon.Core");
    }

    public static string Harness => Path.Combine(RepositoryRoot, "artifacts", "layer-harness", "harness");

    /// <summary>A minimal layer that fetches the next link's <c>vkCreateDevice</c> without an instance (tools/layer-harness/above.c).</summary>
    public static string LayerAbove => Path.Combine(RepositoryRoot, "artifacts", "layer-harness", "libVkLayer_above.so");

    public const string LayerAboveVariable = "NV_HDR_VK_TEST_ABOVE";

    private static bool Required => Environment.GetEnvironmentVariable("NV_HDR_VK_TEST_REQUIRE_ARTIFACTS") == "1";

    /// <summary>Skips the test when <paramref name="path"/> has not been built (or fails it, where it is required).</summary>
    /// <param name="sources">
    /// What the file is built from, relative to the repository: directories or single files. A built file older than
    /// any of them fails the test, so a change to the layer cannot pass against the library published before it.
    /// </param>
    public static void Need(string path, string howToBuild, params ReadOnlySpan<string> sources)
    {
        if (!File.Exists(path))
        {
            var why = $"{Path.GetRelativePath(RepositoryRoot, path)} is not built: {howToBuild}";
            Assert.False(Required, why);
            Assert.Skip(why);
        }

        var built = File.GetLastWriteTimeUtc(path);
        foreach (var source in sources)
        {
            if (NewerThan(built, Path.Combine(RepositoryRoot, source)) is { } newer)
            {
                Assert.Fail($"{Path.GetRelativePath(RepositoryRoot, path)} is older than {Path.GetRelativePath(RepositoryRoot, newer)}: build it again with {howToBuild}");
            }
        }
    }

    public static void NeedLayer()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "the layer is a Linux library");
        Need(Layer, "dotnet publish src/NvHdrVk.Layer -c Release -r linux-x64", "src/NvHdrVk.Layer", "src/NvHdrVk.Pipeline", "src/NvHdrVk.Overlay", "src/NvHdrVk.Vulkan", "src/NvHdrVk.Core", "native/shaders", "external/nv-vk-common/src", "external/nv-vk-common/native/shaders");
    }

    public static void NeedTestHost() =>
        Need(TestHost, "dotnet publish src/NvHdrVk.TestHost -c Release -r linux-x64", "src/NvHdrVk.TestHost", "src/NvHdrVk.Vulkan", "src/NvHdrVk.Core", "external/nv-vk-common/src/NvVkCommon.Vulkan", "external/nv-vk-common/src/NvVkCommon.Core");

    public static void NeedHarness() => Need(Harness, "tools/layer-harness/build.sh", "tools/layer-harness");

    /// <summary>
    /// A made-up <c>XDG_CONFIG_HOME</c> with the manifest of the layer that goes above this one. The loader looks
    /// there before it looks in <c>XDG_DATA_HOME</c>, and what it finds first sits nearer the application.
    /// </summary>
    public static string ConfigHomeWithLayerAbove()
    {
        Need(LayerAbove, "tools/layer-harness/build.sh", "tools/layer-harness");
        var home = Path.Combine(IsolatedSettings.Directory, "loader-config-above");
        var directory = Path.Combine(home, "vulkan", "implicit_layer.d");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "above.json"),
            $$"""
            {
              "file_format_version": "1.0.0",
              "layer": {
                "name": "VK_LAYER_NVHDRVK_test_above",
                "type": "GLOBAL",
                "library_path": "{{LayerAbove}}",
                "api_version": "1.3.0",
                "implementation_version": "1",
                "description": "nv-hdr-vk test: a layer above that looks vkCreateDevice up without an instance",
                "functions": { "vkNegotiateLoaderLayerInterfaceVersion": "vkNegotiateLoaderLayerInterfaceVersion" },
                "enable_environment": { "{{LayerAboveVariable}}": "1" },
                "disable_environment": { "DISABLE_{{LayerAboveVariable}}": "1" }
              }
            }
            """);
        return home;
    }

    /// <summary>
    /// A made-up <c>XDG_CONFIG_HOME</c> with a copy of another layer's manifest, which puts that layer above this one
    /// (see <see cref="ConfigHomeWithLayerAbove"/>): the loader takes the first manifest it finds for a layer's name.
    /// </summary>
    public static string ConfigHomeWithManifest(string name, string manifest)
    {
        var home = Path.Combine(IsolatedSettings.Directory, "loader-config-" + name);
        var directory = Path.Combine(home, "vulkan", "implicit_layer.d");
        Directory.CreateDirectory(directory);
        File.Copy(manifest, Path.Combine(directory, Path.GetFileName(manifest)), overwrite: true);
        return home;
    }

    /// <summary>A program of this machine by its name, from <c>PATH</c>. The test is skipped where there is none.</summary>
    public static string Tool(string name)
    {
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var path = Path.Combine(directory, name);
            if (File.Exists(path))
            {
                return path;
            }
        }

        Assert.Skip($"{name} is not installed here");
        return "";
    }

    /// <summary>A made-up <c>XDG_CONFIG_HOME</c> with nothing in it.</summary>
    public static string EmptyConfigHome()
    {
        var home = Path.Combine(IsolatedSettings.Directory, "loader-config");
        Directory.CreateDirectory(home);
        return home;
    }

    /// <summary>The first source file under <paramref name="source"/> (a directory or a file) written after <paramref name="built"/>.</summary>
    private static string? NewerThan(DateTime built, string source)
    {
        if (File.Exists(source))
        {
            return File.GetLastWriteTimeUtc(source) > built ? source : null;
        }

        if (!Directory.Exists(source))
        {
            return null;
        }

        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var isSource = Path.GetExtension(file) is ".cs" or ".csproj" or ".c" or ".h" or ".sh" or ".props" or ".in" or ".spv";
            var isOutput = file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                || file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal);
            if (isSource && !isOutput && File.GetLastWriteTimeUtc(file) > built)
            {
                return file;
            }
        }

        return null;
    }

    /// <summary>
    /// A made-up <c>XDG_DATA_HOME</c> with the layer's manifest where the loader looks for a user's implicit layers.
    /// The layer is never installed to be tested, and every loader looks here: <c>VK_ADD_IMPLICIT_LAYER_PATH</c>
    /// would do without the made-up home, but only loaders from 1.3.296 on know it.
    /// </summary>
    public static string DataHomeWithLayer()
    {
        var home = Path.Combine(IsolatedSettings.Directory, "loader-data");
        var directory = Path.Combine(home, "vulkan", "implicit_layer.d");
        Directory.CreateDirectory(directory);
        var template = File.ReadAllText(Path.Combine(RepositoryRoot, "native", "layer", "nvhdrvk.json.in"));
        File.WriteAllText(Path.Combine(directory, LayerInstall.ManifestFileName), LayerInstall.RenderManifest(template, Layer));
        return home;
    }

    /// <summary>Runs a program to its end and returns what it printed. A program still running at the timeout is killed and fails the test.</summary>
    public static ProgramResult Run(string fileName, IEnumerable<string> arguments, IReadOnlyDictionary<string, string?>? environment = null, int timeoutSeconds = 120)
    {
        var start = new ProcessStartInfo(fileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        foreach (var (name, value) in environment ?? new Dictionary<string, string?>())
        {
            if (value is null)
            {
                start.Environment.Remove(name);
            }
            else
            {
                start.Environment[name] = value;
            }
        }

        using var process = Process.Start(start) ?? throw new InvalidOperationException($"{fileName} did not start");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(TimeSpan.FromSeconds(timeoutSeconds)))
        {
            process.Kill(entireProcessTree: true);
            Assert.Fail($"{Path.GetFileName(fileName)} was still running after {timeoutSeconds} s");
        }

        process.WaitForExit();
        return new ProgramResult(process.ExitCode, output.GetAwaiter().GetResult(), error.GetAwaiter().GetResult());
    }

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
}

/// <summary>What a program printed and how it ended.</summary>
internal sealed record ProgramResult(int ExitCode, string Output, string Error)
{
    /// <summary>Every <c>name=value</c> in the text, the last value winning: the harness's lines and the layer's summary lines.</summary>
    public static Dictionary<string, string> Values(string text)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var word in text.Split([' ', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries))
        {
            var equals = word.IndexOf('=', StringComparison.Ordinal);
            if (equals > 0)
            {
                values[word[..equals]] = word[(equals + 1)..];
            }
        }

        return values;
    }

    public static long Number(Dictionary<string, string> values, string name)
    {
        Assert.True(values.TryGetValue(name, out var text), $"no {name} in the output");
        return long.Parse(text!, System.Globalization.CultureInfo.InvariantCulture);
    }
}
