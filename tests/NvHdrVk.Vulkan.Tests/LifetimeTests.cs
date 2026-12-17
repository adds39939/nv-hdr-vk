using NvHdrVk.Core.Color;
using NvHdrVk.Vulkan.Tests.Support;
using NvVkCommon.Vulkan.Dispatch;
using Vortice.Vulkan;

namespace NvHdrVk.Vulkan.Tests;

/// <summary>
/// Converters come and go with swapchains: creating and disposing them must leave nothing on the device. The judge is
/// the validation layer, which lists every object still alive when a device is destroyed, so these tests make devices
/// of their own to destroy.
/// </summary>
[Collection(GpuSerialDefinition.Name)]
[Trait("Category", "Gpu")]
public class LifetimeTests(GpuFixture fixture) : GpuTest(fixture)
{
    private static VulkanRig OwnRig()
    {
        var rig = VulkanRig.TryCreate(out var missing);
        if (rig is null)
        {
            Assert.Skip($"These tests need a Vulkan device: {missing}.");
        }

        return rig;
    }

    [Fact]
    public void Creating_and_disposing_converters_in_a_loop_leaves_nothing_on_the_device()
    {
        _ = Rig; // skips here, with the reason, where there is no device
        var rig = OwnRig();
        try
        {
            var settings = Targets.Shader();
            var parameters = ShaderTransferParameters.From(settings);
            VkFormat[] formats = [VkFormat.R8G8B8A8Unorm, VkFormat.R8G8B8A8Srgb, VkFormat.B8G8R8A8Unorm, VkFormat.B8G8R8A8Srgb];
            for (var round = 0; round < 60; round++)
            {
                // A different size and a different number of images each time, as a resize storm has.
                var width = 16 + (round * 7);
                var height = 9 + (round * 5);
                var count = 1 + (round % 4);
                var format = formats[round % formats.Length];
                var picture = Patterns.Random(width, height, round);
                var sources = new DeviceImage[count];
                var destinations = new DeviceImage[count];
                for (var i = 0; i < count; i++)
                {
                    sources[i] = rig.CreateSource(format, picture);
                    destinations[i] = rig.CreateDestination(width, height);
                }

                using (var converter = ShaderHdrConverter.Create(rig.Device, Targets.Offscreen(format, sources, destinations), settings))
                {
                    // Used at least once, so that what is destroyed has been bound and drawn with.
                    var actual = rig.Convert(converter, count - 1, destinations[count - 1]);
                    Assert.True(Expected.Compare(Expected.Convert(picture, parameters), actual).Largest <= 1);
                }

                foreach (var image in sources.Concat(destinations))
                {
                    image.Dispose();
                }
            }

            rig.AssertSilent();
        }
        finally
        {
            rig.Dispose();
        }

        rig.AssertSilent();
        Log($"{rig.DeviceName}: 60 converters created, used and disposed; validation layer {(rig.Validating ? "on and silent, at the device's destruction too" : "not installed")}; the loader said {rig.LoaderMessages().Length} thing(s){string.Concat(rig.LoaderMessages().Select(static m => "\n  " + m))}");
        if (!rig.Validating)
        {
            Assert.Skip("The loop ran, but VK_LAYER_KHRONOS_validation is not installed, so nothing judged what it left behind.");
        }
    }

    /// <summary>
    /// The test above, and the check every other test ends with, pass when the validation layer is silent. This one
    /// shows it is not silent for want of hearing: a sampler left alive when its device goes is reported.
    /// </summary>
    [Fact]
    public unsafe void What_is_left_behind_is_reported()
    {
        _ = Rig;
        var rig = OwnRig();
        try
        {
            if (!rig.Validating)
            {
                Assert.Skip("VK_LAYER_KHRONOS_validation is not installed.");
            }

            var info = new VkSamplerCreateInfo();
            VkSampler sampler;
            VulkanRig.Check(rig.D.CreateSampler(rig.Device.Handle, &info, null, &sampler), "vkCreateSampler");
            rig.AssertSilent();
        }
        finally
        {
            rig.Dispose();
        }

        var said = rig.Messages();
        Assert.NotEmpty(said);
        Assert.Contains(said, message => message.Contains("VkSampler", StringComparison.Ordinal));
    }

    /// <summary>
    /// The same for the synchronisation checks, which are what judges the render pass's layout changes against the
    /// commands around them: two copies into one buffer with nothing ordering them are a hazard, and it is reported.
    /// </summary>
    [Fact]
    public void A_synchronisation_hazard_is_reported()
    {
        _ = Rig;
        var rig = OwnRig();
        try
        {
            if (!rig.SynchronisationChecks)
            {
                Assert.Skip("VK_LAYER_KHRONOS_validation is not installed, or cannot be given settings.");
            }

            using var image = rig.CreateDestination(8, 8);
            using var buffer = rig.CreateHostBuffer(8 * 8 * 4, VkBufferUsageFlags.TransferDst);
            rig.Fill(image, 1, 2, 3, 3);
            rig.AssertSilent();

            var cmd = rig.NewCommandBuffer();
            rig.Begin(cmd);
            rig.CopyToBuffer(cmd, image, buffer);
            rig.CopyToBuffer(cmd, image, buffer);
            rig.End(cmd);
            rig.Run(cmd);
            rig.Free(cmd);

            Assert.Contains(rig.Messages(), message => message.Contains("SYNC-HAZARD", StringComparison.Ordinal));
        }
        finally
        {
            rig.Dispose();
        }
    }
}
