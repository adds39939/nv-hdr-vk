using System.Runtime.InteropServices;
using NvHdrVk.Core.Color;
using NvHdrVk.Vulkan;
using NvHdrVk.Vulkan.Tests.Support;
using Vortice.Vulkan;

namespace NvHdrVk.Pipeline.Tests;

/// <summary>
/// Drawing over images nothing converts, as the layer does for a swapchain it left as the game asked: a submission
/// of its own before each present, which waits on what the present was to wait on and is waited on by the present.
/// Under the validation layer with synchronisation checks.
/// </summary>
[Collection(GpuSerialDefinition.Name)]
[Trait("Category", "Gpu")]
public unsafe class OverlayBindingTests(GpuFixture fixture) : GpuTest(fixture)
{
    private const int Width = 128;
    private const int Height = 72;
    private const ulong Wait = 5_000_000_000;

    private static int _loaderDataCalls;

    /// <summary>Stands for the menu: fills the whole image with one colour that says which frame it was, or draws nothing.</summary>
    private sealed class Flood(VulkanRig rig, DeviceImage[] images) : IFrameOverlay
    {
        public bool Draws { get; set; } = true;

        public uint Red { get; set; } = 100;

        public List<int> Asked { get; } = [];

        public bool Record(VkCommandBuffer commands, int image)
        {
            Asked.Add(image);
            if (!Draws)
            {
                return false;
            }

            var target = images[image].Image;
            rig.Transition(commands, target, VkImageLayout.TransferSrcOptimal, VkImageLayout.TransferDstOptimal);
            var value = new VkClearColorValue(Red / 1023f, 200 / 1023f, 300 / 1023f, 1f);
            var range = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1);
            rig.D.CmdClearColorImage(commands, target, VkImageLayout.TransferDstOptimal, &value, 1, &range);
            rig.Transition(commands, target, VkImageLayout.TransferDstOptimal, VkImageLayout.TransferSrcOptimal);
            return true;
        }
    }

    /// <summary>The game's pictures, as they are when it presents them: drawn, and in the layout they are shown in.</summary>
    private DeviceImage[] Images(int count)
    {
        var images = new DeviceImage[count];
        for (var i = 0; i < count; i++)
        {
            images[i] = Rig.CreateDestination(Width, Height);
            Rig.Fill(images[i], 1, 2, 3, 3);
        }

        return images;
    }

    /// <summary>Stands for the present: waits on the semaphore a drawing signals.</summary>
    private static void Consume(VulkanRig rig, VkSemaphore done)
    {
        var stage = VkPipelineStageFlags.AllCommands;
        var submit = new VkSubmitInfo { waitSemaphoreCount = 1, pWaitSemaphores = &done, pWaitDstStageMask = &stage };
        VulkanRig.Check(rig.D.QueueSubmit(rig.Queue, 1, &submit, default), "vkQueueSubmit");
    }

    /// <summary>Stands for the game: a semaphore its drawing signals, which the present was to wait on.</summary>
    private static VkSemaphore Signalled(VulkanRig rig)
    {
        var info = new VkSemaphoreCreateInfo();
        VkSemaphore semaphore;
        VulkanRig.Check(rig.D.CreateSemaphore(rig.Device.Handle, &info, null, &semaphore), "vkCreateSemaphore");
        var submit = new VkSubmitInfo { signalSemaphoreCount = 1, pSignalSemaphores = &semaphore };
        VulkanRig.Check(rig.D.QueueSubmit(rig.Queue, 1, &submit, default), "vkQueueSubmit");
        return semaphore;
    }

    private static void Dispose(VulkanRig rig, OverlayBinding binding, DeviceImage[] images)
    {
        Assert.True(binding.WaitIdle(Wait));
        rig.WaitIdle();
        binding.Dispose();
        foreach (var image in images)
        {
            image.Dispose();
        }
    }

    [Fact]
    public void What_an_overlay_records_is_drawn_over_the_image_after_what_the_present_was_to_wait_on()
    {
        var rig = Rig;
        var images = Images(3);
        var flood = new Flood(rig, images);
        var binding = OverlayBinding.Create(new HdrPipeline(rig.Device, default), 3, [rig.QueueFamily]);
        Assert.Equal(3, binding.ImageCount);
        Assert.True(binding.OverlaysFinished());
        Assert.True(binding.WaitIdle(0));

        // Image after image, round and round: each drawn over once a frame, its buffer recorded over when its turn
        // comes again, with and without something of the game's to wait on.
        var games = new List<VkSemaphore>();
        var waits = stackalloc VkSemaphore[2];
        for (var frame = 0; frame < 12; frame++)
        {
            var image = (uint)(frame % 3);
            flood.Red = (uint)(100 + frame);
            VkSemaphore done;
            if ((frame & 1) == 0)
            {
                waits[0] = Signalled(rig);
                waits[1] = Signalled(rig);
                games.Add(waits[0]);
                games.Add(waits[1]);
                Assert.True(binding.TryDraw(rig.Queue, rig.QueueFamily, image, 2, waits, flood, out done));
            }
            else
            {
                Assert.True(binding.TryDraw(rig.Queue, rig.QueueFamily, image, 0, null, flood, out done));
            }

            Assert.NotEqual(0UL, done.Handle);
            Consume(rig, done);
        }

        Assert.True(binding.WaitIdle(Wait));
        Assert.True(binding.OverlaysFinished());
        Assert.Equal(12, binding.Overlays);
        Assert.Equal([0, 1, 2, 0, 1, 2, 0, 1, 2, 0, 1, 2], flood.Asked);
        for (var image = 0; image < 3; image++)
        {
            var last = Rgb10A2.Pack((uint)(109 + image), 200, 300);
            Assert.All(rig.Read(images[image]), pixel => Assert.Equal(last, pixel));
        }

        Dispose(rig, binding, images);
        foreach (var semaphore in games)
        {
            rig.D.DestroySemaphore(rig.Device.Handle, semaphore, null);
        }
    }

    /// <summary>
    /// When the overlay has nothing to draw, or the frame cannot be drawn over, nothing is submitted and what the
    /// present was to wait on has not been waited on: the caller presents as it would have.
    /// </summary>
    [Fact]
    public void Nothing_is_submitted_when_there_is_nothing_to_draw_or_it_cannot_be_drawn()
    {
        var rig = Rig;
        var images = Images(2);
        var flood = new Flood(rig, images) { Draws = false };
        var pipeline = new HdrPipeline(rig.Device, default);
        Assert.Throws<ArgumentException>(() => OverlayBinding.Create(pipeline, 2, []));
        Assert.Throws<ArgumentOutOfRangeException>(() => OverlayBinding.Create(pipeline, 0, [rig.QueueFamily]));
        Assert.Throws<ArgumentOutOfRangeException>(() => OverlayBinding.Create(pipeline, 257, [rig.QueueFamily]));
        Assert.Throws<ArgumentNullException>(() => OverlayBinding.Create(null!, 2, [rig.QueueFamily]));

        var binding = OverlayBinding.Create(pipeline, 2, [rig.QueueFamily]);
        var games = Signalled(rig);
        for (var frame = 0; frame < 4; frame++)
        {
            Assert.False(binding.TryDraw(rig.Queue, rig.QueueFamily, (uint)(frame & 1), 1, &games, flood, out var none));
            Assert.Equal(0UL, none.Handle);
        }

        Assert.Equal(4, flood.Asked.Count);
        flood.Draws = true;
        Assert.False(binding.TryDraw(rig.Queue, rig.QueueFamily, 2, 1, &games, flood, out _));
        Assert.False(binding.TryDraw(rig.Queue, rig.QueueFamily + 1, 0, 1, &games, flood, out _));
        Assert.Equal(4, flood.Asked.Count);
        Assert.Equal(0, binding.Overlays);
        Assert.True(binding.OverlaysFinished());

        // The game's semaphore is still signalled and still the present's to wait on: here a drawing that does.
        Assert.True(binding.TryDraw(rig.Queue, rig.QueueFamily, 1, 1, &games, flood, out var done));
        Consume(rig, done);
        Assert.True(binding.WaitIdle(Wait));
        Assert.Equal(1, binding.Overlays);
        Assert.All(rig.Read(images[1]), pixel => Assert.Equal(Rgb10A2.Pack(100, 200, 300), pixel));

        Dispose(rig, binding, images);
        Assert.False(binding.TryDraw(rig.Queue, rig.QueueFamily, 0, 0, null, flood, out _));
        Assert.True(binding.OverlaysFinished());
        Assert.True(binding.WaitIdle(Wait));
        binding.Dispose();
        rig.D.DestroySemaphore(rig.Device.Handle, games, null);
    }

    /// <summary>More semaphores than were allowed for at first: the present of a game may wait on any number.</summary>
    [Fact]
    public void A_frame_may_wait_on_many_semaphores()
    {
        var rig = Rig;
        var images = Images(1);
        var flood = new Flood(rig, images);
        var binding = OverlayBinding.Create(new HdrPipeline(rig.Device, default), 1, [rig.QueueFamily]);
        var games = new VkSemaphore[40];
        for (var i = 0; i < games.Length; i++)
        {
            games[i] = Signalled(rig);
        }

        fixed (VkSemaphore* waits = games)
        {
            Assert.True(binding.TryDraw(rig.Queue, rig.QueueFamily, 0, (uint)games.Length, waits, flood, out var done));
            Consume(rig, done);
        }

        Dispose(rig, binding, images);
        foreach (var semaphore in games)
        {
            rig.D.DestroySemaphore(rig.Device.Handle, semaphore, null);
        }
    }

    [UnmanagedCallersOnly]
    private static VkResult CountLoaderData(VkDevice device, void* handle)
    {
        if (handle != null)
        {
            _loaderDataCalls++;
        }

        return VkResult.Success;
    }

    /// <summary>Inside a layer every command buffer allocated down the chain has to be shown to the loader before it is used.</summary>
    [Fact]
    public void Every_command_buffer_is_passed_through_the_loaders_callback_when_there_is_one()
    {
        var rig = Rig;
        var images = Images(3);
        _loaderDataCalls = 0;
        var binding = OverlayBinding.Create(new HdrPipeline(rig.Device, new HdrPipelineOptions { SetLoaderData = &CountLoaderData }), 3, [rig.QueueFamily]);
        Assert.Equal(3, _loaderDataCalls);
        Assert.True(binding.TryDraw(rig.Queue, rig.QueueFamily, 2, 0, null, new Flood(rig, images), out var done));
        Consume(rig, done);
        Dispose(rig, binding, images);
    }

    /// <summary>
    /// The layer cannot ask whether the present that waited on the last drawing has finished, so it takes the
    /// semaphores and destroys them later; nothing more is drawn, and the rest goes when the GPU is finished.
    /// </summary>
    [Fact]
    public void The_semaphores_can_be_taken_and_outlive_it()
    {
        var rig = Rig;
        var images = Images(3);
        var flood = new Flood(rig, images);
        var binding = OverlayBinding.Create(new HdrPipeline(rig.Device, default), 3, [rig.QueueFamily]);
        Assert.True(binding.TryDraw(rig.Queue, rig.QueueFamily, 1, 0, null, flood, out var last));

        Assert.Equal(0, binding.DetachSemaphores(new VkSemaphore[2]));
        var taken = new VkSemaphore[3];
        Assert.Equal(3, binding.DetachSemaphores(taken));
        Assert.Equal(3, taken.Select(s => s.Handle).Where(h => h != 0).Distinct().Count());
        Assert.Contains(last, taken);
        Assert.Equal(0, binding.DetachSemaphores(new VkSemaphore[3]));
        Assert.False(binding.TryDraw(rig.Queue, rig.QueueFamily, 0, 0, null, flood, out _));

        Assert.True(binding.WaitIdle(Wait));
        binding.Dispose();
        Consume(rig, last);
        rig.WaitIdle();
        foreach (var semaphore in taken)
        {
            rig.D.DestroySemaphore(rig.Device.Handle, semaphore, null);
        }

        foreach (var image in images)
        {
            image.Dispose();
        }
    }

    /// <summary>One after another, as the menu moves from swapchain to swapchain: nothing is left on the device.</summary>
    [Fact]
    public void They_come_and_go_and_leave_nothing_on_the_device()
    {
        var rig = Rig;
        var images = Images(2);
        var flood = new Flood(rig, images);
        var pipeline = new HdrPipeline(rig.Device, default);
        for (var round = 0; round < 40; round++)
        {
            var binding = OverlayBinding.Create(pipeline, 2, [rig.QueueFamily]);
            Assert.True(binding.TryDraw(rig.Queue, rig.QueueFamily, (uint)(round & 1), 0, null, flood, out var done));
            Consume(rig, done);
            Assert.True(binding.WaitIdle(Wait));
            rig.WaitIdle();
            binding.Dispose();
        }

        foreach (var image in images)
        {
            image.Dispose();
        }
    }

    /// <summary>A frame drawn over, steadily: nothing is allocated.</summary>
    [Fact]
    public void Drawing_allocates_nothing()
    {
        var rig = Rig;
        var images = Images(3);
        var flood = new Flood(rig, images);
        var binding = OverlayBinding.Create(new HdrPipeline(rig.Device, default), 3, [rig.QueueFamily]);
        flood.Asked.Capacity = 4096;
        for (var frame = 0; frame < 30; frame++)
        {
            Assert.True(binding.TryDraw(rig.Queue, rig.QueueFamily, (uint)(frame % 3), 0, null, flood, out var done));
            Consume(rig, done);
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        var drawn = 0;
        for (var frame = 0; frame < 3000; frame++)
        {
            if (binding.TryDraw(rig.Queue, rig.QueueFamily, (uint)(frame % 3), 0, null, flood, out var done))
            {
                drawn++;
                Consume(rig, done);
            }

            _ = binding.OverlaysFinished();
        }

        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(3000, drawn);
        Assert.Equal(0, allocated);
        Dispose(rig, binding, images);
    }
}
