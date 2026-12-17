using NvHdrVk.Core.Color;
using NvHdrVk.Core.Settings;
using NvVkCommon.Vulkan.Dispatch;
using Vortice.Vulkan;

namespace NvHdrVk.Vulkan.Tests.Support;

/// <summary>Settings and targets as the tests spell them.</summary>
internal static class Targets
{
    /// <summary>The settings the shader goes by, at the given values, everything else at its default.</summary>
    public static HdrSettings Shader(int peak = 1000, float paperWhite = 203f, SdrTransfer transfer = SdrTransfer.Srgb, CompareMode compare = CompareMode.Off) =>
        HdrSettings.Default with
        {
            PeakNits = peak,
            PaperWhiteNits = paperWhite,
            SdrTransfer = transfer,
            Compare = compare,
        };

    /// <summary>The UNORM format a source of <paramref name="format"/> is viewed in.</summary>
    public static VkFormat ViewOf(VkFormat format) => format switch
    {
        VkFormat.R8G8B8A8Unorm or VkFormat.R8G8B8A8Srgb => VkFormat.R8G8B8A8Unorm,
        VkFormat.B8G8R8A8Unorm or VkFormat.B8G8R8A8Srgb => VkFormat.B8G8R8A8Unorm,
        _ => throw new ArgumentOutOfRangeException(nameof(format)),
    };

    /// <summary>A target for offscreen images: destinations end in <c>TRANSFER_SRC_OPTIMAL</c>, ready to be read back.</summary>
    public static ShaderConverterTarget Offscreen(VkFormat sourceFormat, DeviceImage[] sources, DeviceImage[] destinations) => new(
        sources[0].Width,
        sources[0].Height,
        ViewOf(sourceFormat),
        Array.ConvertAll(sources, static s => s.Image),
        Array.ConvertAll(destinations, static d => d.Image),
        destinations[0].Format,
        VkImageLayout.TransferSrcOptimal);
}

/// <summary>One source picture on the device, its destination and the converter between them.</summary>
internal sealed class Conversion : IDisposable
{
    private readonly VulkanRig _rig;

    public Conversion(VulkanRig rig, Picture picture, in NvHdrVk.Core.Settings.HdrSettings settings, VkFormat sourceFormat = VkFormat.R8G8B8A8Unorm, VkFormat destinationFormat = VkFormat.A2B10G10R10UnormPack32)
    {
        _rig = rig;
        Picture = picture;
        try
        {
            Source = rig.CreateSource(sourceFormat, picture);
            Destination = rig.CreateDestination(picture.Width, picture.Height, destinationFormat);
            Converter = ShaderHdrConverter.Create(rig.Device, Targets.Offscreen(sourceFormat, [Source], [Destination]), settings);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public Picture Picture { get; }

    public DeviceImage Source { get; } = null!;

    public DeviceImage Destination { get; } = null!;

    public ShaderHdrConverter Converter { get; } = null!;

    /// <summary>Converts and reads the destination back.</summary>
    public uint[] Run() => _rig.Convert(Converter, 0, Destination);

    public void Dispose()
    {
        Converter?.Dispose();
        Destination?.Dispose();
        Source?.Dispose();
    }
}
