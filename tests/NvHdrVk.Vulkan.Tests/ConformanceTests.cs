using NvHdrVk.Core.Color;
using NvHdrVk.Core.Settings;
using NvHdrVk.Vulkan.Tests.Support;
using NvVkCommon.Vulkan.Dispatch;
using Vortice.Vulkan;

namespace NvHdrVk.Vulkan.Tests;

/// <summary>
/// The shader against <see cref="ShaderReference"/>, the same transfer on the CPU in double precision: every channel of
/// every pixel within one 10-bit code. Each test writes the largest difference it saw and how many pixels were off by
/// one to its output.
/// </summary>
[Collection(GpuSerialDefinition.Name)]
[Trait("Category", "Gpu")]
public class ConformanceTests(GpuFixture fixture) : GpuTest(fixture)
{
    private const int Width = 256;
    private const int Height = 64;

    private static readonly (int Peak, float PaperWhite)[] Levels = [(1000, 203f), (400, 80f), (2000, 500f), (600, 300f), (2000, 80f)];
    private static readonly SdrTransfer[] Transfers = [SdrTransfer.Srgb, SdrTransfer.Gamma22];

    /// <summary>
    /// Ramps, bars, random pixels, all greys, the primaries, black and white; both transfers; five pairs of peak and
    /// paper white: 70 conversions for each of the four source formats. The sRGB sources hold
    /// the same bytes as the UNORM ones, so all four must give the same result.
    /// </summary>
    [Theory]
    [InlineData(VkFormat.R8G8B8A8Unorm)]
    [InlineData(VkFormat.R8G8B8A8Srgb)]
    [InlineData(VkFormat.B8G8R8A8Unorm)]
    [InlineData(VkFormat.B8G8R8A8Srgb)]
    public void Every_pattern_at_every_setting_is_within_one_code_of_the_reference(VkFormat format)
    {
        var rig = Rig;
        var pictures = Patterns.All(Width, Height);
        var sources = new DeviceImage[pictures.Length];
        var destinations = new DeviceImage[pictures.Length];
        ShaderHdrConverter? converter = null;
        using var readback = rig.CreateHostBuffer(Width * Height * 4, VkBufferUsageFlags.TransferDst);
        try
        {
            for (var i = 0; i < pictures.Length; i++)
            {
                sources[i] = rig.CreateSource(format, pictures[i]);
                destinations[i] = rig.CreateDestination(Width, Height);
            }

            converter = ShaderHdrConverter.Create(rig.Device, Targets.Offscreen(format, sources, destinations), Targets.Shader());
            Assert.Equal(pictures.Length, converter.ImageCount);

            var total = Difference.None;
            var conversions = 0;
            foreach (var transfer in Transfers)
            {
                foreach (var (peak, paperWhite) in Levels)
                {
                    var settings = Targets.Shader(peak, paperWhite, transfer);
                    Assert.True(settings.IsValid);
                    converter.Apply(settings);
                    var parameters = ShaderTransferParameters.From(settings);
                    for (var i = 0; i < pictures.Length; i++)
                    {
                        var actual = rig.Convert(converter, i, destinations[i], readback);
                        var difference = Expected.Compare(Expected.Convert(pictures[i], parameters), actual);
                        Assert.True(
                            difference.Largest <= 1 && difference.WrongAlpha == 0,
                            $"{pictures[i].Name}, {transfer}, peak {peak}, paper white {paperWhite}: {difference}{Worst(pictures[i], parameters, actual, difference)}");
                        total = total.Plus(difference);
                        conversions++;
                    }
                }
            }

            Log($"{rig.DeviceName}, {format}: {conversions} conversions, {total}");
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
    /// All 16,777,216 colours in one 4096 by 4096 picture: nothing between the samples of the other tests is further
    /// from the reference than they are.
    /// </summary>
    [Theory]
    [InlineData(SdrTransfer.Srgb, 1000, 203f)]
    [InlineData(SdrTransfer.Gamma22, 2000, 80f)]
    [InlineData(SdrTransfer.Srgb, 1000, 500f)]
    public void Every_colour_there_is_is_within_one_code_of_the_reference(SdrTransfer transfer, int peak, float paperWhite)
    {
        var rig = Rig;
        var picture = Patterns.EveryColour();
        var settings = Targets.Shader(peak, paperWhite, transfer);
        using var conversion = new Conversion(rig, picture, settings);
        var actual = conversion.Run();
        var parameters = ShaderTransferParameters.From(settings);
        var difference = Expected.Compare(Expected.Convert(picture, parameters), actual);
        Log($"{rig.DeviceName}, {transfer}, peak {peak}, paper white {paperWhite}: {difference}");
        Assert.True(difference.Largest <= 1 && difference.WrongAlpha == 0, $"{difference}{Worst(picture, parameters, actual, difference)}");
    }

    /// <summary>
    /// Either HDR10 format as the destination: the shader writes red, green and blue and the format places them. Only
    /// <c>A2B10G10R10</c> has to be renderable on every device, so the other is tried where it is.
    /// </summary>
    [Fact]
    public void The_red_first_destination_format_gets_the_same_picture()
    {
        var rig = Rig;
        if (!rig.CanRenderTo(VkFormat.A2R10G10B10UnormPack32))
        {
            Assert.Skip($"{rig.DeviceName} cannot render to A2R10G10B10_UNORM_PACK32.");
        }

        var picture = Patterns.Random(Width, Height, 7);
        var settings = Targets.Shader();
        using var blueHigh = new Conversion(rig, picture, settings);
        using var redHigh = new Conversion(rig, picture, settings, destinationFormat: VkFormat.A2R10G10B10UnormPack32);
        var expected = blueHigh.Run();
        var actual = redHigh.Run();
        Expected.SwapRedAndBlue(actual);
        Assert.Equal(expected, actual);
        Assert.True(Expected.Compare(Expected.Convert(picture, ShaderTransferParameters.From(settings)), actual).Largest <= 1);
    }

    private static string Worst(Picture picture, in ShaderTransferParameters parameters, uint[] actual, Difference difference)
    {
        if (difference.FirstWorstIndex < 0)
        {
            return string.Empty;
        }

        var i = difference.FirstWorstIndex;
        var source = picture.Pixels[i];
        Rgb10A2.Unpack(Expected.One(source, parameters), out var er, out var eg, out var eb, out _);
        Rgb10A2.Unpack(actual[i], out var ar, out var ag, out var ab, out var aa);
        return $"; e.g. pixel {i % picture.Width},{i / picture.Width} = ({source & 0xFF}, {(source >> 8) & 0xFF}, {(source >> 16) & 0xFF}): expected ({er}, {eg}, {eb}), got ({ar}, {ag}, {ab}) alpha {aa}";
    }
}
