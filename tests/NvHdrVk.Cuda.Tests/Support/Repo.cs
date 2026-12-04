using System.Diagnostics;
using NvHdrVk.Tests.Shared;

namespace NvHdrVk.Cuda.Tests.Support;

/// <summary>The checkout these tests were built from, and the CUDA headers a development machine has.</summary>
internal static class Repo
{
    private static readonly Lazy<string?> _root = new(FindRoot);

    /// <summary>The repository root, or null when the tests run from somewhere else.</summary>
    public static string? Root => _root.Value;

    /// <summary>
    /// A directory with <c>include/cuda.h</c>: <c>CUDA_PATH</c>, else the CUDA headers that come with the VFX SDK under
    /// the checkout's <c>lib/</c>. Null on CI, which has neither.
    /// </summary>
    public static string? CudaToolkit
    {
        get
        {
            foreach (var candidate in new[]
            {
                Environment.GetEnvironmentVariable("CUDA_PATH"),
                Root is null ? null : Path.Combine(Root, "lib", "VideoFX", "external", "cuda"),
            })
            {
                if (!string.IsNullOrEmpty(candidate) && File.Exists(Path.Combine(candidate, "include", "cuda.h")))
                {
                    return candidate;
                }
            }

            return null;
        }
    }

    private static string? FindRoot()
    {
        for (var directory = AppContext.BaseDirectory; !string.IsNullOrEmpty(directory); directory = Path.GetDirectoryName(directory))
        {
            if (File.Exists(Path.Combine(directory, "NvHdrVk.slnx")))
            {
                return directory;
            }
        }

        return null;
    }
}

/// <summary>External programs (gcc, nvidia-smi) and the files a test writes.</summary>
internal static class Tools
{
    /// <summary>Full path of <paramref name="name"/> on PATH, or null.</summary>
    public static string? Which(string name)
    {
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator))
        {
            var candidate = Path.Combine(directory, name);
            if (!string.IsNullOrEmpty(directory) && File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    /// <summary>Runs <paramref name="file"/> to its end and returns what it wrote to both of its outputs.</summary>
    public static (int ExitCode, string Output) Run(string file, IEnumerable<string> arguments, string? workingDirectory = null, int timeoutMs = 300_000)
    {
        var info = new ProcessStartInfo(file)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = workingDirectory ?? Environment.CurrentDirectory,
        };
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        using var process = Process.Start(info) ?? throw new InvalidOperationException($"cannot start {file}");
        process.StandardInput.Close(); // the tools read no input; never hand them the test host's
        var cancellation = TestContext.Current.CancellationToken;
        var stdout = process.StandardOutput.ReadToEndAsync(cancellation);
        var stderr = process.StandardError.ReadToEndAsync(cancellation);
        if (!process.WaitForExit(timeoutMs))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"{file} did not finish in {timeoutMs} ms");
        }

        // The output pipes reach end-of-file only when every copy of their write ends is closed. Never wait on that
        // indefinitely once the process itself has exited.
        if (!Task.WaitAll([stdout, stderr], 30_000, cancellation))
        {
            throw new TimeoutException($"{file} exited with {process.ExitCode} but its output pipes stayed open");
        }

        return (process.ExitCode, stdout.Result + stderr.Result);
    }

    /// <summary>A new directory under the test process's own, which is removed when the process ends.</summary>
    public static string TempDirectory(string purpose)
    {
        var path = Path.Combine(IsolatedSettings.Directory, $"cuda-{purpose}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }
}
