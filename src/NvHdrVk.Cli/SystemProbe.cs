using System.Diagnostics;
using System.Runtime.InteropServices;

namespace NvHdrVk.Cli;

/// <summary>What a program printed and how it ended.</summary>
internal readonly record struct ProcessResult(int ExitCode, string Output);

/// <summary>The questions <c>nvhdr doctor</c> asks the machine, behind an interface so tests can answer them.</summary>
internal interface ISystemProbe
{
    bool FileExists(string path);

    /// <summary>A text file's contents, or null when it is not there or cannot be read.</summary>
    string? ReadText(string path);

    /// <summary>The full paths of a directory's subdirectories; empty when the directory is not there.</summary>
    IReadOnlyList<string> ListDirectories(string path);

    /// <summary>The full paths of a directory's files, sorted; empty when the directory is not there.</summary>
    IReadOnlyList<string> ListFiles(string path);

    /// <summary>Whether the dynamic loader can open a library by this name. The library is closed again.</summary>
    bool CanLoadLibrary(string name);

    /// <summary>Runs a program and collects its standard output. Null when it cannot be started or does not finish in time.</summary>
    ProcessResult? Run(string fileName, params string[] arguments);

    /// <summary>
    /// Loads the SDK at <paramref name="sdk"/> and converts a picture with TrueHDR, in a process of its own. Null
    /// when that cannot be tried here (not Linux, or this program's own file is not known).
    /// </summary>
    TrueHdrCheck? CheckTrueHdr(NvHdrVk.Core.Sdk.SdkLocation sdk);
}

/// <param name="runTimeout">How long a program run by <see cref="Run"/> may take, output included. Five seconds when not given.</param>
internal sealed class RealSystemProbe(TimeSpan? runTimeout = null) : ISystemProbe
{
    private readonly TimeSpan _runTimeout = runTimeout ?? TimeSpan.FromSeconds(5);

    public bool FileExists(string path) => File.Exists(path);

    public string? ReadText(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public IReadOnlyList<string> ListDirectories(string path)
    {
        try
        {
            if (!Directory.Exists(path))
            {
                return [];
            }

            var directories = Directory.GetDirectories(path);
            Array.Sort(directories, StringComparer.Ordinal);
            return directories;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    public IReadOnlyList<string> ListFiles(string path)
    {
        try
        {
            if (!Directory.Exists(path))
            {
                return [];
            }

            var files = Directory.GetFiles(path);
            Array.Sort(files, StringComparer.Ordinal);
            return files;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    public bool CanLoadLibrary(string name)
    {
        if (!NativeLibrary.TryLoad(name, out var handle))
        {
            return false;
        }

        NativeLibrary.Free(handle);
        return true;
    }

    public TrueHdrCheck? CheckTrueHdr(NvHdrVk.Core.Sdk.SdkLocation sdk)
    {
        // The check is this program run again: only when this process is the program, not a host running it.
        if (!OperatingSystem.IsLinux() || CliHost.RunningProgram() is not { } self)
        {
            return null;
        }

        // Loading the SDK reads some 200 MB of libraries: seconds from a cold disk.
        var child = new RealSystemProbe(TimeSpan.FromSeconds(60));
        return TrueHdrCheck.Parse(child.Run(self, TrueHdrCheck.CommandName, "--core", sdk.CoreDirectory, "--feature", sdk.FeatureDirectory));
    }

    private TimeSpan Remaining(long started)
    {
        var left = _runTimeout - Stopwatch.GetElapsedTime(started);
        return left > TimeSpan.Zero ? left : TimeSpan.Zero;
    }

    public ProcessResult? Run(string fileName, params string[] arguments)
    {
        try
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

            using var process = Process.Start(start);
            if (process is null)
            {
                return null;
            }

            // Read both pipes while waiting: a program that fills one would otherwise never exit. The pipes, not only
            // the process, are waited for within the time allowed: something the program started may have inherited
            // them and keep them open long after the program itself has gone.
            var started = Stopwatch.GetTimestamp();
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(_runTimeout)
                || !Task.WaitAll([output, error], Remaining(started)))
            {
                process.Kill(entireProcessTree: true);
                return null;
            }

            return new ProcessResult(process.ExitCode, output.Result);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException or AggregateException)
        {
            return null;
        }
    }
}
