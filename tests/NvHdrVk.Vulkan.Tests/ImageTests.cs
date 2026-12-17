using NvHdrVk.Core.Color;
using NvHdrVk.Vulkan.Tests.Support;
using NvVkCommon.Vulkan.Dispatch;
using Vortice.Vulkan;

namespace NvHdrVk.Vulkan.Tests;

/// <summary>Which images a conversion reads and writes, and pictures of awkward sizes.</summary>
[Collection(GpuSerialDefinition.Name)]
[Trait("Category", "Gpu")]
public class ImageTests(GpuFixture fixture) : GpuTest(fixture)
{
    /// <summary>
    /// Three pairs of images. Recording index i converts picture i into destination i; the other destinations keep
    /// the pixels they were filled with, and no source is written.
    /// </summary>
    [Fact]
    public void Each_index_converts_its_own_image_and_touches_no_other()
    {
        const int Width = 160;
        const int Height = 90;
        const uint Sentinel = 123u | (456u << 10) | (789u << 20) | (1u << 30);
        var rig = Rig;
        Picture[] pictures = [Patterns.Random(Width, Height, 1), Patterns.ColourBars(Width, Height), Patterns.HorizontalRamp(Width, Height)];
        var sources = new DeviceImage[pictures.Length];
        var destinations = new DeviceImage[pictures.Length];
        ShaderHdrConverter? converter = null;
        try
        {
            for (var i = 0; i < pictures.Length; i++)
            {
                sources[i] = rig.CreateSource(VkFormat.B8G8R8A8Srgb, pictures[i]);
                destinations[i] = rig.CreateDestination(Width, Height);
            }

            var settings = Targets.Shader();
            var parameters = ShaderTransferParameters.From(settings);
            converter = ShaderHdrConverter.Create(rig.Device, Targets.Offscreen(VkFormat.B8G8R8A8Srgb, sources, destinations), settings);
            Assert.Equal(3, converter.ImageCount);
            var storedBefore = Array.ConvertAll(sources, rig.ReadSource);

            for (var index = 0; index < pictures.Length; index++)
            {
                foreach (var destination in destinations)
                {
                    rig.Fill(destination, 123, 456, 789, 1);
                }

                var converted = rig.Convert(converter, index, destinations[index]);

                var difference = Expected.Compare(Expected.Convert(pictures[index], parameters), converted);
                Assert.True(difference.Largest <= 1 && difference.WrongAlpha == 0, $"index {index}: {difference}");
                for (var other = 0; other < pictures.Length; other++)
                {
                    if (other != index)
                    {
                        Assert.All(rig.Read(destinations[other]), pixel => Assert.Equal(Sentinel, pixel));
                    }
                }
            }

            for (var i = 0; i < sources.Length; i++)
            {
                Assert.Equal(storedBefore[i], rig.ReadSource(sources[i]));
            }
        }
        finally
        {
            converter?.Dispose();
            foreach (var image in sources.Concat(destinations))
            {
                image?.Dispose();
            }
        }
    }

    /// <summary>
    /// One pixel, one row, one column, odd sizes, sizes that are multiples of nothing, and 4K: every pixel of the
    /// destination is written (it starts as a fill the conversion could not produce) and is the right one.
    /// </summary>
    [Theory]
    [InlineData(1, 1)]
    [InlineData(1, 7)]
    [InlineData(7, 1)]
    [InlineData(2, 2)]
    [InlineData(3, 5)]
    [InlineData(17, 31)]
    [InlineData(641, 359)]
    [InlineData(1023, 769)]
    [InlineData(1921, 1081)]
    [InlineData(3840, 2160)]
    public void A_picture_of_any_size_is_converted_whole(int width, int height)
    {
        var rig = Rig;
        var picture = Patterns.Random(width, height, (width * 7919) + height);
        var settings = Targets.Shader(1500, 250f);
        using var conversion = new Conversion(rig, picture, settings, VkFormat.R8G8B8A8Srgb);

        // Alpha 0: the converter writes 3 everywhere, so a pixel it missed shows.
        rig.Fill(conversion.Destination, 1023, 0, 1023, 0);
        var actual = conversion.Run();

        var difference = Expected.Compare(Expected.Convert(picture, ShaderTransferParameters.From(settings)), actual);
        Log($"{rig.DeviceName}, {width}x{height}: {difference}");
        Assert.True(difference.Largest <= 1 && difference.WrongAlpha == 0, difference.ToString());
        Assert.All(actual, pixel => Assert.Equal(Rgb10A2.OpaqueAlpha, pixel >> 30));
    }
}
