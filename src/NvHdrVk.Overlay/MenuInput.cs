namespace NvHdrVk.Overlay;

/// <summary>The keys the menu is worked with. Which keys of a keyboard they are is the host's business.</summary>
[Flags]
public enum MenuKeys
{
    None = 0,
    Up = 1 << 0,
    Down = 1 << 1,

    /// <summary>Less of the value that is highlighted, or the choice before it; the button to the left.</summary>
    Left = 1 << 2,

    /// <summary>More of the value that is highlighted, or the next choice; the button to the right.</summary>
    Right = 1 << 3,

    /// <summary>Press what is highlighted, open a list of choices: Enter.</summary>
    Accept = 1 << 4,

    /// <summary>Press or tick what is highlighted, open a list of choices: Space.</summary>
    Press = 1 << 5,

    /// <summary>Close what is open, the menu last: Escape.</summary>
    Cancel = 1 << 6,

    /// <summary>The next page, or with <see cref="Shift"/> the one before: Tab.</summary>
    Next = 1 << 7,

    /// <summary>The page before.</summary>
    PageUp = 1 << 8,

    /// <summary>The next page.</summary>
    PageDown = 1 << 9,

    /// <summary>The first control.</summary>
    Home = 1 << 10,

    /// <summary>The last control.</summary>
    End = 1 << 11,

    /// <summary>Held: left and right move a value ten steps, and Tab turns the pages backwards.</summary>
    Shift = 1 << 12,
}

/// <summary>The buttons of a pointer.</summary>
[Flags]
public enum MenuButtons
{
    None = 0,
    Left = 1,
    Right = 2,
    Middle = 4,
}

/// <summary>
/// What the menu is told for one frame: how big the picture is, how long since the frame before, and what the
/// keyboard and the pointer did. The menu takes nothing away from the game: the host observes and passes on.
/// </summary>
public struct MenuInput : IEquatable<MenuInput>
{
    /// <summary>The picture's size in pixels.</summary>
    public int Width { get; set; }

    public int Height { get; set; }

    /// <summary>Seconds since the frame before.</summary>
    public float Seconds { get; set; }

    /// <summary>The keys that are held.</summary>
    public MenuKeys Held { get; set; }

    /// <summary>The keys that went down since the frame before, those that have come up again included.</summary>
    public MenuKeys Pressed { get; set; }

    /// <summary>There is a pointer over the picture: the menu draws a cursor at it.</summary>
    public bool HasPointer { get; set; }

    /// <summary>Where the pointer is, in pixels of the picture from its top left.</summary>
    public float PointerX { get; set; }

    public float PointerY { get; set; }

    /// <summary>The buttons that are held.</summary>
    public MenuButtons Buttons { get; set; }

    /// <summary>How far the wheel turned since the frame before, in notches, away from the person being positive.</summary>
    public float Wheel { get; set; }

    public static bool operator ==(MenuInput left, MenuInput right) => left.Equals(right);

    public static bool operator !=(MenuInput left, MenuInput right) => !left.Equals(right);

    public readonly bool Equals(MenuInput other) =>
        Width == other.Width && Height == other.Height && Seconds.Equals(other.Seconds) && Held == other.Held && Pressed == other.Pressed
        && HasPointer == other.HasPointer && PointerX.Equals(other.PointerX) && PointerY.Equals(other.PointerY) && Buttons == other.Buttons && Wheel.Equals(other.Wheel);

    public override readonly bool Equals(object? obj) => obj is MenuInput other && Equals(other);

    public override readonly int GetHashCode() => HashCode.Combine(HashCode.Combine(Width, Height, Seconds, Held, Pressed), HasPointer, PointerX, PointerY, Buttons, Wheel);
}
