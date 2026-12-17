using NvHdrVk.Core.Conversion;
using NvHdrVk.Core.Settings;
using NvHdrVk.Core.TrueHdr;
using NvHdrVk.Tests.Shared;
using NvHdrVk.Vulkan.Tests.Support;
using NvVkCommon.Vulkan.Interop;
using Vortice.Vulkan;

namespace NvHdrVk.Layer.Tests;

/// <summary>
/// TrueHDR's table in the layer with no GPU and no SDK: the made-up device below, a table file of made-up numbers in
/// a cache directory of the test's own, and the helper's work done when the test says so
/// (<see cref="TableWorker.Threadless"/>), so that what happens at a present and what happens off it can be told
/// apart: a present asks, submits and switches; it never reads a file or makes a texture.
/// <para>
/// The pictures are not here: TrueHdrSwapchainTests has them, on a display, and the pipeline's TableTests on any GPU.
/// </para>
/// </summary>
[Collection(LayerSerialDefinition.Name)]
public sealed unsafe class TablePresentTests : IDisposable
{
    private const string Surface = "VK_KHR_surface";
    private const string WaylandSurface = "VK_KHR_wayland_surface";
    private const string Swapchain = "VK_KHR_swapchain";

    private static readonly uint[] Table = MakeTable();

    private readonly string _directory = Path.Combine(IsolatedSettings.Directory, "tables-" + Guid.NewGuid().ToString("N"));
    private readonly Dictionary<string, string?> _environment;
    private readonly LoaderSession _loader = new();
    private readonly ulong _surface;
    private readonly List<ulong> _games = [];

    public TablePresentTests()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "the layer is Linux's");
        Directory.CreateDirectory(_directory);
        _environment = new()
        {
            ["XDG_CACHE_HOME"] = Path.Combine(_directory, "cache"),
            ["XDG_STATE_HOME"] = Path.Combine(_directory, "state"),
        };

        FakeChain.Reset();
        FakeVulkan.Reset();
        FakeChain.DeviceBelow = true;
        FakeChain.SurfaceFormats =
        [
            new VkSurfaceFormatKHR { format = VkFormat.B8G8R8A8Srgb, colorSpace = VkColorSpaceKHR.SrgbNonLinear },
            new VkSurfaceFormatKHR { format = VkFormat.A2B10G10R10UnormPack32, colorSpace = VkColorSpaceKHR.Hdr10St2084EXT },
        ];
        FakeChain.DeviceExtensionsOffered = [Swapchain, "VK_EXT_hdr_metadata", "VK_KHR_image_format_list"];
        Assert.Equal(VkResult.Success, _loader.CreateInstance(true, Surface, WaylandSurface));
        _surface = _loader.CreateWaylandSurface(0x1111, 0x2222);
    }

    public void Dispose()
    {
        _loader.Dispose();
        FakeChain.Reset();
        FakeVulkan.Reset();
        LayerLog.Flush();

        // Back to the test process's own (isolated) directories for whatever runs next.
        LayerRuntime.Start(Environment.GetEnvironmentVariable, null);
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private DeviceState Device => LayerState.Devices.Find(DispatchKey.Of(_loader.Device))!;

    private DeviceTables Tables => Device.Resources!.Tables;

    private VkQueue Queue => new(_loader.Queue);

    private string[] Log
    {
        get
        {
            LayerLog.Flush();
            var file = Path.Combine(_directory, "state", "nv-hdr-vk", LayerLog.FileName);
            return File.Exists(file) ? File.ReadAllLines(file) : [];
        }
    }

    private static uint[] MakeTable()
    {
        var table = new uint[TrueHdrTableFile.Entries];
        for (var i = 0; i < table.Length; i++)
        {
            table[i] = ((uint)i * 2654435761u) | 0xC0000000u;
        }

        return table;
    }

    /// <summary>The layer starts with this test's environment, then a device with a converted swapchain on it.</summary>
    private ulong Start(params ReadOnlySpan<(string Name, string? Value)> variables)
    {
        foreach (var (name, value) in variables)
        {
            _environment[name] = value;
        }

        LayerLog.Flush();
        LayerRuntime.Start(_environment.GetValueOrDefault, "/games/a game/game");
        Assert.Equal(VkResult.Success, _loader.CreateDevice(queues: 2, extensions: [Swapchain]));
        var asked = new VkSwapchainCreateInfoKHR
        {
            surface = new VkSurfaceKHR(_surface),
            minImageCount = 3,
            imageFormat = VkFormat.B8G8R8A8Srgb,
            imageColorSpace = VkColorSpaceKHR.SrgbNonLinear,
            imageExtent = new VkExtent2D(1920, 1080),
            imageArrayLayers = 1,
            imageUsage = VkImageUsageFlags.ColorAttachment,
            imageSharingMode = VkSharingMode.Exclusive,
            compositeAlpha = VkCompositeAlphaFlagsKHR.Opaque,
            presentMode = VkPresentModeKHR.Fifo,
        };
        Assert.Equal(VkResult.Success, _loader.CreateSwapchain(&asked, out var swapchain));
        Assert.True(ConversionRefusal.None == Device.LastDecision, $"{Device.LastDecision}: {Device.LastDetail}");
        return swapchain;
    }

    private string PathOf(in TrueHdrTableKey key) =>
        TrueHdrTableCache.PathFor(SettingsPaths.From(_environment.GetValueOrDefault, false), key)!;

    /// <summary>A table of made-up numbers in the cache, stamped with a file that is there and does not change.</summary>
    private string WriteTable(in TrueHdrTableKey key, string? path = null)
    {
        path ??= PathOf(key);
        var stamp = TableSdkStamp.Of(typeof(TablePresentTests).Assembly.Location, "made up for a test");
        Assert.NotNull(stamp);
        TrueHdrTableFile.Write(path, key, stamp.Value, Table);
        return path;
    }

    private string Script(string body)
    {
        var path = Path.Combine(_directory, "builder-" + Guid.NewGuid().ToString("N") + ".sh");
        File.WriteAllText(path, "#!/bin/sh\nall=\"$*\"\nout=\nwhile [ $# -gt 0 ]; do if [ \"$1\" = \"--out\" ]; then out=$2; fi; shift; done\n" + body + "\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        return path;
    }

    private VkResult Present(uint image, ulong swapchain)
    {
        var handle = new VkSwapchainKHR(swapchain);
        var games = FakeVulkan.NewSignalledSemaphore();
        var present = new VkPresentInfoKHR { waitSemaphoreCount = 1, pWaitSemaphores = &games, swapchainCount = 1, pSwapchains = &handle, pImageIndices = &image };
        var result = _loader.Present(Queue, &present);
        _games.Add(games.Handle);
        return result;
    }

    private SwapchainBindingView View(ulong swapchain)
    {
        var state = Device.Swapchains.Find((nint)swapchain);
        Assert.NotNull(state);
        return new SwapchainBindingView(state.Binding.Table is not null, ReferenceEquals(state.Binding.Table, Tables.Current), state.Binding.TableSwitches);
    }

    /// <summary>Rounds of the helper's work until <paramref name="done"/>, for as long as a builder may take.</summary>
    private static void WorkUntil(Func<bool> done, string what)
    {
        var deadline = Environment.TickCount64 + 20_000;
        while (!done())
        {
            Assert.True(Environment.TickCount64 < deadline, $"after 20 s still not: {what}");
            TableWorker.RunOnce();
            Thread.Sleep(5);
        }
    }

    /// <summary>The device goes, and with it everything the layer made on it: what is alive after is the game's own semaphores, which this test made.</summary>
    private void DestroyDeviceLeavingNothing()
    {
        _loader.DestroyDevice();
        Assert.Equal(_games.Select(_ => "semaphore"), FakeVulkan.Live);
        Assert.Empty(FakeVulkan.Errors);
    }

    /// <summary>
    /// A round of the helper's work, after which it has (or has not) something of this device's to wait for. Not what
    /// <see cref="TableWorker.RunOnce"/> returns: that is true also while a builder a test before this one started is
    /// still to be reaped.
    /// </summary>
    private static void Idle(DeviceTables tables, bool idle)
    {
        TableWorker.RunOnce();
        Assert.Equal(idle, !tables.IsBusy);
    }

    private static int Count(string kind) => FakeVulkan.Live.Count(k => k == kind);

    private sealed record SwapchainBindingView(bool HasTable, bool IsCurrent, long Switches);

    [Fact]
    public void A_table_in_the_cache_is_read_off_the_present_uploaded_on_the_presenting_queue_and_then_used()
    {
        WriteTable(TrueHdrTableKey.Of(HdrSettings.Default));
        var swapchain = Start();
        var tables = Tables;
        Assert.True(tables.Supported);

        // Nothing happens before the game presents: nobody has asked.
        Idle(tables, true);
        var (buffers, images) = (Count("buffer"), Count("image"));
        FakeVulkan.Submissions.Clear();

        // The first present asks and goes on showing SDR inside HDR. No file is read and nothing is made at a present.
        Assert.Equal(FakeChain.PresentResult, Present(0, swapchain));
        Assert.False(tables.HasPrepared);
        Assert.Equal((buffers, images), (Count("buffer"), Count("image")));
        Assert.Single(FakeVulkan.Submissions);
        Assert.Equal(new SwapchainBindingView(false, false, 0), View(swapchain) with { IsCurrent = false });

        // The helper reads the file into staging memory and makes the texture. It submits nothing: it has no queue.
        TableWorker.RunOnce();
        Assert.True(tables.HasPrepared);
        Assert.Equal((buffers + 1, images + 1), (Count("buffer"), Count("image")));
        Assert.Single(FakeVulkan.Submissions);
        Assert.Null(tables.Current);

        // The next present submits the copy on its own queue, before its conversion. The made-up device has executed
        // it at once, so this very present is looked up in the table.
        Assert.Equal(FakeChain.PresentResult, Present(1, swapchain));
        Assert.Equal(3, FakeVulkan.Submissions.Count);
        var upload = FakeVulkan.Submissions[1];
        Assert.Equal(((ulong)_loader.Queue, 1, true), (upload.Queue, upload.CommandBuffers, upload.HasFence));
        Assert.Empty(upload.Waits);
        Assert.Empty(upload.Signals);
        Assert.Equal([_games[^1]], FakeVulkan.Submissions[2].Waits);
        Assert.NotNull(tables.Current);
        Assert.Equal(new SwapchainBindingView(true, true, 1), View(swapchain));
        Assert.Equal(1, tables.TablesUsed);

        // The staging memory goes off the present too.
        Assert.Equal(buffers + 1, Count("buffer"));
        TableWorker.RunOnce();
        Assert.Equal((buffers, images + 1), (Count("buffer"), Count("image")));

        // From here a present is what it was: one submission, and nothing asked of the helper.
        foreach (var image in (uint[])[2, 0, 1, 2, 0])
        {
            Assert.Equal(FakeChain.PresentResult, Present(image, swapchain));
        }

        Assert.Equal(8, FakeVulkan.Submissions.Count);
        Assert.Equal(1, View(swapchain).Switches);
        Idle(tables, true);
        Assert.Empty(FakeVulkan.Signalled);

        var log = Log;
        Assert.Contains(log, l => l.Contains("truehdr-p1000-m50-c100-s100.tbl read from the cache", StringComparison.Ordinal));
        Assert.Contains(log, l => l.Contains("swapchain 1: converted by TrueHDR from present 2", StringComparison.Ordinal));
        Assert.DoesNotContain(log, l => l.Contains(" warn ", StringComparison.Ordinal));

        DestroyDeviceLeavingNothing();
    }

    [Fact]
    public void With_no_table_and_no_builder_SDR_is_shown_inside_HDR_and_the_log_says_why_once()
    {
        var swapchain = Start();
        var tables = Tables;
        for (var i = 0u; i < 6; i++)
        {
            Assert.Equal(FakeChain.PresentResult, Present(i % 3, swapchain));
            Idle(tables, true);
        }

        Assert.Equal((0, 1), (tables.TablesUsed, tables.TableFailures));
        Assert.False(tables.HasPrepared);
        Assert.False(View(swapchain).HasTable);
        // Said once, in two lines: what happens, and why.
        var warnings = Log.Where(l => l.Contains(" warn ", StringComparison.Ordinal)).ToArray();
        Assert.Equal(2, warnings.Length);
        Assert.EndsWith($"device {Device.Number}: no TrueHDR table for truehdr-p1000-m50-c100-s100.tbl: SDR is shown inside HDR instead", warnings[0], StringComparison.Ordinal);
        Assert.EndsWith("truehdr-p1000-m50-c100-s100.tbl is not in the cache (Missing: there is no such file) and no nvhdr is beside the layer to build it: run nvhdr install", warnings[1], StringComparison.Ordinal);

        DestroyDeviceLeavingNothing();
    }

    /// <summary>
    /// A card with no memory left for the table (64 MiB and its staging copy): whichever of the table's objects
    /// cannot be made, what was made for it is destroyed, the log says why once, and SDR goes on being shown inside HDR.
    /// </summary>
    [Fact]
    public void A_table_the_gpu_has_no_memory_for_leaves_SDR_inside_HDR_and_nothing_behind()
    {
        WriteTable(TrueHdrTableKey.Of(HdrSettings.Default));
        var swapchain = Start();
        var tables = Tables;
        Assert.Equal(FakeChain.PresentResult, Present(0, swapchain));
        var live = FakeVulkan.Live.Length;

        // The first thing the table needs of the device, off the present, fails.
        FakeVulkan.FailWith = VkResult.ErrorOutOfDeviceMemory;
        FakeVulkan.FailAt = FakeVulkan.FallibleCalls + 1;
        TableWorker.RunOnce();
        Assert.NotNull(FakeVulkan.Failed);
        Assert.False(tables.HasPrepared);
        Assert.Equal((0, 1), (tables.TablesUsed, tables.TableFailures));
        Assert.Equal(live, FakeVulkan.Live.Length);

        // And so does each thing after it, on a device of its own each time, until one gets through.
        var failedAt = new List<string> { FakeVulkan.Failed! };
        for (var step = 2; step < 40; step++)
        {
            DestroyDeviceLeavingNothing();
            swapchain = Start();
            tables = Tables;
            Assert.Equal(FakeChain.PresentResult, Present(0, swapchain));
            live = FakeVulkan.Live.Length;
            FakeVulkan.FailWith = VkResult.ErrorOutOfDeviceMemory;
            var failAt = FakeVulkan.FailAt = FakeVulkan.FallibleCalls + step;
            TableWorker.RunOnce();
            if (FakeVulkan.FallibleCalls < failAt)
            {
                // The table took fewer calls than that: it is ready.
                Assert.True(tables.HasPrepared);
                FakeVulkan.FailAt = 0;
                break;
            }

            failedAt.Add(FakeVulkan.Failed!);
            Assert.False(tables.HasPrepared);
            Assert.Equal((0, 1), (tables.TablesUsed, tables.TableFailures));
            Assert.Equal(live, FakeVulkan.Live.Length);

            // The game's frames are SDR inside HDR, and the table is not asked for again and again.
            FakeVulkan.Submissions.Clear();
            for (var i = 0u; i < 3; i++)
            {
                Assert.Equal(FakeChain.PresentResult, Present(i, swapchain));
                TableWorker.RunOnce();
            }

            Assert.Equal(3, FakeVulkan.Submissions.Count);
            Assert.False(View(swapchain).HasTable);
            Assert.Equal(1, tables.TableFailures);
            Assert.Contains(Log, l => l.Contains(" warn ", StringComparison.Ordinal) && l.Contains("no TrueHDR table for", StringComparison.Ordinal) && l.Contains("SDR is shown inside HDR instead", StringComparison.Ordinal));
            Assert.Contains(Log, l => l.Contains(" warn ", StringComparison.Ordinal) && l.Contains("ErrorOutOfDeviceMemory", StringComparison.Ordinal));
        }

        // The image, its memory, its view, the staging buffer and its memory at the least.
        Assert.True(failedAt.Count >= 4, string.Join(", ", failedAt));
        Assert.Contains("vkAllocateMemory", failedAt);
        DestroyDeviceLeavingNothing();
    }

    [Fact]
    public void An_upload_the_queue_refuses_leaves_SDR_inside_HDR_and_is_not_tried_again()
    {
        WriteTable(TrueHdrTableKey.Of(HdrSettings.Default));
        var swapchain = Start();
        var tables = Tables;
        Assert.Equal(FakeChain.PresentResult, Present(0, swapchain));
        TableWorker.RunOnce();
        Assert.True(tables.HasPrepared);
        var images = Count("image");

        FakeVulkan.FailWith = VkResult.ErrorOutOfDeviceMemory;
        FakeVulkan.FailAt = FakeVulkan.FallibleCalls + 1;
        FakeVulkan.Submissions.Clear();
        Assert.Equal(FakeChain.PresentResult, Present(1, swapchain));
        Assert.Equal("vkQueueSubmit", FakeVulkan.Failed);

        // The game's frame was shown inside HDR as SDR and presented all the same.
        Assert.Single(FakeVulkan.Submissions);
        Assert.False(View(swapchain).HasTable);
        Assert.Equal((0, 1), (tables.TablesUsed, tables.TableFailures));

        // What was made for it is destroyed off the present, and nothing is asked for again.
        Assert.Equal(images, Count("image"));
        TableWorker.RunOnce();
        Assert.Equal(images - 1, Count("image"));
        for (var i = 0u; i < 4; i++)
        {
            Assert.Equal(FakeChain.PresentResult, Present(i % 3, swapchain));
            Idle(tables, true);
            Assert.False(tables.HasPrepared);
        }

        Assert.Contains(Log, l => l.Contains(" warn ", StringComparison.Ordinal) && l.Contains("the TrueHDR table could not be uploaded", StringComparison.Ordinal));
        DestroyDeviceLeavingNothing();
    }

    /// <summary>A game may end at any moment of a table's way to the GPU; whatever exists then is destroyed with the device.</summary>
    [Theory]
    [InlineData("asked")]
    [InlineData("prepared")]
    [InlineData("executing")]
    [InlineData("in use")]
    public void A_device_destroyed_at_any_point_of_a_tables_way_leaves_nothing_behind(string point)
    {
        WriteTable(TrueHdrTableKey.Of(HdrSettings.Default));
        var swapchain = Start();
        var tables = Tables;
        Assert.Equal(FakeChain.PresentResult, Present(0, swapchain));
        if (point != "asked")
        {
            TableWorker.RunOnce();
            Assert.True(tables.HasPrepared);
        }

        if (point == "executing")
        {
            // The GPU has not got to the copy yet: the table is not used, and the present is not held up for it.
            FakeVulkan.FenceStatus = VkResult.NotReady;
            Assert.Equal(FakeChain.PresentResult, Present(1, swapchain));
            Assert.Null(tables.Current);
            Assert.False(View(swapchain).HasTable);

            // It gets there while the game is shutting down.
            FakeVulkan.FenceStatus = VkResult.Success;
        }
        else if (point == "in use")
        {
            Assert.Equal(FakeChain.PresentResult, Present(1, swapchain));
            Assert.True(View(swapchain).HasTable);
        }

        DestroyDeviceLeavingNothing();

        // The helper has nothing left to do for a device that is gone, and does nothing on it.
        TableWorker.RunOnce();
        Assert.False(tables.IsBusy);
        Assert.Equal(_games.Select(_ => "semaphore"), FakeVulkan.Live);
        Assert.Empty(FakeVulkan.Errors);
    }

    [Fact]
    public void A_device_that_cannot_have_the_texture_never_asks_for_a_table()
    {
        WriteTable(TrueHdrTableKey.Of(HdrSettings.Default));
        FakeChain.Max3D = 128;
        var swapchain = Start();
        var tables = Tables;
        Assert.False(tables.Supported);
        for (var i = 0u; i < 4; i++)
        {
            Assert.Equal(FakeChain.PresentResult, Present(i % 3, swapchain));
            Idle(tables, true);
        }

        Assert.False(tables.HasPrepared);
        Assert.Equal((0, 0), (tables.TablesUsed, tables.TableFailures));
        Assert.False(View(swapchain).HasTable);
        Assert.Contains(Log, l => l.EndsWith($"device {Device.Number}: no TrueHDR on this device, which cannot have a 256x256x256 texture of the HDR10 format: SDR is shown inside HDR as it is", StringComparison.Ordinal));
        DestroyDeviceLeavingNothing();
    }

    /// <summary>
    /// The settings changing under a running game, as the menu will change them: the table in use stays in use until
    /// the next one is on the GPU, the one before is destroyed once nothing is drawn with it, and with conversion
    /// switched off the table is put down and kept for when it is switched on again.
    /// </summary>
    [Fact]
    public void A_change_of_settings_changes_the_table_between_frames_and_the_one_before_is_destroyed()
    {
        var first = TrueHdrTableKey.Of(HdrSettings.Default);
        var settings = HdrSettings.Default with { PeakNits = 1600, Saturation = 40 };
        WriteTable(first with { PeakNits = 1600 });
        WriteTable(TrueHdrTableKey.Of(settings));
        var swapchain = Start(("NV_HDR_VK_PEAK_NITS", "1600"));
        var tables = Tables;
        var started = LayerRuntime.Settings.Current.Value;

        // Until a table converts, the picture is SDR inside HDR, and the display is told of the paper white.
        Assert.Equal([203f], FakeVulkan.HdrMetadata);
        Assert.Equal(FakeChain.PresentResult, Present(0, swapchain));
        TableWorker.RunOnce();
        Assert.Equal(FakeChain.PresentResult, Present(1, swapchain));
        TableWorker.RunOnce();
        var one = tables.Current;
        Assert.NotNull(one);
        Assert.True(View(swapchain).IsCurrent);

        // The table puts white on the settings' peak, above the 1,000 nits TrueHDR itself writes too, and the display is told that.
        Assert.Equal([203f, 1600f], FakeVulkan.HdrMetadata);
        var images = Count("image");

        // More saturation is another table. The present that sees the change still shows the first.
        LayerRuntime.Settings.Publish(started with { Hdr = settings });
        Assert.Equal(FakeChain.PresentResult, Present(2, swapchain));
        Assert.Same(one, tables.Current);
        Assert.True(View(swapchain).IsCurrent);
        TableWorker.RunOnce();
        Assert.True(tables.HasPrepared);
        Assert.Equal(images + 1, Count("image"));

        Assert.Equal(FakeChain.PresentResult, Present(0, swapchain));
        var two = tables.Current;
        Assert.NotSame(one, two);
        Assert.Equal(new SwapchainBindingView(true, true, 2), View(swapchain));
        Assert.Equal(2, tables.TablesUsed);

        // The first table is let go of by the swapchain once nothing recorded with it is executing, then destroyed by the helper.
        Assert.Equal(FakeChain.PresentResult, Present(1, swapchain));
        TableWorker.RunOnce();
        Assert.Equal(images, Count("image"));
        Assert.Equal(0, one.Users);

        // Switched off: the table is put down, not destroyed, and the display is told of the paper white again.
        LayerRuntime.Settings.Publish(started with { Hdr = settings with { Enabled = false } });
        Assert.Equal(FakeChain.PresentResult, Present(2, swapchain));
        Assert.Equal(new SwapchainBindingView(false, false, 3), View(swapchain));
        Assert.Same(two, tables.Current);
        Assert.Equal([203f, 1600f, 203f], FakeVulkan.HdrMetadata);
        TableWorker.RunOnce();
        Assert.Equal(images, Count("image"));

        // And back: it is on the GPU still, so the very next present is TrueHDR's, with nothing read.
        LayerRuntime.Settings.Publish(started with { Hdr = settings });
        Assert.Equal(FakeChain.PresentResult, Present(0, swapchain));
        Assert.Equal(new SwapchainBindingView(true, true, 4), View(swapchain));
        Assert.Equal(2, tables.TablesUsed);
        Assert.False(tables.HasPrepared);

        // A change and a change back before the helper has done anything: what it then prepares is not wanted, and is
        // not uploaded.
        LayerRuntime.Settings.Publish(started);
        Assert.Equal(FakeChain.PresentResult, Present(1, swapchain));
        LayerRuntime.Settings.Publish(started with { Hdr = settings });
        Assert.Equal(FakeChain.PresentResult, Present(2, swapchain));
        TableWorker.RunOnce();
        Assert.True(tables.HasPrepared);
        FakeVulkan.Submissions.Clear();
        Assert.Equal(FakeChain.PresentResult, Present(0, swapchain));
        Assert.Single(FakeVulkan.Submissions);
        Assert.False(tables.HasPrepared);
        Assert.Same(two, tables.Current);
        TableWorker.RunOnce();
        Assert.Equal(images, Count("image"));

        // It is asked for again when the settings do come to it.
        LayerRuntime.Settings.Publish(started);
        Assert.Equal(FakeChain.PresentResult, Present(1, swapchain));
        TableWorker.RunOnce();
        Assert.True(tables.HasPrepared);
        Assert.Equal(FakeChain.PresentResult, Present(2, swapchain));
        Assert.NotSame(two, tables.Current);
        Assert.Equal(3, tables.TablesUsed);

        // A lower peak: until its table is in use the pictures still go up to the peak from before, and that is what
        // the display goes on being told.
        var lower = TrueHdrTableKey.Of(started.Hdr) with { PeakNits = 1200 };
        WriteTable(lower);
        FakeVulkan.HdrMetadata.Clear();
        var three = tables.Current;
        LayerRuntime.Settings.Publish(started with { Hdr = lower.ApplyTo(started.Hdr) });
        Assert.Equal(FakeChain.PresentResult, Present(0, swapchain));
        Assert.Same(three, tables.Current);
        Assert.Empty(FakeVulkan.HdrMetadata);
        TableWorker.RunOnce();
        Assert.Equal(FakeChain.PresentResult, Present(1, swapchain));
        Assert.NotSame(three, tables.Current);
        Assert.Equal([1200f], FakeVulkan.HdrMetadata);

        Assert.DoesNotContain(Log, l => l.Contains(" warn ", StringComparison.Ordinal));
        Assert.Empty(FakeVulkan.Signalled);
        DestroyDeviceLeavingNothing();
    }

    /// <summary>
    /// The builder is a program the layer starts and does not wait for: it is given the table's four numbers and where
    /// to put the file. Here a script stands in for it, so that this runs where there is no SDK.
    /// </summary>
    [Fact]
    public void A_table_that_is_not_in_the_cache_is_built_by_the_program_beside_the_layer_while_SDR_is_shown_inside_HDR()
    {
        var key = TrueHdrTableKey.Of(HdrSettings.Default);
        var made = WriteTable(key, Path.Combine(_directory, "made-elsewhere.tbl"));
        var arguments = Path.Combine(_directory, "arguments");
        var builder = Script($"echo \"$all\" > '{arguments}'\nmkdir -p \"$(dirname \"$out\")\"\ncp '{made}' \"$out.part\" && mv \"$out.part\" \"$out\"");
        var swapchain = Start((LayerRuntime.TableBuilderVariable, builder));
        var tables = Tables;
        Assert.Equal(builder, LayerRuntime.TableBuilder);

        Assert.Equal(FakeChain.PresentResult, Present(0, swapchain));
        Idle(tables, false);

        // The game goes on presenting, SDR inside HDR, while the helper waits for the file.
        var presents = 1u;
        WorkUntil(
            () =>
            {
                Assert.Equal(FakeChain.PresentResult, Present(presents++ % 3, swapchain));
                return tables.HasPrepared || tables.Current is not null;
            },
            "the builder's table read");
        Assert.Equal(FakeChain.PresentResult, Present(presents % 3, swapchain));
        Assert.True(View(swapchain).IsCurrent);
        Assert.Equal((1, 0), (tables.TablesUsed, tables.TableFailures));

        // The settle time went by before the builder was started, and the file is where the next game will find it.
        Assert.Equal($"build-table --peak 1000 --middle-grey 50 --contrast 0 --saturation 0 --out {PathOf(key)} --detach", File.ReadAllText(arguments).Trim());
        Assert.True(File.Exists(PathOf(key)));
        var log = Log;
        Assert.Contains(log, l => l.Contains("is not in the cache (Missing", StringComparison.Ordinal) && l.EndsWith("building it; SDR is shown inside HDR until it is ready", StringComparison.Ordinal));
        Assert.Contains(log, l => l.EndsWith($"the builder is {builder}", StringComparison.Ordinal));
        Assert.Contains(log, l => l.Contains("truehdr-p1000-m50-c100-s100.tbl built in ", StringComparison.Ordinal));
        Assert.DoesNotContain(log, l => l.Contains(" warn ", StringComparison.Ordinal));

        DestroyDeviceLeavingNothing();
    }

    /// <summary>Whatever the builder does wrong, the game is shown inside HDR as SDR and the log says what happened, once.</summary>
    [Theory]
    [InlineData("exit 3", "the builder exited with 3 and left no table")]
    [InlineData("kill -9 $$", "the builder was ended by a signal")]
    [InlineData("mkdir -p \"$(dirname \"$out\")\"; echo not a table > \"$out\"", "the builder's file cannot be used (")]
    [InlineData("mkdir -p \"$(dirname \"$out\")\"; echo 'the SDK is not where it was' > \"$out.failed\"; exit 3", "the builder said: the SDK is not where it was")]
    [InlineData("sleep 3", "the builder had not finished after 300 ms")]
    public void A_builder_that_fails_leaves_SDR_inside_HDR_and_says_so(string body, string expected)
    {
        var builder = Script(body);
        var swapchain = Start((LayerRuntime.TableBuilderVariable, builder), (LayerRuntime.TestBuilderTimeoutVariable, "300"));
        var tables = Tables;
        var presents = 0u;
        WorkUntil(
            () =>
            {
                Assert.Equal(FakeChain.PresentResult, Present(presents++ % 3, swapchain));
                return tables.TableFailures != 0;
            },
            "the builder's failure seen");

        for (var i = 0; i < 20; i++)
        {
            Assert.Equal(FakeChain.PresentResult, Present(presents++ % 3, swapchain));
            TableWorker.RunOnce();
        }

        Assert.Equal((0, 1), (tables.TablesUsed, tables.TableFailures));
        Assert.False(tables.HasPrepared);
        Assert.False(View(swapchain).HasTable);
        var warnings = Log.Where(l => l.Contains(" warn ", StringComparison.Ordinal) && l.Contains($"device {Device.Number}: ", StringComparison.Ordinal)).ToArray();
        Assert.Equal(2, warnings.Length);
        Assert.EndsWith("SDR is shown inside HDR instead", warnings[0], StringComparison.Ordinal);
        Assert.Contains(expected, warnings[1], StringComparison.Ordinal);

        DestroyDeviceLeavingNothing();
    }

    /// <summary>
    /// The builder's work is done by a process it starts and does not wait for, which holds the table's lock while it
    /// lives. One that is ended by NVIDIA's libraries (as in the Steam Runtime's container, before the builder gave
    /// them the <c>libcuda.so</c> they ask for) leaves no table, no reason and no exit code anyone reads: the lock,
    /// let go of, is what says so, well before the minute and more a builder is given.
    /// </summary>
    [Fact]
    public void A_builder_whose_work_ends_without_a_table_or_a_reason_is_not_waited_for_to_the_end()
    {
        var builder = Script("mkdir -p \"$(dirname \"$out\")\"\n: > \"$out.lock\"\nexit 0");
        var swapchain = Start((LayerRuntime.TableBuilderVariable, builder), (LayerRuntime.TestBuilderTimeoutVariable, "60000"));
        var tables = Tables;
        var presents = 0u;
        var started = Environment.TickCount64;
        WorkUntil(
            () =>
            {
                Assert.Equal(FakeChain.PresentResult, Present(presents++ % 3, swapchain));
                return tables.TableFailures != 0;
            },
            "the builder's end seen");

        Assert.InRange(Environment.TickCount64 - started, DeviceTables.WorkerGraceNs / 1_000_000, 15_000);
        Assert.Equal((0, 1), (tables.TablesUsed, tables.TableFailures));
        var warnings = Log.Where(l => l.Contains(" warn ", StringComparison.Ordinal) && l.Contains($"device {Device.Number}: ", StringComparison.Ordinal)).ToArray();
        Assert.Equal(2, warnings.Length);
        Assert.EndsWith("SDR is shown inside HDR instead", warnings[0], StringComparison.Ordinal);
        Assert.Contains("the builder ended and left neither a table nor a reason: it may have crashed", warnings[1], StringComparison.Ordinal);

        DestroyDeviceLeavingNothing();
    }

    /// <summary>A builder that is slow, and holds the lock as the real one does, is waited for: its table is used when it comes.</summary>
    [Fact]
    public void A_builder_whose_work_takes_longer_than_the_grace_is_waited_for_while_it_holds_the_lock()
    {
        var key = TrueHdrTableKey.Of(HdrSettings.Default);
        var made = WriteTable(key, Path.Combine(_directory, "made-elsewhere.tbl"));
        var seconds = DeviceTables.WorkerGraceNs / 1_000_000_000 + 3;
        var builder = Script(
            "mkdir -p \"$(dirname \"$out\")\"\n"
            + $"( flock 9; sleep {seconds}; cp '{made}' \"$out.part\" && mv \"$out.part\" \"$out\" ) 9> \"$out.lock\" > /dev/null 2>&1 &\n"
            + "exit 0");
        var swapchain = Start((LayerRuntime.TableBuilderVariable, builder), (LayerRuntime.TestBuilderTimeoutVariable, "60000"));
        var tables = Tables;
        var presents = 0u;
        WorkUntil(
            () =>
            {
                Assert.Equal(FakeChain.PresentResult, Present(presents++ % 3, swapchain));
                return tables.HasPrepared || tables.Current is not null || tables.TableFailures != 0;
            },
            "the builder's table read");
        Assert.Equal(FakeChain.PresentResult, Present(presents % 3, swapchain));
        Assert.Equal((1, 0), (tables.TablesUsed, tables.TableFailures));
        Assert.DoesNotContain(Log, l => l.Contains(" warn ", StringComparison.Ordinal) && l.Contains($"device {Device.Number}: ", StringComparison.Ordinal));

        DestroyDeviceLeavingNothing();
    }

    [Fact]
    public void A_builder_that_is_named_and_is_not_there_is_no_builder()
    {
        var swapchain = Start((LayerRuntime.TableBuilderVariable, Path.Combine(_directory, "no-such-program")));
        Assert.Null(LayerRuntime.TableBuilder);
        Assert.Equal(FakeChain.PresentResult, Present(0, swapchain));
        Idle(Tables, true);
        Assert.Equal(1, Tables.TableFailures);
        Assert.Contains(Log, l => l.EndsWith("truehdr: builder=none", StringComparison.Ordinal));
        Assert.Contains(Log, l => l.EndsWith($"truehdr: table=truehdr-p1000-m50-c100-s100.tbl cache={Path.Combine(_directory, "cache", "nv-hdr-vk", "tables")}", StringComparison.Ordinal));
    }

    /// <summary>
    /// After an update of the SDK every table in the cache is a file that is there and cannot be used, and it stays
    /// there until the builder puts the new one in its place. It is not the builder's file, and the builder is waited
    /// for.
    /// </summary>
    [Fact]
    public void A_file_in_the_cache_that_cannot_be_used_is_not_taken_for_the_one_the_builder_is_making()
    {
        var key = TrueHdrTableKey.Of(HdrSettings.Default);
        var made = WriteTable(key, Path.Combine(_directory, "made-elsewhere.tbl"));
        Directory.CreateDirectory(Path.GetDirectoryName(PathOf(key))!);
        File.WriteAllText(PathOf(key), "what an older version left here");
        File.SetLastWriteTimeUtc(PathOf(key), DateTime.UtcNow.AddDays(-3));

        // Many rounds of the helper's work go by while this builder is at it.
        var builder = Script($"sleep 0.4\ncp '{made}' \"$out.part\" && mv \"$out.part\" \"$out\"");
        var swapchain = Start((LayerRuntime.TableBuilderVariable, builder));
        var tables = Tables;
        var presents = 0u;
        WorkUntil(
            () =>
            {
                Assert.Equal(FakeChain.PresentResult, Present(presents++ % 3, swapchain));
                return tables.Current is not null || tables.TableFailures != 0;
            },
            "the builder's table in use");
        Assert.Equal((1, 0), (tables.TablesUsed, tables.TableFailures));
        Assert.True(View(swapchain).IsCurrent);
        var log = Log;
        Assert.Contains(log, l => l.Contains("is not in the cache (", StringComparison.Ordinal) && !l.Contains("(Missing", StringComparison.Ordinal) && l.EndsWith("building it; SDR is shown inside HDR until it is ready", StringComparison.Ordinal));
        Assert.Contains(log, l => l.Contains("truehdr-p1000-m50-c100-s100.tbl built in ", StringComparison.Ordinal));
        Assert.DoesNotContain(log, l => l.Contains(" warn ", StringComparison.Ordinal));
        DestroyDeviceLeavingNothing();
    }

    /// <summary>
    /// A table prepared for settings that have moved on is discarded at a present, and asked for again when they come
    /// back. Both can happen between two looks of the helper thread, which must not take the second ask for the one
    /// it has already answered.
    /// </summary>
    [Fact]
    public void A_table_discarded_and_asked_for_again_between_two_looks_of_the_helper_is_prepared_again()
    {
        var settings = HdrSettings.Default with { Saturation = 40 };
        WriteTable(TrueHdrTableKey.Of(HdrSettings.Default));
        WriteTable(TrueHdrTableKey.Of(settings));
        var swapchain = Start();
        var tables = Tables;
        var started = LayerRuntime.Settings.Current.Value;
        Assert.Equal(FakeChain.PresentResult, Present(0, swapchain));
        TableWorker.RunOnce();
        Assert.Equal(FakeChain.PresentResult, Present(1, swapchain));
        TableWorker.RunOnce();
        var one = tables.Current;
        Assert.NotNull(one);

        // Asked for and prepared; then not wanted, and discarded at the present that would have uploaded it.
        LayerRuntime.Settings.Publish(started with { Hdr = settings });
        Assert.Equal(FakeChain.PresentResult, Present(2, swapchain));
        TableWorker.RunOnce();
        Assert.True(tables.HasPrepared);
        LayerRuntime.Settings.Publish(started);
        Assert.Equal(FakeChain.PresentResult, Present(0, swapchain));
        Assert.False(tables.HasPrepared);

        // Wanted again before the helper has looked.
        LayerRuntime.Settings.Publish(started with { Hdr = settings });
        Assert.Equal(FakeChain.PresentResult, Present(1, swapchain));
        TableWorker.RunOnce();
        Assert.True(tables.HasPrepared);
        Assert.Equal(FakeChain.PresentResult, Present(2, swapchain));
        Assert.NotSame(one, tables.Current);
        Assert.True(View(swapchain).IsCurrent);
        Assert.Equal((2, 0), (tables.TablesUsed, tables.TableFailures));
        DestroyDeviceLeavingNothing();
    }

    /// <summary>
    /// The settings can move on while a table's upload is executing. The table that then arrives is not the one asked
    /// for any more: it is not shown, it and its staging memory are destroyed, and it is asked for again if the
    /// settings come back to it.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_table_that_arrives_after_the_settings_moved_on_is_not_used(bool switchedOff)
    {
        var settings = HdrSettings.Default with { Saturation = 40 };
        WriteTable(TrueHdrTableKey.Of(HdrSettings.Default));
        WriteTable(TrueHdrTableKey.Of(settings));
        var swapchain = Start();
        var tables = Tables;
        var started = LayerRuntime.Settings.Current.Value;
        Assert.Equal(FakeChain.PresentResult, Present(0, swapchain));
        TableWorker.RunOnce();
        Assert.Equal(FakeChain.PresentResult, Present(1, swapchain));
        TableWorker.RunOnce();
        var one = tables.Current;
        Assert.NotNull(one);
        var (images, buffers) = (Count("image"), Count("buffer"));

        // The second table's upload is submitted, and the GPU has not got to it when the settings change again.
        LayerRuntime.Settings.Publish(started with { Hdr = settings });
        Assert.Equal(FakeChain.PresentResult, Present(0, swapchain));
        TableWorker.RunOnce();
        Assert.True(tables.HasPrepared);

        // (An image that has not been converted yet: nothing of its own is waited for.)
        FakeVulkan.FenceStatus = VkResult.NotReady;
        Assert.Equal(FakeChain.PresentResult, Present(2, swapchain));
        Assert.False(tables.HasPrepared);
        Assert.Equal(images + 1, Count("image"));
        LayerRuntime.Settings.Publish(switchedOff ? started with { Hdr = started.Hdr with { Enabled = false } } : started);
        FakeVulkan.FenceStatus = VkResult.Success;

        // It arrives: the first table is still the device's, and what the second took is given back.
        Assert.Equal(FakeChain.PresentResult, Present(1, swapchain));
        Assert.Same(one, tables.Current);
        Assert.Equal(!switchedOff, View(swapchain).HasTable);
        Assert.Equal(1, tables.TablesUsed);
        TableWorker.RunOnce();
        Assert.Equal((images, buffers), (Count("image"), Count("buffer")));

        // And it is asked for again when the settings come back to it.
        LayerRuntime.Settings.Publish(started with { Hdr = settings });
        Assert.Equal(FakeChain.PresentResult, Present(2, swapchain));
        TableWorker.RunOnce();
        Assert.True(tables.HasPrepared);
        Assert.Equal(FakeChain.PresentResult, Present(0, swapchain));
        Assert.NotSame(one, tables.Current);
        Assert.True(View(swapchain).IsCurrent);
        Assert.Equal((2, 0), (tables.TablesUsed, tables.TableFailures));
        Assert.DoesNotContain(Log, l => l.Contains(" warn ", StringComparison.Ordinal));
        DestroyDeviceLeavingNothing();
    }

    /// <summary>
    /// What stops one build (no SDK, no CUDA) stops the next, and every table the settings rest on would start another
    /// builder. After four in a row that came to nothing no more are started in that game.
    /// </summary>
    [Fact]
    public void After_four_builds_that_came_to_nothing_no_more_builders_are_started()
    {
        var runs = Path.Combine(_directory, "runs");
        var builder = Script($"echo run >> '{runs}'\nexit 3");
        var swapchain = Start((LayerRuntime.TableBuilderVariable, builder));
        var tables = Tables;
        var started = LayerRuntime.Settings.Current.Value;
        var presents = 0u;
        for (var table = 1; table <= 6; table++)
        {
            LayerRuntime.Settings.Publish(started with { Hdr = started.Hdr with { Saturation = table } });
            WorkUntil(
                () =>
                {
                    Assert.Equal(FakeChain.PresentResult, Present(presents++ % 3, swapchain));
                    return tables.TableFailures == table;
                },
                $"failure {table} seen");
        }

        Assert.Equal(4, File.ReadAllLines(runs).Length);
        var reasons = Log.Where(l => l.Contains(" warn ", StringComparison.Ordinal) && l.Contains($"device {Device.Number}: ", StringComparison.Ordinal) && !l.EndsWith("SDR is shown inside HDR instead", StringComparison.Ordinal)).ToArray();
        Assert.Equal(6, reasons.Length);
        Assert.All(reasons[..4], r => Assert.EndsWith("the builder exited with 3 and left no table", r, StringComparison.Ordinal));
        Assert.All(reasons[4..], r => Assert.EndsWith("4 builds have come to nothing in this game: no more are started", r, StringComparison.Ordinal));
        Assert.False(View(swapchain).HasTable);
        DestroyDeviceLeavingNothing();
    }

    /// <summary>
    /// The builder finds the SDK, the cache and the settings through the environment, so it must be the game's. (In a
    /// program that names <c>environ</c> itself the variable inside the C library is null; the layer reads the
    /// program's. That case cannot be made here: this test's host is not such a program.)
    /// </summary>
    [Fact]
    public void A_program_is_started_with_the_environment_of_this_process_and_its_arguments()
    {
        var seen = Path.Combine(_directory, "seen");
        var program = Script($"printf '%s\\n%s\\n' \"$PATH\" \"$all\" > '{seen}.part' && mv '{seen}.part' '{seen}'");
        Assert.Equal(0, NativeSpawn.Start(program, ["one", "two words", "--three"], out var child));
        Assert.NotEqual(0, child);
        var deadline = Environment.TickCount64 + 20_000;
        int? exit;
        while (!NativeSpawn.TryReap(child, out exit))
        {
            Assert.True(Environment.TickCount64 < deadline, "the program did not end");
            Thread.Sleep(5);
        }

        Assert.Equal(0, exit);
        Assert.Equal([Environment.GetEnvironmentVariable("PATH"), "one two words --three"], File.ReadAllLines(seen));
    }
}
