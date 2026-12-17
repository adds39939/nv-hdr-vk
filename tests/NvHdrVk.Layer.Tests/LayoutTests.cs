using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using NvVkCommon.Vulkan.Interop;
using Vortice.Vulkan;

namespace NvHdrVk.Layer.Tests;

/// <summary>
/// The loader's structures as this project declares them, against the sizes and offsets <c>vulkan/vk_layer.h</c> gives
/// on a 64-bit platform (printed from the header with a C program when these were written). The layer harness, which
/// is compiled against the real header, checks the same thing by use.
/// </summary>
public unsafe class LayoutTests
{
    [Fact]
    public void The_negotiation_structure_matches_the_header()
    {
        Assert.Equal(48, sizeof(NegotiateLayerInterface));
        Assert.Equal(0, (int)Marshal.OffsetOf<NegotiateLayerInterface>(nameof(NegotiateLayerInterface.SType)));
        Assert.Equal(8, (int)Marshal.OffsetOf<NegotiateLayerInterface>(nameof(NegotiateLayerInterface.PNext)));
        Assert.Equal(16, (int)Marshal.OffsetOf<NegotiateLayerInterface>(nameof(NegotiateLayerInterface.LoaderLayerInterfaceVersion)));
        NegotiateLayerInterface value;
        Assert.Equal(24, (int)((byte*)&value.GetInstanceProcAddr - (byte*)&value));
        Assert.Equal(32, (int)((byte*)&value.GetDeviceProcAddr - (byte*)&value));
        Assert.Equal(40, (int)((byte*)&value.GetPhysicalDeviceProcAddr - (byte*)&value));
        Assert.Equal(1, (int)NegotiateLayerStructType.InterfaceStruct);
        Assert.Equal(2u, LayerInterface.CurrentInterfaceVersion);
    }

    [Fact]
    public void The_chain_structures_match_the_header()
    {
        Assert.Equal(24, sizeof(LayerInstanceLink));
        Assert.Equal(24, sizeof(LayerDeviceLink));
        LayerInstanceLink instanceLink;
        Assert.Equal(8, (int)((byte*)&instanceLink.NextGetInstanceProcAddr - (byte*)&instanceLink));
        LayerDeviceLink deviceLink;
        Assert.Equal(8, (int)((byte*)&deviceLink.NextGetInstanceProcAddr - (byte*)&deviceLink));
        Assert.Equal(16, (int)((byte*)&deviceLink.NextGetDeviceProcAddr - (byte*)&deviceLink));

        Assert.Equal(40, sizeof(LayerInstanceCreateInfo));
        LayerInstanceCreateInfo instanceInfo;
        Assert.Equal(16, (int)((byte*)&instanceInfo.Function - (byte*)&instanceInfo));
        Assert.Equal(24, (int)((byte*)&instanceInfo.LayerInfo - (byte*)&instanceInfo));

        Assert.Equal(32, sizeof(LayerDeviceCreateInfo));
        LayerDeviceCreateInfo deviceInfo;
        Assert.Equal(16, (int)((byte*)&deviceInfo.Function - (byte*)&deviceInfo));
        Assert.Equal(24, (int)((byte*)&deviceInfo.LayerInfo - (byte*)&deviceInfo));

        Assert.Equal(47, (int)LayerInterface.LoaderInstanceCreateInfo);
        Assert.Equal(48, (int)LayerInterface.LoaderDeviceCreateInfo);
        Assert.Equal(0, (int)LayerFunction.LinkInfo);
        Assert.Equal(16, sizeof(ChainHeader));
    }

    /// <summary>The Vortice.Vulkan types the layer reads and writes by offset or passes through pointers.</summary>
    [Fact]
    public void The_vulkan_structures_are_the_size_vulkan_gives_them()
    {
        Assert.Equal(520, sizeof(VkLayerProperties));
        Assert.Equal(260, sizeof(VkExtensionProperties));
        Assert.Equal(64, sizeof(VkInstanceCreateInfo));
        Assert.Equal(72, sizeof(VkDeviceCreateInfo));
        Assert.Equal(64, sizeof(VkPresentInfoKHR));
        Assert.Equal(104, sizeof(VkSwapchainCreateInfoKHR));
        Assert.Equal(80, sizeof(VkImageBlit));
        Assert.Equal(nint.Size, sizeof(VkInstance));
        Assert.Equal(nint.Size, sizeof(VkDevice));
        Assert.Equal(nint.Size, sizeof(VkQueue));
        Assert.Equal(8, sizeof(VkSwapchainKHR));
        Assert.Equal(4, Unsafe.SizeOf<VkResult>());
    }

    [Fact]
    public void The_layers_name_and_version_are_what_the_manifest_says()
    {
        Assert.Equal(Core.Install.LayerInstall.LayerName, LayerIdentity.Name);
        Assert.Equal(LayerIdentity.Name, System.Text.Encoding.UTF8.GetString(LayerIdentity.NameUtf8));
        Assert.Equal(LayerIdentity.Description, System.Text.Encoding.UTF8.GetString(LayerIdentity.DescriptionUtf8));
        Assert.True(LayerIdentity.NameUtf8.Length < 256 && LayerIdentity.DescriptionUtf8.Length < 256);

        var template = File.ReadAllText(Path.Combine(Artifacts.RepositoryRoot, "native", "layer", "nvhdrvk.json.in"));
        using var document = System.Text.Json.JsonDocument.Parse(template);
        var layer = document.RootElement.GetProperty("layer");
        Assert.Equal(LayerIdentity.Name, layer.GetProperty("name").GetString());
        Assert.Equal(LayerIdentity.Description, layer.GetProperty("description").GetString());
        Assert.Equal(LayerIdentity.ImplementationVersion.ToString(System.Globalization.CultureInfo.InvariantCulture), layer.GetProperty("implementation_version").GetString());
        var version = new VkVersion(LayerIdentity.SpecVersion);
        Assert.Equal($"{version.Major}.{version.Minor}.{version.Patch}", layer.GetProperty("api_version").GetString());
        Assert.Equal((1u, 4u), (version.Major, version.Minor));
    }
}
