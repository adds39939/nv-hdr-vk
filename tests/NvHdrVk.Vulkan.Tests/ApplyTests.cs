using NvHdrVk.Core.Color;
using NvHdrVk.Core.Settings;
using NvHdrVk.Vulkan.Tests.Support;
using Vortice.Vulkan;

namespace NvHdrVk.Vulkan.Tests;

/// <summary>Settings reach a command buffer that was recorded before they changed.</summary>
[Collection(GpuSerialDefinition.Name)]
[Trait("Category", "Gpu")]
public class ApplyTests(GpuFixture fixture) : GpuTest(fixture)
{
    /// <summary>
    /// One command buffer, recorded once and submitted three times with <c>Apply</c> in between: each submission gives
    /// the picture of the settings applied last, which is what lets the layer record once for each swapchain image.
    /// </summary>
    [Fact]
    public void Apply_between_two_submissions_of_one_recorded_buffer_changes_the_second()
    {
        var rig = Rig;
        var picture = Patterns.Random(320, 180, 3);
        var first = Targets.Shader(1000, 203f, SdrTransfer.Srgb);
        var second = Targets.Shader(2000, 100f, SdrTransfer.Gamma22);
        using var conversion = new Conversion(rig, picture, first);
        using var readback = rig.CreateHostBuffer(picture.Pixels.Length * 4L, VkBufferUsageFlags.TransferDst);

        var cmd = rig.NewCommandBuffer();
        try
        {
            rig.Begin(cmd);
            conversion.Converter.Record(cmd, 0);
            rig.CopyToBuffer(cmd, conversion.Destination, readback);
            rig.End(cmd);

            rig.Run(cmd);
            var a = readback.AsSpan<uint>().ToArray();

            conversion.Converter.Apply(second);
            rig.Run(cmd);
            var b = readback.AsSpan<uint>().ToArray();

            conversion.Converter.Apply(first);
            rig.Run(cmd);
            var c = readback.AsSpan<uint>().ToArray();

            var expectedFirst = Expected.Convert(picture, ShaderTransferParameters.From(first));
            var expectedSecond = Expected.Convert(picture, ShaderTransferParameters.From(second));
            Assert.True(Expected.Compare(expectedFirst, expectedSecond).OffByMore > picture.Pixels.Length / 2, "the two settings must give different pictures for this to show anything");
            Assert.True(Expected.Compare(expectedFirst, a).Largest <= 1);
            Assert.True(Expected.Compare(expectedSecond, b).Largest <= 1);
            Assert.NotEqual(a, b);
            Assert.Equal(a, c);
        }
        finally
        {
            rig.Free(cmd);
        }
    }
}
