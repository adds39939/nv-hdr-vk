using NvHdrVk.Core.Control;
using NvHdrVk.Core.Conversion;
using NvHdrVk.Core.Settings;
using NvHdrVk.Overlay;
using NvHdrVk.Tests.Shared;
using NvHdrVk.Vulkan.Tests.Support;
using NvVkCommon.Core.Color;
using NvVkCommon.Core.Settings;
using NvVkCommon.Input;
using NvVkCommon.Overlay;
using NvVkCommon.Vulkan.Interop;
using Vortice.Vulkan;

namespace NvHdrVk.Layer.Tests;

/// <summary>
/// The control socket and the hotkeys as the layer uses them, with no GPU: a converted swapchain on the made-up chain,
/// presents from the test's own thread, a client on another, and a keyboard whose keys the test presses. The socket
/// is in the tests' own state directory (see IsolatedSettings), never in the user's.
/// <para>ConvertedSwapchainTests has the same with a real game, a real display and the published <c>nvhdr ctl</c>.</para>
/// </summary>
[Collection(LayerSerialDefinition.Name)]
public sealed unsafe partial class LayerControlTests : IDisposable
{
    private const int LeftShift = 42;
    private const int LeftControl = 29;
    private const int F7 = 65;

    private readonly LoaderSession _loader = new();
    private readonly ulong _surface;
    private readonly PressedKeyboard _keyboard = new();

    public LayerControlTests()
    {
        // Every present of these tests looks: they come faster than a game's, and each is one step of a test. Steps
        // may be far apart, so no capture is given up as a game's that stops when it loses the keyboard, but in the
        // test of that.
        LayerControl.LookEveryNs = 0;
        LayerMenu.Instance.KeyboardTimeoutMs = int.MaxValue;
        FakeChain.Reset();
        FakeVulkan.Reset();
        FakeChain.DeviceBelow = true;
        FakeChain.SurfaceFormats =
        [
            new VkSurfaceFormatKHR { format = VkFormat.B8G8R8A8Srgb, colorSpace = VkColorSpaceKHR.SrgbNonLinear },
            new VkSurfaceFormatKHR { format = VkFormat.A2B10G10R10UnormPack32, colorSpace = VkColorSpaceKHR.Hdr10St2084EXT },
        ];
        FakeChain.DeviceExtensionsOffered = ["VK_KHR_swapchain", "VK_EXT_hdr_metadata", "VK_KHR_image_format_list"];
        Assert.Equal(VkResult.Success, _loader.CreateInstance(true, "VK_KHR_surface", "VK_KHR_wayland_surface"));
        Assert.Equal(VkResult.Success, _loader.CreateDevice(queues: 1, extensions: ["VK_KHR_swapchain"]));
        _surface = _loader.CreateWaylandSurface(0x1111, 0x2222);
    }

    public void Dispose()
    {
        // What a test changed while "the game ran" is taken back: the settings are the process's, and other tests read them.
        LayerControl.Live?.Unset(null);
        LayerControl.ForgetDisplay();
        LayerMenu.Instance.Set(false);
        if (LayerMenu.Instance.Model is { } menu)
        {
            // The menu is the process's too: a pattern left showing would be the next test's.
            menu.Pattern = CalibrationPattern.None;
        }

        LayerControl.Detach(_keyboard);
        LayerControl.LookEveryNs = LayerControl.LookIntervalNs;
        LayerMenu.Instance.KeyboardTimeoutMs = GameMenu.DefaultKeyboardTimeoutMs;
        LayerMenu.Instance.KeyboardStaysWithGame = false;
        _loader.Dispose();
        FakeChain.Reset();
        FakeVulkan.Reset();
    }

    private DeviceState Device => LayerState.Devices.Find(DispatchKey.Of(_loader.Device))!;

    private VkQueue Queue => new(_loader.Queue);

    private static HdrSettings InForce => LayerRuntime.Settings.Current.Value.Hdr;

    private ulong Create(VkFormat format = VkFormat.B8G8R8A8Srgb, VkColorSpaceKHR colorSpace = VkColorSpaceKHR.SrgbNonLinear)
    {
        var asked = new VkSwapchainCreateInfoKHR
        {
            surface = new VkSurfaceKHR(_surface),
            minImageCount = 3,
            imageFormat = format,
            imageColorSpace = colorSpace,
            imageExtent = new VkExtent2D(1920, 1080),
            imageArrayLayers = 1,
            imageUsage = VkImageUsageFlags.ColorAttachment,
            imageSharingMode = VkSharingMode.Exclusive,
            compositeAlpha = VkCompositeAlphaFlagsKHR.Opaque,
            presentMode = VkPresentModeKHR.Fifo,
        };
        Assert.Equal(VkResult.Success, _loader.CreateSwapchain(&asked, out var swapchain));
        return swapchain;
    }

    private void Present(ulong swapchain, uint image)
    {
        var handle = new VkSwapchainKHR(swapchain);
        var games = FakeVulkan.NewSignalledSemaphore();
        var present = new VkPresentInfoKHR { waitSemaphoreCount = 1, pWaitSemaphores = &games, swapchainCount = 1, pSwapchains = &handle, pImageIndices = &image };
        Assert.Equal(FakeChain.PresentResult, _loader.Present(Queue, &present));
    }

    /// <summary>Presents, a millisecond apart as the socket is looked at no oftener, until the client has its answer.</summary>
    private ControlReply Ask(ulong swapchain, string socket, string request)
    {
        var asked = Task.Run(() => ControlClient.Request(socket, request, TimeSpan.FromSeconds(30)), TestContext.Current.CancellationToken);
        for (var image = 0u; !asked.IsCompleted; image = (image + 1) % 3)
        {
            Present(swapchain, image);
            Thread.Sleep(1);
        }

        var reply = asked.GetAwaiter().GetResult();
        Assert.True(reply.Outcome == ControlOutcome.Answered, $"{request}: {reply.Outcome} {reply.Text}");
        return reply;
    }

    [Fact]
    public void A_converted_swapchain_gives_the_game_a_socket_and_the_last_device_takes_it_away()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "the control socket is a Linux one");
        Assert.Null(LayerControl.SocketPath);

        var swapchain = Create();
        var device = Device;
        Assert.True(ConversionRefusal.None == device.LastDecision, $"{device.LastDecision}: {device.LastDetail}");
        var socket = LayerControl.SocketPath;
        Assert.NotNull(socket);
        Assert.True(File.Exists(socket));

        // In the tests' own state directory, beside the log, under this process's number.
        Assert.Equal(Path.Combine(Environment.GetEnvironmentVariable("XDG_STATE_HOME")!, "nv-hdr-vk", "control", $"{Environment.ProcessId}.sock"), socket);
        Assert.StartsWith(IsolatedSettings.Directory, socket, StringComparison.Ordinal);

        var status = Ask(swapchain, socket, "status");
        Assert.True(status.Succeeded, status.Text);
        Assert.Contains($"pid={Environment.ProcessId}", status.Lines);
        Assert.Contains("converted_swapchains=1", status.Lines);
        Assert.Contains(status.Lines, l => l.StartsWith($"swapchain=d{device.Number}-s1 1920x1080 ", StringComparison.Ordinal) && l.Contains(" converter=", StringComparison.Ordinal));
        Assert.Contains(status.Lines, l => l.StartsWith("executable=", StringComparison.Ordinal));
        Assert.Contains(status.Lines, l => l.StartsWith("layer=", StringComparison.Ordinal));

        // A second swapchain is the same game: the same socket.
        var second = Create();
        Assert.Equal(socket, LayerControl.SocketPath);
        Assert.Contains("converted_swapchains=2", Ask(second, socket, "status").Lines);

        _loader.DestroyDevice();
        Assert.Null(LayerControl.SocketPath);
        Assert.False(File.Exists(socket));
        Assert.Empty(FakeVulkan.Errors);
    }

    /// <summary>
    /// The game does its own HDR: the layer leaves its swapchain as it is, and the game can still be asked why
    /// nothing is converted. Its presents go down as the game made them.
    /// </summary>
    [Fact]
    public void A_swapchain_left_as_the_game_asked_has_a_socket_too_and_status_says_why_it_is_not_converted()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "the control socket is a Linux one");
        var own = Create(VkFormat.A2B10G10R10UnormPack32, VkColorSpaceKHR.Hdr10St2084EXT);
        var device = Device;
        Assert.Equal(ConversionRefusal.GameIsHdr, device.LastDecision);
        Assert.Equal(0, device.Swapchains.Count);
        var plain = Assert.Single(device.Plain.Values());
        Assert.Equal((ConversionRefusal.GameIsHdr, 1920, 1080), (plain.Refusal, plain.Width, plain.Height));

        var socket = LayerControl.SocketPath;
        Assert.NotNull(socket);
        var status = Ask(own, socket, "status");
        Assert.True(status.Succeeded, status.Text);
        Assert.Contains("converted_swapchains=0", status.Lines);
        Assert.Contains($"left_alone=d{device.Number}-s1 1920x1080 A2B10G10R10UnormPack32 reason=game-is-hdr", status.Lines);
        Assert.Contains($"why=d{device.Number}-s1 {ConversionRefusal.GameIsHdr.Describe()}", status.Lines);
        Assert.Contains("menu=closed", status.Lines);

        // Nothing was made to draw on it, and nothing is: the menu is closed.
        Assert.Null(plain.Drawing);
        Assert.Null(device.Resources);

        var destroy = (delegate* unmanaged<VkDevice, VkSwapchainKHR, VkAllocationCallbacks*, void>)_loader.DeviceFunction(_loader.Device, "vkDestroySwapchainKHR");
        destroy(new VkDevice(_loader.Device), new VkSwapchainKHR(own), null);
        Assert.Equal(0, device.Plain.Count);
        Assert.Empty(FakeVulkan.Errors);
    }

    [Fact]
    public void A_setting_changed_over_the_socket_is_in_force_at_once_and_only_until_it_is_taken_back()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "the control socket is a Linux one");
        var swapchain = Create();
        var socket = LayerControl.SocketPath!;
        var before = InForce;
        var changes = LayerControl.Changes;
        FakeVulkan.HdrMetadata.Clear();

        Assert.True(Ask(swapchain, socket, "set hdr.peakNits 1600").Succeeded);
        Assert.Equal(1600, InForce.PeakNits);
        Present(swapchain, 0);

        // No table here, so the picture is SDR inside HDR, and the peak is not what it goes up to: the display is
        // told nothing new. A paper white is, with the next present.
        Assert.Empty(FakeVulkan.HdrMetadata);
        Assert.True(Ask(swapchain, socket, "set hdr.paperWhiteNits 300").Succeeded);
        Present(swapchain, 1);
        Assert.Equal([300f], FakeVulkan.HdrMetadata);
        Assert.Equal("1600", Ask(swapchain, socket, "get hdr.peakNits").Text);

        var refused = Ask(swapchain, socket, "set hdr.peakNits 80");
        Assert.False(refused.Succeeded);
        Assert.Contains("is not a value for hdr.peakNits", refused.Text, StringComparison.Ordinal);
        Assert.Equal(1600, InForce.PeakNits);

        Assert.True(Ask(swapchain, socket, "unset").Succeeded);
        Assert.Equal(before, InForce);
        Assert.Equal(changes + 4, LayerControl.Changes);
        Assert.Empty(FakeVulkan.Errors);
    }

    [Fact]
    public void A_frame_asked_for_over_the_socket_is_asked_of_the_next_present()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "the control socket is a Linux one");
        var swapchain = Create();
        var socket = LayerControl.SocketPath!;
        var prefix = Path.Combine(IsolatedSettings.Directory, "frames-" + Guid.NewGuid().ToString("N"), "x-");

        var relative = Ask(swapchain, socket, "dump-frame x-");
        Assert.False(relative.Succeeded);
        Assert.False(LayerRuntime.DumpRequested);

        // The answer is where it goes; its directory is made. The made-up device has no picture to give, so what
        // comes of it here is the reason and not the files: ConvertedSwapchainTests has those.
        var asked = Ask(swapchain, socket, $"dump-frame {prefix}");
        Assert.True(asked.Succeeded, asked.Text);
        Assert.Equal(prefix, asked.Text);
        Assert.True(Directory.Exists(Path.GetDirectoryName(prefix)));
        Present(swapchain, 1);
        Assert.False(LayerRuntime.DumpRequested);
        var status = Ask(swapchain, socket, "status");
        Assert.Contains(status.Lines, l => l.StartsWith("dump=" + prefix, StringComparison.Ordinal) || l.StartsWith("dump_failure=", StringComparison.Ordinal));
    }

    [Fact]
    public void The_toggle_hotkey_switches_the_conversion_at_the_next_present_once_for_each_press()
    {
        var toggle = LayerRuntime.Settings.Current.Value.ToggleKey;
        Assert.Equal(new KeyChord(KeyModifiers.Shift, F7), toggle);
        var swapchain = Create();
        LayerControl.Attach(_keyboard);
        var hotkeys = LayerControl.Hotkeys;
        Assert.True(InForce.Enabled);

        Present(swapchain, 0);
        Assert.True(_keyboard.Polls > 0);

        // Shift goes down, then F7: the present that hears it already reads the new settings. (What that does to
        // the picture is ConvertedSwapchainTests' to show: nothing is drawn here.)
        _keyboard.Key(LeftShift, true);
        _keyboard.Key(F7, true);
        Present(swapchain, 1);
        Assert.False(InForce.Enabled);
        Assert.Equal(hotkeys + 1, LayerControl.Hotkeys);

        // Held: nothing more happens, however many frames go by.
        Present(swapchain, 2);
        Present(swapchain, 0);
        Assert.False(InForce.Enabled);
        Assert.Equal(hotkeys + 1, LayerControl.Hotkeys);

        // Up and down again: on again.
        _keyboard.Key(F7, false);
        Present(swapchain, 1);
        _keyboard.Key(F7, true);
        Present(swapchain, 2);
        Assert.True(InForce.Enabled);
        Assert.Equal(hotkeys + 2, LayerControl.Hotkeys);

        // With Ctrl held too it is another chord, and not this one.
        _keyboard.Key(F7, false);
        _keyboard.Key(LeftControl, true);
        Present(swapchain, 0);
        _keyboard.Key(F7, true);
        Present(swapchain, 1);
        Assert.True(InForce.Enabled);
        Assert.Equal(hotkeys + 2, LayerControl.Hotkeys);
        Assert.Empty(FakeVulkan.Errors);
    }

    [Fact]
    public void Presents_that_only_look_at_the_socket_and_the_keyboard_allocate_nothing()
    {
        var swapchain = Create();
        LayerControl.Attach(_keyboard);
        for (var i = 0u; i < 64; i++)
        {
            Present(swapchain, i % 3);
        }

        // What the conversion itself allocates is not asked here: the made-up device below keeps books in lists.
        // ConvertedSwapchainTests asks it of a real one, with the socket and a real keyboard listened to.
        var polls = _keyboard.Polls;
        var allocated = LayerControl.AllocatedBytes;
        for (var i = 0u; i < 3000; i++)
        {
            Present(swapchain, i % 3);
        }

        Assert.Equal(polls + 3000, _keyboard.Polls);
        Assert.Equal(allocated, LayerControl.AllocatedBytes);
    }

    /// <summary>
    /// The game turns its own HDR on: its new swapchain is left alone, and its presents are passed on untouched. It
    /// still has its socket and its keyboard, and they are still looked at: a socket nobody looked at would be a
    /// game that never answers, and a keyboard nobody looked at would have its events pile up unread.
    /// </summary>
    [Fact]
    public void A_game_that_stops_converting_still_answers_and_still_has_its_keyboard_looked_at()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "the control socket is a Linux one");
        Create();
        var socket = LayerControl.SocketPath!;
        LayerControl.Attach(_keyboard);

        var own = Create(VkFormat.A2B10G10R10UnormPack32, VkColorSpaceKHR.Hdr10St2084EXT);
        Assert.Equal(ConversionRefusal.GameIsHdr, Device.LastDecision);
        var polls = _keyboard.Polls;
        var passedOn = Device.Stats.Presents;

        var status = Ask(own, socket, "status");
        Assert.True(status.Succeeded, status.Text);
        Assert.Contains($"pid={Environment.ProcessId}", status.Lines);
        Assert.True(Device.Stats.Presents > passedOn, "the presents of the game's own HDR swapchain were not passed on as they are");
        Assert.True(_keyboard.Polls > polls, "the keyboard was not looked at by presents that are not converted");

        // And what is said to it then is in force when a swapchain is converted again.
        Assert.True(Ask(own, socket, "set hdr.paperWhiteNits 240").Succeeded);
        Assert.Equal(240, InForce.PaperWhiteNits);
        Assert.Empty(FakeVulkan.Errors);
    }

    /// <summary>
    /// A surface destroyed in order has its keyboard disposed of while its display is there. One left alive when its
    /// instance is destroyed, which a game may not do and can, has it abandoned: no longer looked at, and nothing
    /// asked of a display that may be gone.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_surface_that_goes_takes_its_keyboard_out_of_what_is_looked_at(bool leftAliveWithItsInstance)
    {
        var swapchain = Create();
        LayerControl.Attach(_keyboard);
        Device.Instance!.Surfaces.Find((nint)_surface)!.Keyboard = _keyboard;
        Present(swapchain, 0);
        Assert.Equal(1, LayerControl.Keyboards);

        _loader.DestroyDevice();
        if (leftAliveWithItsInstance)
        {
            _loader.DestroyInstance();
        }
        else
        {
            _loader.DestroySurface(_surface);
        }

        Assert.Equal(0, LayerControl.Keyboards);
        Assert.Equal(1, _keyboard.Disposals);
        Assert.Equal(leftAliveWithItsInstance, _keyboard.WasAbandoned);
    }

    /// <summary>A keyboard whose keys the test presses: they are heard by the next poll, as a window system's are.</summary>
    private sealed class PressedKeyboard : GameKeyboard
    {
        private readonly Queue<(int Code, bool Down)> _events = new();

        public int Polls { get; private set; }

        public int Disposals { get; private set; }

        public bool WasAbandoned { get; private set; }

        public override bool IsAlive => true;

        public void Key(int code, bool down) => _events.Enqueue((code, down));

        /// <summary>Where the test's mouse is and what it holds; shown only while the layer watches the pointer.</summary>
        public PointerState Pointing { get; set; }

        /// <summary>How far the test's wheel has turned since the last poll that watched.</summary>
        public int Turned { get; set; }

        /// <summary>What the test's desktop says of the display the surface is on; nothing until it is set.</summary>
        public DisplayLuminance Shown { get; set; }

        public override void Poll(long nowNs)
        {
            Polls++;
            var pointing = WatchPointer ? Pointing : default;
            if (WatchPointer)
            {
                pointing.Wheel = Turned;
                Turned = 0;
            }

            PointerNow = pointing;
            LuminanceNow = Shown;
            Keys.BeginPoll();
            Keys.GainFocus();
            while (_events.TryDequeue(out var key))
            {
                if (key.Down)
                {
                    Keys.Press(key.Code);
                }
                else
                {
                    Keys.Release(key.Code);
                }
            }
        }

        protected override void Dispose(bool disposing)
        {
            Disposals++;
            WasAbandoned = Abandoned;
        }
    }
}
