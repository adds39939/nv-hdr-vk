using System.Runtime.InteropServices;

namespace NvHdrVk.Overlay.Tests;

/// <summary>
/// The menu's SPIR-V as this library embeds it: the checked-in files, SPIR-V 1.0, with the push constants where the
/// struct that fills them has them. (That the checked-in files are what the sources compile to is NvHdrVk.Vulkan's
/// test, of every file in the directory.) None of this needs a GPU.
/// </summary>
public class MenuShaderTests
{
    private static readonly string[] Shaders = ["menu.vert.spv", "menu.frag.spv"];

    [Fact]
    public void Embedded_spirv_is_the_checked_in_spirv()
    {
        string? shaders = null;
        for (var directory = AppContext.BaseDirectory; !string.IsNullOrEmpty(directory); directory = Path.GetDirectoryName(directory))
        {
            if (File.Exists(Path.Combine(directory, "NvHdrVk.slnx")))
            {
                shaders = Path.Combine(directory, "native", "shaders", "spirv");
                break;
            }
        }

        if (shaders is null || !Directory.Exists(shaders))
        {
            Assert.Skip("the source tree is not where these tests were built");
        }

        foreach (var name in Shaders)
        {
            Assert.Equal(File.ReadAllBytes(Path.Combine(shaders, name)), MenuResources.Shader(name));
        }
    }

    [Fact]
    public void The_shaders_are_SPIRV_1_0()
    {
        foreach (var name in Shaders)
        {
            var words = MemoryMarshal.Cast<byte, uint>(MenuResources.Shader(name));
            Assert.Equal(0x07230203u, words[0]);
            Assert.Equal(0x00010000u, words[1]);
        }
    }

    /// <summary>Both stages declare the same block, and its members are where <see cref="MenuConstants"/> has them.</summary>
    [Fact]
    public unsafe void The_push_constants_are_laid_out_as_the_struct_that_fills_them()
    {
        const uint OpMemberDecorate = 72;
        const uint DecorationOffset = 35;
        foreach (var name in Shaders)
        {
            var words = MemoryMarshal.Cast<byte, uint>(MenuResources.Shader(name));
            var offsets = new SortedDictionary<uint, uint>();
            for (var i = 5; i < words.Length;)
            {
                var count = (int)(words[i] >> 16);
                Assert.True(count > 0);
                if ((words[i] & 0xFFFF) == OpMemberDecorate && words[i + 3] == DecorationOffset)
                {
                    // The vertex shader has a second block, gl_PerVertex, whose members have no offsets.
                    offsets[words[i + 2]] = words[i + 4];
                }

                i += count;
            }

            static uint At(string field) => (uint)Marshal.OffsetOf<MenuConstants>(field);
            Assert.Equal([At(nameof(MenuConstants.Scale)), At(nameof(MenuConstants.Translate)), At(nameof(MenuConstants.White)), At(nameof(MenuConstants.Encoding))], offsets.Values);
            Assert.Equal([0u, 8u, 16u, 20u], offsets.Values);
        }

        Assert.Equal(24, sizeof(MenuConstants));
    }

    [Fact]
    public void The_font_is_a_truetype_file_that_is_small()
    {
        var font = MenuResources.Font();
        Assert.Equal([0x00, 0x01, 0x00, 0x00], font[..4]);
        Assert.InRange(font.Length, 10_000, 40_000);
    }
}
