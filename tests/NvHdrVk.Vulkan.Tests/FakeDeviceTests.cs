using NvHdrVk.Core.Color;
using NvHdrVk.Core.Settings;
using NvHdrVk.Vulkan.Tests.Support;
using NvVkCommon.Vulkan;
using NvVkCommon.Vulkan.Dispatch;
using Vortice.Vulkan;

namespace NvHdrVk.Vulkan.Tests;

/// <summary>
/// What can be shown without a GPU, on <see cref="FakeVulkan"/>: which targets are refused and that refusing reaches no
/// Vulkan function, that a failure at any step of creation leaves nothing behind, what <c>Record</c> records and what
/// <c>Apply</c> writes.
/// </summary>
[Collection(FakeDeviceDefinition.Name)]
public unsafe class FakeDeviceTests
{
    private static readonly VkImage[] TwoSources = [new(0x51), new(0x52)];
    private static readonly VkImage[] TwoDestinations = [new(0xD1), new(0xD2)];

    private static long _sink;

    public FakeDeviceTests()
    {
        FakeVulkan.Reset();
    }

    private static ShaderConverterTarget Good => new(
        640,
        360,
        VkFormat.B8G8R8A8Unorm,
        TwoSources,
        TwoDestinations,
        VkFormat.A2B10G10R10UnormPack32,
        VkImageLayout.PresentSrcKHR);

    public static TheoryData<string> BadTargets => [.. Bad().Keys];

    private static Dictionary<string, ShaderConverterTarget> Bad() => new()
    {
        ["no width"] = Good with { Width = 0 },
        ["negative height"] = Good with { Height = -1 },
        ["sRGB source view"] = Good with { SourceViewFormat = VkFormat.B8G8R8A8Srgb },
        ["16-bit source view"] = Good with { SourceViewFormat = VkFormat.R16G16B16A16Sfloat },
        ["packed 8-bit source view"] = Good with { SourceViewFormat = VkFormat.A8B8G8R8UnormPack32 },
        ["undefined source view"] = Good with { SourceViewFormat = VkFormat.Undefined },
        ["8-bit destination"] = Good with { DestinationFormat = VkFormat.R8G8B8A8Unorm },
        ["float destination"] = Good with { DestinationFormat = VkFormat.R16G16B16A16Sfloat },
        ["final layout undefined"] = Good with { DestinationFinalLayout = VkImageLayout.Undefined },
        ["final layout preinitialized"] = Good with { DestinationFinalLayout = VkImageLayout.Preinitialized },
        ["no sources"] = Good with { Sources = [], Destinations = [] },
        ["null sources"] = Good with { Sources = null! },
        ["null destinations"] = Good with { Destinations = null! },
        ["fewer destinations"] = Good with { Destinations = [TwoDestinations[0]] },
        ["more destinations"] = Good with { Destinations = [.. TwoDestinations, new VkImage(0xD3)] },
        ["a null source"] = Good with { Sources = [TwoSources[0], VkImage.Null] },
        ["a null destination"] = Good with { Destinations = [VkImage.Null, TwoDestinations[1]] },
        ["everything default"] = default,
    };

    [Theory]
    [MemberData(nameof(BadTargets))]
    public void A_bad_target_is_refused_before_anything_is_created(string which)
    {
        var device = FakeVulkan.NewDevice();
        var target = Bad()[which];

        Assert.Throws<ArgumentException>(() => ShaderHdrConverter.Create(device, target, HdrSettings.Default));

        Assert.Equal(0, FakeVulkan.Calls);
        Assert.Empty(FakeVulkan.Live);
    }

    [Fact]
    public void A_null_device_is_refused()
    {
        Assert.Throws<ArgumentNullException>(() => ShaderHdrConverter.Create(null!, Good, HdrSettings.Default));
        Assert.Equal(0, FakeVulkan.Calls);
    }

    [Theory]
    [InlineData(VkFormat.R8G8B8A8Unorm, VkFormat.A2B10G10R10UnormPack32, VkImageLayout.PresentSrcKHR)]
    [InlineData(VkFormat.B8G8R8A8Unorm, VkFormat.A2R10G10B10UnormPack32, VkImageLayout.TransferSrcOptimal)]
    public void Creating_makes_what_two_images_need_and_disposing_destroys_all_of_it(VkFormat view, VkFormat destination, VkImageLayout layout)
    {
        var device = FakeVulkan.NewDevice();
        var converter = ShaderHdrConverter.Create(device, Good with { SourceViewFormat = view, DestinationFormat = destination, DestinationFinalLayout = layout }, HdrSettings.Default);

        Assert.True(converter.IsReady);
        Assert.Equal(2, converter.ImageCount);

        // Nothing dispatchable, and the shader modules are gone once the pipelines have them. Two pipelines: the one
        // that computes the conversion and the one that looks it up in a table, whose set has a layout of its own.
        Assert.Equal(
            [
                "buffer", "descriptor pool", "descriptor set", "descriptor set", "descriptor set layout", "descriptor set layout", "framebuffer", "framebuffer",
                "image view", "image view", "image view", "image view", "memory", "pipeline", "pipeline", "pipeline layout", "render pass", "sampler",
            ],
            FakeVulkan.Live);

        converter.Dispose();
        Assert.Empty(FakeVulkan.Live);
        Assert.False(converter.IsReady);

        var calls = FakeVulkan.Calls;
        converter.Dispose();
        Assert.Equal(calls, FakeVulkan.Calls);
        Assert.Empty(FakeVulkan.Errors);
    }

    /// <summary>
    /// Every call that can fail is made to, one creation at a time, until creation gets through: each time the caller
    /// gets a <see cref="VulkanException"/> naming the call and its result, and nothing is left alive.
    /// </summary>
    [Fact]
    public void A_failure_at_any_step_of_creation_leaves_nothing_behind()
    {
        var device = FakeVulkan.NewDevice();
        var failed = new List<string>();
        for (var step = 1; ; step++)
        {
            FakeVulkan.Reset();
            FakeVulkan.FailAt = step;
            FakeVulkan.FailWith = step % 2 == 0 ? VkResult.ErrorOutOfHostMemory : VkResult.ErrorOutOfDeviceMemory;
            ShaderHdrConverter converter;
            try
            {
                converter = ShaderHdrConverter.Create(device, Good, HdrSettings.Default);
            }
            catch (VulkanException e)
            {
                Assert.Equal(FakeVulkan.FailWith, e.Result);
                Assert.Equal(FakeVulkan.Failed, e.Call);
                Assert.Contains(e.Call, e.Message, StringComparison.Ordinal);
                Assert.Empty(FakeVulkan.Live);
                Assert.Empty(FakeVulkan.Errors);
                failed.Add(e.Call);
                continue;
            }

            // No call was left to fail: this creation succeeded.
            Assert.Null(FakeVulkan.Failed);
            converter.Dispose();
            Assert.Empty(FakeVulkan.Live);
            break;
        }

        // Two images: the uniform buffer (4 calls), three shader modules, the render pass, two views and a framebuffer
        // for each image, the sampler, three layouts, the pool, a set for each image, the two pipelines.
        Assert.Equal(4 + 3 + 1 + 6 + 1 + 3 + 1 + 2 + 2, failed.Count);
        Assert.Equal("vkCreateBuffer", failed[0]);
        Assert.Equal("vkCreateGraphicsPipelines", failed[^1]);
        foreach (var call in (string[])["vkAllocateMemory", "vkBindBufferMemory", "vkMapMemory", "vkCreateShaderModule", "vkCreateRenderPass", "vkCreateImageView", "vkCreateFramebuffer", "vkCreateSampler", "vkCreateDescriptorSetLayout", "vkCreatePipelineLayout", "vkCreateDescriptorPool", "vkAllocateDescriptorSets"])
        {
            Assert.Contains(call, failed);
        }
    }

    [Fact]
    public void A_device_with_no_host_visible_memory_for_the_uniform_buffer_fails_cleanly()
    {
        var device = FakeVulkan.NewDevice();
        FakeVulkan.MemoryTypeBits = 0b010; // device-local only

        var e = Assert.Throws<VulkanException>(() => ShaderHdrConverter.Create(device, Good, HdrSettings.Default));

        Assert.Equal(VkResult.ErrorUnknown, e.Result);
        Assert.Equal(nameof(ChainDevice.FindMemoryType), e.Call);
        Assert.Empty(FakeVulkan.Live);
        Assert.Empty(FakeVulkan.Errors);
    }

    [Fact]
    public void Record_is_one_render_pass_with_one_draw_and_refuses_an_index_it_has_no_image_for()
    {
        var device = FakeVulkan.NewDevice();
        using var converter = ShaderHdrConverter.Create(device, Good, HdrSettings.Default);
        var cmd = new VkCommandBuffer(0xC0DE);

        converter.Record(cmd, 1);

        Assert.Equal(["vkCmdBeginRenderPass", "vkCmdBindPipeline", "vkCmdBindDescriptorSets", "vkCmdDraw", "vkCmdEndRenderPass"], FakeVulkan.Commands);

        FakeVulkan.Commands.Clear();
        Assert.Throws<ArgumentOutOfRangeException>(() => converter.Record(cmd, 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => converter.Record(cmd, -1));
        Assert.Empty(FakeVulkan.Commands);
        Assert.Empty(FakeVulkan.Errors);
    }

    [Fact]
    public void A_table_is_a_texture_with_its_own_set_and_a_staging_buffer_until_it_is_uploaded()
    {
        var device = FakeVulkan.NewDevice();
        var table = LookupTable.Create(device);
        Assert.Equal(
            ["buffer", "descriptor pool", "descriptor set", "descriptor set layout", "image", "image view", "memory", "memory", "sampler"],
            FakeVulkan.Live);
        Assert.NotEqual(0UL, table.DescriptorSet.Handle);

        // The staging memory is the whole table, and it is there to be written.
        Assert.Equal(LookupTable.Bytes, table.Staging.Length);
        Assert.Equal(64 * 1024 * 1024, LookupTable.Bytes);
        table.Staging[^1] = 0x5A;

        var cmd = new VkCommandBuffer(0xC0DE);
        table.RecordUpload(cmd);
        Assert.Equal(["vkCmdPipelineBarrier", "vkCmdCopyBufferToImage", "vkCmdPipelineBarrier"], FakeVulkan.Commands);

        table.ReleaseStaging();
        Assert.True(table.Staging.IsEmpty);
        Assert.Equal(["descriptor pool", "descriptor set", "descriptor set layout", "image", "image view", "memory", "sampler"], FakeVulkan.Live);
        Assert.Throws<ObjectDisposedException>(() => table.RecordUpload(cmd));

        // A converter draws with it through its second pipeline, with the table's set beside its own.
        using (var converter = ShaderHdrConverter.Create(device, Good, HdrSettings.Default))
        {
            FakeVulkan.Commands.Clear();
            FakeVulkan.Binds.Clear();
            converter.Record(cmd, 0, table);
            Assert.Equal(["vkCmdBeginRenderPass", "vkCmdBindPipeline", "vkCmdBindDescriptorSets", "vkCmdDraw", "vkCmdEndRenderPass"], FakeVulkan.Commands);

            // The same commands as without a table, but another pipeline and one set more.
            converter.Record(cmd, 0);
            Assert.Equal(2, FakeVulkan.Binds.Count);
            Assert.Equal((2u, 1u), (FakeVulkan.Binds[0].Sets, FakeVulkan.Binds[1].Sets));
            Assert.NotEqual(FakeVulkan.Binds[0].Pipeline, FakeVulkan.Binds[1].Pipeline);
        }

        table.AddUser();
        table.AddUser();
        table.RemoveUser();
        Assert.Equal(1, table.Users);

        table.Dispose();
        Assert.Empty(FakeVulkan.Live);
        var calls = FakeVulkan.Calls;
        table.Dispose();
        Assert.Equal(calls, FakeVulkan.Calls);
        Assert.Empty(FakeVulkan.Errors);
    }

    [Fact]
    public void A_table_that_cannot_be_completed_leaves_nothing_behind()
    {
        var device = FakeVulkan.NewDevice();
        var failed = new List<string>();
        for (var step = 1; ; step++)
        {
            FakeVulkan.Reset();
            FakeVulkan.FailAt = step;
            LookupTable table;
            try
            {
                table = LookupTable.Create(device);
            }
            catch (VulkanException e)
            {
                Assert.Equal(FakeVulkan.Failed, e.Call);
                Assert.Empty(FakeVulkan.Live);
                Assert.Empty(FakeVulkan.Errors);
                failed.Add(e.Call);
                continue;
            }

            table.Dispose();
            Assert.Empty(FakeVulkan.Live);
            break;
        }

        // The staging buffer (4 calls), the image (3), its view, the sampler, the set's layout, pool and set.
        Assert.Equal(4 + 3 + 1 + 1 + 3, failed.Count);
        Assert.Equal("vkCreateBuffer", failed[0]);
        Assert.Equal("vkAllocateDescriptorSets", failed[^1]);
    }

    [Fact]
    public void A_disposed_converter_refuses_to_be_used()
    {
        var device = FakeVulkan.NewDevice();
        var converter = ShaderHdrConverter.Create(device, Good, HdrSettings.Default);
        converter.Dispose();
        var calls = FakeVulkan.Calls;

        Assert.Throws<ObjectDisposedException>(() => converter.Apply(HdrSettings.Default));
        Assert.Throws<ObjectDisposedException>(() => converter.Record(new VkCommandBuffer(0xC0DE), 0));
        Assert.Equal(calls, FakeVulkan.Calls);
    }

    [Fact]
    public void It_says_what_kind_of_converter_it_is()
    {
        var device = FakeVulkan.NewDevice();
        using var converter = ShaderHdrConverter.Create(device, Good, HdrSettings.Default);

        var capabilities = converter.Capabilities;
        Assert.False(capabilities.RequiresCuda);
        Assert.True(capabilities.AcceptsBlueFirst);
        Assert.False(capabilities.LoadMayBlock);
        Assert.True(capabilities.ReloadsOnResize);
    }

    /// <summary>The numbers the shader is given are the reference's, for the settings and the picture's width.</summary>
    [Fact]
    public void Apply_writes_the_uniform_block_and_makes_no_Vulkan_call()
    {
        var device = FakeVulkan.NewDevice();
        using var converter = ShaderHdrConverter.Create(device, Good, Targets.Shader(peak: 1000, paperWhite: 200f));
        var u = FakeVulkan.MappedUniforms;
        Assert.True(u != null);
        var calls = FakeVulkan.Calls;

        // Create applied its settings.
        Assert.Equal(0.02f, u->PaperWhite);
        Assert.Equal(0, u->Transfer);
        Assert.Equal((0, -1, 0), (u->SplitColumn, u->LineColumn, u->SideBySide));

        var matrix = ColorMatrices.Bt709ToBt2020;
        Assert.Equal((float)matrix.M11, u->ToBt2020[0]);
        Assert.Equal((float)matrix.M12, u->ToBt2020[1]);
        Assert.Equal((float)matrix.M23, u->ToBt2020[6]);
        Assert.Equal((float)matrix.M31, u->ToBt2020[8]);

        converter.Apply(Targets.Shader(peak: 2000, paperWhite: 80f, transfer: SdrTransfer.Gamma22, compare: CompareMode.Split));
        Assert.Equal(0.008f, u->PaperWhite);
        Assert.Equal(1, u->Transfer);
        Assert.Equal((320, 320, 0), (u->SplitColumn, u->LineColumn, u->SideBySide));

        converter.Apply(Targets.Shader(compare: CompareMode.SideBySide));
        Assert.Equal((320, 320, 1), (u->SplitColumn, u->LineColumn, u->SideBySide));
        Assert.Equal(1f / 320, u->Squeeze[0]);
        Assert.Equal(1f / 320, u->Squeeze[1]);
        Assert.Equal(1f / 360, u->Squeeze[2]);

        // A paper white above the peak is the paper white all the same.
        converter.Apply(Targets.Shader(peak: 400, paperWhite: 500f));
        Assert.Equal(0.05f, u->PaperWhite);

        Assert.Equal(calls, FakeVulkan.Calls);
    }

    [Theory]
    [InlineData(1, 0, -1)]
    [InlineData(2, 1, -1)]
    [InlineData(3, 1, 1)]
    [InlineData(1921, 960, 960)]
    public void A_picture_too_narrow_for_two_halves_and_a_line_gets_no_line(int width, int split, int line)
    {
        var u = ShaderUniforms.From(Targets.Shader(compare: CompareMode.Split), width, 5);
        Assert.Equal((split, line), (u.SplitColumn, u.LineColumn));
        Assert.Equal(1f / (width - split), u.Squeeze[1]);
        Assert.True(float.IsFinite(u.Squeeze[0]));
    }

    /// <summary>The measurement itself must be able to see an allocation, or the zero below means nothing.</summary>
    [Fact]
    public void The_measurement_sees_an_allocation()
    {
        Assert.True(Allocations.Measure(static () => GC.KeepAlive(new byte[64])) >= Allocations.Windows * 64);
        Assert.Equal(0, Allocations.Measure(static () => _sink++));
    }

    /// <summary>The converter's own code, with the driver taken out of the measurement.</summary>
    [Fact]
    public void Apply_and_Record_allocate_nothing()
    {
        var device = FakeVulkan.NewDevice();
        using var converter = ShaderHdrConverter.Create(device, Good, HdrSettings.Default);
        var cmd = new VkCommandBuffer(0xC0DE);
        var a = Targets.Shader();
        var b = Targets.Shader(compare: CompareMode.Split) with { Enabled = false };
        FakeVulkan.Recording = false;
        var callsBefore = FakeVulkan.Calls;

        var allocated = Allocations.Measure(() =>
        {
            for (var i = 0; i < 1000; i++)
            {
                converter.Apply((i & 1) == 0 ? a : b);
                converter.Record(cmd, i & 1);
            }
        });

        Assert.Equal(0, allocated);
        Assert.Equal((Allocations.Windows + 1) * 1000 * 5, FakeVulkan.Calls - callsBefore);
    }

    [Fact]
    public void An_image_is_created_with_memory_and_disposed_with_it()
    {
        var device = FakeVulkan.NewDevice();
        var info = ImageInfo();

        var image = DeviceImage.Create(device, &info);

        Assert.Equal(["image", "memory"], FakeVulkan.Live);
        Assert.True(image.Image.IsNotNull && image.Memory.IsNotNull);
        Assert.Equal((VkFormat.B8G8R8A8Srgb, 640, 360), (image.Format, image.Width, image.Height));

        image.Dispose();
        Assert.Empty(FakeVulkan.Live);
        Assert.True(image.Image.IsNull && image.Memory.IsNull);
        image.Dispose();
        Assert.Empty(FakeVulkan.Errors);
    }

    [Theory]
    [InlineData(1, "vkCreateImage")]
    [InlineData(2, "vkAllocateMemory")]
    [InlineData(3, "vkBindImageMemory")]
    public void An_image_that_cannot_be_completed_leaves_nothing_behind(int step, string call)
    {
        var device = FakeVulkan.NewDevice();
        var info = ImageInfo();
        FakeVulkan.FailAt = step;
        FakeVulkan.FailWith = VkResult.ErrorOutOfDeviceMemory;

        VulkanException? thrown = null;
        try
        {
            DeviceImage.Create(device, &info).Dispose();
        }
        catch (VulkanException e)
        {
            thrown = e;
        }

        Assert.NotNull(thrown);
        Assert.Equal((VkResult.ErrorOutOfDeviceMemory, call), (thrown.Result, thrown.Call));
        Assert.Empty(FakeVulkan.Live);
        Assert.Empty(FakeVulkan.Errors);
    }

    [Fact]
    public void An_image_whose_memory_cannot_be_device_local_is_refused_and_destroyed()
    {
        var device = FakeVulkan.NewDevice();
        var info = ImageInfo();
        FakeVulkan.MemoryTypeBits = 0b100; // host-visible only

        VulkanException? thrown = null;
        try
        {
            DeviceImage.Create(device, &info).Dispose();
        }
        catch (VulkanException e)
        {
            thrown = e;
        }

        Assert.NotNull(thrown);
        Assert.Equal(nameof(ChainDevice.FindMemoryType), thrown.Call);
        Assert.Empty(FakeVulkan.Live);
    }

    [Fact]
    public void Only_2D_images_are_made()
    {
        var device = FakeVulkan.NewDevice();
        var info = ImageInfo();
        info.imageType = VkImageType.Image3D;

        var refused = false;
        try
        {
            DeviceImage.Create(device, &info).Dispose();
        }
        catch (ArgumentException)
        {
            refused = true;
        }

        Assert.True(refused);
        Assert.Equal(0, FakeVulkan.Calls);
    }

    [Fact]
    public void The_first_memory_type_with_every_wanted_property_is_chosen()
    {
        var device = FakeVulkan.NewDevice(); // 0: local and host-visible, 1: local, 2: host-visible
        const VkMemoryPropertyFlags Host = VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent;

        Assert.Equal(0u, device.FindMemoryType(0b111, VkMemoryPropertyFlags.DeviceLocal));
        Assert.Equal(1u, device.FindMemoryType(0b110, VkMemoryPropertyFlags.DeviceLocal));
        Assert.Equal(2u, device.FindMemoryType(0b110, Host));
        Assert.Equal(0u, device.FindMemoryType(0b111, Host | VkMemoryPropertyFlags.DeviceLocal));
        Assert.Equal(1u, device.FindMemoryType(0b010, 0));

        // Bits beyond the types the device has are not types.
        Assert.Throws<VulkanException>(() => device.FindMemoryType(0xFFFFFFF8, 0));
        Assert.Throws<VulkanException>(() => device.FindMemoryType(0b010, Host));
        Assert.Throws<VulkanException>(() => device.FindMemoryType(0, VkMemoryPropertyFlags.DeviceLocal));
        Assert.Throws<VulkanException>(() => device.FindMemoryType(0b111, VkMemoryPropertyFlags.HostCached));
        Assert.Equal(0, FakeVulkan.Calls);
    }

    private static VkImageCreateInfo ImageInfo() => new()
    {
        flags = VkImageCreateFlags.MutableFormat,
        imageType = VkImageType.Image2D,
        format = VkFormat.B8G8R8A8Srgb,
        extent = new VkExtent3D(640, 360, 1),
        mipLevels = 1,
        arrayLayers = 1,
        samples = VkSampleCountFlags.Count1,
        tiling = VkImageTiling.Optimal,
        usage = VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.Sampled,
        sharingMode = VkSharingMode.Exclusive,
        initialLayout = VkImageLayout.Undefined,
    };
}

/// <summary>The tests on the made-up device share its static state and run one at a time. They need no GPU.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class FakeDeviceDefinition
{
    public const string Name = "Fake device (serial)";
}
