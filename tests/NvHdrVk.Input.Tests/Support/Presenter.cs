using System.Diagnostics;
using NvHdrVk.Core.Settings;

namespace NvHdrVk.Input.Tests.Support;

/// <summary>
/// The layer's part at a present: poll the keyboard, then look once for hotkeys. It counts what fired, so a test can
/// say how often, and it can present until something is seen: the tests wait for what they caused, with a long
/// deadline, never for a time. It also counts presses of one more chord, <paramref name="extra"/>, so that a test can
/// have three chords to tell apart where the layer has two hotkeys.
/// </summary>
internal sealed class Presenter(GameKeyboard keyboard, HotkeyTracker tracker, KeyChord extra = default)
{
    private readonly HotkeyTracker _extra = new(extra, KeyChord.Unbound);

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private long _nowNs;
    private long _presents;
    private long _presses;
    private int _menus;
    private int _toggles;
    private int _extras;

    public GameKeyboard Keyboard => keyboard;

    public long Presents => Volatile.Read(ref _presents);

    /// <summary>Every press the keyboard has reported, hotkey or not.</summary>
    public long Presses => Volatile.Read(ref _presses);

    public int Menus => Volatile.Read(ref _menus);

    public int Toggles => Volatile.Read(ref _toggles);

    /// <summary>Presses of the extra chord.</summary>
    public int Extras => Volatile.Read(ref _extras);

    /// <summary>One present. The clock moves on by the X11 poller's interval, so every present may ask the server again.</summary>
    public void Present()
    {
        _nowNs += X11Keyboard.RequestIntervalNs;
        keyboard.Poll(_nowNs);
        ref readonly var state = ref keyboard.State;
        var fired = tracker.Update(in state);
        if ((fired & HotkeyActions.Menu) != 0)
        {
            Interlocked.Increment(ref _menus);
        }

        if ((fired & HotkeyActions.Toggle) != 0)
        {
            Interlocked.Increment(ref _toggles);
        }

        if ((_extra.Update(in state) & HotkeyActions.Menu) != 0)
        {
            Interlocked.Increment(ref _extras);
        }

        Interlocked.Add(ref _presses, state.PressCount);
        Interlocked.Increment(ref _presents);
    }

    /// <summary>
    /// The mean time of a present when presents are a few milliseconds apart, as a game's are: only the presents are
    /// timed, not the pauses between them.
    /// </summary>
    public double PacedNanoseconds(int presents, int millisecondsApart)
    {
        long ticks = 0;
        for (var present = 0; present < presents; present++)
        {
            Thread.Sleep(millisecondsApart);
            var started = Stopwatch.GetTimestamp();
            Present();
            ticks += Stopwatch.GetTimestamp() - started;
        }

        return ticks * (1e9 / Stopwatch.Frequency) / presents;
    }

    /// <summary>Presents until <paramref name="seen"/> says so. Fails the test when it never does.</summary>
    public void Until(Func<bool> seen, string what)
    {
        var started = Stopwatch.GetTimestamp();
        for (var present = 0; ; present++)
        {
            Present();
            if (seen())
            {
                return;
            }

            if (Stopwatch.GetElapsedTime(started) > Patience)
            {
                Assert.Fail($"after {Patience.TotalSeconds:0} s and {present} presents: {what} (focus: {keyboard.State.HasFocus}, keys down: {keyboard.State.DownCount}, alive: {keyboard.IsAlive})");
            }

            // A game presents every few milliseconds; the first tries come at once.
            if (present > 20)
            {
                Thread.Sleep(1);
            }
        }
    }

    /// <summary>Waits, without presenting, for something another thread brings about.</summary>
    public static void Wait(Func<bool> seen, string what) => Wait(seen, () => what);

    /// <summary>The same, with the failure's words made only when they are needed: they can say how far things got.</summary>
    public static void Wait(Func<bool> seen, Func<string> what)
    {
        var started = Stopwatch.GetTimestamp();
        while (!seen())
        {
            if (Stopwatch.GetElapsedTime(started) > Patience)
            {
                Assert.Fail($"after {Patience.TotalSeconds:0} s: {what()}");
            }

            Thread.Sleep(1);
        }
    }
}
