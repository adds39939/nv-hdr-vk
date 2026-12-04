using NvHdrVk.Vulkan.Tests.Support;

namespace NvHdrVk.Vulkan.Tests;

/// <summary>
/// Hot-path rule: what runs for every frame allocates nothing. Here through the real loader, driver and validation
/// layer; <see cref="FakeDeviceTests"/> has the same measurement with none of them, and shows that the measurement can
/// see an allocation.
/// </summary>
[Collection(GpuSerialDefinition.Name)]
[Trait("Category", "Gpu")]
public class AllocationTests(GpuFixture fixture) : GpuTest(fixture)
{
    private const int CallsPerWindow = 200;

    [Fact]
    public void Apply_and_Record_allocate_nothing()
    {
        var rig = Rig;
        using var conversion = new Conversion(rig, Patterns.ColourBars(64, 36), Targets.Shader());
        var converter = conversion.Converter;
        var a = Targets.Shader();
        var b = Targets.Shader(2000, 80f, NvHdrVk.Core.Settings.SdrTransfer.Gamma22, NvHdrVk.Core.Settings.CompareMode.Split);
        var cmd = rig.NewCommandBuffer();
        try
        {
            var allocated = Allocations.Measure(() =>
            {
                rig.Begin(cmd);
                for (var i = 0; i < CallsPerWindow; i++)
                {
                    converter.Apply((i & 1) == 0 ? a : b);
                    converter.Record(cmd, 0);
                }

                rig.End(cmd);
            });

            Assert.Equal(0, allocated);

            // What was recorded last is a buffer of real conversions: it runs.
            converter.Apply(a);
            rig.Run(cmd);
        }
        finally
        {
            rig.Free(cmd);
        }
    }
}
