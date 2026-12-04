using System.Diagnostics;
using System.Globalization;
using NvHdrVk.Core.Conversion;
using NvHdrVk.Core.Settings;
using NvHdrVk.Cuda;
using NvHdrVk.Vfx;

namespace NvHdrVk.Cli;

/// <summary>
/// <c>nvhdr bench</c>: what TrueHDR costs on this machine, as a Markdown report. For each size, with debanding on and
/// off: the GPU time of a run from CUDA events, the time a thread that waits for the run spends, the time the call
/// that enqueues it takes, how long the effect takes to load and the GPU memory it holds. Then what the SDK costs
/// the process, and how long the whole conversion takes to tabulate.
/// </summary>
internal static class BenchCommand
{
    private const string DefaultSizes = "1920x1080,2560x1440,3840x2160";
    private const int DefaultRuns = 2000;

    /// <summary>Runs queued at once: under what a stream holds before an enqueue call starts to wait (measured: about 113).</summary>
    private const int Batch = 48;

    public static int Run(Arguments args, CliHost host)
    {
        var sizes = SizesOf(args.Option("sizes") ?? DefaultSizes);
        var runs = args.Option("runs") is { } wanted
            ? (int.TryParse(wanted, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n is >= Batch and <= 1_000_000
                ? n
                : throw new UsageException($"'{wanted}' is not a value for --runs: expected a whole number from {Batch} to 1000000."))
            : DefaultRuns;
        var outputPath = args.Option("output") is { } named && named != "-" ? named : null; // "-" is standard output, as for convert
        var settingsPath = args.Option("settings");
        args.EnsureAllConsumed();

        // Before minutes of measuring, not after: a report that cannot be written where it was asked for.
        if (outputPath is not null && (Directory.Exists(outputPath) || !Directory.Exists(Path.GetDirectoryName(Path.GetFullPath(outputPath)))))
        {
            host.Error.WriteLine($"nvhdr: the report cannot be written to {outputPath}: {(Directory.Exists(outputPath) ? "it is a directory" : "its directory does not exist")}.");
            return CommandDispatcher.ExitCheckFailed;
        }

        var before = ProcessMemory.Read();
        var librariesBefore = ProcessMemory.MappedLibraries();
        var started = Stopwatch.GetTimestamp();
        using var session = TrueHdrSession.Open(host, settingsPath, game: null);
        if (session is null)
        {
            return CommandDispatcher.ExitCheckFailed;
        }

        var openMilliseconds = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        var afterOpen = ProcessMemory.Read();
        try
        {
            var report = new StringWriter(CultureInfo.InvariantCulture);
            var context = session.Context;
            report.WriteLine("# TrueHDR on this machine");
            report.WriteLine();
            report.WriteLine($"Written by `nvhdr bench{(runs == DefaultRuns ? "" : $" --runs {runs}")}` ({CommandDispatcher.Version.Split('+')[0]}) on {DateTime.UtcNow:yyyy-MM-dd}. {runs} runs for each row, after 20 to warm up.");
            report.WriteLine();
            report.WriteLine("| | |");
            report.WriteLine("| --- | --- |");
            report.WriteLine($"| GPU | {context.Device.Name}, {context.Device.TotalMemoryBytes / (1024.0 * 1024 * 1024):F0} GiB |");
            report.WriteLine($"| CUDA driver interface | {CudaDriver.DriverVersion / 1000}.{CudaDriver.DriverVersion % 1000 / 10} |");
            report.WriteLine($"| NVIDIA VFX SDK | {VfxSdk.Version}, found through {NvHdrVk.Core.Sdk.SdkLocator.Describe(session.Sdk.Source)} |");
            report.WriteLine();

            var rows = new List<Row>();
            double? firstLoad = null;
            foreach (var (width, height) in sizes)
            {
                foreach (var debanding in (ReadOnlySpan<bool>)[true, false])
                {
                    host.Error.WriteLine($"nvhdr: {width}x{height}, debanding {(debanding ? "on" : "off")}...");
                    var row = Measure(context, width, height, HdrSettings.Default with { Debanding = debanding }, runs);
                    firstLoad ??= row.LoadMilliseconds;
                    rows.Add(row);
                }
            }

            var afterRuns = ProcessMemory.Read();
            report.WriteLine("## A run");
            report.WriteLine();
            report.WriteLine("GPU time is between two CUDA events on the effect's stream, with the stream kept busy so that no time of the");
            report.WriteLine("calling thread is in it. \"Waited for\" is the wall-clock time of a run whose caller waits for the picture");
            report.WriteLine("(`NvVFX_Run` without its asynchronous flag). \"Enqueue\" is the time the asynchronous call takes to return.");
            report.WriteLine();
            report.WriteLine("| Size | Debanding | GPU p50 | GPU p99 | GPU max | Waited for p50 | Waited for p99 | Enqueue p50 | Enqueue p99 |");
            report.WriteLine("| --- | --- | --- | --- | --- | --- | --- | --- | --- |");
            foreach (var row in rows)
            {
                report.WriteLine($"| {row.Width}x{row.Height} | {(row.Debanding ? "on" : "off")} | {row.Gpu.P50:F3} ms | {row.Gpu.P99:F3} ms | {row.Gpu.Max:F3} ms | {row.Waited.P50:F3} ms | {row.Waited.P99:F3} ms | {row.Enqueue.P50 * 1000:F1} µs | {row.Enqueue.P99 * 1000:F1} µs |");
            }

            report.WriteLine();
            report.WriteLine("## Loading, and memory on the GPU");
            report.WriteLine();
            report.WriteLine("\"Load\" is creating the effect, binding its images, setting its values and `NvVFX_Load`. The first row's is the");
            report.WriteLine("first load in the process. \"Second instance\" is the same again while the first is alive. GPU memory is the fall");
            report.WriteLine("in the device's free memory, so anything else using the GPU at that moment is in it too.");
            report.WriteLine();
            report.WriteLine("| Size | Debanding | Load | Second instance | Destroy | GPU memory: loaded and run | Still held after destroy |");
            report.WriteLine("| --- | --- | --- | --- | --- | --- | --- |");
            foreach (var row in rows)
            {
                report.WriteLine($"| {row.Width}x{row.Height} | {(row.Debanding ? "on" : "off")} | {row.LoadMilliseconds:F1} ms | {row.SecondLoadMilliseconds:F1} ms | {row.DestroyMilliseconds:F1} ms | {Mebibytes(row.GpuBytesLoaded)} | {Mebibytes(row.GpuBytesAfterDestroy)} |");
            }

            report.WriteLine();
            report.WriteLine("## The whole conversion as a table");
            report.WriteLine();
            var table = new uint[TrueHdrTable.Entries];
            var builds = new double[3];
            for (var i = 0; i < builds.Length; i++)
            {
                var start = Stopwatch.GetTimestamp();
                TrueHdrTable.Build(context, HdrSettings.Default with { PeakNits = 1000 - (i * 100) }, table);
                builds[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            }

            report.WriteLine($"`TrueHdrTable.Build` (every one of the 16,777,216 colours through the effect in one 4096x4096 run, 64 MiB back):");
            report.WriteLine($"{builds[0]:F0}, {builds[1]:F0} and {builds[2]:F0} ms for three builds with different settings.");
            report.WriteLine();
            report.WriteLine("## What the SDK costs the process");
            report.WriteLine();
            var libraries = ProcessMemory.MappedLibraries();
            var added = libraries.Where(l => !librariesBefore.ContainsKey(l.Key)).OrderByDescending(l => l.Value).ToList();
            report.WriteLine("| | |");
            report.WriteLine("| --- | --- |");
            report.WriteLine($"| CUDA started and the SDK's libraries loaded | {openMilliseconds:F0} ms |");
            report.WriteLine($"| Resident memory | {before.ResidentKb / 1024.0:F0} MiB before, {afterOpen.ResidentKb / 1024.0:F0} MiB with the SDK loaded, {afterRuns.ResidentKb / 1024.0:F0} MiB after the runs above |");
            report.WriteLine($"| Address space | {before.VirtualKb / 1048576.0:F1} GiB before, {afterRuns.VirtualKb / 1048576.0:F1} GiB after |");
            report.WriteLine($"| Threads | {before.Threads} before, {afterRuns.Threads} after |");
            report.WriteLine($"| Libraries mapped | {librariesBefore.Count} before, {libraries.Count} after: {added.Count} more, {added.Sum(l => l.Value) / (1024.0 * 1024):F0} MiB of files |");
            report.WriteLine();
            report.WriteLine("The libraries the SDK brought in, largest first:");
            report.WriteLine();
            foreach (var (path, bytes) in added)
            {
                report.WriteLine($"- `{Path.GetFileName(path)}` ({bytes / (1024.0 * 1024):F1} MiB){(path.StartsWith(session.Sdk.CoreDirectory, StringComparison.Ordinal) || path.Contains("nvvfx", StringComparison.OrdinalIgnoreCase) ? "" : ", from the system")}");
            }

            var text = report.ToString();
            if (outputPath is null)
            {
                host.Out.Write(text);
            }
            else
            {
                File.WriteAllText(outputPath, text);
                host.Out.WriteLine($"Wrote {outputPath}");
            }

            return CommandDispatcher.ExitOk;
        }
        catch (Exception e) when (e is VfxException or CudaException or IOException or UnauthorizedAccessException)
        {
            host.Error.WriteLine($"nvhdr: {e.Message.ReplaceLineEndings(" ").Trim()}");
            return CommandDispatcher.ExitCheckFailed;
        }
    }

    private static string Mebibytes(long bytes) => string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024):F0} MiB");

    private static List<(int Width, int Height)> SizesOf(string text)
    {
        var sizes = new List<(int, int)>();
        foreach (var part in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var x = part.IndexOf('x', StringComparison.OrdinalIgnoreCase);
            if (x > 0
                && int.TryParse(part.AsSpan(0, x), NumberStyles.None, CultureInfo.InvariantCulture, out var width)
                && int.TryParse(part.AsSpan(x + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var height)
                && width is >= 16 and <= 16384 && height is >= 16 and <= 16384)
            {
                sizes.Add((width, height));
                continue;
            }

            throw new UsageException($"'{part}' is not a size: expected <width>x<height>, each from 16 to 16384, with commas between sizes.");
        }

        return sizes.Count > 0 ? sizes : throw new UsageException("--sizes needs at least one size.");
    }

    /// <summary>One row of the report: an effect of one size loaded, run <paramref name="runs"/> times each way, and destroyed.</summary>
    internal static Row Measure(CudaContext context, int width, int height, in HdrSettings settings, int runs)
    {
        context.Synchronize();
        var freeBefore = context.MemoryInfo.FreeBytes;
        using var stream = CudaStream.Create(context);
        using var input = CudaDeviceBuffer.AllocateImage(context, width, height, PixelFormat.Rgba8Unorm);
        using var output = CudaDeviceBuffer.AllocateImage(context, width, height, PixelFormat.A2B10G10R10Unorm);
        var imageBytes = input.SizeBytes + output.SizeBytes;

        // A picture with something in it: a ramp in each channel. What is in it does not change the time (measured).
        var picture = new uint[width * height];
        for (var i = 0; i < picture.Length; i++)
        {
            var (x, y) = (i % width, i / width);
            picture[i] = (uint)(x * 255 / (width - 1)) | ((uint)(y * 255 / (height - 1)) << 8) | ((uint)((x + y) & 0xFF) << 16) | 0xFF00_0000u;
        }

        stream.CopyImageFromHost(picture, input.AsImage());
        stream.Synchronize();

        var start = Stopwatch.GetTimestamp();
        var effect = TrueHdrEffect.Load(stream, input.AsImage(), output.AsImage(), settings);
        var load = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        var timers = new CudaSpanTimer[Batch];
        try
        {
            for (var i = 0; i < timers.Length; i++)
            {
                timers[i] = CudaSpanTimer.Create(context);
            }

            for (var i = 0; i < 20; i++)
            {
                effect.Convert(input.AsImage(), output.AsImage());
            }

            var waited = new double[runs];
            for (var i = 0; i < runs; i++)
            {
                start = Stopwatch.GetTimestamp();
                effect.Convert(input.AsImage(), output.AsImage());
                waited[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            }

            // Batches queued back to back: every span but a batch's first begins behind the run before it, so it
            // holds GPU time only. A batch's first span also holds the time to enqueue it and is left out.
            var gpu = new List<double>(runs);
            var enqueue = new List<double>(runs);
            while (gpu.Count < runs)
            {
                for (var i = 0; i < Batch; i++)
                {
                    timers[i].Begin(stream);
                    start = Stopwatch.GetTimestamp();
                    effect.Enqueue(input.AsImage(), output.AsImage());
                    var call = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    timers[i].End(stream);
                    enqueue.Add(call);
                }

                stream.Synchronize();
                for (var i = 1; i < Batch; i++)
                {
                    gpu.Add(timers[i].WaitElapsedNanoseconds() / 1e6);
                }
            }

            context.Synchronize();
            var freeLoaded = context.MemoryInfo.FreeBytes;

            start = Stopwatch.GetTimestamp();
            var second = TrueHdrEffect.Load(stream, input.AsImage(), output.AsImage(), settings);
            var secondLoad = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            second.Dispose();

            start = Stopwatch.GetTimestamp();
            effect.Dispose();
            var destroy = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            context.Synchronize();
            var freeDestroyed = context.MemoryInfo.FreeBytes;
            return new Row(width, height, settings.Debanding, Spread.Of(gpu), Spread.Of(waited), Spread.Of(enqueue), load, secondLoad, destroy,
                freeBefore - freeLoaded - imageBytes, freeBefore - freeDestroyed - imageBytes);
        }
        finally
        {
            effect.Dispose();
            foreach (var timer in timers)
            {
                timer?.Dispose();
            }
        }
    }

    /// <summary>Milliseconds: the median, the 99th percentile and the largest.</summary>
    internal readonly record struct Spread(double P50, double P99, double Max)
    {
        public static Spread Of(IEnumerable<double> values)
        {
            var sorted = values.ToArray();
            Array.Sort(sorted);
            return sorted.Length == 0
                ? default
                : new Spread(sorted[(sorted.Length - 1) / 2], sorted[(int)Math.Ceiling(sorted.Length * 0.99) - 1], sorted[^1]);
        }
    }

    internal sealed record Row(
        int Width, int Height, bool Debanding, Spread Gpu, Spread Waited, Spread Enqueue,
        double LoadMilliseconds, double SecondLoadMilliseconds, double DestroyMilliseconds, long GpuBytesLoaded, long GpuBytesAfterDestroy);
}

/// <summary>What this process holds, read from <c>/proc</c>; zeros where there is no <c>/proc</c>.</summary>
internal readonly record struct ProcessMemory(long ResidentKb, long VirtualKb, int Threads)
{
    public static ProcessMemory Read()
    {
        long resident = 0, size = 0;
        var threads = 0;
        try
        {
            foreach (var line in File.ReadLines("/proc/self/status"))
            {
                if (line.StartsWith("VmRSS:", StringComparison.Ordinal))
                {
                    resident = Number(line);
                }
                else if (line.StartsWith("VmSize:", StringComparison.Ordinal))
                {
                    size = Number(line);
                }
                else if (line.StartsWith("Threads:", StringComparison.Ordinal))
                {
                    threads = (int)Number(line);
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }

        return new ProcessMemory(resident, size, threads);
    }

    /// <summary>The shared libraries mapped into this process, each with its file's size.</summary>
    public static Dictionary<string, long> MappedLibraries()
    {
        var libraries = new Dictionary<string, long>(StringComparer.Ordinal);
        try
        {
            foreach (var line in File.ReadLines("/proc/self/maps"))
            {
                var slash = line.IndexOf('/', StringComparison.Ordinal);
                if (slash < 0)
                {
                    continue;
                }

                var path = line[slash..];
                if (path.Contains(".so", StringComparison.Ordinal) && !libraries.ContainsKey(path))
                {
                    libraries[path] = File.Exists(path) ? new FileInfo(path).Length : 0;
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }

        return libraries;
    }

    private static long Number(string line)
    {
        var digits = line.AsSpan(line.IndexOf(':', StringComparison.Ordinal) + 1).Trim();
        var end = digits.IndexOf(' ');
        return long.TryParse(end < 0 ? digits : digits[..end], NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : 0;
    }
}
