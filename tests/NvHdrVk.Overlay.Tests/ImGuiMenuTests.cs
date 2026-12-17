using NvHdrVk.Core.Settings;
using NvHdrVk.Vulkan.Tests.Support;
using NvVkCommon.Core.Color;

namespace NvHdrVk.Overlay.Tests;

/// <summary>
/// The menu drawn with Dear ImGui and worked with keys and a pointer, with no GPU: what comes out is the model and
/// the lists of triangles. Dear ImGui has one context at a time for the process, so everything that draws a menu is in
/// the one serial collection, with the tests that have a device.
/// </summary>
[Collection(GpuSerialDefinition.Name)]
public sealed unsafe class ImGuiMenuTests
{
    private const int Width = 1920;
    private const int Height = 1080;

    private readonly MenuModel _model = new();
    private MenuInput _input = new() { Width = Width, Height = Height, Seconds = 1f / 60 };

    [Fact]
    public void A_frame_of_menu_is_triangles_inside_the_picture()
    {
        using var menu = MenuSupport.NewMenu();
        Frames(menu, 3);
        var data = menu.DrawData;
        Assert.True(data != null);
        Assert.True(data->TotalVtxCount > 100, $"{data->TotalVtxCount} vertices");
        Assert.True(data->TotalIdxCount >= data->TotalVtxCount);
        Assert.Equal((Width, Height), ((int)data->DisplaySize.X, (int)data->DisplaySize.Y));
        for (var l = 0; l < data->CmdListsCount; l++)
        {
            var list = data->CmdLists.Data[l].Handle;
            for (var v = 0; v < list->VtxBuffer.Size; v++)
            {
                var at = list->VtxBuffer.Data[v].Pos;
                Assert.InRange(at.X, -1f, Width + 1f);
                Assert.InRange(at.Y, -1f, Height + 1f);
            }
        }
    }

    [Fact]
    public void The_keys_walk_the_controls_and_change_what_they_land_on()
    {
        using var menu = MenuSupport.NewMenu();
        Frames(menu, 3);
        Assert.True(_model.Hdr.Enabled);

        // The highlight starts on the first control, "Enable": space unticks it, enter ticks it again.
        Tap(menu, MenuKeys.Press);
        Assert.False(_model.Hdr.Enabled);
        Tap(menu, MenuKeys.Accept);
        Assert.True(_model.Hdr.Enabled);

        // The peak, a slider: a step each way, ten with Shift, and no further than its limits.
        Tap(menu, MenuKeys.Down);
        Assert.Equal(1000, _model.Hdr.PeakNits);
        Tap(menu, MenuKeys.Right);
        Assert.Equal(1010, _model.Hdr.PeakNits);
        Tap(menu, MenuKeys.Left);
        Tap(menu, MenuKeys.Left);
        Assert.Equal(990, _model.Hdr.PeakNits);
        Tap(menu, MenuKeys.Right, MenuKeys.Shift);
        Assert.Equal(1090, _model.Hdr.PeakNits);
        for (var i = 0; i < 12; i++)
        {
            Tap(menu, MenuKeys.Right, MenuKeys.Shift);
        }

        Assert.Equal(HdrLimits.MaxPeakNits, _model.Hdr.PeakNits);
        Assert.True(_model.Hdr.IsValid);

        // The comparison, a choice, five controls further down: right is the next name and left the one before,
        // without opening the list.
        for (var i = 0; i < 5; i++)
        {
            Tap(menu, MenuKeys.Down);
        }

        Assert.Equal(CompareMode.Off, _model.Hdr.Compare);
        Tap(menu, MenuKeys.Left);
        Assert.Equal(CompareMode.Off, _model.Hdr.Compare);
        Tap(menu, MenuKeys.Right);
        Assert.Equal(CompareMode.Split, _model.Hdr.Compare);
        Tap(menu, MenuKeys.Left);
        Assert.Equal(CompareMode.Off, _model.Hdr.Compare);
    }

    [Fact]
    public void A_key_that_is_held_goes_on_moving_the_value()
    {
        using var menu = MenuSupport.NewMenu();
        Frames(menu, 3);
        Tap(menu, MenuKeys.Down);

        // A second and a half at 60 frames a second: the first step, a pause, then steps one after another.
        _input.Held = MenuKeys.Right;
        _input.Pressed = MenuKeys.Right;
        Frames(menu, 90);
        _input.Held = MenuKeys.None;
        Frames(menu, 2);
        Assert.InRange(_model.Hdr.PeakNits, 1100, 1400);
    }

    [Fact]
    public void A_list_of_choices_opens_and_is_chosen_from_with_the_keys()
    {
        using var menu = MenuSupport.NewMenu();
        Frames(menu, 3);
        for (var i = 0; i < 6; i++)
        {
            Tap(menu, MenuKeys.Down); // to the comparison, the last control of the page
        }

        // Open it, down two names, take that one.
        Tap(menu, MenuKeys.Press);
        Tap(menu, MenuKeys.Down);
        Tap(menu, MenuKeys.Down);
        Tap(menu, MenuKeys.Accept);
        Assert.Equal(CompareMode.SideBySide, _model.Hdr.Compare);

        // Open it again and think better of it: Escape closes the list, and not the menu.
        Tap(menu, MenuKeys.Press);
        Tap(menu, MenuKeys.Up);
        Tap(menu, MenuKeys.Cancel);
        Assert.Equal((CompareMode.SideBySide, MenuRequests.None), (_model.Hdr.Compare, _model.Requests));
        Tap(menu, MenuKeys.Cancel);
        Assert.Equal(MenuRequests.Close, _model.Requests);
    }

    [Fact]
    public void Tab_and_the_page_keys_turn_the_pages_round_and_round()
    {
        using var menu = MenuSupport.NewMenu();
        Frames(menu, 3);
        Assert.Equal(MenuPage.Picture, _model.Page);
        Tap(menu, MenuKeys.Next);
        Assert.Equal(MenuPage.Status, _model.Page);
        Tap(menu, MenuKeys.PageDown);
        Assert.Equal(MenuPage.Menu, _model.Page);
        Tap(menu, MenuKeys.Next);
        Assert.Equal(MenuPage.Calibrate, _model.Page);
        Tap(menu, MenuKeys.Next);
        Assert.Equal(MenuPage.Picture, _model.Page);
        Tap(menu, MenuKeys.Next, MenuKeys.Shift);
        Assert.Equal(MenuPage.Calibrate, _model.Page);
        Tap(menu, MenuKeys.PageUp);
        Assert.Equal(MenuPage.Menu, _model.Page);
        Tap(menu, MenuKeys.PageUp);
        Assert.Equal(MenuPage.Status, _model.Page);

        // On the menu's own page the keys work its controls as on the first, from the first of them.
        Tap(menu, MenuKeys.Next);
        Tap(menu, MenuKeys.Right);
        Assert.Equal(1.05f, _model.Overlay.Scale, 3);
        Tap(menu, MenuKeys.Down);
        Tap(menu, MenuKeys.Right);
        Assert.Equal(OverlayPosition.TopRight, _model.Overlay.Position);
    }

    /// <summary>The calibration page with the keys: the pattern, the settings it is for, and the button that takes the desktop's word.</summary>
    [Fact]
    public void The_calibration_page_chooses_a_pattern_and_matches_the_display()
    {
        using var menu = MenuSupport.NewMenu();
        _model.Status = new MenuStatus { Width = Width, Height = Height, Converting = true };
        Frames(menu, 3);
        Assert.Empty(Markers(menu));
        Tap(menu, MenuKeys.Next, MenuKeys.Shift);
        Assert.Equal(MenuPage.Calibrate, _model.Page);
        Assert.Equal(CalibrationPattern.None, _model.Showing);
        Assert.Empty(Markers(menu));

        // Nothing is known of the display: the first control is the pattern, and under it the peak.
        Tap(menu, MenuKeys.Right);
        Assert.Equal(CalibrationPattern.Peak, _model.Showing);
        Assert.Equal([MenuModel.PatternFieldNits, 1000f, 0f], Markers(menu));
        Tap(menu, MenuKeys.Down);
        Tap(menu, MenuKeys.Right);
        Assert.Equal(1010, _model.Hdr.PeakNits);
        Assert.Equal([MenuModel.PatternFieldNits, 1010f, 0f], Markers(menu));

        // The other pattern: TrueHDR's middle grey beside the desktop's.
        Tap(menu, MenuKeys.Up);
        Tap(menu, MenuKeys.Right);
        Assert.Equal(CalibrationPattern.Brightness, _model.Showing);
        Assert.Equal([203f * MenuModel.MiddleGreyOfWhite, 50f, 0f], Markers(menu));

        // On another page nothing is drawn over the picture, and on this one again it is.
        Tap(menu, MenuKeys.Next);
        Assert.Equal(MenuPage.Picture, _model.Page);
        Assert.Empty(Markers(menu));
        Tap(menu, MenuKeys.Next, MenuKeys.Shift);
        Assert.Equal([203f * MenuModel.MiddleGreyOfWhite, 50f, 0f], Markers(menu));

        // The desktop says what the display shows: the button above the pattern takes its word, and is gone
        // once the peak is what it would make it.
        _model.Display = new DisplayLuminance(800, 500);
        Frames(menu, 2);
        Tap(menu, MenuKeys.Up);
        Tap(menu, MenuKeys.Press);
        Assert.Equal(400, _model.Hdr.PeakNits);
        Assert.True(_model.Hdr.IsValid);
        Tap(menu, MenuKeys.Press);
        Tap(menu, MenuKeys.Accept);
        Assert.Equal(400, _model.Hdr.PeakNits);

        // An SDR picture: no pattern, whatever was chosen, and the page is still there to be read.
        _model.Status = new MenuStatus { Width = Width, Height = Height, Converting = false };
        Frames(menu, 2);
        Assert.Equal(CalibrationPattern.None, _model.Showing);
        Assert.Empty(Markers(menu));
        Assert.Equal(0, ImGuiMenu.ToolkitErrors);
    }

    /// <summary>The luminances the last frame's lists ask for, in the order they are drawn in.</summary>
    private static float[] Markers(ImGuiMenu menu)
    {
        var found = new List<float>();
        var data = menu.DrawData;
        for (var l = 0; l < data->CmdListsCount; l++)
        {
            var list = data->CmdLists.Data[l].Handle;
            for (var c = 0; c < list->CmdBuffer.Size; c++)
            {
                if (list->CmdBuffer.Data[c].UserCallback == MenuRenderer.LuminanceMarker)
                {
                    found.Add(BitConverter.UInt32BitsToSingle((uint)(nuint)list->CmdBuffer.Data[c].UserCallbackData));
                }
            }
        }

        return [.. found];
    }

    [Fact]
    public void The_buttons_ask_for_what_they_say()
    {
        using var menu = MenuSupport.NewMenu();
        Frames(menu, 3);

        // End is the last thing on the page, the row of buttons: the first of them, then along the row.
        Tap(menu, MenuKeys.End);
        var asked = MenuRequests.None;
        for (var i = 0; i < 3; i++)
        {
            _model.Requests = MenuRequests.None;
            Tap(menu, MenuKeys.Press);
            asked |= _model.Requests;
            Assert.Equal(1, System.Numerics.BitOperations.PopCount((uint)_model.Requests));
            Tap(menu, MenuKeys.Right);
        }

        Assert.Equal(MenuRequests.SaveForGame | MenuRequests.SaveForAll | MenuRequests.Reset, asked);

        // A save button that says "Saved" is the same button: the highlight stays on it, and it saves again.
        Tap(menu, MenuKeys.Left);
        Tap(menu, MenuKeys.Left);
        foreach (var save in new[] { MenuRequests.SaveForGame, MenuRequests.SaveForAll })
        {
            _model.Saved = save;
            Frames(menu, 2);
            _model.Requests = MenuRequests.None;
            Tap(menu, MenuKeys.Press);
            Assert.Equal(save, _model.Requests);
            Tap(menu, MenuKeys.Right);
        }

        _model.Saved = MenuRequests.None;
    }

    /// <summary>
    /// The menu's page with the keys: a key control listens when it is pressed and stops when it is pressed again,
    /// when Escape is pressed (which then does not close the menu), or when the page is left. The last button asks for
    /// the default keys.
    /// </summary>
    [Fact]
    public void A_key_control_listens_until_it_is_pressed_again_or_escaped_or_left()
    {
        using var menu = MenuSupport.NewMenu();
        _model.MenuKeyName.Set("Shift+F6");
        _model.ToggleKeyName.Set("Shift+F7");
        Frames(menu, 3);
        Tap(menu, MenuKeys.PageDown);
        Tap(menu, MenuKeys.PageDown);
        Assert.Equal(MenuPage.Menu, _model.Page);

        Tap(menu, MenuKeys.End);
        _model.Requests = MenuRequests.None;
        Tap(menu, MenuKeys.Press);
        Assert.Equal(MenuRequests.DefaultKeys, _model.Requests);

        Tap(menu, MenuKeys.Up);
        var named = Vertices(menu);
        Tap(menu, MenuKeys.Press);
        Assert.Equal(MenuSetting.ToggleKey, _model.Recording);

        // It says what it wants instead of the key's name.
        Assert.NotEqual(named, Vertices(menu));
        Tap(menu, MenuKeys.Accept);
        Assert.Null(_model.Recording);

        Tap(menu, MenuKeys.Up);
        Tap(menu, MenuKeys.Accept);
        Assert.Equal(MenuSetting.MenuKey, _model.Recording);
        _model.Requests = MenuRequests.None;
        Tap(menu, MenuKeys.Cancel);
        Assert.Null(_model.Recording);
        Assert.Equal(MenuRequests.None, _model.Requests);

        Tap(menu, MenuKeys.Press);
        Assert.Equal(MenuSetting.MenuKey, _model.Recording);
        Tap(menu, MenuKeys.Next);
        Assert.Equal(MenuPage.Calibrate, _model.Page);
        Assert.Null(_model.Recording);
        Assert.Equal(0, ImGuiMenu.ToolkitErrors);
    }

    private static int Vertices(ImGuiMenu menu) => menu.DrawData->TotalVtxCount;

    [Fact]
    public void Escape_asks_for_the_menu_to_be_closed()
    {
        using var menu = MenuSupport.NewMenu();
        Frames(menu, 3);
        Assert.Equal(MenuRequests.None, _model.Requests);
        Tap(menu, MenuKeys.Cancel);
        Assert.Equal(MenuRequests.Close, _model.Requests);
    }

    [Fact]
    public void A_key_down_and_up_between_two_frames_is_still_a_press()
    {
        using var menu = MenuSupport.NewMenu();
        Frames(menu, 3);

        // Never held at a frame: only among the presses.
        _input.Pressed = MenuKeys.Press;
        Frames(menu, 1);
        _input.Pressed = MenuKeys.None;
        Frames(menu, 3);
        Assert.False(_model.Hdr.Enabled);
    }

    [Fact]
    public void The_pointer_presses_what_it_is_over()
    {
        using var menu = MenuSupport.NewMenu();
        _model.Set(MenuSetting.MenuPosition, (int)OverlayPosition.TopLeft);
        Frames(menu, 3);

        // Find the tick box by looking: sweep down the left of the menu, clicking, until the setting changes.
        var changed = false;
        for (var y = 30; y < 300 && !changed; y += 6)
        {
            _input.HasPointer = true;
            (_input.PointerX, _input.PointerY) = (48, y);
            Frames(menu, 2);
            _input.Buttons = MenuButtons.Left;
            Frames(menu, 2);
            _input.Buttons = MenuButtons.None;
            Frames(menu, 2);
            changed = !_model.Hdr.Enabled;
        }

        Assert.True(changed, "no click anywhere down the menu's left changed 'Enable'");
    }

    /// <summary>
    /// A slider held by the pointer when the pointer leaves the picture is let go of where it is. (Told only that
    /// the pointer is nowhere, the toolkit keeps the button down and takes nowhere for the slider's far left.)
    /// </summary>
    [Fact]
    public void A_slider_the_pointer_is_dragging_stays_where_it_is_when_the_pointer_leaves_the_picture()
    {
        using var menu = MenuSupport.NewMenu();
        _model.Set(MenuSetting.MenuPosition, (int)OverlayPosition.TopLeft);
        Frames(menu, 3);

        // Find a slider by looking: sweep down the menu pressing, until a number follows the pointer along. From
        // below the names of the pages, which a press would turn.
        var held = false;
        for (var y = Top(menu) + 76; y < 500 && !held; y += 6)
        {
            _input.HasPointer = true;
            (_input.PointerX, _input.PointerY) = (150, y);
            Frames(menu, 2);
            var before = _model.Hdr;
            _input.Buttons = MenuButtons.Left;
            Frames(menu, 2);
            _input.PointerX = 190;
            Frames(menu, 2);
            var there = _model.Hdr;
            _input.PointerX = 230;
            Frames(menu, 2);
            held = _model.Hdr != there && there != before && _model.Hdr.Enabled == before.Enabled && _model.Hdr.Compare == before.Compare;
            if (!held)
            {
                // Something else: let go, close the list it may have opened, and tick again the box it may have
                // unticked.
                _input.Buttons = MenuButtons.None;
                Frames(menu, 2);
                Tap(menu, MenuKeys.Cancel);
                if (_model.Hdr.Enabled != before.Enabled)
                {
                    _input.Buttons = MenuButtons.Left;
                    Frames(menu, 2);
                    _input.Buttons = MenuButtons.None;
                    Frames(menu, 2);
                    Assert.Equal(before.Enabled, _model.Hdr.Enabled);
                }
            }
        }

        Assert.True(held, "no press anywhere down the menu took hold of a slider");
        var dragged = _model.Hdr;

        // Off the picture with the button still down, as a drag that overshoots a window's edge is.
        _input.HasPointer = false;
        Frames(menu, 4);
        Assert.Equal(dragged, _model.Hdr);

        // And back, the button long since let go: nothing is held, and nothing follows the pointer.
        _input.HasPointer = true;
        _input.Buttons = MenuButtons.None;
        (_input.PointerX, _input.PointerY) = (150, _input.PointerY);
        Frames(menu, 4);
        Assert.Equal(dragged, _model.Hdr);
        Assert.Equal(0, ImGuiMenu.ToolkitErrors);
    }

    /// <summary>A time between frames that is no number is not passed on: the toolkit would end the game over it.</summary>
    [Theory]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    [InlineData(float.NegativeInfinity)]
    [InlineData(-1f)]
    [InlineData(0f)]
    public void A_time_between_frames_that_makes_no_sense_is_put_right(float seconds)
    {
        using var menu = MenuSupport.NewMenu();
        Frames(menu, 2);
        _input.Seconds = seconds;
        Frames(menu, 4);
        Assert.True(menu.DrawData->TotalVtxCount > 100);
    }

    [Fact]
    public void The_pages_show_what_the_model_says_and_only_that()
    {
        using var menu = MenuSupport.NewMenu();
        Frames(menu, 3);

        // A reason is words on the page.
        var plain = menu.DrawData->TotalVtxCount;
        _model.Status = _model.Status with { Converting = false };
        _model.Reason.Set("The game presents HDR itself: 100% of it is left alone.");
        Frames(menu, 3);
        Assert.True(menu.DrawData->TotalVtxCount > plain);
    }

    [Fact]
    public void The_menu_is_the_same_share_of_a_bigger_picture_and_follows_its_size_setting()
    {
        using var menu = MenuSupport.NewMenu();
        _model.Set(MenuSetting.MenuPosition, (int)OverlayPosition.TopLeft);
        Frames(menu, 3);
        var small = Extent(menu);

        (_input.Width, _input.Height) = (3840, 2160);
        Frames(menu, 3);
        var big = Extent(menu);
        Assert.InRange(big.Width / small.Width, 1.9f, 2.1f);
        Assert.InRange(big.Height / small.Height, 1.9f, 2.1f);

        _model.Set(MenuSetting.MenuScale, 0.5f);
        Frames(menu, 3);
        var halved = Extent(menu);
        Assert.InRange(halved.Width / big.Width, 0.45f, 0.55f);
    }

    [Theory]
    [InlineData(OverlayPosition.TopLeft, 0f, 0f)]
    [InlineData(OverlayPosition.TopRight, 1f, 0f)]
    [InlineData(OverlayPosition.BottomLeft, 0f, 1f)]
    [InlineData(OverlayPosition.BottomRight, 1f, 1f)]
    [InlineData(OverlayPosition.Center, 0.5f, 0.5f)]
    public void The_menu_sits_where_its_position_says(OverlayPosition position, float across, float down)
    {
        using var menu = MenuSupport.NewMenu();
        _model.Set(MenuSetting.MenuPosition, (int)position);
        Frames(menu, 3);
        var extent = Extent(menu);
        var centre = (X: extent.Left + (extent.Width / 2), Y: extent.Top + (extent.Height / 2));
        var expected = (X: (extent.Width / 2) + 24 + ((Width - extent.Width - 48) * across), Y: (extent.Height / 2) + 24 + ((Height - extent.Height - 48) * down));
        Assert.InRange(centre.X - expected.X, -2f, 2f);
        Assert.InRange(centre.Y - expected.Y, -2f, 2f);
    }

    [Fact]
    public void A_frame_allocates_nothing()
    {
        using var menu = MenuSupport.NewMenu();
        _model.Game.Set("Game.exe");
        _model.Source.Set("B8G8R8A8Unorm, sRGB");
        _model.Target.Set("HDR10");
        _model.MenuKeyName.Set("Shift+F6");
        _model.ToggleKeyName.Set("Ctrl+Alt+Shift+Super+PrintScreen");
        _model.Status = new MenuStatus { Width = Width, Height = Height, Converting = true, TrueHdr = TrueHdrState.Waiting, PresentMedianNs = 4500, PresentHighNs = 9250, FramesPerSecond = 120, GpuMemoryBytes = 207L << 20 };

        // Keys, the pointer, every page, values changing: all of it once before anything is counted.
        var frame = 0;
        void Busy(int frames)
        {
            for (var i = 0; i < frames; i++, frame++)
            {
                var key = (frame / 8 % 16) switch { 0 or 1 or 2 => MenuKeys.Down, 3 or 4 => MenuKeys.Right, 5 => MenuKeys.Press, 6 => MenuKeys.Accept, 7 => MenuKeys.Cancel, 9 => MenuKeys.Next, 10 => MenuKeys.Shift | MenuKeys.Right, _ => MenuKeys.Left };
                var held = frame % 8 < 4 ? key : MenuKeys.None;
                _input.Pressed = held & ~_input.Held;
                _input.Held = held;
                _input.HasPointer = frame % 2000 > 1000;
                (_input.PointerX, _input.PointerY) = (100 + (frame % 700), 100 + (frame % 500));
                _input.Buttons = frame % 97 < 3 ? MenuButtons.Left : MenuButtons.None;
                _model.Requests = MenuRequests.None;
                _model.Status = _model.Status with { FramesPerSecond = 100 + (frame % 40) };
                menu.Frame(_model, _input);
            }
        }

        Busy(4000);
        Assert.Equal(0, Allocations.Measure(() => Busy(4000)));

        // And the toolkit had nothing to put right in how it was called.
        Assert.Equal(0, ImGuiMenu.ToolkitErrors);
    }

    [Fact]
    public void Opening_and_closing_a_thousand_times_leaves_nothing_behind()
    {
        using var menu = MenuSupport.NewMenu();
        void Cycles(int count)
        {
            for (var i = 0; i < count; i++)
            {
                menu.Opened();
                Frames(menu, 2);
                Tap(menu, MenuKeys.Down);
                Tap(menu, MenuKeys.Cancel);
                Assert.Equal(MenuRequests.Close, _model.Requests);
                _model.Requests = MenuRequests.None;
            }
        }

        // A few first, for what the toolkit makes once and keeps.
        Cycles(10);
        var vertices = menu.DrawData->TotalVtxCount;
        var before = menu.ToolkitAllocations;
        Cycles(1000);
        Assert.Equal(vertices, menu.DrawData->TotalVtxCount);
        Assert.Equal(before, menu.ToolkitAllocations);
    }

    /// <summary>
    /// The toolkit's assertions are in the library as it is packaged, and one that fails ends the process, which in
    /// the layer is the game. So: everything a game and a person can do to the menu, at random and for a long time,
    /// in sizes from one pixel to 8K. The test passes by still being here.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Whatever_is_done_to_the_menu_it_goes_on(int seed)
    {
        using var menu = MenuSupport.NewMenu();
        var random = new Random(seed);
        (int Width, int Height)[] sizes = [(1, 1), (64, 36), (640, 360), (1280, 720), (1920, 1080), (3840, 2160), (7680, 4320), (720, 1280), (5120, 1440), (0, 0), (-5, -5)];
        var keys = Enum.GetValues<MenuKeys>();
        var settings = Enum.GetValues<MenuSetting>();
        for (var frame = 0; frame < 20_000; frame++)
        {
            if (random.Next(400) == 0)
            {
                (_input.Width, _input.Height) = sizes[random.Next(sizes.Length)];
            }

            if (random.Next(40) == 0)
            {
                var control = MenuModel.ControlOf(settings[random.Next(settings.Length)]);
                _model.Set(control.Setting, control.Minimum - 1 + ((float)random.NextDouble() * (control.Maximum - control.Minimum + 2)));
            }

            if (random.Next(300) == 0)
            {
                menu.Opened();
            }

            if (random.Next(500) == 0)
            {
                _model.Status = _model.Status with { Converting = random.Next(2) == 0, TrueHdr = (TrueHdrState)random.Next(4), PresentMedianNs = random.NextInt64(1L << 40), GpuMemoryBytes = random.NextInt64(1L << 50), FramesPerSecond = random.Next(100000) };
                _model.Reason.Set(random.Next(2) == 0 ? "" : new string('%', random.Next(300)) + "s %n 100% of it");
                _model.Message.Set(random.Next(2) == 0 ? "" : "Saved for Game.exe \u00e9\u4e16\ud83d\ude00 %d");
            }

            // Keys in any combination, a few frames each.
            if (random.Next(3) == 0)
            {
                var held = MenuKeys.None;
                for (var k = random.Next(3); k > 0; k--)
                {
                    held |= keys[random.Next(keys.Length)];
                }

                _input.Pressed = (held & ~_input.Held) | (random.Next(20) == 0 ? keys[random.Next(keys.Length)] : MenuKeys.None);
                _input.Held = held;
            }
            else
            {
                _input.Pressed = MenuKeys.None;
            }

            // A pointer that comes and goes, anywhere at all, with its buttons and wheel.
            if (random.Next(200) == 0)
            {
                _input.HasPointer = !_input.HasPointer;
            }

            (_input.PointerX, _input.PointerY) = random.Next(50) == 0
                ? (random.Next(-100000, 100000), random.Next(-100000, 100000))
                : (random.Next(0, Math.Max(_input.Width, 1)), random.Next(0, Math.Max(_input.Height, 1)));
            _input.Buttons = random.Next(4) == 0 ? (MenuButtons)random.Next(8) : _input.Buttons;
            _input.Wheel = random.Next(30) == 0 ? random.Next(-5, 6) : 0;
            _input.Seconds = random.Next(100) == 0 ? random.Next(-1, 20) : 1f / random.Next(20, 500);
            _model.Requests = MenuRequests.None;
            menu.Frame(_model, _input);

            Assert.True(_model.Hdr.IsValid);
            Assert.InRange(_model.Overlay.Scale, OverlaySettings.MinScale, OverlaySettings.MaxScale);
            Assert.True(Enum.IsDefined(_model.Page));
        }
    }

    private void Frames(ImGuiMenu menu, int count)
    {
        for (var i = 0; i < count; i++)
        {
            menu.Frame(_model, _input);
            _input.Pressed = MenuKeys.None;
        }
    }

    /// <summary>A key held for two frames and let go for two, as a person would, with others held all the while.</summary>
    private void Tap(ImGuiMenu menu, MenuKeys key, MenuKeys with = MenuKeys.None)
    {
        _input.Held = key | with;
        _input.Pressed = key;
        Frames(menu, 2);
        _input.Held = with;
        Frames(menu, 2);
        _input.Held = MenuKeys.None;
    }

    private static int Top(ImGuiMenu menu) => (int)Extent(menu).Top;

    /// <summary>The rectangle around everything the last frame drew.</summary>
    private static (float Left, float Top, float Width, float Height) Extent(ImGuiMenu menu)
    {
        var data = menu.DrawData;
        var (left, top, right, bottom) = (float.MaxValue, float.MaxValue, float.MinValue, float.MinValue);
        for (var l = 0; l < data->CmdListsCount; l++)
        {
            var list = data->CmdLists.Data[l].Handle;
            for (var v = 0; v < list->VtxBuffer.Size; v++)
            {
                var at = list->VtxBuffer.Data[v].Pos;
                (left, top, right, bottom) = (Math.Min(left, at.X), Math.Min(top, at.Y), Math.Max(right, at.X), Math.Max(bottom, at.Y));
            }
        }

        return (left, top, right - left, bottom - top);
    }
}
