namespace NvHdrVk.Input;

/// <summary>How far a <see cref="MenuCapture"/> has got.</summary>
public enum CaptureState
{
    /// <summary>Asking the desktop: the game still has its keyboard and pointer.</summary>
    Starting,

    /// <summary>The capture's surface is shown: the desktop gives it the keyboard and the pointer, and the game neither.</summary>
    Captured,

    /// <summary>The desktop cannot do it (<see cref="MenuCapture.Problem"/> says what it lacks): the game keeps its input.</summary>
    Unavailable,

    /// <summary>The desktop took it away, or the connection broke: the game has its input again.</summary>
    Lost,
}

/// <summary>
/// The pointer as the last <see cref="MenuCapture.Poll"/> left it: whether it is over the capture's surface, what is
/// held, and how far it moved and the wheel turned during that poll (<see cref="MenuCapture.Mouse"/>).
/// </summary>
public struct CapturedPointer : IEquatable<CapturedPointer>
{
    /// <summary>The pointer is the capture's: between <c>wl_pointer.enter</c> and <c>leave</c> on its surface.</summary>
    public bool Inside { readonly get; set; }

    /// <summary>
    /// How far the mouse moved during the poll, rightwards, in the desktop's units (logical pixels, with its
    /// acceleration). The pointer itself does not move: it is held in place and hidden while it is the capture's.
    /// </summary>
    public float MovedX { readonly get; set; }

    /// <summary>How far it moved downwards.</summary>
    public float MovedY { readonly get; set; }

    /// <summary>The buttons that are down.</summary>
    public PointerButtons Buttons { readonly get; set; }

    /// <summary>How far the wheel turned during the poll, in 120ths of a notch, positive away from the user.</summary>
    public int Wheel { readonly get; set; }

    public static bool operator ==(CapturedPointer left, CapturedPointer right) => left.Equals(right);

    public static bool operator !=(CapturedPointer left, CapturedPointer right) => !left.Equals(right);

    public readonly bool Equals(CapturedPointer other) =>
        Inside == other.Inside && MovedX.Equals(other.MovedX) && MovedY.Equals(other.MovedY) && Buttons == other.Buttons && Wheel == other.Wheel;

    public override readonly bool Equals(object? obj) => obj is CapturedPointer other && Equals(other);

    public override readonly int GetHashCode() => HashCode.Combine(Inside, MovedX, MovedY, Buttons, Wheel);
}

/// <summary>
/// The keyboard and the pointer, taken from the game while the layer's menu is open: a surface of the layer's own
/// that the desktop gives them to, so that the game is sent neither and the menu has both. Disposing gives them back.
/// <para>
/// It is polled, like <see cref="GameKeyboard"/>, by one thread at a time, and disposed by whichever thread holds it
/// then (the caller keeps polls and disposal apart): <see cref="Poll"/> leaves <see cref="Keys"/> and
/// <see cref="Mouse"/> as they were at that moment.
/// </para>
/// </summary>
public abstract class MenuCapture : IDisposable
{
    private KeyboardState _keys;
    private CapturedPointer _pointer;

    /// <summary>How far it has got.</summary>
    public abstract CaptureState State { get; }

    /// <summary>
    /// The capture takes the keyboard as well as the pointer. Where it does not, the game keeps the keyboard and is
    /// sent every key: for a game that stops drawing when the keyboard leaves it, which would show no menu at all.
    /// </summary>
    public bool TakesKeyboard { get; protected init; } = true;

    /// <summary>What the desktop lacks, or what went wrong, where <see cref="State"/> is <see cref="CaptureState.Unavailable"/> or <see cref="CaptureState.Lost"/>.</summary>
    public string? Problem { get; protected set; }

    /// <summary>The capture's keyboard: presses since the poll before, and what is down. <see cref="KeyboardState.HasFocus"/> while the desktop gives it the keyboard.</summary>
    public ref readonly KeyboardState Keys => ref _keys;

    /// <summary>The capture's pointer.</summary>
    public ref readonly CapturedPointer Mouse => ref _pointer;

    /// <summary>
    /// How wide the capture's surface is, in the desktop's units: the display's width where it covers the display, as it
    /// does. 0 until the desktop has said.
    /// </summary>
    public int SurfaceWidth { get; protected set; }

    protected ref KeyboardState KeysNow => ref _keys;

    protected ref CapturedPointer MouseNow => ref _pointer;

    /// <summary>Hears what the desktop has said since the last poll. Allocates nothing.</summary>
    public abstract void Poll();

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected abstract void Dispose(bool disposing);
}
