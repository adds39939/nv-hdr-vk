namespace NvHdrVk.Layer;

/// <summary>
/// How many pixels of a swapchain's picture one unit of its Wayland surface is, for the menu's pointer.
/// <para>
/// <c>wl_pointer</c> says where the pointer is in the surface's own units, and how large the surface is in those
/// units is told only to the game's own objects, which the layer does not touch. The two differ wherever the desktop
/// is scaled or the game draws at another size than its window has: a Proton game on Wine's Wayland driver at 145%
/// has 1.45 pixels to the unit (seen: a 1280x720 swapchain on a surface of 883x497), an SDL game that knows about
/// scaling the same, a game that draws 1280x720 into a full-screen window on a 4K display at 145% has 0.48, and a
/// game that knows nothing of scaling has 1.
/// </para>
/// <para>
/// So the scale is taken to be the display's, which the user states (<c>overlay.pointerScale</c>; <c>nvhdr doctor</c>
/// says what it is), until the pointer shows otherwise: it is never outside its surface, so the farthest it has been
/// from the left and from the top says how large the surface is at least, and with the picture's size how many
/// pixels a unit is at most. A pointer taken to the right or bottom edge once settles it.
/// </para>
/// <para>
/// What the pointer showed can only make the answer smaller, and it is kept: for as long as the picture has its size
/// and the stated scale is what it was. So a window that is moved to a display with a larger scale keeps the smaller
/// answer, and stating the scale again (the menu's slider moved, <c>nvhdr ctl set</c>) is what starts it over.
/// </para>
/// <para>
/// While a button is held the answer does not change at all. The menu's own slider for the stated scale is dragged
/// with the pointer this scales: were each step to move the pointer, the pointer would move the slider again.
/// </para>
/// </summary>
internal struct SurfaceUnits
{
    private int _width;
    private int _height;
    private float _stated;
    private float _farthestX;
    private float _farthestY;
    private float _answer;

    /// <summary>
    /// The pixels to a unit for a picture of <paramref name="width"/> by <paramref name="height"/> pixels, given
    /// that the display's scale is <paramref name="most"/> and where the pointer is.
    /// </summary>
    /// <param name="most">The display's scale: the answer until the pointer has been farther than that allows.</param>
    /// <param name="width">The picture's width in pixels.</param>
    /// <param name="height">The picture's height in pixels.</param>
    /// <param name="x">Where the pointer is from the surface's left edge, in its units.</param>
    /// <param name="y">Where the pointer is from the surface's top edge.</param>
    /// <param name="over">The pointer is over the surface.</param>
    /// <param name="held">
    /// A button is down, any button. A pointer that is dragged is still reported after it has left, with a place
    /// that is outside the surface, which says nothing of its size.
    /// </param>
    public float Scale(float most, int width, int height, float x, float y, bool over, bool held)
    {
        var same = width == _width && height == _height;
        if (held && same && _answer > 0f)
        {
            return _answer;
        }

        var stated = float.IsFinite(most) && most > 0f ? most : 1f;
        if (!same || stated != _stated)
        {
            // Another picture (the window was resized, or went to full screen), or the scale stated anew: what was
            // learnt is about the old one.
            (_width, _height, _stated, _farthestX, _farthestY) = (width, height, stated, 0f, 0f);
        }

        if (over && !held && float.IsFinite(x) && float.IsFinite(y))
        {
            _farthestX = MathF.Max(_farthestX, x);
            _farthestY = MathF.Max(_farthestY, y);
        }

        var scale = stated;
        if (_farthestX > 0f)
        {
            scale = MathF.Min(scale, width / _farthestX);
        }

        if (_farthestY > 0f)
        {
            scale = MathF.Min(scale, height / _farthestY);
        }

        _answer = scale;
        return scale;
    }
}
