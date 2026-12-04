namespace NvHdrVk.Input;

/// <summary>The buttons of a mouse: the three the menu knows, and whether any other is down.</summary>
[Flags]
public enum PointerButtons
{
    None = 0,
    Left = 1,
    Right = 2,
    Middle = 4,

    /// <summary>
    /// Some other button (a side button, say). Nothing to the menu, but a pointer with any button down is one the
    /// compositor goes on reporting after it has left the window. Wayland only: an X server's mask has no such bit.
    /// </summary>
    Other = 8,
}

/// <summary>
/// The game's pointer as a poll of its <see cref="GameKeyboard"/> left it, while the pointer is watched
/// (<see cref="GameKeyboard.WatchPointer"/>): where it is over the game's window, what is held, and how far the wheel
/// turned during that poll. Like the keyboard it is observed, never taken: the game gets every movement and click.
/// </summary>
public struct PointerState : IEquatable<PointerState>
{
    /// <summary>A notch of a wheel in the units of <see cref="Wheel"/>.</summary>
    public const int WheelNotch = 120;

    /// <summary>
    /// True while the pointer is known to be the game's. Wayland: between <c>wl_pointer.enter</c> and <c>leave</c> on
    /// one of the game's surfaces. X11: while the game's window has the keyboard and the pointer is on its screen;
    /// whether it is inside the window is for the caller, who knows the window's size.
    /// </summary>
    public bool Inside { readonly get; set; }

    /// <summary>
    /// Where it is, from the left edge. Wayland: of the surface it is on, in the surface's own units, which are
    /// pixels only when the surface is not scaled. X11: of the window, in pixels.
    /// </summary>
    public float X { readonly get; set; }

    /// <summary>Where it is, from the top edge.</summary>
    public float Y { readonly get; set; }

    /// <summary>The buttons that are down.</summary>
    public PointerButtons Buttons { readonly get; set; }

    /// <summary>
    /// How far the wheel turned during the poll, in 120ths of a notch, positive away from the user (up a page).
    /// Wayland only: an X server says a wheel's notch as a button pressed and released at once, which asking it what
    /// is down never sees.
    /// </summary>
    public int Wheel { readonly get; set; }

    public static bool operator ==(PointerState left, PointerState right) => left.Equals(right);

    public static bool operator !=(PointerState left, PointerState right) => !left.Equals(right);

    public readonly bool Equals(PointerState other) =>
        Inside == other.Inside && X.Equals(other.X) && Y.Equals(other.Y) && Buttons == other.Buttons && Wheel == other.Wheel;

    public override readonly bool Equals(object? obj) => obj is PointerState other && Equals(other);

    public override readonly int GetHashCode() => HashCode.Combine(Inside, X, Y, Buttons, Wheel);
}
