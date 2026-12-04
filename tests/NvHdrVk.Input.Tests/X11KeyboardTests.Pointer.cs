using NvHdrVk.Input.Tests.Support;

namespace NvHdrVk.Input.Tests;

/// <summary>The pointer on X11: asked of the server with the keys, and only while it is wanted.</summary>
public sealed partial class X11KeyboardTests
{
    [Fact]
    public void The_pointer_is_asked_for_while_it_is_watched_and_the_game_has_the_keyboard()
    {
        // The game's window is 100 by 100 at 40, 30 on the screen.
        using var rig = new Rig(servers.Need(), user => user.CreateWindow(user.Root, x: 40, y: 30));
        rig.Presenter.Until(() => rig.State.HasFocus, "the game's focus was not noticed");
        rig.User.MovePointer(50, 60);
        rig.Settle();
        Assert.Equal(default, rig.Keyboard.Mouse);

        rig.Keyboard.WatchPointer = true;
        rig.Presenter.Until(() => rig.Keyboard.Mouse.Inside, "the pointer was not found");
        Assert.Equal((10f, 30f, PointerButtons.None, 0), (rig.Keyboard.Mouse.X, rig.Keyboard.Mouse.Y, rig.Keyboard.Mouse.Buttons, rig.Keyboard.Mouse.Wheel));

        // In the window's own coordinates, to the left of it and above it too: whether that is inside is the caller's to say.
        rig.User.MovePointer(139, 129);
        rig.Presenter.Until(() => rig.Keyboard.Mouse.X == 99f, "the movement was not seen");
        Assert.Equal(99f, rig.Keyboard.Mouse.Y);
        rig.User.MovePointer(20, 10);
        rig.Presenter.Until(() => rig.Keyboard.Mouse.X == -20f, "the movement out of the window was not seen");
        Assert.Equal((-20f, true), (rig.Keyboard.Mouse.Y, rig.Keyboard.Mouse.Inside));

        rig.User.Button(1, down: true);
        rig.Presenter.Until(() => rig.Keyboard.Mouse.Buttons == PointerButtons.Left, "the left button was not seen");
        rig.User.Button(3, down: true);
        rig.User.Button(2, down: true);
        rig.Presenter.Until(() => rig.Keyboard.Mouse.Buttons == (PointerButtons.Left | PointerButtons.Right | PointerButtons.Middle), "the buttons were not seen");
        rig.User.Button(1, down: false);
        rig.User.Button(2, down: false);
        rig.Presenter.Until(() => rig.Keyboard.Mouse.Buttons == PointerButtons.Right, "the buttons were not seen to come up");
        rig.User.Button(3, down: false);
        rig.Presenter.Until(() => rig.Keyboard.Mouse.Buttons == PointerButtons.None, "the right button was not seen to come up");

        // Another window has the keyboard: the pointer is not the game's to act on.
        rig.Focus(rig.Other, games: false);
        Assert.Equal(default, rig.Keyboard.Mouse);
        rig.Presenter.Present();
        Assert.Equal(default, rig.Keyboard.Mouse);
        rig.Focus(rig.Window, games: true);
        rig.Presenter.Until(() => rig.Keyboard.Mouse.Inside, "the pointer was not found again");

        // No longer wanted: nothing more is asked about it.
        rig.Keyboard.WatchPointer = false;
        rig.Presenter.Present();
        rig.Settle();
        Assert.Equal(default, rig.Keyboard.Mouse);
        Assert.True(rig.Keyboard.IsAlive);
    }

    [Fact]
    public void Watching_the_pointer_allocates_nothing_and_a_window_that_is_gone_has_none()
    {
        using var rig = new Rig(servers.Need());
        rig.Keyboard.WatchPointer = true;
        rig.User.MovePointer(5, 6);
        rig.Presenter.Until(() => rig.Keyboard.Mouse.Inside && rig.Keyboard.Mouse.X == 5f, "the pointer was not found");

        var keyboard = rig.Keyboard;
        var now = 1L << 40;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 300; i++)
        {
            keyboard.Poll(now += X11Keyboard.RequestIntervalNs);
            Thread.Sleep(1);
        }

        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, allocated);
        Assert.Equal((5f, 6f), (keyboard.Mouse.X, keyboard.Mouse.Y));

        rig.User.DestroyWindow(rig.Window);
        rig.Presenter.Until(() => !rig.Keyboard.Mouse.Inside, "the pointer of a window that is gone stayed");
        Assert.True(rig.Keyboard.IsAlive);
    }
}
