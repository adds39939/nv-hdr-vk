namespace NvHdrVk.Layer.Tests;

/// <summary>How many of a picture's pixels a unit of its Wayland surface is taken to be, from the display's scale and from where the pointer has been.</summary>
public class SurfaceUnitsTests
{
    [Fact]
    public void Until_the_pointer_says_otherwise_the_scale_is_the_displays()
    {
        var units = default(SurfaceUnits);
        Assert.Equal(1.45f, units.Scale(1.45f, 1280, 720, 0f, 0f, over: false, held: false));
        Assert.Equal(1.45f, units.Scale(1.45f, 1280, 720, 100f, 100f, over: true, held: false));

        // A Proton game at 145%: 1280x720 pixels on a surface of 883x497 units. The pointer in its far corner
        // agrees with the display's scale (to the unit the corner is short of the edge).
        Assert.Equal(1.45f, units.Scale(1.45f, 1280, 720, 882f, 496f, over: true, held: false), 3);
        Assert.Equal(1f, default(SurfaceUnits).Scale(1f, 1280, 720, 640f, 360f, over: true, held: false));
    }

    [Fact]
    public void A_pointer_that_has_been_farther_than_the_scale_allows_shows_a_larger_surface()
    {
        // A game that knows nothing of scaling: 1280x720 pixels on 1280x720 units, on a desktop at 145%.
        var units = default(SurfaceUnits);
        Assert.Equal(1.45f, units.Scale(1.45f, 1280, 720, 400f, 300f, over: true, held: false));
        Assert.Equal(1280f / 1000f, units.Scale(1.45f, 1280, 720, 1000f, 300f, over: true, held: false));
        Assert.Equal(1280f / 1279f, units.Scale(1.45f, 1280, 720, 1279f, 300f, over: true, held: false));

        // What was learnt stays when the pointer comes back, and when it leaves.
        Assert.Equal(1280f / 1279f, units.Scale(1.45f, 1280, 720, 10f, 10f, over: true, held: false));
        Assert.Equal(1280f / 1279f, units.Scale(1.45f, 1280, 720, 0f, 0f, over: false, held: false));

        // Either direction will do: down as well as across.
        var down = default(SurfaceUnits);
        Assert.Equal(720f / 719f, down.Scale(1.45f, 1280, 720, 10f, 719f, over: true, held: false));
    }

    [Fact]
    public void A_small_picture_in_a_large_window_has_less_than_a_pixel_to_the_unit()
    {
        // 1280x720 drawn into a full-screen window on a 4K display at 145%: 2648x1490 units.
        var units = default(SurfaceUnits);
        Assert.Equal(1.45f, units.Scale(1.45f, 1280, 720, 300f, 200f, over: true, held: false));
        Assert.Equal(720f / 1489f, units.Scale(1.45f, 1280, 720, 2647f, 1489f, over: true, held: false));
        Assert.Equal(720f / 1489f, units.Scale(1.45f, 1280, 720, 300f, 200f, over: true, held: false));
    }

    [Fact]
    public void A_pointer_that_is_dragged_out_of_the_window_says_nothing_of_its_size()
    {
        var units = default(SurfaceUnits);
        Assert.Equal(1.45f, units.Scale(1.45f, 1280, 720, 5000f, 3000f, over: true, held: true));
        Assert.Equal(1.45f, units.Scale(1.45f, 1280, 720, 5000f, 3000f, over: false, held: false));
        Assert.Equal(1.45f, units.Scale(1.45f, 1280, 720, 200f, 200f, over: true, held: false));
        Assert.Equal(1.45f, units.Scale(1.45f, 1280, 720, float.NaN, float.PositiveInfinity, over: true, held: false));
    }

    [Fact]
    public void A_picture_of_another_size_starts_again()
    {
        var units = default(SurfaceUnits);
        Assert.Equal(1f, units.Scale(1.45f, 1280, 720, 1280f, 720f, over: true, held: false));

        // The window went to full screen at the display's own size: what the small window showed is not about this.
        Assert.Equal(1.45f, units.Scale(1.45f, 3840, 2160, 600f, 400f, over: true, held: false));
        Assert.Equal(1.45f, units.Scale(1.45f, 3840, 2160, 2647f, 1489f, over: true, held: false), 2);
    }

    [Fact]
    public void While_a_button_is_held_the_answer_does_not_change()
    {
        // The menu's slider for the scale, dragged from 1 towards 1.45 with the pointer this scales: the pointer
        // stays where the drag began to count from, whatever the slider has reached.
        var units = default(SurfaceUnits);
        Assert.Equal(1f, units.Scale(1f, 1280, 720, 300f, 200f, over: true, held: false));
        Assert.Equal(1f, units.Scale(1.05f, 1280, 720, 310f, 200f, over: true, held: true));
        Assert.Equal(1f, units.Scale(1.45f, 1280, 720, 380f, 200f, over: true, held: true));
        Assert.Equal(1f, units.Scale(4f, 1280, 720, 5000f, 200f, over: false, held: true));

        // Let go, it is the scale the slider was left at.
        Assert.Equal(1.45f, units.Scale(1.45f, 1280, 720, 380f, 200f, over: true, held: false));

        // A picture of another size is another matter even so.
        Assert.Equal(2f, units.Scale(2f, 1920, 1080, 380f, 200f, over: true, held: true));
    }

    [Fact]
    public void Stating_the_scale_again_starts_again()
    {
        // A window of 1280x720 pixels on a display at 125% (1024 units across), then moved to one at 145% (883).
        var units = default(SurfaceUnits);
        Assert.Equal(1.25f, units.Scale(1.45f, 1280, 720, 1024f, 300f, over: true, held: false));
        Assert.Equal(1.25f, units.Scale(1.45f, 1280, 720, 882f, 300f, over: true, held: false));

        // Nothing the pointer does shows the surface to be smaller than it was. The user's word does.
        Assert.Equal(1.4f, units.Scale(1.4f, 1280, 720, 882f, 300f, over: true, held: false));
        Assert.Equal(1.45f, units.Scale(1.45f, 1280, 720, 882f, 300f, over: true, held: false), 2);
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(-2f)]
    [InlineData(float.NaN)]
    public void A_scale_that_is_no_scale_is_taken_as_one(float most) =>
        Assert.Equal(1f, default(SurfaceUnits).Scale(most, 1280, 720, 10f, 10f, over: true, held: false));
}
