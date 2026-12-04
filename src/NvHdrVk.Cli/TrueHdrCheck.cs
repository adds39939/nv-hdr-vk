using System.Globalization;
using NvHdrVk.Core.Color;
using NvHdrVk.Core.Sdk;
using NvHdrVk.Core.Settings;
using NvHdrVk.Cuda;
using NvHdrVk.Vfx;

namespace NvHdrVk.Cli;

/// <summary>Whether TrueHDR really ran on this machine, and what was seen.</summary>
/// <param name="Works">A picture was converted and came out as expected.</param>
/// <param name="Detail">One line: what ran, or why it did not.</param>
internal readonly record struct TrueHdrCheck(bool Works, string Detail)
{
    /// <summary>The command <c>nvhdr doctor</c> runs in a process of its own; not in the usage text.</summary>
    public const string CommandName = "truehdr-check";

    private const string OkPrefix = "ok ";
    private const string FailedPrefix = "failed ";

    /// <summary>
    /// <c>nvhdr truehdr-check --core &lt;dir&gt; --feature &lt;dir&gt;</c>: loads the SDK there, converts one small
    /// picture and prints one line, "ok ..." or "failed ...". Doctor runs it as a child, so that a library that
    /// crashes or hangs while loading takes the child with it and not the report.
    /// </summary>
    public static int Run(Arguments args, CliHost host)
    {
        var core = args.Option("core") ?? throw new UsageException("truehdr-check needs --core <directory>.");
        var feature = args.Option("feature") ?? throw new UsageException("truehdr-check needs --feature <directory>.");
        args.EnsureAllConsumed();
        TrueHdrCheck check;
        try
        {
            check = Check(new SdkLocation(Path.GetFullPath(core), Path.GetFullPath(feature), SdkSource.Environment));
        }
        catch (Exception e)
        {
            // Whatever it was, the parent is told in the one line it reads, not left with an exit code.
            check = new TrueHdrCheck(false, $"{e.GetType().Name}: {e.Message.ReplaceLineEndings(" ").Trim()}");
        }

        host.Out.WriteLine((check.Works ? OkPrefix : FailedPrefix) + check.Detail);
        return check.Works ? CommandDispatcher.ExitOk : CommandDispatcher.ExitCheckFailed;
    }

    /// <summary>What the child printed, read back by the parent.</summary>
    public static TrueHdrCheck Parse(ProcessResult? result)
    {
        if (result is not { } ran)
        {
            return new TrueHdrCheck(false, "the check did not start, or did not finish in time");
        }

        // The last line that is a result: a library may print on its way in or out, before or after it.
        var line = ran.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .LastOrDefault(l => l.StartsWith(OkPrefix, StringComparison.Ordinal) || l.StartsWith(FailedPrefix, StringComparison.Ordinal)) ?? "";
        if (ran.ExitCode == 0 && line.StartsWith(OkPrefix, StringComparison.Ordinal))
        {
            return new TrueHdrCheck(true, line[OkPrefix.Length..]);
        }

        return line.StartsWith(FailedPrefix, StringComparison.Ordinal)
            ? new TrueHdrCheck(false, line[FailedPrefix.Length..])
            : new TrueHdrCheck(false, ran.ExitCode > 128
                ? $"the process loading the SDK was killed by signal {ran.ExitCode - 128}"
                : $"the process loading the SDK exited {ran.ExitCode} without a result");
    }

    /// <summary>Loads the SDK at <paramref name="sdk"/> in this process and converts a 256x256 grey picture.</summary>
    public static TrueHdrCheck Check(SdkLocation sdk)
    {
        const int Side = 256;
        try
        {
            using var session = TrueHdrSession.TryOpen(sdk, HdrSettings.Default, out var reason);
            if (session is null)
            {
                return new TrueHdrCheck(false, reason ?? "TrueHDR cannot be used");
            }

            using var converter = TrueHdrPictureConverter.Create(session.Context, Side, Side, session.Settings);
            var grey = new uint[converter.PixelCount];
            grey.AsSpan().Fill(0xFF80_8080u);
            var hdr = new uint[converter.PixelCount];

            // Twice: the first run after loading takes several times longer than the ones that follow.
            converter.Convert(grey, hdr);
            converter.Convert(grey, hdr);
            var nits = Hdr10Picture.LuminanceOf(hdr[(Side / 2 * Side) + (Side / 2)]);

            // Middle grey at the default setting comes out near 50 nits (measured: 51.3). Black, or something far
            // off, is an SDK that loaded but does not work.
            return nits is > 25 and < 100
                ? new TrueHdrCheck(true, string.Create(CultureInfo.InvariantCulture, $"SDK {VfxSdk.Version} on {session.Context.Device.Name}: mid grey converted to {nits:F0} nits in {converter.LastRunNanoseconds / 1e6:F2} ms"))
                : new TrueHdrCheck(false, string.Create(CultureInfo.InvariantCulture, $"the SDK loaded and ran, but mid grey came out at {nits:F1} nits where about 50 is expected"));
        }
        catch (Exception e) when (e is VfxException or CudaException or DllNotFoundException or EntryPointNotFoundException)
        {
            return new TrueHdrCheck(false, e.Message.ReplaceLineEndings(" ").Trim());
        }
    }
}
