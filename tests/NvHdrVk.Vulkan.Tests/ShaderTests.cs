using System.Diagnostics;
using System.Runtime.InteropServices;

namespace NvHdrVk.Vulkan.Tests;

/// <summary>
/// The SPIR-V a build embeds: it is the checked-in one, the checked-in one is what the sources compile to, it is
/// SPIR-V 1.0 (a Vulkan 1.0 device takes nothing newer), and its uniform block is laid out as the C# that fills it.
/// None of this needs a GPU.
/// </summary>
public class ShaderTests
{
    private static readonly string[] Shaders = ["hdr.vert.spv", "hdr.frag.spv"];

    /// <summary><c>native/shaders</c> of the checkout these tests were built from, or null when they run from somewhere else.</summary>
    private static string? ShaderDirectory()
    {
        for (var directory = AppContext.BaseDirectory; !string.IsNullOrEmpty(directory); directory = Path.GetDirectoryName(directory))
        {
            if (File.Exists(Path.Combine(directory, "NvHdrVk.slnx")))
            {
                var shaders = Path.Combine(directory, "native", "shaders");
                return Directory.Exists(shaders) ? shaders : null;
            }
        }

        return null;
    }

    [Fact]
    public void Embedded_spirv_is_the_checked_in_spirv()
    {
        var directory = ShaderDirectory();
        if (directory is null)
        {
            Assert.Skip("the source tree is not where these tests were built");
        }

        foreach (var name in Shaders)
        {
            Assert.Equal(File.ReadAllBytes(Path.Combine(directory, "spirv", name)), NvHdrVk.Vulkan.Shaders.Load(name));
        }
    }

    /// <summary>
    /// Compiles the sources again and compares bytes, but only with the compiler that made the checked-in files: another
    /// version may well emit different, equally good SPIR-V, and that is not staleness.
    /// </summary>
    [Fact]
    public void Checked_in_spirv_is_up_to_date_with_the_sources()
    {
        var directory = ShaderDirectory();
        if (directory is null || OperatingSystem.IsWindows())
        {
            Assert.Skip("needs the source tree and bash");
        }

        var version = Run("glslangValidator", "--version");
        if (version is null)
        {
            Assert.Skip("glslangValidator is not installed");
        }

        var recorded = File.ReadAllText(Path.Combine(directory, "spirv", "COMPILER")).Trim();
        var installed = version.Split('\n')[0].Trim();
        if (recorded != installed)
        {
            Assert.Skip($"installed compiler '{installed}' differs from the one that generated the SPIR-V ('{recorded}')");
        }

        var output = Path.Combine(NvHdrVk.Tests.Shared.IsolatedSettings.Directory, $"spirv-{Guid.NewGuid():N}");
        Directory.CreateDirectory(output);
        try
        {
            Assert.NotNull(Run("bash", Path.Combine(directory, "build.sh"), output));
            // Every file there is, the menu's (which NvHdrVk.Overlay embeds) with the converter's.
            var checkedIn = Directory.GetFiles(Path.Combine(directory, "spirv"), "*.spv").Select(Path.GetFileName).Order().ToArray();
            Assert.Equal(checkedIn, Directory.GetFiles(output, "*.spv").Select(Path.GetFileName).Order());
            foreach (var name in checkedIn)
            {
                Assert.True(
                    File.ReadAllBytes(Path.Combine(directory, "spirv", name!)).AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(output, name!))),
                    $"native/shaders/spirv/{name} is stale: run native/shaders/build.sh");
            }
        }
        finally
        {
            Directory.Delete(output, recursive: true);
        }
    }

    [Fact]
    public void The_shaders_are_SPIRV_1_0()
    {
        foreach (var name in Shaders)
        {
            var words = MemoryMarshal.Cast<byte, uint>(NvHdrVk.Vulkan.Shaders.Load(name));
            Assert.Equal(0x07230203u, words[0]);
            Assert.Equal(0x00010000u, words[1]);
        }
    }

    /// <summary>
    /// The member offsets the fragment shader's uniform block was compiled with (its <c>OpMemberDecorate ... Offset</c>
    /// instructions, in member order) are those of <see cref="ShaderUniforms"/>.
    /// </summary>
    [Fact]
    public unsafe void The_uniform_block_is_laid_out_as_the_struct_that_fills_it()
    {
        const uint OpMemberDecorate = 72;
        const uint DecorationOffset = 35;
        var words = MemoryMarshal.Cast<byte, uint>(NvHdrVk.Vulkan.Shaders.Load("hdr.frag.spv"));
        var offsets = new SortedDictionary<uint, uint>();
        for (var i = 5; i < words.Length;)
        {
            var count = (int)(words[i] >> 16);
            Assert.True(count > 0);
            if ((words[i] & 0xFFFF) == OpMemberDecorate && words[i + 3] == DecorationOffset)
            {
                offsets.Add(words[i + 2], words[i + 4]);
            }

            i += count;
        }

        static uint At<T>(string field) => (uint)Marshal.OffsetOf<T>(field);
        Assert.Equal(
            [
                At<ShaderUniforms>(nameof(ShaderUniforms.ToBt2020)),
                At<ShaderUniforms>(nameof(ShaderUniforms.Squeeze)),
                At<ShaderUniforms>(nameof(ShaderUniforms.PaperWhite)),
                At<ShaderUniforms>(nameof(ShaderUniforms.Transfer)),
                At<ShaderUniforms>(nameof(ShaderUniforms.SplitColumn)),
                At<ShaderUniforms>(nameof(ShaderUniforms.LineColumn)),
                At<ShaderUniforms>(nameof(ShaderUniforms.SideBySide)),
            ],
            offsets.Values);
        Assert.Equal([0u, 48u, 64u, 68u, 72u, 76u, 80u], offsets.Values);

        // std140 rounds the block up to a multiple of its largest alignment, 16: the buffer is at least that long.
        Assert.Equal(96, sizeof(ShaderUniforms));
    }

    private static string? Run(string file, params string[] arguments)
    {
        try
        {
            var info = new ProcessStartInfo(file) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var argument in arguments)
            {
                info.ArgumentList.Add(argument);
            }

            using var process = Process.Start(info)!;
            process.StandardInput.Close(); // the tools read no input; never hand them the test host's
            var stderr = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
            var stdout = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            Assert.True(process.ExitCode == 0, $"{file} failed: {stdout}{stderr.Result}");
            return stdout;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }
}
