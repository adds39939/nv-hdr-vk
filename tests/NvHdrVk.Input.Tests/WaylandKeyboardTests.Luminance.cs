using System.Globalization;
using NvHdrVk.Core.Color;
using NvHdrVk.Input.Tests.Support;

namespace NvHdrVk.Input.Tests;

/// <summary>
/// What the compositor says of the display a surface is on (the colour-management protocol), heard on the listener's
/// queue. The stand-in's side of the protocol is made by wayland-scanner from the protocol's XML, so these also
/// check the descriptions of it that the listener makes by hand: a message that differed would end the connection.
/// </summary>
public sealed partial class WaylandKeyboardTests
{
    private static void AwaitColour(Rig rig, int feedbacks, int descriptions, Action? present = null) =>
        rig.Compositor.Command(string.Create(CultureInfo.InvariantCulture, $"await-colour 0 {feedbacks} {descriptions}"), present ?? rig.Presenter.Present);

    private static void Healthy(Rig rig)
    {
        Assert.Equal(0, rig.Game.Error);
        Assert.True(rig.Keyboard.IsAlive);
        Assert.False(rig.Game.DispatchEnded);
    }

    [Fact]
    public void A_surfaces_luminances_are_learned_and_followed_as_they_change()
    {
        using var rig = Rig.Start(setUp: ["colour 0 on", "luminance 0 800 500 800"]);
        using var keyboard = GameKeyboard.TryCreate(WindowSystem.Wayland, rig.Game.Display, rig.Game.Surface, null);
        Assert.NotNull(keyboard);
        rig.Tell("enter 0");
        Assert.False(keyboard.Luminance.IsKnown);

        void Present()
        {
            rig.Presenter.Present();
            keyboard.Poll(0);
        }

        rig.Presenter.Until(() => { keyboard.Poll(0); return keyboard.Luminance.IsKnown; }, "the display's luminances were not learned");
        Assert.Equal(new DisplayLuminance(800, 500), keyboard.Luminance);
        Assert.Equal(325, keyboard.Luminance.PeakInPictureNits, 0);
        Assert.Equal(400, keyboard.Luminance.PeakSetting);

        // One feedback for the surface, and the description let go of once it had been read.
        AwaitColour(rig, 1, 0, Present);

        // A keyboard made for no surface asks nothing.
        Assert.False(rig.Keyboard.Luminance.IsKnown);

        // The window moves to another display, or the desktop is set otherwise.
        rig.Compositor.Command("luminance 0 1000 203 1000", Present);
        rig.Presenter.Until(() => { keyboard.Poll(0); return keyboard.Luminance.MaxNits == 1000; }, "the change was not heard");
        Assert.Equal(new DisplayLuminance(1000, 203), keyboard.Luminance);
        Assert.Equal(1000, keyboard.Luminance.PeakSetting);

        // No target stated: the colour volume's most is the display's.
        rig.Compositor.Command("luminance 0 650 300 0", Present);
        rig.Presenter.Until(() => { keyboard.Poll(0); return keyboard.Luminance.MaxNits == 650; }, "the change was not heard");
        Assert.Equal(new DisplayLuminance(650, 300), keyboard.Luminance);

        // A target that differs from the colour volume is the display.
        rig.Compositor.Command("luminance 0 10000 203 1200", Present);
        rig.Presenter.Until(() => { keyboard.Poll(0); return keyboard.Luminance.MaxNits == 1200; }, "the change was not heard");

        // Many changes at once: the last is what is known, and nothing is left behind.
        for (var i = 1; i <= 40; i++)
        {
            rig.Compositor.Command(string.Create(CultureInfo.InvariantCulture, $"luminance 0 {400 + i} 250 {400 + i}"));
        }

        rig.Presenter.Until(() => { keyboard.Poll(0); return keyboard.Luminance.MaxNits == 440; }, "the last of many changes was not heard");
        Assert.Equal(250, keyboard.Luminance.ReferenceNits);
        AwaitColour(rig, 1, 0, Present);

        keyboard.Dispose();
        Assert.False(keyboard.Luminance.IsKnown);
        AwaitColour(rig, 0, 0);
        rig.Settle();
        Healthy(rig);
    }

    [Fact]
    public void A_compositor_without_the_protocol_or_that_takes_it_away_leaves_nothing_known()
    {
        using var rig = Rig.Start();
        using var keyboard = GameKeyboard.TryCreate(WindowSystem.Wayland, rig.Game.Display, rig.Game.Surface, null);
        Assert.NotNull(keyboard);
        rig.Tell("enter 0");
        void Present()
        {
            rig.Presenter.Present();
            keyboard.Poll(0);
        }

        rig.Settle();
        keyboard.Poll(0);
        Assert.False(keyboard.Luminance.IsKnown);
        Assert.False(((WaylandKeyboard)keyboard).HasColourManager);

        // It appears while the game runs: asked then.
        rig.Compositor.Command("colour 0 on", Present);
        rig.Presenter.Until(() => { keyboard.Poll(0); return keyboard.Luminance.IsKnown; }, "a colour manager that came later was not asked");
        Assert.Equal(new DisplayLuminance(600, 203), keyboard.Luminance);
        Assert.True(((WaylandKeyboard)keyboard).HasColourManager);

        // It goes: what was known of the display is not known any more, and what was made through it is destroyed.
        rig.Compositor.Command("colour 0 off", Present);
        rig.Presenter.Until(() => { keyboard.Poll(0); return !keyboard.Luminance.IsKnown; }, "a colour manager that went was still believed");
        AwaitColour(rig, 0, 0, Present);

        // And comes back, with something else to say.
        rig.Compositor.Command("luminance 0 900 450 900", Present);
        rig.Compositor.Command("colour 0 on", Present);
        rig.Presenter.Until(() => { keyboard.Poll(0); return keyboard.Luminance.IsKnown; }, "a colour manager that came back was not asked");
        Assert.Equal(new DisplayLuminance(900, 450), keyboard.Luminance);
        rig.Settle();
        Healthy(rig);
    }

    [Fact]
    public void A_description_that_fails_has_a_file_or_never_answers_does_no_harm()
    {
        using var rig = Rig.Start(setUp: ["colour 0 on", "describe 0 failed"]);
        using var keyboard = GameKeyboard.TryCreate(WindowSystem.Wayland, rig.Game.Display, rig.Game.Surface, null);
        Assert.NotNull(keyboard);
        rig.Tell("enter 0");
        void Present()
        {
            rig.Presenter.Present();
            keyboard.Poll(0);
        }

        // Failed: nothing known, and the description is destroyed.
        AwaitColour(rig, 1, 0, Present);
        rig.Settle();
        keyboard.Poll(0);
        Assert.False(keyboard.Luminance.IsKnown);

        // With an ICC file among what is said: the descriptor is closed, over and over, and none is left open.
        rig.Compositor.Command("describe 0 icc", Present);
        rig.Compositor.Command("luminance 0 700 350 700", Present);
        rig.Presenter.Until(() => { keyboard.Poll(0); return keyboard.Luminance.MaxNits == 700; }, "the description with a file was not read");
        var open = Directory.GetFiles("/proc/self/fd").Length;
        for (var i = 1; i <= 50; i++)
        {
            rig.Compositor.Command(string.Create(CultureInfo.InvariantCulture, $"luminance 0 {700 + i} 350 {700 + i}"), Present);
        }

        rig.Presenter.Until(() => { keyboard.Poll(0); return keyboard.Luminance.MaxNits == 750; }, "the last description with a file was not read");
        Assert.InRange(Directory.GetFiles("/proc/self/fd").Length, 0, open + 4);

        // Failing after something was known: what was known stays.
        rig.Compositor.Command("describe 0 failed", Present);
        rig.Compositor.Command("luminance 0 100 100 100", Present);
        AwaitColour(rig, 1, 0, Present);
        rig.Settle();
        keyboard.Poll(0);
        Assert.Equal(new DisplayLuminance(750, 350), keyboard.Luminance);

        // Never answered: the description waits, and is let go of when the next is asked for or the keyboard goes.
        rig.Compositor.Command("describe 0 silent", Present);
        rig.Compositor.Command("luminance 0 100 100 100", Present);
        AwaitColour(rig, 1, 1, Present);
        rig.Compositor.Command("luminance 0 100 100 100", Present);
        AwaitColour(rig, 1, 1, Present);
        keyboard.Dispose();
        AwaitColour(rig, 0, 0);
        rig.Settle();
        Healthy(rig);
    }

    [Fact]
    public void Each_surface_has_its_own_and_the_last_keyboard_takes_everything_with_it()
    {
        using var rig = Rig.Start(setUp: ["colour 0 on", "luminance 0 800 400 800"]);
        var second = rig.Game.AddSurface();
        rig.Tell("await-surfaces 0 2");
        using var first = GameKeyboard.TryCreate(WindowSystem.Wayland, rig.Game.Display, rig.Game.Surface, null)!;
        using var other = GameKeyboard.TryCreate(WindowSystem.Wayland, rig.Game.Display, second, null)!;
        rig.Tell("enter 0");
        void Present()
        {
            rig.Presenter.Present();
            first.Poll(0);
            other.Poll(0);
        }

        rig.Presenter.Until(() => { first.Poll(0); other.Poll(0); return first.Luminance.IsKnown && other.Luminance.IsKnown; }, "two surfaces were not both asked about");
        AwaitColour(rig, 2, 0, Present);

        // One goes while the others live: only its feedback goes.
        other.Dispose();
        AwaitColour(rig, 1, 0, Present);
        Assert.True(first.Luminance.IsKnown);

        // A disposed keyboard polled again asks nothing, of a surface that may be gone.
        other.Poll(0);
        other.Poll(0);
        rig.Settle();
        AwaitColour(rig, 1, 0, Present);

        // The rest go, the rig's own last: nothing of the listener's is left on the compositor.
        first.Dispose();
        rig.Keyboard.Dispose();
        AwaitColour(rig, 0, 0, () => { });
        Assert.Equal(0, rig.Game.Error);
        Assert.False(rig.Game.DispatchEnded);
    }

    [Fact]
    public void An_abandoned_keyboard_and_a_dead_compositor_are_survived()
    {
        using (var rig = Rig.Start(setUp: ["colour 0 on"]))
        {
            using var keyboard = GameKeyboard.TryCreate(WindowSystem.Wayland, rig.Game.Display, rig.Game.Surface, null)!;
            rig.Tell("enter 0");
            rig.Presenter.Until(() => { keyboard.Poll(0); return keyboard.Luminance.IsKnown; }, "the display's luminances were not learned");

            // Abandoned: nothing is sent for it, and it knows nothing afterwards.
            keyboard.Abandon();
            Assert.False(keyboard.Luminance.IsKnown);
            keyboard.Poll(0);
            rig.Settle();
            AwaitColour(rig, 1, 0);
            Healthy(rig);
        }

        using (var rig = Rig.Start(setUp: ["colour 0 on", "describe 0 silent"]))
        {
            using var keyboard = GameKeyboard.TryCreate(WindowSystem.Wayland, rig.Game.Display, rig.Game.Surface, null)!;
            AwaitColour(rig, 1, 1, () => { rig.Presenter.Present(); keyboard.Poll(0); });

            // The compositor dies with a description outstanding.
            rig.Compositor.Kill();
            Presenter.Wait(() => { rig.Presenter.Present(); keyboard.Poll(0); return !keyboard.IsAlive; }, "the dead compositor was not noticed");
            Assert.False(keyboard.Luminance.IsKnown);
            keyboard.Dispose();
        }
    }
}
