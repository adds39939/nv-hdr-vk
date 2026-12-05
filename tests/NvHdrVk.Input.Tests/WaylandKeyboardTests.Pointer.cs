using System.Diagnostics;
using System.Globalization;
using NvHdrVk.Input.Tests.Support;

namespace NvHdrVk.Input.Tests;

/// <summary>The pointer, which the menu's mouse is: heard on the listener's own queue, and only while it is wanted.</summary>
public sealed partial class WaylandKeyboardTests
{
    private const int ButtonLeft = 0x110;
    private const int ButtonRight = 0x111;
    private const int ButtonMiddle = 0x112;
    private const int ButtonSide = 0x113;

    private static void AwaitPointers(Rig rig, int pointers, int seat = 0) =>
        rig.Compositor.Command(string.Create(CultureInfo.InvariantCulture, $"await-pointers {seat} {pointers}"), rig.Presenter.Present);

    /// <summary>
    /// Has the compositor do something and presents until everything sent so far has been heard, as
    /// <see cref="Rig.Settle"/> does. Returns how far the wheel turned over those presents: each poll has only its own.
    /// </summary>
    private static int Turned(Rig rig, string command, int markerSeat = 0)
    {
        var turned = 0;
        void Present()
        {
            rig.Presenter.Present();
            turned += rig.Keyboard.Mouse.Wheel;
        }

        var before = rig.Presenter.Presses;
        rig.Compositor.Command(command, Present);
        rig.Compositor.Command(string.Create(CultureInfo.InvariantCulture, $"key {markerSeat} {Keys.F12} 1"), Present);
        rig.Compositor.Command(string.Create(CultureInfo.InvariantCulture, $"key {markerSeat} {Keys.F12} 0"), Present);
        var started = Stopwatch.GetTimestamp();
        while (rig.Presenter.Presses <= before || rig.State.IsDown(Keys.F12))
        {
            Present();
            Assert.True(Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(30), "the marker key was not heard");
        }

        return turned;
    }

    [Fact]
    public void The_pointer_is_followed_while_it_is_watched_and_let_go_of_when_it_is_not()
    {
        using var rig = Rig.Start(setUp: "pcaps 0 3");
        ref readonly var mouse = ref rig.Keyboard.Mouse;
        rig.Tell("enter 0");
        rig.Settle();

        // Not watched: the listener has no wl_pointer at all, and whatever the pointer does is not heard.
        AwaitPointers(rig, 0);
        rig.Tell("pointer-enter 0 10 20");
        rig.Tell("pointer-leave 0");
        rig.Settle();
        Assert.Equal(default, mouse);

        rig.Keyboard.WatchPointer = true;
        AwaitPointers(rig, 1);
        rig.Settle();
        Assert.False(mouse.Inside);

        rig.Tell("pointer-enter 0 100.5 50.25");
        rig.Presenter.Until(() => rig.Keyboard.Mouse.Inside, "the pointer did not arrive");
        Assert.Equal((100.5f, 50.25f, PointerButtons.None), (mouse.X, mouse.Y, mouse.Buttons));

        rig.Tell("motion 0 640 359.5");
        rig.Presenter.Until(() => rig.Keyboard.Mouse.X == 640f, "the movement did not arrive");
        Assert.Equal(359.5f, mouse.Y);

        // The three buttons the menu knows, and of the others that one is down.
        rig.Tell(string.Create(CultureInfo.InvariantCulture, $"button 0 {ButtonLeft} 1"));
        rig.Presenter.Until(() => rig.Keyboard.Mouse.Buttons == PointerButtons.Left, "the left button did not go down");
        rig.Tell(string.Create(CultureInfo.InvariantCulture, $"button 0 {ButtonRight} 1"));
        rig.Tell(string.Create(CultureInfo.InvariantCulture, $"button 0 {ButtonMiddle} 1"));
        rig.Tell(string.Create(CultureInfo.InvariantCulture, $"button 0 {ButtonSide} 1"));
        rig.Tell(string.Create(CultureInfo.InvariantCulture, $"button 0 {ButtonSide + 1} 1"));
        rig.Presenter.Until(() => rig.Keyboard.Mouse.Buttons == (PointerButtons.Left | PointerButtons.Right | PointerButtons.Middle | PointerButtons.Other), "the buttons did not go down");
        rig.Tell(string.Create(CultureInfo.InvariantCulture, $"button 0 {ButtonLeft} 0"));
        rig.Tell(string.Create(CultureInfo.InvariantCulture, $"button 0 {ButtonSide} 0"));
        rig.Presenter.Until(() => rig.Keyboard.Mouse.Buttons == (PointerButtons.Right | PointerButtons.Middle | PointerButtons.Other), "the left button did not come up");
        rig.Tell(string.Create(CultureInfo.InvariantCulture, $"button 0 {ButtonSide + 1} 0"));
        rig.Presenter.Until(() => rig.Keyboard.Mouse.Buttons == (PointerButtons.Right | PointerButtons.Middle), "the last of the other buttons did not come up");

        // It leaves with buttons held: nothing of it is the game's any more.
        rig.Tell("pointer-leave 0");
        rig.Presenter.Until(() => !rig.Keyboard.Mouse.Inside, "the pointer did not leave");
        Assert.Equal(default, mouse);
        rig.Tell("motion 0 1 1");
        rig.Tell(string.Create(CultureInfo.InvariantCulture, $"button 0 {ButtonLeft} 1"));
        rig.Settle();
        Assert.Equal(default, mouse);

        // No longer wanted: the wl_pointer is given back, and the keyboard goes on as before.
        rig.Tell("pointer-enter 0 5 6");
        rig.Presenter.Until(() => rig.Keyboard.Mouse.Inside, "the pointer did not come back");
        rig.Keyboard.WatchPointer = false;
        AwaitPointers(rig, 0);
        rig.Settle();
        Assert.Equal(default, mouse);
        Assert.True(rig.State.HasFocus);
        Assert.Equal(rig.OwnKeyboards + 1, rig.Compositor.Count(0).Keyboards);
        Assert.Equal(0, rig.Game.Error);
    }

    /// <summary>The menu opens with the pointer already over the game: the pointer that is made then is told where it is.</summary>
    [Fact]
    public void A_pointer_already_over_the_game_is_known_as_soon_as_it_is_watched()
    {
        using var rig = Rig.Start(setUp: "pcaps 0 3");
        rig.Tell("pointer-enter 0 300 200");
        rig.Keyboard.WatchPointer = true;
        rig.Presenter.Until(() => rig.Keyboard.Mouse.Inside, "the pointer was not known");
        Assert.Equal((300f, 200f), (rig.Keyboard.Mouse.X, rig.Keyboard.Mouse.Y));
    }

    /// <summary>
    /// A wheel is counted in 120ths of a notch, positive away from the user, however the compositor says it: in
    /// 120ths (version 8 on), in whole notches (5 to 7), or only as a distance (before, and for anything that is
    /// not a wheel).
    /// </summary>
    [Theory]
    [InlineData(0, "axis {0} 15 120", -120)]
    [InlineData(0, "axis {0} -30 -240", 240)]
    [InlineData(0, "axis {0} 7.5 0", -60)]
    [InlineData(7, "axis {0} 15 120", -120)]
    [InlineData(7, "axis {0} -45 -360", 360)]
    [InlineData(4, "axis {0} 30 240", -240)]
    [InlineData(4, "axis {0} -15 0", 120)]
    public void The_wheel_is_counted_in_notches_whatever_the_seats_version(int version, string command, int expected)
    {
        using var rig = Rig.Start(setUp: "pcaps 0 3");
        var seat = 0;
        if (version != 0)
        {
            // A second seat, advertised at an older version: its pointer speaks that version.
            seat = 1;
            rig.Tell(string.Create(CultureInfo.InvariantCulture, $"add 1 {version}"));
            rig.Await(1, 1, seat: 1);
            rig.Tell("pcaps 1 3");
        }

        rig.Tell(string.Create(CultureInfo.InvariantCulture, $"enter {seat}"));
        rig.Keyboard.WatchPointer = true;
        AwaitPointers(rig, 1, seat);
        rig.Tell(string.Create(CultureInfo.InvariantCulture, $"pointer-enter {seat} 10 10"));
        rig.Presenter.Until(() => rig.Keyboard.Mouse.Inside, "the pointer did not arrive");

        Assert.Equal(expected, Turned(rig, string.Format(CultureInfo.InvariantCulture, command, seat), seat));

        // Outside the game the wheel is somebody else's.
        rig.Tell(string.Create(CultureInfo.InvariantCulture, $"pointer-leave {seat}"));
        Assert.Equal(0, Turned(rig, string.Format(CultureInfo.InvariantCulture, command, seat), seat));
        Assert.Equal(0, rig.Game.Error);
    }

    /// <summary>A seat that loses its pointer, or goes altogether, takes what it held with it; one that gets a pointer while it is wanted has it followed.</summary>
    [Fact]
    public void A_pointer_comes_and_goes_with_its_seats_capability()
    {
        using var rig = Rig.Start();
        rig.Keyboard.WatchPointer = true;
        rig.Tell("enter 0");
        rig.Settle();
        AwaitPointers(rig, 0);

        rig.Tell("pcaps 0 3");
        AwaitPointers(rig, 1);
        rig.Tell("pointer-enter 0 40 30");
        rig.Tell(string.Create(CultureInfo.InvariantCulture, $"button 0 {ButtonLeft} 1"));
        rig.Presenter.Until(() => rig.Keyboard.Mouse.Buttons == PointerButtons.Left, "the button did not go down");

        rig.Tell("pcaps 0 2");
        AwaitPointers(rig, 0);
        rig.Settle();
        Assert.Equal(default, rig.Keyboard.Mouse);
        Assert.True(rig.State.HasFocus);

        // And on a second seat, which is then removed with its pointer over the game.
        rig.Tell("add 1");
        rig.Await(1, 1, seat: 1);
        rig.Tell("pcaps 1 3");
        AwaitPointers(rig, 1, seat: 1);
        rig.Tell("pointer-enter 1 7 8");
        rig.Presenter.Until(() => rig.Keyboard.Mouse.Inside, "the second seat's pointer did not arrive");
        Assert.Equal((7f, 8f), (rig.Keyboard.Mouse.X, rig.Keyboard.Mouse.Y));
        rig.Tell("remove 1");
        rig.Presenter.Until(() => !rig.Keyboard.Mouse.Inside, "the removed seat's pointer stayed");
        Assert.Equal(0, rig.Game.Error);
    }

    /// <summary>
    /// A game has surfaces its picture is not on: a title bar it draws itself, a second window. A keyboard made for
    /// a surface has the pointer only while it is over that one, so that a press on the title bar, whose places are
    /// counted from its own corner, is not a press on the menu.
    /// </summary>
    [Fact]
    public void A_keyboard_made_for_a_surface_has_the_pointer_only_while_it_is_over_that_surface()
    {
        using var rig = Rig.Start(setUp: "pcaps 0 3");
        var decoration = rig.Game.AddSurface();
        rig.Tell("await-surfaces 0 2");
        using var onPicture = GameKeyboard.TryCreate(WindowSystem.Wayland, rig.Game.Display, rig.Game.Surface, null);
        using var onDecoration = GameKeyboard.TryCreate(WindowSystem.Wayland, rig.Game.Display, decoration, null);
        Assert.NotNull(onPicture);
        Assert.NotNull(onDecoration);
        GameKeyboard[] all = [rig.Keyboard, onPicture, onDecoration];
        foreach (var keyboard in all)
        {
            keyboard.WatchPointer = true;
        }

        void Until(Func<bool> seen, string what) => rig.Presenter.Until(
            () =>
            {
                onPicture.Poll(0);
                onDecoration.Poll(0);
                return seen();
            },
            what);

        rig.Tell("enter 0");
        AwaitPointers(rig, 1);

        // Over the title bar, pressed: the keyboard of the picture's surface knows of no pointer, and one made for no
        // surface in particular takes it wherever it is, as before. Each keyboard has the events read by its own last
        // poll, and the game's thread reads them when it will: a present polls that last keyboard before these two,
        // so it is waited for as well.
        rig.Tell("pointer-enter 0 12 8 1");
        rig.Tell(string.Create(CultureInfo.InvariantCulture, $"button 0 {ButtonLeft} 1"));
        Until(
            () => onDecoration.Mouse.Buttons == PointerButtons.Left && rig.Keyboard.Mouse.Inside,
            "the press on the second surface was not heard by its keyboard, or the pointer by the one made for no surface");
        Assert.Equal((true, 12f, 8f), (onDecoration.Mouse.Inside, onDecoration.Mouse.X, onDecoration.Mouse.Y));
        Assert.Equal(default, onPicture.Mouse);

        // It moves on to the picture: now that keyboard has it, and the other has not.
        rig.Tell(string.Create(CultureInfo.InvariantCulture, $"button 0 {ButtonLeft} 0"));
        rig.Tell("pointer-leave 0");
        rig.Tell("pointer-enter 0 300 200 0");
        Until(() => onPicture.Mouse.Inside, "the pointer did not come over the first surface");
        Assert.Equal((300f, 200f, PointerButtons.None), (onPicture.Mouse.X, onPicture.Mouse.Y, onPicture.Mouse.Buttons));
        Assert.False(onDecoration.Mouse.Inside);
        Assert.Equal(0, rig.Game.Error);
    }

    /// <summary>Following the pointer allocates nothing, movement after movement.</summary>
    [Fact]
    public void A_watched_pointer_allocates_nothing()
    {
        using var rig = Rig.Start(setUp: "pcaps 0 3");
        rig.Keyboard.WatchPointer = true;
        rig.Tell("enter 0");
        rig.Tell("pointer-enter 0 1 1");
        rig.Presenter.Until(() => rig.Keyboard.Mouse.Inside, "the pointer did not arrive");
        for (var i = 0; i < 50; i++)
        {
            rig.Tell(string.Create(CultureInfo.InvariantCulture, $"motion 0 {i} {i}"));
        }

        rig.Settle();
        var commands = Enumerable.Range(0, 200).Select(i => string.Create(CultureInfo.InvariantCulture, $"motion 0 {i + 100} {i}")).ToArray();
        foreach (var command in commands)
        {
            rig.Compositor.Command(command);
        }

        rig.Compositor.Command("axis 0 15 120");
        var keyboard = rig.Keyboard;
        var now = 1L << 40;
        var turned = 0;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 2000 && (keyboard.Mouse.X != 299f || turned == 0); i++)
        {
            keyboard.Poll(now += 1_000_000);
            turned += keyboard.Mouse.Wheel;
            if (i > 100)
            {
                Thread.Sleep(1);
            }
        }

        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal((299f, 199f, -120), (keyboard.Mouse.X, keyboard.Mouse.Y, turned));
        Assert.Equal(0, allocated);
    }
}
