using NvHdrVk.Cli;
using NvHdrVk.Core.Imaging;

namespace NvHdrVk.Core.Tests.Cli;

/// <summary>
/// <c>nvhdr convert</c> and <c>nvhdr bench</c> up to the point where a GPU is needed: what they refuse, and what they
/// say on a machine without TrueHDR. The conversions themselves are tested in NvHdrVk.Vfx.Tests.
/// </summary>
public class ConvertCommandTests
{
    private static string Picture(FakeMachine machine)
    {
        Directory.CreateDirectory(machine.Scratch);
        var path = Path.Combine(machine.Scratch, "picture.png");
        using var file = File.Create(path);
        Png.WriteRgb8(file, 4, 4, new uint[16]);
        return path;
    }

    [Theory]
    [InlineData("Missing what to convert", "convert")]
    [InlineData("convert needs --output <file> (- is standard output).", "convert", "a.png")]
    [InlineData("The output's format is not clear from 'out.jpg': name the file .png, .r10 or .rgb48, or say --format png, r10 or rgb48.", "convert", "a.png", "--output", "out.jpg")]
    [InlineData("The output's format is not clear from '-'", "convert", "a.png", "--output", "-")]
    [InlineData("'avif' is not a format: expected png, r10 or rgb48.", "convert", "a.png", "--output", "out.png", "--format", "avif")]
    [InlineData("Standard input is read as raw frames: say their size with --raw <width>x<height>.", "convert", "-", "--output", "out.png")]
    [InlineData("A PNG holds one picture: with --raw, write r10 or rgb48 (--format, or the output's extension).", "convert", "a.rgba", "--raw", "4x4", "--output", "out.png")]
    [InlineData("'4by4' is not a size: expected <width>x<height>, each from 1 to 16384.", "convert", "a.rgba", "--raw", "4by4", "--output", "out.r10")]
    [InlineData("'0x4' is not a size", "convert", "a.rgba", "--raw", "0x4", "--output", "out.r10")]
    [InlineData("'16385x4' is not a size", "convert", "a.rgba", "--raw", "16385x4", "--output", "out.r10")]
    [InlineData("'-3' is not a value for --frames: expected a whole number above zero.", "convert", "a.rgba", "--raw", "4x4", "--output", "out.r10", "--frames=-3")]
    [InlineData("'0' is not a value for --frames", "convert", "a.rgba", "--raw", "4x4", "--output", "out.r10", "--frames", "0")]
    [InlineData("--stats needs a file.", "convert", "a.rgba", "--raw", "4x4", "--output", "out.r10", "--stats", "-")]
    [InlineData("The output is the input: name another file.", "convert", "a.r10", "--raw", "4x4", "--output", "./a.r10")]
    [InlineData("--stats names the input: name another file.", "convert", "a.rgba", "--raw", "4x4", "--output", "a.r10", "--stats", "a.rgba")]
    [InlineData("--stats names the output: name another file.", "convert", "a.rgba", "--raw", "4x4", "--output", "a.r10", "--stats", "./a.r10")]
    [InlineData("An empty name is not a file to convert.", "convert", "", "--output", "out.png")]
    [InlineData("Unknown option '--colour'.", "convert", "a.png", "--output", "out.png", "--colour", "x")]
    [InlineData("Unexpected argument 'b.png'.", "convert", "a.png", "b.png", "--output", "out.png")]
    [InlineData("is not a profile name", "convert", "a.png", "--output", "out.png", "--game", "dir/game")]
    [InlineData("'4k' is not a size: expected <width>x<height>, each from 16 to 16384, with commas between sizes.", "bench", "--sizes", "1920x1080,4k")]
    [InlineData("'8x8' is not a size", "bench", "--sizes", "8x8")]
    [InlineData("--sizes needs at least one size.", "bench", "--sizes", ",")]
    [InlineData("'12' is not a value for --runs: expected a whole number from 48 to 1000000.", "bench", "--runs", "12")]
    [InlineData("Unknown option '--frames'.", "bench", "--frames", "3")]
    public void What_cannot_be_meant_is_a_usage_error_before_anything_is_opened(string message, params string[] args)
    {
        var machine = FakeMachine.Healthy();
        var (exit, output, error) = machine.Invoke(args);
        Assert.Equal(CommandDispatcher.ExitUsage, exit);
        Assert.Equal("", output);
        Assert.Contains(message, error, StringComparison.Ordinal);
        Assert.EndsWith("Run 'nvhdr --help' for usage.\n", error, StringComparison.Ordinal);
    }

    [Fact]
    public void The_format_comes_from_the_outputs_extension_whatever_its_case_unless_it_is_named()
    {
        // Each gets as far as looking for the picture, which is not there: the format was understood.
        var machine = FakeMachine.Healthy();
        var missing = Path.Combine(machine.Scratch, "nothing.png");
        foreach (var arguments in (string[][])[["--output", "a.PNG"], ["--output", "a.r10"], ["--output", "a.Rgb48"], ["--output", "a.bin", "--format", "R10"], ["--output", "-", "--format", "rgb48"]])
        {
            var (exit, _, error) = machine.Invoke(["convert", missing, .. arguments]);
            Assert.Equal(CommandDispatcher.ExitCheckFailed, exit);
            Assert.Contains("nothing.png", error, StringComparison.Ordinal);
            Assert.DoesNotContain("usage", error, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void A_file_that_is_not_a_picture_is_refused_and_nothing_is_written()
    {
        var machine = FakeMachine.Healthy();
        Directory.CreateDirectory(machine.Scratch);
        var input = Path.Combine(machine.Scratch, "notes.png");
        File.WriteAllText(input, "not a picture");
        var output = Path.Combine(machine.Scratch, "out.png");
        var (exit, _, error) = machine.Invoke("convert", input, "--output", output);
        Assert.Equal(CommandDispatcher.ExitCheckFailed, exit);
        Assert.Equal($"nvhdr: {input} is not a PNG file. Other pictures and clips go through as raw frames: see --raw.\n", error);
        Assert.False(File.Exists(output));

        File.WriteAllBytes(input, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0]);
        (exit, _, error) = machine.Invoke("convert", input, "--output", output);
        Assert.Equal(CommandDispatcher.ExitCheckFailed, exit);
        Assert.Equal("nvhdr: the file ends in the middle of a chunk\n", error);
        Assert.False(File.Exists(output));
    }

    /// <summary>A machine with no SDK: one sentence saying so, exit 1, no output file, nothing thrown.</summary>
    [Fact]
    public void Without_the_sdk_convert_and_bench_say_that_truehdr_cannot_be_used()
    {
        var machine = new FakeMachine();
        var output = Path.Combine(machine.Scratch, "out.png");
        var (exit, text, error) = machine.Invoke("convert", Picture(machine), "--output", output);
        Assert.Equal(CommandDispatcher.ExitCheckFailed, exit);
        Assert.Equal("", text);
        Assert.StartsWith("nvhdr: TrueHDR cannot be used here: the NVIDIA VFX SDK with the TrueHDR feature was not found", error, StringComparison.Ordinal);
        Assert.False(File.Exists(output));

        (exit, text, error) = machine.Invoke("bench", "--output", output);
        Assert.Equal(CommandDispatcher.ExitCheckFailed, exit);
        Assert.Equal("", text);
        Assert.StartsWith("nvhdr: TrueHDR cannot be used here: the NVIDIA VFX SDK with the TrueHDR feature was not found", error, StringComparison.Ordinal);
        Assert.False(File.Exists(output));
    }

    /// <summary>A directory that the search takes for an SDK but whose files are not there to load.</summary>
    [Fact]
    public void An_sdk_that_is_named_but_not_really_there_is_reported_as_incomplete()
    {
        var machine = FakeMachine.Healthy();
        var (exit, _, error) = machine.Invoke("convert", Picture(machine), "--output", Path.Combine(machine.Scratch, "out.r10"));
        Assert.Equal(CommandDispatcher.ExitCheckFailed, exit);
        Assert.StartsWith(
            OperatingSystem.IsLinux()
                ? "nvhdr: TrueHDR cannot be used here: the NVIDIA VFX SDK at "
                : "nvhdr: TrueHDR cannot be used here: TrueHDR is used on Linux only",
            error, StringComparison.Ordinal);
        if (OperatingSystem.IsLinux())
        {
            Assert.Contains(" is incomplete: ", error, StringComparison.Ordinal);
        }

        Assert.False(File.Exists(Path.Combine(machine.Scratch, "out.r10")));
    }

    /// <summary>TrueHDR fails on a picture that is nearly a line, so one is refused by name before the SDK is asked.</summary>
    [Theory]
    [InlineData("2000x3")]
    [InlineData("4x1000")]
    public void A_picture_too_thin_for_truehdr_is_refused_with_the_reason(string size)
    {
        var machine = FakeMachine.Healthy();
        Directory.CreateDirectory(machine.Scratch);
        var frames = Path.Combine(machine.Scratch, "thin.rgba");
        File.WriteAllBytes(frames, new byte[2000 * 3 * 4]);
        var (exit, output, error) = machine.Invoke("convert", frames, "--raw", size, "--output", Path.Combine(machine.Scratch, "thin.r10"));
        Assert.Equal(CommandDispatcher.ExitCheckFailed, exit);
        Assert.Equal("", output);
        Assert.Equal($"nvhdr: TrueHDR does not take a picture of {size}: none wider than 242 times its height or taller than 121 times its width.\n", error.ReplaceLineEndings("\n"));
        Assert.False(File.Exists(Path.Combine(machine.Scratch, "thin.r10")));
    }

    /// <summary>Found out before the measuring, which takes minutes, not after it.</summary>
    [Fact]
    public void Bench_refuses_a_report_it_could_not_write_before_measuring_anything()
    {
        var machine = FakeMachine.Healthy();
        Directory.CreateDirectory(machine.Scratch);
        var (exit, _, error) = machine.Invoke("bench", "--output", Path.Combine(machine.Scratch, "no-such-directory", "bench.md"));
        Assert.Equal(CommandDispatcher.ExitCheckFailed, exit);
        Assert.Equal($"nvhdr: the report cannot be written to {Path.Combine(machine.Scratch, "no-such-directory", "bench.md")}: its directory does not exist.\n", error.ReplaceLineEndings("\n"));

        (exit, _, error) = machine.Invoke("bench", "--output", machine.Scratch);
        Assert.Equal(CommandDispatcher.ExitCheckFailed, exit);
        Assert.Equal($"nvhdr: the report cannot be written to {machine.Scratch}: it is a directory.\n", error.ReplaceLineEndings("\n"));
    }

    [Fact]
    public void The_help_names_both_commands()
    {
        var (exit, output, _) = new FakeMachine().Invoke("--help");
        Assert.Equal(0, exit);
        Assert.Contains("nvhdr convert <picture.png> --output <file>", output, StringComparison.Ordinal);
        Assert.Contains("nvhdr convert <frames> --raw <w>x<h> --output <file>", output, StringComparison.Ordinal);
        Assert.Contains("nvhdr bench [--sizes <w>x<h>,...] [--runs <n>] [--output <file>]", output, StringComparison.Ordinal);
        Assert.DoesNotContain(TrueHdrCheck.CommandName, output, StringComparison.Ordinal);
    }
}

public class TrueHdrCheckTests
{
    [Fact]
    public void The_childs_line_is_read_back()
    {
        Assert.Equal(new TrueHdrCheck(true, "SDK 1.3.0 on a GPU: mid grey converted to 51 nits in 0.05 ms"),
            TrueHdrCheck.Parse(new ProcessResult(0, "ok SDK 1.3.0 on a GPU: mid grey converted to 51 nits in 0.05 ms\n")));
        Assert.Equal(new TrueHdrCheck(false, "there is no CUDA device: TrueHDR needs an NVIDIA RTX GPU"),
            TrueHdrCheck.Parse(new ProcessResult(1, "failed there is no CUDA device: TrueHDR needs an NVIDIA RTX GPU\n")));

        // Whatever a library printed before the result or after it (on its way out), the result is the line that is one.
        Assert.Equal(new TrueHdrCheck(true, "fine"), TrueHdrCheck.Parse(new ProcessResult(0, "some library's chatter\r\nok fine\r\n")));
        Assert.Equal(new TrueHdrCheck(true, "fine"), TrueHdrCheck.Parse(new ProcessResult(0, "ok fine\nbye from a library's destructor\n")));
        Assert.Equal(new TrueHdrCheck(false, "no"), TrueHdrCheck.Parse(new ProcessResult(1, "failed no\nbye\n")));
    }

    [Fact]
    public void A_child_that_died_or_never_answered_is_a_failure_with_what_is_known()
    {
        Assert.Equal(new TrueHdrCheck(false, "the check did not start, or did not finish in time"), TrueHdrCheck.Parse(null));
        Assert.Equal(new TrueHdrCheck(false, "the process loading the SDK was killed by signal 11"), TrueHdrCheck.Parse(new ProcessResult(139, "")));
        Assert.Equal(new TrueHdrCheck(false, "the process loading the SDK exited 70 without a result"), TrueHdrCheck.Parse(new ProcessResult(70, "")));

        // "ok" from a process that did not exit 0 is not believed.
        Assert.False(TrueHdrCheck.Parse(new ProcessResult(134, "ok fine\n")).Works);
    }

    [Fact]
    public void The_check_needs_both_directories()
    {
        var machine = new FakeMachine();
        Assert.Equal(CommandDispatcher.ExitUsage, machine.Invoke(TrueHdrCheck.CommandName).Exit);
        Assert.Equal(CommandDispatcher.ExitUsage, machine.Invoke(TrueHdrCheck.CommandName, "--core", "/x").Exit);
    }
}
