using System.Diagnostics;
using System.Runtime.InteropServices;
using NvHdrVk.Core.Settings;
using NvHdrVk.Tests.Shared;
using NvHdrVk.Vfx.Tests.Support;

namespace NvHdrVk.Vfx.Tests;

/// <summary>
/// The C# bindings against a plain C program on the same SDK (tools/sdk-probe): the picture
/// <see cref="TrueHdrEffect"/> writes is the one the C program writes, bit for bit. What differs between the two is
/// everything this project wrote: how the libraries are loaded, the image descriptors around caller memory, the
/// stream, the upload and the read-back.
/// </summary>
[Trait("Category", "Gpu")]
[Trait("Category", "Vfx")]
[Collection(GpuSerialDefinition.Name)]
public class ProbeComparisonTests
{
    [Theory]
    [InlineData(1920, 1080, true)]
    [InlineData(1920, 1080, false)]
    [InlineData(1366, 768, true)] // a width whose rows the SDK pads when it allocates; ours are not padded
    public void The_bindings_write_what_the_c_probe_writes_bit_for_bit(int width, int height, bool debanding)
    {
        Hardware.Need();
        var expected = ProbeDump(width, height, debanding);

        using var rig = new Rig(width, height);
        rig.Stream.CopyImageFromHost(ProbeFrame.Rgba(width, height), rig.Input.AsImage());
        using var effect = TrueHdrEffect.Load(rig.Stream, rig.Input.AsImage(), rig.Output.AsImage(), HdrSettings.Default with { Debanding = debanding });
        effect.Enqueue(rig.Input.AsImage(), rig.Output.AsImage());
        var first = rig.ReadOutput();
        effect.Convert(rig.Input.AsImage(), rig.Output.AsImage());
        var second = rig.ReadOutput();

        AssertSame(expected, first, width, "the first run, enqueued");
        AssertSame(expected, second, width, "the second run, synchronous");
    }

    private static void AssertSame(uint[] expected, uint[] actual, int width, string what)
    {
        Assert.Equal(expected.Length, actual.Length);
        var differing = 0;
        var firstAt = -1;
        for (var i = 0; i < expected.Length; i++)
        {
            if (expected[i] != actual[i])
            {
                differing++;
                firstAt = firstAt < 0 ? i : firstAt;
            }
        }

        Assert.True(
            differing == 0,
            differing == 0 ? "" : $"{what}: {differing} of {expected.Length} pixels differ from the C probe's; the first at ({firstAt % width}, {firstAt / width}): {actual[firstAt]:x8}, the probe has {expected[firstAt]:x8}");
    }

    /// <summary>Builds and runs the C probe in its dump mode and returns the picture it wrote.</summary>
    private static uint[] ProbeDump(int width, int height, bool debanding)
    {
        var sdk = Hardware.Sdk!;
        var root = Path.GetDirectoryName(sdk.CoreDirectory.TrimEnd(Path.DirectorySeparatorChar));
        Assert.SkipUnless(
            root is not null && root == Path.GetDirectoryName(sdk.FeatureDirectory.TrimEnd(Path.DirectorySeparatorChar)),
            "the C probe needs the SDK and the feature under one directory, as scripts/fetch-sdk.sh leaves them");
        Assert.SkipUnless(OnPath("gcc") && OnPath("bash"), "the C probe needs gcc and bash");

        var directory = Path.Combine(IsolatedSettings.Directory, "probe");
        Directory.CreateDirectory(directory);
        var file = Path.Combine(directory, $"{width}x{height}-{(debanding ? "deband" : "plain")}.r10");
        var start = new ProcessStartInfo("bash")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = directory,
        };
        start.ArgumentList.Add(Path.Combine(Hardware.RepositoryRoot, "tools", "sdk-probe", "run.sh"));
        foreach (var argument in new[] { "--dump", $"{width}", $"{height}", debanding ? "0" : "1", file })
        {
            start.ArgumentList.Add(argument);
        }

        start.Environment["NV_HDR_VK_SDK"] = root;
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        var output = process.StandardOutput.ReadToEnd();
        if (!process.WaitForExit(TimeSpan.FromMinutes(2)))
        {
            process.Kill(entireProcessTree: true);
            Assert.Fail("the C probe did not finish in two minutes");
        }

        Assert.True(process.ExitCode == 0 && File.Exists(file), $"the C probe failed (exit {process.ExitCode}): {output} {error.Result}");
        var bytes = File.ReadAllBytes(file);
        Assert.Equal(width * height * 4, bytes.Length);
        return MemoryMarshal.Cast<byte, uint>(bytes).ToArray();
    }

    private static bool OnPath(string program) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Any(directory => File.Exists(Path.Combine(directory, program)));
}
