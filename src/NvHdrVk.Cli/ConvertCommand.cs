using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using NvHdrVk.Core.Color;
using NvHdrVk.Core.Imaging;
using NvHdrVk.Core.Settings;
using NvHdrVk.Vfx;

namespace NvHdrVk.Cli;

/// <summary>How <c>nvhdr convert</c> writes an HDR picture.</summary>
internal enum HdrFileFormat
{
    /// <summary>A 16-bit RGB PNG that says it is BT.2020 PQ (<c>cICP</c>): one picture, for a viewer.</summary>
    Png,

    /// <summary>The words as TrueHDR writes them and an HDR10 swapchain takes them: FFmpeg's <c>x2bgr10le</c>.</summary>
    R10,

    /// <summary>Three little-endian 16-bit samples a pixel: FFmpeg's <c>rgb48le</c>.</summary>
    Rgb48,
}

/// <summary>
/// <c>nvhdr convert</c>: SDR pictures through TrueHDR with the settings a game would get. One PNG, or a stream of raw
/// RGBA frames (a clip decoded by FFmpeg) from a file or standard input. It reports what each converted picture asks
/// of a display, which is how the effect's behaviour over a clip is looked at without a display.
/// </summary>
internal static class ConvertCommand
{
    private const string StandardStream = "-";

    public static int Run(Arguments args, CliHost host)
    {
        var input = args.Required("what to convert: a PNG file, or with --raw a file of RGBA frames (- is standard input)");
        var output = args.Option("output") ?? throw new UsageException("convert needs --output <file> (- is standard output).");
        var format = FormatOf(args.Option("format"), output);
        var raw = args.Option("raw") is { } size ? SizeOf(size) : ((int Width, int Height)?)null;
        var limit = args.Option("frames") is { } frames ? CountOf(frames, "--frames") : long.MaxValue;
        var statsPath = args.Option("stats");
        var settingsPath = args.Option("settings");
        var game = args.Option("game") is { } name ? SettingsCommand.ProfileName(name) : null;
        args.EnsureAllConsumed();
        if (input.Length == 0)
        {
            throw new UsageException("An empty name is not a file to convert.");
        }

        if (raw is null && input == StandardStream)
        {
            throw new UsageException("Standard input is read as raw frames: say their size with --raw <width>x<height>.");
        }

        if (raw is not null && format == HdrFileFormat.Png)
        {
            throw new UsageException("A PNG holds one picture: with --raw, write r10 or rgb48 (--format, or the output's extension).");
        }

        if (statsPath == StandardStream)
        {
            throw new UsageException("--stats needs a file.");
        }

        // What is written is created while the input is still being read: one file under two of these names would
        // be emptied before it was read, or written twice over.
        var inputFile = input == StandardStream ? host.StandardInputFile() : input;
        if (inputFile is not null && output != StandardStream && SameFile(inputFile, output))
        {
            throw new UsageException("The output is the input: name another file.");
        }

        if (statsPath is not null && inputFile is not null && SameFile(inputFile, statsPath))
        {
            throw new UsageException("--stats names the input: name another file.");
        }

        if (statsPath is not null && output != StandardStream && SameFile(output, statsPath))
        {
            throw new UsageException("--stats names the output: name another file.");
        }

        // Where the summary goes: not into the pictures when those go to standard output.
        var report = output == StandardStream ? host.Error : host.Out;
        var summary = new Summary();
        try
        {
            using var source = Open(input, raw, host, out var width, out var height);
            if (!TrueHdrEffect.TakesSize(width, height))
            {
                host.Error.WriteLine($"nvhdr: TrueHDR does not take a picture of {width}x{height}: none wider than {TrueHdrEffect.MaxWidthPerHeight} times its height or taller than {TrueHdrEffect.MaxHeightPerWidth} times its width.");
                return CommandDispatcher.ExitCheckFailed;
            }

            using var session = TrueHdrSession.Open(host, settingsPath, game);
            if (session is null)
            {
                return CommandDispatcher.ExitCheckFailed;
            }

            using var converter = TrueHdrPictureConverter.Create(session.Context, width, height, session.Settings);
            var sdr = new uint[converter.PixelCount];
            var hdr = new uint[converter.PixelCount];
            var samples = format == HdrFileFormat.R10 ? [] : new ushort[converter.PixelCount * 3];

            // Nothing is created, and nothing that exists is emptied, until there is a first picture to write.
            Stream? destination = null;
            StreamWriter? stats = null;
            try
            {
                while (summary.Frames < limit && source.Read(sdr))
                {
                    converter.Convert(sdr, hdr);
                    if (destination is null)
                    {
                        destination = output == StandardStream ? host.StandardOutput() : Create(output);
                        stats = statsPath is null ? null : new StreamWriter(Create(statsPath));
                        stats?.WriteLine("frame,mean_nits,peak_nits,max_channel_nits,mean_max_channel_nits,gpu_ms");
                    }

                    var levels = Hdr10Picture.Measure(hdr);
                    stats?.WriteLine(string.Create(CultureInfo.InvariantCulture,
                        $"{summary.Frames},{levels.MeanLuminance:F3},{levels.PeakLuminance:F2},{levels.MaxChannel:F2},{levels.MeanMaxChannel:F3},{converter.LastRunNanoseconds / 1e6:F3}"));
                    Write(destination, format, width, height, hdr, samples);
                    summary.Add(levels, converter.LastRunNanoseconds);
                }

                destination?.Flush();
                stats?.Flush();
            }
            finally
            {
                stats?.Dispose();
                destination?.Dispose();
            }

            if (summary.Frames == 0)
            {
                host.Error.WriteLine($"nvhdr: {Describe(input)} holds no whole {width}x{height} frame; nothing was written.");
                return CommandDispatcher.ExitCheckFailed;
            }

            if (source.LeftOver > 0)
            {
                host.Error.WriteLine($"nvhdr: note: {source.LeftOver} bytes after the last whole frame were left out; is --raw {width}x{height} the frames' size?");
            }

            // The settings' own numbers, and the middle grey the picture has: above 1,000 nits the effect is given
            // others, and its picture is multiplied up.
            var p = session.Settings.Clamped(null);
            report.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{summary.Frames} {(summary.Frames == 1 ? "picture" : "pictures")} of {width}x{height} to {Describe(output)} as {NameOf(format)}: peak {p.PeakNits}, middle grey {converter.Scale.MiddleGrey}, contrast {p.Contrast}, saturation {p.Saturation}, debanding {(p.Debanding ? "on" : "off")}"));
            report.WriteLine(summary.Frames == 1
                ? string.Create(CultureInfo.InvariantCulture, $"mean {summary.LastMean:F1} nits, brightest pixel {summary.Peak:F0} nits, brightest channel {summary.MaxChannel:F0} nits; converted in {summary.MeanGpuMilliseconds:F3} ms on the GPU")
                : string.Create(CultureInfo.InvariantCulture, $"mean {summary.MeanOfMeans:F1} nits (from {summary.LowestMean:F1} to {summary.HighestMean:F1}), brightest pixel {summary.Peak:F0} nits, brightest channel {summary.MaxChannel:F0} nits; largest change of the mean between two frames {summary.LargestStep:F1} nits; {summary.MeanGpuMilliseconds:F3} ms a frame on the GPU"));
            return CommandDispatcher.ExitOk;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PngException or VfxException or Cuda.CudaException)
        {
            host.Error.WriteLine($"nvhdr: {e.Message.ReplaceLineEndings(" ").Trim()}");
            if (summary.Frames > 0)
            {
                // A stream of frames is written as it is converted: what got out before the failure is still there.
                host.Error.WriteLine($"nvhdr: stopped after {summary.Frames} {(summary.Frames == 1 ? "picture" : "pictures")}; {Describe(output)} holds those and is incomplete.");
            }

            return CommandDispatcher.ExitCheckFailed;
        }
    }

    /// <summary>
    /// A file to write, made new. Not shared with anything: when the input is this file under another name (a link),
    /// opening it fails here, before it is emptied, because the input is already open.
    /// </summary>
    private static FileStream Create(string path) => new(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);

    /// <summary>Whether two names are one file: the same path once made absolute and followed through symbolic links.</summary>
    private static bool SameFile(string a, string b)
    {
        return string.Equals(Resolve(a), Resolve(b), StringComparison.Ordinal);

        static string Resolve(string path)
        {
            var full = Path.GetFullPath(path);
            try
            {
                return File.ResolveLinkTarget(full, returnFinalTarget: true)?.FullName ?? full;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return full;
            }
        }
    }

    private static string Describe(string path) => path == StandardStream ? "the standard stream" : path;

    private static string NameOf(HdrFileFormat format) => format switch
    {
        HdrFileFormat.Png => "a 16-bit PNG (BT.2020 PQ)",
        HdrFileFormat.R10 => "r10 (A2B10G10R10 words, FFmpeg's x2bgr10le)",
        _ => "rgb48 (FFmpeg's rgb48le)",
    };

    private static HdrFileFormat FormatOf(string? named, string output)
    {
        var name = named ?? Path.GetExtension(output).TrimStart('.');
        return name.ToUpperInvariant() switch
        {
            "PNG" => HdrFileFormat.Png,
            "R10" => HdrFileFormat.R10,
            "RGB48" => HdrFileFormat.Rgb48,
            _ => throw new UsageException(named is not null
                ? $"'{named}' is not a format: expected png, r10 or rgb48."
                : $"The output's format is not clear from '{output}': name the file .png, .r10 or .rgb48, or say --format png, r10 or rgb48."),
        };
    }

    private static (int Width, int Height) SizeOf(string text)
    {
        var x = text.IndexOf('x', StringComparison.OrdinalIgnoreCase);
        if (x > 0
            && int.TryParse(text.AsSpan(0, x), NumberStyles.None, CultureInfo.InvariantCulture, out var width)
            && int.TryParse(text.AsSpan(x + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var height)
            && width is > 0 and <= Png.MaxDimension && height is > 0 and <= Png.MaxDimension)
        {
            return (width, height);
        }

        throw new UsageException($"'{text}' is not a size: expected <width>x<height>, each from 1 to {Png.MaxDimension}.");
    }

    private static long CountOf(string text, string option) =>
        long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var count) && count > 0
            ? count
            : throw new UsageException($"'{text}' is not a value for {option}: expected a whole number above zero.");

    private static FrameSource Open(string input, (int Width, int Height)? raw, CliHost host, out int width, out int height)
    {
        if (raw is { } size)
        {
            (width, height) = size;
            return new FrameSource(input == StandardStream ? host.StandardInput() : new FileStream(input, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20));
        }

        var file = File.ReadAllBytes(input);
        if (!Png.IsPng(file))
        {
            throw new PngException($"{input} is not a PNG file. Other pictures and clips go through as raw frames: see --raw.");
        }

        var picture = Png.Read(file);
        (width, height) = (picture.Width, picture.Height);
        return new FrameSource(picture.ToRgba8());
    }

    private static void Write(Stream destination, HdrFileFormat format, int width, int height, ReadOnlySpan<uint> hdr, ushort[] samples)
    {
        if (format != HdrFileFormat.R10)
        {
            Hdr10Picture.ToRgb48(hdr, samples);
        }

        switch (format)
        {
            case HdrFileFormat.Png:
                Png.WriteRgb16(destination, width, height, samples, PngColour.Bt2020Pq);
                break;
            case HdrFileFormat.R10:
                WriteLittleEndian(destination, MemoryMarshal.AsBytes(hdr), sizeof(uint));
                break;
            default:
                WriteLittleEndian(destination, MemoryMarshal.AsBytes(samples.AsSpan()), sizeof(ushort));
                break;
        }
    }

    /// <summary>Writes words as little-endian bytes: as they are in memory on every machine this runs on.</summary>
    private static void WriteLittleEndian(Stream destination, ReadOnlySpan<byte> words, int wordSize)
    {
        if (BitConverter.IsLittleEndian)
        {
            destination.Write(words);
            return;
        }

        var swapped = words.ToArray();
        for (var i = 0; i < swapped.Length; i += wordSize)
        {
            swapped.AsSpan(i, wordSize).Reverse();
        }

        destination.Write(swapped);
    }

    /// <summary>SDR frames one after another: one decoded picture, or a stream of raw RGBA bytes read a frame at a time.</summary>
    private sealed class FrameSource : IDisposable
    {
        private readonly Stream? _stream;
        private uint[]? _single;

        public FrameSource(Stream stream) => _stream = stream;

        public FrameSource(uint[] picture) => _single = picture;

        /// <summary>Bytes of a last, incomplete frame.</summary>
        public long LeftOver { get; private set; }

        public bool Read(Span<uint> frame)
        {
            if (_stream is null)
            {
                if (_single is null)
                {
                    return false;
                }

                _single.CopyTo(frame);
                _single = null;
                return true;
            }

            var bytes = MemoryMarshal.AsBytes(frame);
            var read = _stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
            if (read < bytes.Length)
            {
                LeftOver = read;
                return false;
            }

            if (!BitConverter.IsLittleEndian)
            {
                BinaryPrimitives.ReverseEndianness(frame, frame);
            }

            return true;
        }

        public void Dispose() => _stream?.Dispose();
    }

    private sealed class Summary
    {
        private double _sumOfMeans;
        private long _gpuNanoseconds;

        public long Frames { get; private set; }

        public double LastMean { get; private set; }

        public double LowestMean { get; private set; } = double.MaxValue;

        public double HighestMean { get; private set; }

        public double Peak { get; private set; }

        public double MaxChannel { get; private set; }

        /// <summary>The largest difference in mean luminance between one frame and the next.</summary>
        public double LargestStep { get; private set; }

        public double MeanOfMeans => Frames == 0 ? 0 : _sumOfMeans / Frames;

        public double MeanGpuMilliseconds => Frames == 0 ? 0 : _gpuNanoseconds / 1e6 / Frames;

        public void Add(in Hdr10PictureLevels levels, long gpuNanoseconds)
        {
            if (Frames > 0)
            {
                LargestStep = Math.Max(LargestStep, Math.Abs(levels.MeanLuminance - LastMean));
            }

            Frames++;
            LastMean = levels.MeanLuminance;
            _sumOfMeans += levels.MeanLuminance;
            LowestMean = Math.Min(LowestMean, levels.MeanLuminance);
            HighestMean = Math.Max(HighestMean, levels.MeanLuminance);
            Peak = Math.Max(Peak, levels.PeakLuminance);
            MaxChannel = Math.Max(MaxChannel, levels.MaxChannel);
            _gpuNanoseconds += gpuNanoseconds;
        }
    }
}
