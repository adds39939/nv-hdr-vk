using System.Text;
using NvHdrVk.Core.Control;
using NvHdrVk.Core.Conversion;
using NvHdrVk.Core.Settings;
using NvHdrVk.Core.Time;
using NvHdrVk.Overlay;
using NvHdrVk.Vulkan.Tests.Support;
using NvVkCommon.Core.Control;
using NvVkCommon.Core.Settings;
using NvVkCommon.Input;
using NvVkCommon.Overlay;
using Vortice.Vulkan;

namespace NvHdrVk.Layer.Tests;

/// <summary>
/// The menu as the layer drives it, with no GPU: opened and closed by its hotkey, worked with the keys of a keyboard
/// that is the test's, changing the settings in force. What it looks like over a picture is ConvertedSwapchainTests'
/// to show, on a real device.
/// </summary>
public sealed unsafe partial class LayerControlTests
{
    private const int F6 = 64;
    private const int Space = 57;
    private const int Escape = 1;
    private const int Down = 108;
    private const int Right = 106;
    private const int Left = 105;
    private const int Tab = 15;
    private const int F8 = 66;
    private const int Enter = 28;
    private const int End = 107;

    /// <summary>The menu's library, beside the tests as the build put it; without it (Windows, an old C library) these tests are skipped.</summary>
    private static void NeedMenu()
    {
        var library = Path.Combine(AppContext.BaseDirectory, "runtimes", "linux-x64", "native", "cimgui.so");
        Assert.SkipUnless(OperatingSystem.IsLinux() && File.Exists(library), "Dear ImGui's library is not here");
        Environment.SetEnvironmentVariable(LayerMenu.LibraryVariable, library);
        var opened = LayerMenu.Instance.Set(true);
        Assert.SkipUnless(opened.Succeeded || LayerMenu.Instance.Problem is null, $"no menu here: {LayerMenu.Instance.Problem}");
        LayerMenu.Instance.Set(false);
    }

    private void Tap(ulong swapchain, int key)
    {
        _keyboard.Key(key, true);
        Present(swapchain, 0);
        _keyboard.Key(key, false);
        Present(swapchain, 1);
    }

    /// <summary>
    /// The menu is the process's, and so is the page it is on: a test starts on the page the test before it left.
    /// </summary>
    private void TurnTo(ulong swapchain, string page)
    {
        for (var i = 0; i < 4 && LayerMenu.Instance.Model!.Page.Name != page; i++)
        {
            Tap(swapchain, Tab);
        }

        Assert.Equal(page, LayerMenu.Instance.Model!.Page.Name);
    }

    private void OpenWithTheHotkey(ulong swapchain)
    {
        Assert.Equal(new KeyChord(KeyModifiers.Shift, F6), LayerRuntime.Settings.Current.Value.MenuKey);
        _keyboard.Key(LeftShift, true);
        _keyboard.Key(F6, true);
        Present(swapchain, 0);
        _keyboard.Key(F6, false);
        _keyboard.Key(LeftShift, false);
        Present(swapchain, 1);
    }

    [Fact]
    public void The_menu_hotkey_opens_the_menu_and_closes_it_and_only_an_open_menu_is_drawn()
    {
        NeedMenu();
        var swapchain = Create();
        LayerControl.Attach(_keyboard);
        var frames = LayerMenu.Instance.Frames;
        var recorded = LayerMenu.Instance.Recorded;
        for (var i = 0u; i < 8; i++)
        {
            Present(swapchain, i % 3);
        }

        Assert.False(LayerMenu.Instance.IsOpen);
        Assert.Equal(frames, LayerMenu.Instance.Frames);
        Assert.Equal(0, Device.Swapchains.Values()[0].Binding.Overlays);

        OpenWithTheHotkey(swapchain);
        Assert.True(LayerMenu.Instance.IsOpen);
        for (var i = 0u; i < 8; i++)
        {
            Present(swapchain, i % 3);
        }

        // A frame of the menu with every present from the one that heard the key, and all but the toolkit's first
        // (which lays the window out and draws nothing but its letters' texture) in the present's own submission.
        Assert.Equal(frames + 10, LayerMenu.Instance.Frames);
        Assert.Equal(recorded + 10, LayerMenu.Instance.Recorded);
        Assert.Equal(10, Device.Swapchains.Values()[0].Binding.Overlays);

        OpenWithTheHotkey(swapchain);
        Assert.False(LayerMenu.Instance.IsOpen);
        for (var i = 0u; i < 8; i++)
        {
            Present(swapchain, i % 3);
        }

        Assert.Equal(frames + 10, LayerMenu.Instance.Frames);
        Assert.Equal(10, Device.Swapchains.Values()[0].Binding.Overlays);
        Assert.Empty(FakeVulkan.Errors);
    }

    [Fact]
    public void The_keys_work_the_menu_and_what_they_change_is_in_force_in_the_present_that_heard_them()
    {
        NeedMenu();
        var swapchain = Create();
        LayerControl.Attach(_keyboard);
        OpenWithTheHotkey(swapchain);
        Present(swapchain, 2);
        Assert.True(InForce.Enabled);
        TurnTo(swapchain, "Picture");

        // The highlight is on the first control, HDR itself: Space switches it, in the present that heard the key.
        _keyboard.Key(Space, true);
        Present(swapchain, 0);
        Assert.False(InForce.Enabled);
        _keyboard.Key(Space, false);
        Present(swapchain, 1);
        Tap(swapchain, Space);
        Assert.True(InForce.Enabled);

        // Down to the peak, and Right moves it a step: what the menu shows is what is in force.
        var peak = InForce.PeakNits;
        Tap(swapchain, Down);
        Tap(swapchain, Right);
        Assert.NotEqual(peak, InForce.PeakNits);
        Assert.Equal(InForce, LayerMenu.Instance.Model!.Hdr);

        // A change made another way while the menu is open is what the menu shows from the next frame.
        Assert.True(LayerControl.Live!.Set("hdr.peakNits", "1700").Succeeded);
        Present(swapchain, 2);
        Assert.Equal(1700, LayerMenu.Instance.Model.Hdr.PeakNits);

        // Tab turns the page; Escape closes the menu.
        Tap(swapchain, Tab);
        Assert.Equal("Status", LayerMenu.Instance.Model.Page.Name);
        Assert.True(LayerMenu.Instance.Model.Status.Converting);

        // Three stand-in pictures of 1920 by 1080, four bytes a pixel; no table here, so SDR is shown inside HDR.
        Assert.Equal(3L * 1920 * 1080 * 4, LayerMenu.Instance.Model.Status.GpuMemoryBytes);
        Assert.Equal(1920, LayerMenu.Instance.Model.Status.Width);
        Tap(swapchain, Escape);
        Assert.False(LayerMenu.Instance.IsOpen);
        Assert.Empty(FakeVulkan.Errors);
    }

    /// <summary>
    /// The phase's gate, without a GPU: a key recorded in the menu is the menu's key from that present on, and is in
    /// the settings file; the old key no longer opens the menu. A key is listened for only while its control says so:
    /// Escape stops it and leaves the menu open, a key the menu moves with is refused, and the last button brings the
    /// default keys back.
    /// </summary>
    [Fact]
    public void A_key_recorded_in_the_menu_opens_it_from_then_on_and_is_kept()
    {
        NeedMenu();
        var swapchain = Create();
        LayerControl.Attach(_keyboard);
        var path = Path.Combine(Environment.GetEnvironmentVariable("XDG_CONFIG_HOME")!, "nv-hdr-vk", "settings.json");
        Assert.False(File.Exists(path));
        try
        {
            OpenWithTheHotkey(swapchain);
            TurnTo(swapchain, "Menu");
            var model = LayerMenu.Instance.Model!;
            Assert.Equal("Shift+F6", Encoding.UTF8.GetString(model.KeyName(Hotkey.Menu).Text));
            Assert.Equal("Shift+F7", Encoding.UTF8.GetString(model.KeyName(Hotkey.Toggle).Text));

            // From the first control (size, corner, paper white, opacity, display scale) down to the menu's key.
            Present(swapchain, 0);
            Down5(swapchain);
            Tap(swapchain, Space);
            Assert.Equal(Hotkey.Menu, model.Recording);

            // Escape is heard as "no key", not by the menu, which stays open.
            Tap(swapchain, Escape);
            Assert.Null(model.Recording);
            Assert.True(LayerMenu.Instance.IsOpen);

            // Held for a while, Escape is not the menu's once the listening has stopped: the highlight is where it was,
            // so Space listens again.
            Tap(swapchain, Space);
            Assert.Equal(Hotkey.Menu, model.Recording);
            _keyboard.Key(Escape, true);
            for (var i = 0u; i < 4; i++)
            {
                Present(swapchain, i % 3);
            }

            _keyboard.Key(Escape, false);
            Present(swapchain, 1);
            Assert.Null(model.Recording);
            Assert.True(LayerMenu.Instance.IsOpen);
            Tap(swapchain, Space);
            Assert.Equal(Hotkey.Menu, model.Recording);

            // Nor is Enter, held, refused once: it does not press the control again.
            _keyboard.Key(Enter, true);
            for (var i = 0u; i < 4; i++)
            {
                Present(swapchain, i % 3);
            }

            _keyboard.Key(Enter, false);
            Present(swapchain, 1);
            Assert.Null(model.Recording);
            Assert.Equal("Enter is one of the menu's keys: choose another", Encoding.UTF8.GetString(model.Message.Text));

            // A key the menu is worked with would be two things at once.
            Tap(swapchain, Space);
            Tap(swapchain, Down);
            Assert.Null(model.Recording);
            Assert.Equal("Down is one of the menu's keys: choose another", Encoding.UTF8.GetString(model.Message.Text));
            Assert.Equal(new KeyChord(KeyModifiers.Shift, F6), LayerRuntime.Settings.Current.Value.MenuKey);

            // Ctrl+F8: heard, not fired, and the menu's key at once, in the file too.
            Tap(swapchain, Space);
            _keyboard.Key(LeftControl, true);
            Tap(swapchain, F8);
            _keyboard.Key(LeftControl, false);
            Present(swapchain, 2);
            Assert.Null(model.Recording);
            Assert.True(LayerMenu.Instance.IsOpen);
            Assert.Equal(new KeyChord(KeyModifiers.Control, F8), LayerRuntime.Settings.Current.Value.MenuKey);
            Assert.Equal($"the menu key is Ctrl+F8 now: saved to {path}", Encoding.UTF8.GetString(model.Message.Text));
            Assert.Equal("Ctrl+F8", Encoding.UTF8.GetString(model.KeyName(Hotkey.Menu).Text));
            Assert.Equal("Ctrl+F8", SettingsSerializer.Deserialize(File.ReadAllText(path)).Hotkeys.Menu);

            // The old key does nothing now; the new one closes the menu and opens it again.
            _keyboard.Key(LeftShift, true);
            Tap(swapchain, F6);
            _keyboard.Key(LeftShift, false);
            Present(swapchain, 0);
            Assert.True(LayerMenu.Instance.IsOpen);
            _keyboard.Key(LeftControl, true);
            Tap(swapchain, F8);
            Assert.False(LayerMenu.Instance.IsOpen);
            Tap(swapchain, F8);
            Assert.True(LayerMenu.Instance.IsOpen);
            _keyboard.Key(LeftControl, false);
            Present(swapchain, 0);

            // The default keys again, from the button below the two keys. Opened again, the highlight is on the first control.
            TurnTo(swapchain, "Menu");
            Present(swapchain, 1);
            Down5(swapchain);
            Tap(swapchain, Down);
            Tap(swapchain, Down);
            Tap(swapchain, Space);
            Assert.Equal(new KeyChord(KeyModifiers.Shift, F6), LayerRuntime.Settings.Current.Value.MenuKey);
            Assert.Equal("Shift+F6", Encoding.UTF8.GetString(model.KeyName(Hotkey.Menu).Text));
            Assert.Null(SettingsSerializer.Deserialize(File.ReadAllText(path)).Hotkeys.Menu);
            Assert.Empty(FakeVulkan.Errors);
        }
        finally
        {
            // The settings are the process's, and the next test opens the menu with Shift+F6.
            LayerControl.Live!.DefaultHotkeys();
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    /// <summary>
    /// A save from the menu that works says so on its button, "Saved", for a moment and with no line below; one that
    /// cannot be written says why below the buttons.
    /// </summary>
    [Fact]
    public void A_save_from_the_menu_says_saved_on_its_button_for_a_moment_and_a_failed_one_says_why()
    {
        NeedMenu();
        var swapchain = Create();
        LayerControl.Attach(_keyboard);
        var path = Path.Combine(Environment.GetEnvironmentVariable("XDG_CONFIG_HOME")!, "nv-hdr-vk", "settings.json");
        Assert.False(File.Exists(path));
        try
        {
            OpenWithTheHotkey(swapchain);
            TurnTo(swapchain, "Picture");
            var model = LayerMenu.Instance.Model!;

            // Nothing changed: nothing to write, which is said, and the button does not claim it saved.
            Present(swapchain, 0);
            Tap(swapchain, End);
            Tap(swapchain, Right);
            Tap(swapchain, Space);
            Assert.Equal(MenuRequests.None, model.Saved);
            Assert.Equal("nothing to save: no setting has been changed", Encoding.UTF8.GetString(model.Message.Text));
            Assert.False(File.Exists(path));

            // Where the file goes is a directory: it cannot be written, which is said below the buttons.
            Assert.True(LayerControl.Live!.Set("hdr.peakNits", "1700").Succeeded);
            Directory.CreateDirectory(path);
            Tap(swapchain, Space);
            Assert.Equal(MenuRequests.None, model.Saved);
            Assert.Contains(path, Encoding.UTF8.GetString(model.Message.Text), StringComparison.Ordinal);
            Directory.Delete(path);

            // Written: the button says so, and nothing is said below; the line from before goes.
            Tap(swapchain, Space);
            var saved = MonotonicClock.NowNs;
            Assert.True(File.Exists(path));
            Assert.Equal(MenuRequests.SaveForAll, model.Saved);
            Assert.True(model.Message.IsEmpty);

            // For a moment: then the button says what it does again.
            for (var i = 0u; model.Saved != MenuRequests.None && MonotonicClock.NowNs - saved < GameMenu.SavedNs + 5_000_000_000; i++)
            {
                Present(swapchain, i % 3);
                Thread.Sleep(50);
            }

            Assert.Equal(MenuRequests.None, model.Saved);
            Assert.InRange(MonotonicClock.NowNs - saved, GameMenu.SavedNs, GameMenu.SavedNs + 5_000_000_000);
            Assert.True(model.Message.IsEmpty);
            Assert.Empty(FakeVulkan.Errors);
        }
        finally
        {
            LayerControl.Live!.Unset(null);
            if (Directory.Exists(path))
            {
                Directory.Delete(path);
            }

            if (File.Exists(path))
            {
                File.Delete(path);
            }

            // What was saved is what the process goes by until it reads the file again, and the settings are other
            // tests' too. Asking for the keys there already are reads it, and writes nothing.
            LayerControl.Live!.DefaultHotkeys();
        }
    }

    /// <summary>
    /// A listening that no frame of the menu has renewed for a second lapses: the menu's own key closes it again. (Open
    /// on a swapchain it cannot be drawn on, it would otherwise keep every key from the hotkeys for good.)
    /// </summary>
    [Fact]
    public void A_listening_that_no_frame_renews_lapses_and_the_hotkeys_work_again()
    {
        NeedMenu();
        var swapchain = Create();
        LayerControl.Attach(_keyboard);
        OpenWithTheHotkey(swapchain);
        TurnTo(swapchain, "Menu");
        Present(swapchain, 0);
        Down5(swapchain);
        Tap(swapchain, Space);
        Assert.Equal(Hotkey.Menu, LayerMenu.Instance.Model!.Recording);

        Thread.Sleep(TimeSpan.FromTicks(GameMenu.ListenLapseNs / 100).Add(TimeSpan.FromMilliseconds(100)));
        OpenWithTheHotkey(swapchain);
        Assert.False(LayerMenu.Instance.IsOpen);
        Assert.Equal(new KeyChord(KeyModifiers.Shift, F6), LayerRuntime.Settings.Current.Value.MenuKey);
    }

    private void Down5(ulong swapchain)
    {
        for (var i = 0; i < 5; i++)
        {
            Tap(swapchain, Down);
        }
    }

    [Fact]
    public void The_frames_of_an_open_menu_allocate_nothing()
    {
        NeedMenu();
        var swapchain = Create();
        LayerControl.Attach(_keyboard);
        OpenWithTheHotkey(swapchain);
        for (var i = 0u; i < 64; i++)
        {
            Present(swapchain, i % 3);
        }

        var allocated = LayerMenu.Instance.AllocatedBytes;
        var control = LayerControl.AllocatedBytes;
        var frames = LayerMenu.Instance.Frames;
        for (var i = 0u; i < 3000; i++)
        {
            // Keys held and let go, the highlight walking: frames in which something happens, and nothing changes.
            if (i % 50 == 0)
            {
                _keyboard.Key(Down, i % 100 == 0);
            }

            Present(swapchain, i % 3);
        }

        Assert.Equal(frames + 3000, LayerMenu.Instance.Frames);
        Assert.Equal(allocated, LayerMenu.Instance.AllocatedBytes);
        Assert.Equal(control, LayerControl.AllocatedBytes);
    }

    [Fact]
    public void The_menu_is_opened_and_closed_over_the_socket_and_status_says_which_it_is()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "the control socket is a Linux one");
        NeedMenu();
        var swapchain = Create();
        var socket = LayerControl.SocketPath!;
        Assert.Contains("menu=closed", Ask(swapchain, socket, "status").Lines);

        var opened = Ask(swapchain, socket, "menu open");
        Assert.True(opened.Succeeded, opened.Text);
        Assert.Equal("open", opened.Text);
        Assert.True(LayerMenu.Instance.IsOpen);
        Assert.Contains("menu=open", Ask(swapchain, socket, "status").Lines);
        Assert.Equal("open", Ask(swapchain, socket, "menu open").Text);

        Assert.Equal("closed", Ask(swapchain, socket, "menu").Text);
        Assert.False(LayerMenu.Instance.IsOpen);
        Assert.Equal("open", Ask(swapchain, socket, "menu").Text);
        Assert.Equal("closed", Ask(swapchain, socket, "menu close").Text);
        Assert.Contains("menu=closed", Ask(swapchain, socket, "status").Lines);

        var wrong = Ask(swapchain, socket, "menu sideways");
        Assert.False(wrong.Succeeded);
        Assert.Contains("menu takes 'open', 'close' or nothing", wrong.Text, StringComparison.Ordinal);
        Assert.Empty(FakeVulkan.Errors);
    }

    [Fact]
    public void An_open_menu_goes_with_its_swapchain_and_is_drawn_on_the_one_that_replaces_it()
    {
        NeedMenu();
        var first = Create();
        LayerControl.Attach(_keyboard);
        OpenWithTheHotkey(first);
        Present(first, 2);
        var recorded = LayerMenu.Instance.Recorded;
        Assert.True(recorded >= 2);

        // A window resized: the new swapchain is made while the old one is there, and the old one is destroyed.
        var second = Create();
        var destroy = (delegate* unmanaged<VkDevice, VkSwapchainKHR, VkAllocationCallbacks*, void>)_loader.DeviceFunction(_loader.Device, "vkDestroySwapchainKHR");
        destroy(new VkDevice(_loader.Device), new VkSwapchainKHR(first), null);
        for (var i = 0u; i < 6; i++)
        {
            Present(second, i % 3);
        }

        Assert.True(LayerMenu.Instance.IsOpen);
        Assert.Equal(recorded + 6, LayerMenu.Instance.Recorded);
        Assert.Equal(6, Assert.Single(Device.Swapchains.Values()).Binding.Overlays);

        // The device goes with the menu open: what drew it goes too, and nothing is left to draw with.
        _loader.DestroyDevice();
        Assert.True(LayerMenu.Instance.IsOpen);
        Assert.Empty(FakeVulkan.Errors);
    }

    [Fact]
    public void A_menu_stays_on_the_swapchain_that_shows_it_while_that_one_is_presented_and_moves_when_it_is_not()
    {
        NeedMenu();
        var first = Create();
        var second = Create();
        LayerControl.Attach(_keyboard);
        OpenWithTheHotkey(first);
        var frames = LayerMenu.Instance.Frames;
        for (var i = 0u; i < 6; i++)
        {
            Present(first, i % 3);
            Present(second, i % 3);
        }

        // One menu, in one window: the other's presents go without it.
        Assert.Equal(frames + 6, LayerMenu.Instance.Frames);
        var swapchains = Device.Swapchains.Values();
        Assert.Equal(1, swapchains.Count(s => s.Binding.Overlays == 0));

        // The first is presented no more (minimised, or replaced and kept): after a moment the menu is the second's.
        Thread.Sleep((int)(GameMenu.MoveAfterNs / 1_000_000) + 50);
        for (var i = 0u; i < 6; i++)
        {
            Present(second, i % 3);
        }

        Assert.Equal(frames + 12, LayerMenu.Instance.Frames);
        Assert.All(swapchains, s => Assert.True(s.Binding.Overlays > 0));
        Assert.Empty(FakeVulkan.Errors);
    }

    /// <summary>
    /// The phase's menu on a swapchain the layer declined: it opens there too, drawn over the game's own picture in
    /// a submission of the layer's that the present then waits on, and it says why the game is not converted. With
    /// the menu closed the present goes down as the game made it.
    /// </summary>
    [Fact]
    public void On_a_swapchain_left_as_the_game_asked_the_menu_opens_all_the_same_and_says_why_it_is_not_converted()
    {
        NeedMenu();
        var own = Create(VkFormat.A2B10G10R10UnormPack32, VkColorSpaceKHR.Hdr10St2084EXT);
        LayerControl.Attach(_keyboard);
        var plain = Assert.Single(Device.Plain.Values());
        var handle = new VkSwapchainKHR(own);
        var games = FakeVulkan.NewSignalledSemaphore();
        var image = 0u;
        var present = new VkPresentInfoKHR { waitSemaphoreCount = 1, pWaitSemaphores = &games, swapchainCount = 1, pSwapchains = &handle, pImageIndices = &image };

        Assert.Equal(FakeChain.PresentResult, _loader.Present(Queue, &present));
        Assert.Equal((nint)(&present), FakeChain.LastPresentInfo);
        Assert.Equal([games.Handle], FakeChain.PresentsSeen[^1].Waits);
        Assert.Null(plain.Drawing);

        OpenWithTheHotkey(own);
        Assert.True(LayerMenu.Instance.IsOpen);
        var frames = LayerMenu.Instance.Frames;
        for (var i = 0u; i < 6; i++)
        {
            image = i % 3;
            games = FakeVulkan.NewSignalledSemaphore();
            Assert.Equal(FakeChain.PresentResult, _loader.Present(Queue, &present));

            // What the present waits on is the layer's own, signalled when the menu has been drawn; the game's
            // semaphore was waited on by that drawing.
            var waits = FakeChain.PresentsSeen[^1].Waits;
            Assert.Single(waits);
            Assert.NotEqual(games.Handle, waits[0]);
        }

        Assert.Equal(frames + 6, LayerMenu.Instance.Frames);
        Assert.NotNull(plain.Drawing);
        Assert.Equal(8, plain.Drawing.Overlays);

        // It says what the swapchain is and why it is left alone, and that nothing converts it.
        var model = LayerMenu.Instance.Model!;
        Assert.False(model.Status.Converting);
        Assert.Equal((0L, 0L, 0L), (model.Status.PresentMedianNs, model.Status.PresentHighNs, model.Status.GpuMemoryBytes));
        Assert.Equal((1920, 1080), (model.Status.Width, model.Status.Height));
        Assert.Equal("This game is not converted. " + ConversionRefusal.GameIsHdr.Why(), Encoding.UTF8.GetString(model.Reason.Text));
        Assert.True(model.Advice.IsEmpty);
        Assert.StartsWith("A2B10G10R10UnormPack32 in Hdr10St2084", Encoding.UTF8.GetString(model.Source.Text), StringComparison.Ordinal);
        Assert.True(model.Target.IsEmpty);

        // The keys work it as anywhere: what is changed is in force for when a swapchain is converted again.
        Assert.True(InForce.Enabled);
        TurnTo(own, "Picture");
        Tap(own, Space);
        Assert.False(InForce.Enabled);

        // Closed, the present is the game's own again.
        Tap(own, Escape);
        Assert.False(LayerMenu.Instance.IsOpen);
        image = 0;
        games = FakeVulkan.NewSignalledSemaphore();
        Assert.Equal(FakeChain.PresentResult, _loader.Present(Queue, &present));
        Assert.Equal((nint)(&present), FakeChain.LastPresentInfo);
        Assert.Equal([games.Handle], FakeChain.PresentsSeen[^1].Waits);

        // Its swapchain goes, and what drew the menu on it with it.
        var destroy = (delegate* unmanaged<VkDevice, VkSwapchainKHR, VkAllocationCallbacks*, void>)_loader.DeviceFunction(_loader.Device, "vkDestroySwapchainKHR");
        destroy(new VkDevice(_loader.Device), handle, null);
        Assert.Equal(0, Device.Plain.Count);
        Assert.Empty(FakeVulkan.Errors);
    }

    /// <summary>A swapchain in a format the menu is not drawn in (HLG): the menu is open and nothing is drawn, and status says why.</summary>
    [Fact]
    public void On_a_swapchain_whose_format_the_menu_is_not_drawn_in_nothing_is_drawn_and_status_says_why()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "the control socket is a Linux one");
        NeedMenu();
        FakeChain.SurfaceFormats =
        [
            new VkSurfaceFormatKHR { format = VkFormat.A2B10G10R10UnormPack32, colorSpace = VkColorSpaceKHR.Hdr10HlgEXT },
            new VkSurfaceFormatKHR { format = VkFormat.A2B10G10R10UnormPack32, colorSpace = VkColorSpaceKHR.Hdr10St2084EXT },
        ];
        var own = Create(VkFormat.A2B10G10R10UnormPack32, VkColorSpaceKHR.Hdr10HlgEXT);
        var socket = LayerControl.SocketPath!;
        var frames = LayerMenu.Instance.Frames;
        Assert.Equal("open", Ask(own, socket, "menu open").Text);
        for (var i = 0u; i < 6; i++)
        {
            Present(own, i % 3);
        }

        Assert.Equal(frames, LayerMenu.Instance.Frames);
        Assert.Null(Assert.Single(Device.Plain.Values()).Drawing);
        var status = Ask(own, socket, "status");
        Assert.Contains("menu=open", status.Lines);
        Assert.Contains(status.Lines, l => l.StartsWith("menu_problem=it cannot be drawn on swapchain d", StringComparison.Ordinal) && l.Contains("A2B10G10R10UnormPack32 in Hdr10Hlg", StringComparison.Ordinal));
    }

    /// <summary>
    /// A game that does its own HDR in scRGB, as it asks for it natively and as Wine's Wayland driver asks for it: it is
    /// left alone, and the menu is drawn into its frames as linear light. Other half floats are no such thing.
    /// </summary>
    [Theory]
    [InlineData(VkColorSpaceKHR.ExtendedSrgbLinearEXT)]
    [InlineData(VkColorSpaceKHR.PassThroughEXT)]
    public void On_a_games_own_scrgb_the_menu_is_drawn_as_linear_light(VkColorSpaceKHR colorSpace)
    {
        NeedMenu();
        FakeChain.SurfaceFormats =
        [
            new VkSurfaceFormatKHR { format = VkFormat.R16G16B16A16Sfloat, colorSpace = colorSpace },
            new VkSurfaceFormatKHR { format = VkFormat.A2B10G10R10UnormPack32, colorSpace = VkColorSpaceKHR.Hdr10St2084EXT },
        ];
        var own = Create(VkFormat.R16G16B16A16Sfloat, colorSpace);
        var plain = Assert.Single(Device.Plain.Values());
        Assert.Equal(ConversionRefusal.GameIsHdr, plain.Refusal);
        Assert.Equal(MenuEncoding.ScRgb, PlainSwapchain.EncodingOf(plain.Format, plain.ColorSpace));
        Assert.Null(PlainSwapchain.EncodingOf(VkFormat.R16G16B16A16Sfloat, VkColorSpaceKHR.Hdr10St2084EXT));
        LayerControl.Attach(_keyboard);
        OpenWithTheHotkey(own);
        var frames = LayerMenu.Instance.Frames;
        for (var i = 0u; i < 3; i++)
        {
            Present(own, i);
        }

        Assert.Equal(frames + 3, LayerMenu.Instance.Frames);
        Assert.True(plain.Drawing is { Overlays: >= 3 });
        Assert.Null(plain.NoMenu);
        Assert.Empty(FakeVulkan.Errors);
    }

    private static long MenuFailures()
    {
        var summary = LayerMenu.Instance.Summary() ?? string.Empty;
        var at = summary.IndexOf("menu_failures=", StringComparison.Ordinal);
        Assert.True(at >= 0, summary);
        var digits = summary[(at + "menu_failures=".Length)..];
        var end = digits.IndexOf(' ', StringComparison.Ordinal);
        return long.Parse(end < 0 ? digits : digits[..end], System.Globalization.CultureInfo.InvariantCulture);
    }

    private ulong CreateAsAsked(VkFormat format, VkColorSpaceKHR colorSpace, VkSwapchainCreateFlagsKHR flags = 0)
    {
        var asked = new VkSwapchainCreateInfoKHR
        {
            flags = flags,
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

    private void DestroySwapchain(ulong swapchain)
    {
        var destroy = (delegate* unmanaged<VkDevice, VkSwapchainKHR, VkAllocationCallbacks*, void>)_loader.DeviceFunction(_loader.Device, "vkDestroySwapchainKHR");
        destroy(new VkDevice(_loader.Device), new VkSwapchainKHR(swapchain), null);
    }

    /// <summary>
    /// Two windows the menu cannot be drawn in, presented turn about: each is found out once and passed over from
    /// then on. (Tried again at every present, each would cost an exception and a line in the log every frame.)
    /// </summary>
    [Fact]
    public void Two_swapchains_the_menu_cannot_be_drawn_on_are_each_found_out_once()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "the control socket is a Linux one");
        NeedMenu();
        FakeChain.SurfaceFormats =
        [
            new VkSurfaceFormatKHR { format = VkFormat.A2B10G10R10UnormPack32, colorSpace = VkColorSpaceKHR.Hdr10HlgEXT },
            new VkSurfaceFormatKHR { format = VkFormat.A2B10G10R10UnormPack32, colorSpace = VkColorSpaceKHR.Hdr10St2084EXT },
        ];
        var first = Create(VkFormat.A2B10G10R10UnormPack32, VkColorSpaceKHR.Hdr10HlgEXT);
        var second = Create(VkFormat.A2B10G10R10UnormPack32, VkColorSpaceKHR.Hdr10HlgEXT);
        var socket = LayerControl.SocketPath!;
        Assert.Equal("open", Ask(first, socket, "menu open").Text);
        Present(first, 0);
        Present(second, 0);
        var failures = MenuFailures();
        var frames = LayerMenu.Instance.Frames;
        for (var i = 0u; i < 60; i++)
        {
            Present(i % 2 == 0 ? first : second, i % 3);
        }

        Assert.Equal(failures, MenuFailures());
        Assert.Equal(frames, LayerMenu.Instance.Frames);
        Assert.All(Device.Plain.Values(), plain => Assert.StartsWith("it cannot be drawn on swapchain d", plain.NoMenu, StringComparison.Ordinal));
        Assert.Contains(Ask(first, socket, "status").Lines, l => l.StartsWith("menu_problem=it cannot be drawn on swapchain d", StringComparison.Ordinal));

        // They go, and the reason with them: a swapchain the menu can be drawn on has it at once.
        DestroySwapchain(first);
        DestroySwapchain(second);
        FakeChain.SurfaceFormats =
        [
            new VkSurfaceFormatKHR { format = VkFormat.B8G8R8A8Srgb, colorSpace = VkColorSpaceKHR.SrgbNonLinear },
            new VkSurfaceFormatKHR { format = VkFormat.A2B10G10R10UnormPack32, colorSpace = VkColorSpaceKHR.Hdr10St2084EXT },
        ];
        var third = Create();
        Present(third, 0);
        Present(third, 1);
        Assert.True(LayerMenu.Instance.Frames > frames);
        Assert.DoesNotContain(Ask(third, socket, "status").Lines, l => l.StartsWith("menu_problem=", StringComparison.Ordinal));
        Assert.Empty(FakeVulkan.Errors);
    }

    /// <summary>
    /// A swapchain whose images get their memory only as they are acquired (VK_EXT_swapchain_maintenance1): what
    /// draws the menu makes a view of every image at once, which those do not allow. It is said, and nothing is made.
    /// </summary>
    [Fact]
    public void A_swapchain_whose_images_have_no_memory_until_they_are_acquired_gets_no_menu_and_status_says_why()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "the control socket is a Linux one");
        NeedMenu();
        const VkSwapchainCreateFlagsKHR DeferredMemory = (VkSwapchainCreateFlagsKHR)0x8;
        var own = CreateAsAsked(VkFormat.A2B10G10R10UnormPack32, VkColorSpaceKHR.Hdr10St2084EXT, DeferredMemory);
        var plain = Assert.Single(Device.Plain.Values());
        var socket = LayerControl.SocketPath!;
        var frames = LayerMenu.Instance.Frames;
        Assert.Equal("open", Ask(own, socket, "menu open").Text);
        for (var i = 0u; i < 6; i++)
        {
            Present(own, i % 3);
        }

        Assert.Equal(frames, LayerMenu.Instance.Frames);
        Assert.Null(plain.Drawing);
        Assert.Contains(Ask(own, socket, "status").Lines, l => l.StartsWith("menu_problem=", StringComparison.Ordinal) && l.Contains("given their memory only as they are acquired", StringComparison.Ordinal));
        Assert.Empty(FakeVulkan.Errors);
    }

    /// <summary>Ten bits of SDR, which DXVK asks for where it can and which is left alone where there is no HDR: the menu is drawn there as on eight.</summary>
    [Fact]
    public void On_ten_bits_of_sdr_the_menu_is_drawn_as_on_eight()
    {
        NeedMenu();
        FakeChain.SurfaceFormats = [new VkSurfaceFormatKHR { format = VkFormat.A2B10G10R10UnormPack32, colorSpace = VkColorSpaceKHR.SrgbNonLinear }];
        var own = Create(VkFormat.A2B10G10R10UnormPack32, VkColorSpaceKHR.SrgbNonLinear);
        var plain = Assert.Single(Device.Plain.Values());
        Assert.Equal(MenuEncoding.SrgbEncoded, PlainSwapchain.EncodingOf(VkFormat.A2B10G10R10UnormPack32, VkColorSpaceKHR.SrgbNonLinear));
        Assert.Equal(MenuEncoding.SrgbEncoded, PlainSwapchain.EncodingOf(VkFormat.A2R10G10B10UnormPack32, VkColorSpaceKHR.SrgbNonLinear));
        LayerControl.Attach(_keyboard);
        OpenWithTheHotkey(own);
        var frames = LayerMenu.Instance.Frames;
        for (var i = 0u; i < 3; i++)
        {
            Present(own, i);
        }

        Assert.Equal(frames + 3, LayerMenu.Instance.Frames);
        Assert.True(plain.Drawing is { Overlays: >= 3 });
        Assert.Null(plain.NoMenu);
        Assert.Empty(FakeVulkan.Errors);
    }

    /// <summary>
    /// A game that presents on a queue that cannot draw is left alone for that very reason, and the menu that would
    /// say so cannot be drawn by that queue either: the menu is open and not to be seen, and status says why.
    /// </summary>
    [Fact]
    public void On_a_present_queue_that_cannot_draw_nothing_is_drawn_and_status_says_why()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "the control socket is a Linux one");
        NeedMenu();
        _loader.DestroyDevice();
        FakeChain.SecondFamilyFlags = VkQueueFlags.Compute | VkQueueFlags.Transfer;
        Assert.Equal(VkResult.Success, _loader.CreateDevice(queues: 1, secondFamilyQueues: 1, extensions: ["VK_KHR_swapchain"]));
        var own = Create(VkFormat.A2B10G10R10UnormPack32, VkColorSpaceKHR.Hdr10St2084EXT);
        var plain = Assert.Single(Device.Plain.Values());
        var cannotDraw = new VkQueue(FakeChain.QueueOf(_loader.Device, 1, 0));
        var image = 0u;
        void PresentOn(VkQueue queue)
        {
            var handle = new VkSwapchainKHR(own);
            var index = image;
            var games = FakeVulkan.NewSignalledSemaphore();
            var present = new VkPresentInfoKHR { waitSemaphoreCount = 1, pWaitSemaphores = &games, swapchainCount = 1, pSwapchains = &handle, pImageIndices = &index };
            Assert.Equal(FakeChain.PresentResult, _loader.Present(queue, &present));

            // As the game made it: nothing of the layer's is waited on.
            Assert.Equal((nint)(&present), FakeChain.LastPresentInfo);
            Assert.Equal([games.Handle], FakeChain.PresentsSeen[^1].Waits);
        }

        Assert.True(LayerMenu.Instance.Set(true).Succeeded);
        PresentOn(cannotDraw);
        var failures = MenuFailures();
        for (var i = 0; i < 20; i++)
        {
            image = (uint)(i % 3);
            PresentOn(cannotDraw);
        }

        Assert.Equal(failures, MenuFailures());
        Assert.EndsWith("the queue the game presents on cannot draw", plain.NoMenu, StringComparison.Ordinal);
        Assert.Equal(0, plain.Drawing?.Overlays ?? 0);
        var status = new List<string>();
        LayerMenu.Instance.AddStatus(status);
        Assert.Contains("menu=open", status);
        Assert.Contains($"menu_problem={plain.NoMenu}", status);
        Assert.Empty(FakeVulkan.Errors);
    }

    /// <summary>
    /// Any one call failing while the menu is drawn over a game's own frame: the game's present goes down all the
    /// same, and when what the menu recorded was not submitted, what drew it is given up, since the toolkit has
    /// been told of textures that were then never filled. Nothing invalid is done on the way.
    /// </summary>
    [Fact]
    public void A_call_that_fails_while_the_menu_is_drawn_over_the_games_frame_costs_the_menu_and_not_the_present()
    {
        NeedMenu();
        var failed = new List<string>();
        for (var step = 1; step < 40; step++)
        {
            var own = Create(VkFormat.A2B10G10R10UnormPack32, VkColorSpaceKHR.Hdr10St2084EXT);
            var plain = Assert.Single(Device.Plain.Values());
            Assert.True(LayerMenu.Instance.Set(true).Succeeded);
            Present(own, 0);
            Present(own, 1);
            Assert.True(plain.Drawing is { Overlays: 2 });

            FakeVulkan.FailAt = FakeVulkan.FallibleCalls + step;
            FakeVulkan.FailWith = VkResult.ErrorOutOfDeviceMemory;
            Present(own, 2);
            var call = FakeVulkan.FailAt != 0 && FakeVulkan.FallibleCalls >= FakeVulkan.FailAt ? FakeVulkan.Failed : null;
            FakeVulkan.FailAt = 0;
            if (call is not null)
            {
                failed.Add(call);
                if (call == "vkQueueSubmit")
                {
                    Assert.EndsWith("a frame of it could not be submitted", plain.NoMenu, StringComparison.Ordinal);
                }
            }

            // The game goes on presenting, with the menu or without it.
            for (var i = 0u; i < 4; i++)
            {
                Present(own, i % 3);
            }

            Assert.True(plain.NoMenu is not null || plain.Drawing!.Overlays >= 5, $"after {call} failed the menu was neither given up nor drawn");
            LayerMenu.Instance.Set(false);
            DestroySwapchain(own);
            Assert.Equal(0, Device.Plain.Count);
            Assert.Empty(FakeVulkan.Errors);
            if (call is null)
            {
                break;
            }
        }

        TestContext.Current.TestOutputHelper?.WriteLine($"failed in turn: {string.Join(", ", failed)}");
        Assert.Contains("vkQueueSubmit", failed);
    }

    /// <summary>
    /// What the status page calls the conversion's cost is the conversion's: a present with the menu drawn into it
    /// takes many times as long, and is counted and timed apart, however long the menu is looked at.
    /// </summary>
    [Fact]
    public void Presents_with_the_menu_in_them_are_timed_apart_from_the_conversions()
    {
        NeedMenu();
        var swapchain = Create();
        LayerControl.Attach(_keyboard);
        for (var i = 0u; i < PresentStats.WarmUpPresents + 8; i++)
        {
            Present(swapchain, i % 3);
        }

        var converted = Device.ConvertedStats;
        Assert.Equal(8, converted.Measured);
        Assert.Equal(0, Device.MenuStats.Presents);

        OpenWithTheHotkey(swapchain);
        var measured = converted.Measured;
        var presents = converted.Presents;
        var withMenu = Device.MenuStats.Presents;
        for (var i = 0u; i < 40; i++)
        {
            Present(swapchain, i % 3);
        }

        // Counted among the converted presents, as they are; timed with the menu's.
        Assert.Equal(presents + 40, converted.Presents);
        Assert.Equal(measured, converted.Measured);
        Assert.Equal(withMenu + 40, Device.MenuStats.Presents);
        Assert.True(Device.MenuStats.Measured > 0);

        Tap(swapchain, Escape);
        Assert.False(LayerMenu.Instance.IsOpen);
        measured = converted.Measured;
        withMenu = Device.MenuStats.Presents;
        for (var i = 0u; i < 5; i++)
        {
            Present(swapchain, i % 3);
        }

        Assert.Equal(measured + 5, converted.Measured);
        Assert.Equal(withMenu, Device.MenuStats.Presents);
    }

    /// <summary>
    /// Where the pointer is, is counted from the corner of the window it is over. With two windows, the pointer over
    /// the other one is not the menu's: only the keyboard of the menu's own window says where the menu's pointer is.
    /// </summary>
    [Fact]
    public void A_pointer_over_another_of_the_games_windows_is_not_the_menus()
    {
        NeedMenu();
        var swapchain = Create();
        using var other = new PressedKeyboard();
        LayerControl.Attach(_keyboard);
        LayerControl.Attach(other);
        try
        {
            Device.Instance!.Surfaces.Find((nint)_surface)!.Keyboard = _keyboard;
            OpenWithTheHotkey(swapchain);
            Present(swapchain, 2);

            // The other window's keyboard has the pointer, at a place that in this window would be on the menu.
            var pointed = LayerMenu.Instance.Pointed;
            other.Pointing = new PointerState { Inside = true, X = 60, Y = 60, Buttons = PointerButtons.Left };
            for (var i = 0u; i < 6; i++)
            {
                Present(swapchain, i % 3);
            }

            Assert.Equal(pointed, LayerMenu.Instance.Pointed);
            Assert.True(InForce.Enabled);

            // It comes over this window: now it is the menu's.
            other.Pointing = default;
            _keyboard.Pointing = new PointerState { Inside = true, X = 60, Y = 60 };
            for (var i = 0u; i < 3; i++)
            {
                Present(swapchain, i);
            }

            Assert.Equal(pointed + 3, LayerMenu.Instance.Pointed);
        }
        finally
        {
            Device.Instance!.Surfaces.Find((nint)_surface)!.Keyboard = null;
            LayerControl.Detach(other);
        }
    }

    /// <summary>
    /// On a scaled desktop a Wayland pointer is told in units that are larger than the picture's pixels. With the
    /// display's scale stated, a click half as far across and down lands where one at the full distance did.
    /// </summary>
    [Fact]
    public void With_the_displays_scale_stated_the_pointer_is_taken_to_the_pixel_it_is_over()
    {
        NeedMenu();
        var swapchain = Create();
        LayerControl.Attach(_keyboard);
        OpenWithTheHotkey(swapchain);
        Present(swapchain, 2);
        TurnTo(swapchain, "Picture");

        // Where the first setting is, for a pointer told in units of so many pixels: the click that switches HDR off.
        int Find(int x, float scale)
        {
            for (var y = 20; y < 300; y += 4)
            {
                var (atX, atY) = (x / scale, y / scale);
                _keyboard.Pointing = new PointerState { Inside = true, X = atX, Y = atY };
                Present(swapchain, 0);
                _keyboard.Pointing = new PointerState { Inside = true, X = atX, Y = atY, Buttons = PointerButtons.Left };
                Present(swapchain, 1);
                _keyboard.Pointing = new PointerState { Inside = true, X = atX, Y = atY };
                Present(swapchain, 2);
                if (!InForce.Enabled)
                {
                    // And on again, for the next search.
                    _keyboard.Pointing = new PointerState { Inside = true, X = atX, Y = atY, Buttons = PointerButtons.Left };
                    Present(swapchain, 0);
                    _keyboard.Pointing = new PointerState { Inside = true, X = atX, Y = atY };
                    Present(swapchain, 1);
                    Assert.True(InForce.Enabled);
                    return y;
                }
            }

            return -1;
        }

        var plain = Find(60, 1f);
        Assert.True(plain > 0, "no click down the menu switched HDR off");

        var live = LayerControl.Live!;
        Assert.Equal(ControlResult.Ok(), live.Take(live.Current.Hdr, live.Current.Overlay with { PointerScale = 2f }));

        // Half as far in the surface's units is as far in pixels. (Were the scale not applied, the click that
        // switches HDR would be found twice as far down.)
        Assert.Equal(plain, Find(60, 2f));
        Assert.Equal(ControlResult.Ok(), live.Take(live.Current.Hdr, live.Current.Overlay with { PointerScale = 1f }));
    }

    /// <summary>
    /// The mouse works the menu while the game's pointer is over the picture: the layer follows the pointer only
    /// while the menu is open, draws a cursor of its own where it takes the pointer to be, and a click on a control
    /// is a click on it.
    /// </summary>
    [Fact]
    public void The_games_pointer_works_the_menu_while_it_is_open_and_is_not_followed_when_it_is_closed()
    {
        NeedMenu();
        var swapchain = Create();
        LayerControl.Attach(_keyboard);
        _keyboard.Pointing = new PointerState { Inside = true, X = 60, Y = 20 };
        for (var i = 0u; i < 4; i++)
        {
            Present(swapchain, i % 3);
        }

        Assert.False(_keyboard.WatchPointer);
        var pointed = LayerMenu.Instance.Pointed;

        OpenWithTheHotkey(swapchain);
        Present(swapchain, 2);
        Assert.True(_keyboard.WatchPointer);
        Assert.True(LayerMenu.Instance.Pointed > pointed);
        TurnTo(swapchain, "Picture");

        // Down the menu at one place across it, a click at each step, until the first control that is a setting
        // takes one: HDR is switched off by it, in the settings in force.
        Assert.True(InForce.Enabled);
        var clicked = -1;
        for (var y = 20; y < 300 && clicked < 0; y += 4)
        {
            _keyboard.Pointing = new PointerState { Inside = true, X = 60, Y = y };
            Present(swapchain, 0);
            _keyboard.Pointing = new PointerState { Inside = true, X = 60, Y = y, Buttons = PointerButtons.Left };
            Present(swapchain, 1);
            _keyboard.Pointing = new PointerState { Inside = true, X = 60, Y = y };
            Present(swapchain, 2);
            if (!InForce.Enabled)
            {
                clicked = y;
            }
        }

        Assert.True(clicked > 0, "no click down the menu switched HDR off");
        Assert.True(LayerMenu.Instance.IsOpen);

        // The same click again switches it back on.
        _keyboard.Pointing = new PointerState { Inside = true, X = 60, Y = clicked, Buttons = PointerButtons.Left };
        Present(swapchain, 0);
        _keyboard.Pointing = new PointerState { Inside = true, X = 60, Y = clicked };
        Present(swapchain, 1);
        Assert.True(InForce.Enabled);

        // Outside the picture, or not the game's at all, the pointer is nothing to the menu: a button held there
        // clicks nothing, and the keys go on working it.
        pointed = LayerMenu.Instance.Pointed;
        _keyboard.Pointing = new PointerState { Inside = true, X = 5000, Y = clicked, Buttons = PointerButtons.Left };
        Present(swapchain, 2);
        _keyboard.Pointing = new PointerState { Inside = false, X = 60, Y = clicked, Buttons = PointerButtons.Left };
        Present(swapchain, 0);
        _keyboard.Pointing = default;
        Present(swapchain, 1);
        Assert.Equal(pointed, LayerMenu.Instance.Pointed);
        Assert.True(InForce.Enabled);

        // The wheel is passed on while the pointer is over the picture, and a frame with the mouse in it allocates
        // nothing either.
        _keyboard.Pointing = new PointerState { Inside = true, X = 60, Y = clicked };
        for (var i = 0u; i < 30; i++)
        {
            Present(swapchain, i % 3);
        }

        var allocated = LayerMenu.Instance.AllocatedBytes;
        var control = LayerControl.AllocatedBytes;
        for (var i = 0u; i < 300; i++)
        {
            _keyboard.Pointing = new PointerState { Inside = true, X = 60 + (i % 50), Y = clicked + (i % 7) };
            _keyboard.Turned = (i % 10) == 0 ? 120 : 0;
            Present(swapchain, i % 3);
        }

        Assert.Equal(allocated, LayerMenu.Instance.AllocatedBytes);
        Assert.Equal(control, LayerControl.AllocatedBytes);

        // Closed: the pointer is let go of at the next look at the keyboard.
        Tap(swapchain, Escape);
        Assert.False(LayerMenu.Instance.IsOpen);
        Present(swapchain, 2);
        Assert.False(_keyboard.WatchPointer);
        Assert.Empty(FakeVulkan.Errors);
    }

    /// <summary>
    /// Opened and closed a thousand times in one game: the menu is the same menu each time, what draws it is made
    /// once for its swapchain and kept, and nothing is left on the device that was not there after the first time.
    /// </summary>
    [Fact]
    public void Opening_and_closing_the_menu_a_thousand_times_makes_nothing_new()
    {
        NeedMenu();
        var swapchain = Create();
        LayerControl.Attach(_keyboard);
        void Cycle(uint from)
        {
            Assert.True(LayerMenu.Instance.Set(true).Succeeded);
            Present(swapchain, from % 3);
            Present(swapchain, (from + 1) % 3);
            Present(swapchain, (from + 2) % 3);
            Assert.True(LayerMenu.Instance.Set(false).Succeeded);
            Present(swapchain, from % 3);
        }

        for (var i = 0u; i < 5; i++)
        {
            Cycle(i);
        }

        // What the game itself leaves is a semaphore for each of its presents (this test's own, never destroyed):
        // 4,000 of them. Everything else on the device is the layer's.
        static string[] Layers() => [.. FakeVulkan.Live.Where(kind => kind != "semaphore")];
        var semaphores = FakeVulkan.Live.Count(kind => kind == "semaphore");
        var live = Layers();
        var frames = LayerMenu.Instance.Frames;
        static string Failures()
        {
            var summary = LayerMenu.Instance.Summary() ?? string.Empty;
            return summary[summary.IndexOf("menu_failures=", StringComparison.Ordinal)..];
        }

        var failures = Failures();
        for (var i = 0u; i < 1000; i++)
        {
            Cycle(i);
        }

        Assert.Equal(frames + 3000, LayerMenu.Instance.Frames);

        // Nothing but buffers may differ, and of those only this: each of the three pictures has its triangles'
        // two and, from the first time the toolkit's texture changes in a frame drawn over it, one the texture's
        // pixels are copied from. Which frames those are is the toolkit's business (it draws its letters as they
        // are first needed), so a picture may get its third after the first five rounds. Nine is all there can be.
        static string[] But(string[] kinds) => [.. kinds.Where(kind => kind != "buffer")];
        var after = Layers();
        Assert.Equal(But(live), But(after));
        Assert.InRange(after.Length - But(after).Length, live.Length - But(live).Length, 9);
        Assert.Equal(semaphores + 4000, FakeVulkan.Live.Count(kind => kind == "semaphore"));
        Assert.StartsWith("menu_failures=", failures, StringComparison.Ordinal);
        Assert.Equal(failures, Failures());
        Assert.False(LayerMenu.Instance.IsOpen);
        Assert.Empty(FakeVulkan.Errors);
    }
}
