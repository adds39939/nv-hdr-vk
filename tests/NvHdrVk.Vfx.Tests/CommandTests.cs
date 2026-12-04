using System.Globalization;
using System.Runtime.InteropServices;
using NvHdrVk.Cli;
using NvHdrVk.Core.Color;
using NvHdrVk.Core.Imaging;
using NvHdrVk.Core.Sdk;
using NvHdrVk.Core.Settings;
using NvHdrVk.Cuda;
using NvHdrVk.Tests.Shared;
using NvHdrVk.Vfx.Tests.Support;

namespace NvHdrVk.Vfx.Tests;

/// <summary>
/// <c>nvhdr convert</c>, <c>nvhdr bench</c> and doctor's check run in this process on the GPU, with settings, state and
/// output files in a temporary directory. What the commands refuse before a GPU is needed is tested in
/// NvHdrVk.Core.Tests.
/// </summary>
[Trait("Category", "Gpu")]
[Trait("Category", "Vfx")]
[Collection(GpuSerialDefinition.Name)]
public class CommandTests
{
    private const int Width = 96;
    private const int Height = 54;

    private sealed class Command
    {
        private readonly Dictionary<string, string?> _environment = [];

        public Command()
        {
            Directory = Path.Combine(IsolatedSettings.Directory, "commands", Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(Directory);
        }

        public string Directory { get; }

        public MemoryStream StandardOutput { get; } = new();

        public byte[] StandardInput { get; set; } = [];

        /// <summary>The most bytes one read of standard input gives, as a pipe gives fewer than were asked for.</summary>
        public int StandardInputChunk { get; set; } = int.MaxValue;

        /// <summary>The file standard input is said to be redirected from.</summary>
        public string? StandardInputFile { get; set; }

        /// <summary>Bytes standard output takes before its reader is gone.</summary>
        public long StandardOutputRoom { get; set; } = long.MaxValue;

        public string File(string name) => Path.Combine(Directory, name);

        public void Set(string variable, string? value) => _environment[variable] = value;

        public (int Exit, string Out, string Error) Run(params string[] args)
        {
            using var output = new StringWriter();
            using var error = new StringWriter();
            var host = new CliHost
            {
                Out = output,
                Error = error,

                // The test process's own environment (whose XDG directories are temporary ones), with this run's on top.
                Environment = name => _environment.TryGetValue(name, out var value) ? value : Environment.GetEnvironmentVariable(name),
                System = new RealSystemProbe(),
                BaseDirectory = AppContext.BaseDirectory,
                StandardInput = () => new Trickle(StandardInput, StandardInputChunk),
                StandardOutput = () => new KeepOpen(StandardOutput, StandardOutputRoom),
                StandardInputFile = () => StandardInputFile,
            };
            var exit = CommandDispatcher.Run(args, host);
            return (exit, output.ToString(), error.ToString());
        }

        private sealed class Trickle(byte[] data, int chunk) : MemoryStream(data)
        {
            public override int Read(Span<byte> buffer) => base.Read(buffer[..Math.Min(buffer.Length, chunk)]);

            public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(count, chunk));
        }

        /// <summary>The command disposes the stream it writes to; the test reads it afterwards.</summary>
        private sealed class KeepOpen(MemoryStream inner, long room) : Stream
        {
            public override bool CanRead => false;

            public override bool CanSeek => false;

            public override bool CanWrite => true;

            public override long Length => inner.Length;

            public override long Position { get => inner.Position; set => throw new NotSupportedException(); }

            public override void Flush()
            {
            }

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();

            public override void Write(byte[] buffer, int offset, int count)
            {
                if (inner.Length + count > room)
                {
                    throw new IOException("Broken pipe");
                }

                inner.Write(buffer, offset, count);
            }
        }
    }

    /// <summary>Frame <paramref name="index"/> of a made-up clip: the probe's picture, darker with each frame.</summary>
    private static uint[] Frame(int index)
    {
        var pixels = ProbeFrame.Rgba(Width, Height);
        for (var i = 0; i < pixels.Length; i++)
        {
            var p = pixels[i];
            pixels[i] = ((p & 0xFF) >> index) | ((((p >> 8) & 0xFF) >> index) << 8) | ((((p >> 16) & 0xFF) >> index) << 16) | 0xFF00_0000u;
        }

        return pixels;
    }

    /// <summary>What TrueHDR itself gives for a picture under <paramref name="settings"/>, through the library.</summary>
    private static uint[] Expected(uint[] rgba, in HdrSettings settings)
    {
        using var context = CudaContext.RetainPrimary();
        using var converter = TrueHdrPictureConverter.Create(context, Width, Height, settings);
        var hdr = new uint[rgba.Length];
        converter.Convert(rgba, hdr);
        return hdr;
    }

    private static byte[] Bytes(params uint[][] frames) => [.. frames.SelectMany(f => MemoryMarshal.AsBytes(f.AsSpan()).ToArray())];

    [Fact]
    public void A_png_becomes_a_sixteen_bit_png_marked_as_hdr10_holding_what_truehdr_wrote()
    {
        Hardware.Need();
        var command = new Command();
        using (var file = File.Create(command.File("in.png")))
        {
            Png.WriteRgb8(file, Width, Height, Frame(0));
        }

        var (exit, output, error) = command.Run("convert", command.File("in.png"), "--output", command.File("out.png"));
        Assert.True(exit == 0, error);
        Assert.Equal("", error);
        Assert.StartsWith($"1 picture of {Width}x{Height} to {command.File("out.png")} as a 16-bit PNG (BT.2020 PQ): peak 1000, middle grey 50, contrast 0, saturation 0, debanding off\n", output.ReplaceLineEndings("\n"), StringComparison.Ordinal);
        Assert.Matches(@"\nmean \d+\.\d nits, brightest pixel \d+ nits, brightest channel \d+ nits; converted in \d+\.\d{3} ms on the GPU\n$", output.ReplaceLineEndings("\n"));

        var picture = Png.Read(File.ReadAllBytes(command.File("out.png")));
        Assert.Equal((Width, Height, 16), (picture.Width, picture.Height, picture.BitDepth));
        Assert.Equal(PngColour.Bt2020Pq, picture.Colour);
        var expected = Expected(Frame(0), HdrSettings.Default);
        for (var i = 0; i < expected.Length; i++)
        {
            Rgb10A2.Unpack(expected[i], out var r, out var g, out var b, out _);
            Assert.Equal((r, g, b), (Hdr10Picture.Narrow(picture.Samples[i * 4]), Hdr10Picture.Narrow(picture.Samples[(i * 4) + 1]), Hdr10Picture.Narrow(picture.Samples[(i * 4) + 2])));
        }

        // The white patch of the probe's picture is there, at the peak.
        Assert.InRange(Hdr10Picture.Measure(expected).PeakLuminance, 900, 1010);
    }

    [Fact]
    public void Raw_frames_piped_in_come_out_as_the_words_truehdr_wrote_with_a_line_of_levels_for_each()
    {
        Hardware.Need();
        var command = new Command { StandardInput = Bytes(Frame(0), Frame(1), Frame(3)) };
        var (exit, output, error) = command.Run("convert", "-", "--raw", $"{Width}x{Height}", "--format", "r10", "--output", "-", "--stats", command.File("levels.csv"));
        Assert.True(exit == 0, error);

        // Nothing but pictures on standard output: the summary goes to the error stream.
        Assert.Equal("", output);
        Assert.StartsWith($"3 pictures of {Width}x{Height} to the standard stream as r10 (A2B10G10R10 words, FFmpeg's x2bgr10le): ", error, StringComparison.Ordinal);
        Assert.Contains("largest change of the mean between two frames", error, StringComparison.Ordinal);
        Assert.Equal(Bytes(Expected(Frame(0), HdrSettings.Default), Expected(Frame(1), HdrSettings.Default), Expected(Frame(3), HdrSettings.Default)), command.StandardOutput.ToArray());

        var lines = File.ReadAllLines(command.File("levels.csv"));
        Assert.Equal("frame,mean_nits,peak_nits,max_channel_nits,mean_max_channel_nits,gpu_ms", lines[0]);
        Assert.Equal(4, lines.Length);
        var means = new List<double>();
        for (var frame = 0; frame < 3; frame++)
        {
            var fields = lines[frame + 1].Split(',');
            Assert.Equal(6, fields.Length);
            Assert.Equal(frame.ToString(CultureInfo.InvariantCulture), fields[0]);
            var levels = Hdr10Picture.Measure(Expected(Frame(frame == 2 ? 3 : frame), HdrSettings.Default));
            Assert.Equal(levels.MeanLuminance, double.Parse(fields[1], CultureInfo.InvariantCulture), 3);
            Assert.Equal(levels.PeakLuminance, double.Parse(fields[2], CultureInfo.InvariantCulture), 2);
            Assert.Equal(levels.MaxChannel, double.Parse(fields[3], CultureInfo.InvariantCulture), 2);
            Assert.InRange(double.Parse(fields[5], CultureInfo.InvariantCulture), 0.001, 50);
            means.Add(levels.MeanLuminance);
        }

        // Darker frames in, darker frames out.
        Assert.True(means[0] > means[1] && means[1] > means[2], string.Join(", ", means));
    }

    [Fact]
    public void A_file_of_frames_is_converted_to_sixteen_bit_samples_up_to_the_number_asked_for()
    {
        Hardware.Need();
        var command = new Command();
        File.WriteAllBytes(command.File("clip.rgba"), [.. Bytes(Frame(0), Frame(2), Frame(1)), 1, 2, 3]);

        var (exit, output, error) = command.Run("convert", command.File("clip.rgba"), "--raw", $"{Width}x{Height}", "--output", command.File("clip.rgb48"), "--frames", "2");
        Assert.True(exit == 0, error);
        Assert.Equal("", error);
        Assert.StartsWith($"2 pictures of {Width}x{Height} to {command.File("clip.rgb48")} as rgb48 (FFmpeg's rgb48le): ", output, StringComparison.Ordinal);
        var written = MemoryMarshal.Cast<byte, ushort>(File.ReadAllBytes(command.File("clip.rgb48"))).ToArray();
        var expected = new ushort[Width * Height * 6];
        Hdr10Picture.ToRgb48(Expected(Frame(0), HdrSettings.Default), expected);
        Hdr10Picture.ToRgb48(Expected(Frame(2), HdrSettings.Default), expected.AsSpan(Width * Height * 3));
        Assert.Equal(expected, written);

        // All of it: three frames, and a word about the three bytes that are not a frame.
        (exit, output, error) = command.Run("convert", command.File("clip.rgba"), "--raw", $"{Width}x{Height}", "--output", command.File("clip.r10"));
        Assert.True(exit == 0, error);
        Assert.StartsWith("3 pictures of ", output, StringComparison.Ordinal);
        Assert.Equal($"nvhdr: note: 3 bytes after the last whole frame were left out; is --raw {Width}x{Height} the frames' size?\n", error.ReplaceLineEndings("\n"));
        Assert.Equal((long)Width * Height * 4 * 3, new FileInfo(command.File("clip.r10")).Length);
    }

    [Fact]
    public void A_file_shorter_than_one_frame_is_an_error_not_an_empty_clip()
    {
        Hardware.Need();
        var command = new Command();
        File.WriteAllBytes(command.File("short.rgba"), new byte[100]);
        var (exit, output, error) = command.Run("convert", command.File("short.rgba"), "--raw", $"{Width}x{Height}", "--output", command.File("out.r10"));
        Assert.Equal(CommandDispatcher.ExitCheckFailed, exit);
        Assert.Equal("", output);
        Assert.Equal($"nvhdr: {command.File("short.rgba")} holds no whole {Width}x{Height} frame; nothing was written.\n", error.ReplaceLineEndings("\n"));
        Assert.False(File.Exists(command.File("out.r10")), "an empty output file was left behind");

        // What was there from an earlier run is neither emptied nor removed, and no statistics file appears.
        File.WriteAllBytes(command.File("kept.r10"), [1, 2, 3]);
        (exit, _, _) = command.Run("convert", command.File("short.rgba"), "--raw", $"{Width}x{Height}", "--output", command.File("kept.r10"), "--stats", command.File("levels.csv"));
        Assert.Equal(CommandDispatcher.ExitCheckFailed, exit);
        Assert.Equal([1, 2, 3], File.ReadAllBytes(command.File("kept.r10")));
        Assert.False(File.Exists(command.File("levels.csv")));
    }

    /// <summary>
    /// The output and the statistics are created while the input is still being read, so one file under two of those
    /// names would be emptied before it was read. Refused whatever the names look like, with the input untouched.
    /// </summary>
    [Fact]
    public void An_output_or_statistics_file_that_is_the_input_under_another_name_is_refused_and_the_input_is_kept()
    {
        Hardware.Need();
        if (!OperatingSystem.IsLinux())
        {
            Assert.Skip("Links are made the Linux way here.");
        }

        var command = new Command();
        var clip = Bytes(Frame(0), Frame(1));
        File.WriteAllBytes(command.File("clip.rgba"), clip);
        var size = $"{Width}x{Height}";

        File.CreateSymbolicLink(command.File("link.r10"), command.File("clip.rgba"));
        var (exit, _, error) = command.Run("convert", command.File("clip.rgba"), "--raw", size, "--output", command.File("link.r10"));
        Assert.Equal(CommandDispatcher.ExitUsage, exit);
        Assert.Contains("The output is the input: name another file.", error, StringComparison.Ordinal);

        (exit, _, error) = command.Run("convert", command.File("clip.rgba"), "--raw", size, "--output", command.File("out.r10"), "--stats", command.File("link.r10"));
        Assert.Equal(CommandDispatcher.ExitUsage, exit);
        Assert.Contains("--stats names the input: name another file.", error, StringComparison.Ordinal);

        (exit, _, error) = command.Run("convert", command.File("clip.rgba"), "--raw", size, "--output", command.File("out.r10"), "--stats", command.File("out.r10"));
        Assert.Equal(CommandDispatcher.ExitUsage, exit);
        Assert.Contains("--stats names the output: name another file.", error, StringComparison.Ordinal);

        // Standard input redirected from the file that is to be written.
        command.StandardInput = clip;
        command.StandardInputFile = command.File("clip.rgba");
        (exit, _, error) = command.Run("convert", "-", "--raw", size, "--format", "r10", "--output", command.File("clip.rgba"));
        Assert.Equal(CommandDispatcher.ExitUsage, exit);
        Assert.Contains("The output is the input: name another file.", error, StringComparison.Ordinal);

        // A hard link is the same file with nothing in its name to show it: the open itself refuses, before emptying it.
        using (var ln = System.Diagnostics.Process.Start("ln", [command.File("clip.rgba"), command.File("hard.r10")]))
        {
            ln.WaitForExit();
            Assert.Equal(0, ln.ExitCode);
        }

        (exit, _, error) = command.Run("convert", command.File("clip.rgba"), "--raw", size, "--output", command.File("hard.r10"));
        Assert.Equal(CommandDispatcher.ExitCheckFailed, exit);
        Assert.StartsWith("nvhdr: ", error, StringComparison.Ordinal);

        Assert.Equal(clip, File.ReadAllBytes(command.File("clip.rgba")));
        Assert.False(File.Exists(command.File("out.r10")));
    }

    /// <summary>A pipe hands over fewer bytes than were asked for; frames are still whole frames.</summary>
    [Fact]
    public void Frames_that_arrive_a_few_bytes_at_a_time_are_the_same_frames()
    {
        Hardware.Need();
        var command = new Command { StandardInput = Bytes(Frame(0), Frame(2)), StandardInputChunk = 1000 };
        var (exit, _, error) = command.Run("convert", "-", "--raw", $"{Width}x{Height}", "--format", "r10", "--output", "-");
        Assert.True(exit == 0, error);
        Assert.Equal(Bytes(Expected(Frame(0), HdrSettings.Default), Expected(Frame(2), HdrSettings.Default)), command.StandardOutput.ToArray());
    }

    /// <summary>An encoder that died is not written to until the clip ends and then reported as a success.</summary>
    [Fact]
    public void A_reader_that_goes_away_stops_the_conversion_with_an_error()
    {
        Hardware.Need();
        var frameBytes = (long)Width * Height * 4;
        var command = new Command { StandardInput = Bytes(Frame(0), Frame(1), Frame(2), Frame(3)), StandardOutputRoom = (frameBytes * 2) + 100 };
        var (exit, output, error) = command.Run("convert", "-", "--raw", $"{Width}x{Height}", "--format", "r10", "--output", "-");
        Assert.Equal(CommandDispatcher.ExitCheckFailed, exit);
        Assert.Equal("", output);
        Assert.Equal("nvhdr: Broken pipe\nnvhdr: stopped after 2 pictures; the standard stream holds those and is incomplete.\n", error.ReplaceLineEndings("\n"));
        Assert.Equal(frameBytes * 2, command.StandardOutput.Length);
    }

    [Fact]
    public void A_png_can_go_to_standard_output()
    {
        Hardware.Need();
        var command = new Command();
        using (var file = File.Create(command.File("in.png")))
        {
            Png.WriteRgb8(file, Width, Height, Frame(0));
        }

        var (exit, output, error) = command.Run("convert", command.File("in.png"), "--format", "png", "--output", "-");
        Assert.True(exit == 0, error);
        Assert.Equal("", output);
        Assert.StartsWith($"1 picture of {Width}x{Height} to the standard stream as a 16-bit PNG (BT.2020 PQ): ", error, StringComparison.Ordinal);
        var picture = Png.Read(command.StandardOutput.ToArray());
        Assert.Equal((Width, Height, 16), (picture.Width, picture.Height, picture.BitDepth));
        Assert.Equal(PngColour.Bt2020Pq, picture.Colour);
    }

    /// <summary>A place the user named that is not what ends up being used is said, not passed over in silence.</summary>
    [Fact]
    public void A_named_sdk_or_settings_file_that_is_not_there_is_mentioned()
    {
        Hardware.Need();
        var command = new Command();
        File.WriteAllBytes(command.File("clip.rgba"), Bytes(Frame(0)));
        command.Set("NV_HDR_VK_SDK", command.File("no-sdk-here"));
        var (exit, _, error) = command.Run("convert", command.File("clip.rgba"), "--raw", $"{Width}x{Height}", "--output", command.File("out.r10"), "--settings", command.File("none.json"));
        Assert.True(exit == 0, error);
        var notes = error.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, notes.Length);
        Assert.Equal($"nvhdr: note: {command.File("none.json")} does not exist, so the defaults apply", notes[0]);
        Assert.StartsWith($"nvhdr: note: the NVIDIA VFX SDK is not usable at {command.File("no-sdk-here")} (", notes[1], StringComparison.Ordinal);
        Assert.Contains("; using the one found through ", notes[1], StringComparison.Ordinal);
    }

    /// <summary>The settings a game would get: the saved file, a game's profile over it, a variable over both.</summary>
    [Fact]
    public void The_conversion_uses_the_settings_in_force()
    {
        Hardware.Need();
        var command = new Command();
        File.WriteAllBytes(command.File("in.rgba"), Bytes(Frame(0)));
        File.WriteAllText(command.File("settings.json"),
            """{ "hdr": { "peakNits": 600, "debanding": true }, "games": { "dark.exe": { "middleGrey": 20 } } }""");
        string[] convert = ["convert", command.File("in.rgba"), "--raw", $"{Width}x{Height}", "--output", command.File("out.r10"), "--settings", command.File("settings.json")];

        var (exit, output, error) = command.Run(convert);
        Assert.True(exit == 0, error);
        Assert.Contains(": peak 600, middle grey 50, contrast 0, saturation 0, debanding on\n", output.ReplaceLineEndings("\n"), StringComparison.Ordinal);
        var saved = HdrSettings.Default with { PeakNits = 600, Debanding = true };
        Assert.Equal(Bytes(Expected(Frame(0), saved)), File.ReadAllBytes(command.File("out.r10")));
        Assert.InRange(Hdr10Picture.Measure(Expected(Frame(0), saved)).PeakLuminance, 540, 610);

        (exit, output, error) = command.Run([.. convert, "--game", "dark.exe"]);
        Assert.True(exit == 0, error);
        Assert.Contains(": peak 600, middle grey 20, ", output, StringComparison.Ordinal);
        Assert.Equal(Bytes(Expected(Frame(0), saved with { MiddleGrey = 20 })), File.ReadAllBytes(command.File("out.r10")));

        command.Set("NV_HDR_VK_CONTRAST", "50");
        (exit, output, error) = command.Run([.. convert, "--game", "dark.exe"]);
        Assert.True(exit == 0, error);
        Assert.Contains(": peak 600, middle grey 20, contrast 50, ", output, StringComparison.Ordinal);
        Assert.Equal(Bytes(Expected(Frame(0), saved with { MiddleGrey = 20, Contrast = 50 })), File.ReadAllBytes(command.File("out.r10")));
    }

    [Fact]
    public void Bench_writes_a_report_with_a_row_for_each_size_and_debanding_setting()
    {
        Hardware.Need();
        var command = new Command();
        var (exit, output, error) = command.Run("bench", "--sizes", "320x240,640x360", "--runs", "96", "--output", command.File("bench.md"));
        Assert.True(exit == 0, error);
        Assert.Equal($"Wrote {command.File("bench.md")}\n", output.ReplaceLineEndings("\n"));
        var report = File.ReadAllText(command.File("bench.md"));
        Assert.StartsWith("# TrueHDR on this machine\n", report, StringComparison.Ordinal);
        Assert.Contains($"| NVIDIA VFX SDK | {VfxSdk.Version}, found through ", report, StringComparison.Ordinal);
        foreach (var row in (string[])["| 320x240 | on |", "| 320x240 | off |", "| 640x360 | on |", "| 640x360 | off |"])
        {
            // Once in the table of runs and once in the table of loading and memory.
            Assert.Equal(2, report.Split('\n').Count(l => l.StartsWith(row, StringComparison.Ordinal)));
        }

        Assert.Matches(@"\| 640x360 \| on \| 0\.\d{3} ms \| \d+\.\d{3} ms \| \d+\.\d{3} ms \| 0\.\d{3} ms \| \d+\.\d{3} ms \| \d+\.\d µs \| \d+\.\d µs \|", report);
        Assert.Contains("## The whole conversion as a table", report, StringComparison.Ordinal);

        // The libraries the SDK brings are listed by a run of the program itself; this process had them already.
        Assert.Contains("## What the SDK costs the process", report, StringComparison.Ordinal);
        Assert.Matches(@"\| Libraries mapped \| \d+ before, \d+ after: \d+ more, \d+ MiB of files \|", report);
        Assert.DoesNotContain("NaN", report, StringComparison.Ordinal);
        Assert.Contains("Written by `nvhdr bench --runs 96` (", report, StringComparison.Ordinal);

        // "-" is standard output, as for convert: no file of that name.
        (exit, output, error) = command.Run("bench", "--sizes", "320x240", "--runs", "48", "--output", "-");
        Assert.True(exit == 0, error);
        Assert.StartsWith("# TrueHDR on this machine\n", output.ReplaceLineEndings("\n"), StringComparison.Ordinal);
        Assert.False(File.Exists("-"));
    }

    /// <summary>
    /// The effect's budget: a 4K picture in under 1.5 ms at the 99th percentile. With debanding on, which
    /// is the dearer of the two; the default is off.
    /// </summary>
    [Fact]
    public void A_4k_run_takes_under_a_millisecond_and_a_half_at_the_99th_percentile()
    {
        Hardware.Need();
        using var context = CudaContext.RetainPrimary();
        var row = BenchCommand.Measure(context, 3840, 2160, HdrSettings.Default with { Debanding = true }, runs: 2000);
        Assert.True(row.Gpu.P99 < 1.5, $"GPU time p50 {row.Gpu.P50:F3} ms, p99 {row.Gpu.P99:F3} ms, max {row.Gpu.Max:F3} ms");
        Assert.True(row.Waited.P99 < 1.5, $"waited-for p50 {row.Waited.P50:F3} ms, p99 {row.Waited.P99:F3} ms, max {row.Waited.Max:F3} ms");
        Assert.InRange(row.Gpu.P50, 0.05, 1.5);

        // The call that enqueues a run does not wait for it.
        Assert.True(row.Enqueue.P50 < row.Gpu.P50 / 4, $"enqueue p50 {row.Enqueue.P50 * 1000:F1} µs against a run of {row.Gpu.P50:F3} ms");
    }

    [Fact]
    public void The_check_doctor_runs_converts_a_picture_here()
    {
        Hardware.Need();
        var check = TrueHdrCheck.Check(Hardware.Sdk!);
        Assert.True(check.Works, check.Detail);
        Assert.Matches(@"^SDK \d+\.\d+\.\d+ on .+: mid grey converted to 5\d nits in \d+\.\d\d ms$", check.Detail);

        // The same through the command, as doctor's child process runs it.
        var command = new Command();
        var (exit, output, error) = command.Run(TrueHdrCheck.CommandName, "--core", Hardware.Sdk!.CoreDirectory, "--feature", Hardware.Sdk.FeatureDirectory);
        Assert.True(exit == 0, error);
        Assert.True(TrueHdrCheck.Parse(new ProcessResult(exit, output)).Works);
    }

    [Fact]
    public void The_check_says_why_when_the_sdk_is_not_where_it_was_said_to_be()
    {
        Hardware.Need();
        var nowhere = Path.Combine(IsolatedSettings.Directory, "no-sdk");
        var check = TrueHdrCheck.Check(new SdkLocation(Path.Combine(nowhere, "VideoFX"), Path.Combine(nowhere, "nvvfxtruehdr"), SdkSource.Environment));
        Assert.False(check.Works);
        Assert.StartsWith($"the NVIDIA VFX SDK at {Path.Combine(nowhere, "VideoFX")} is incomplete: ", check.Detail, StringComparison.Ordinal);
    }
}
