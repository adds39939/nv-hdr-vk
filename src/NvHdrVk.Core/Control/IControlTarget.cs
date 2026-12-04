using NvHdrVk.Core.Settings;

namespace NvHdrVk.Core.Control;

/// <summary>
/// How a request ended: done, with something to tell (<c>ok off</c>) or nothing (<c>ok</c>), or refused with the
/// sentence that says why (<c>error ...</c>).
/// </summary>
public readonly record struct ControlResult(bool Succeeded, string? Text)
{
    public static ControlResult Ok(string? text = null) => new(true, text);

    public static ControlResult Error(string text) => new(false, text);
}

/// <summary>
/// What the control channel acts on: a running game's settings and the layer that converts it. The layer implements
/// it (the settings part is <see cref="LiveSettings"/>, ready to forward to); tests put a made-up one in its place.
/// <para>
/// Every member is called on the thread that calls <see cref="ControlServer.Poll"/>, which is a thread presenting a
/// frame: none may block or throw. A request that cannot be met is answered with
/// <see cref="ControlResult.Error"/>.
/// </para>
/// </summary>
public interface IControlTarget
{
    /// <summary>The settings in force: what <c>get</c> reports.</summary>
    ResolvedSettings Current { get; }

    /// <summary>
    /// Adds what <c>status</c> reports, one <c>key=value</c> to a line: the process, the game, its profile, how many
    /// swapchains are converted, by what, and where TrueHDR's table is.
    /// </summary>
    void Status(ICollection<string> lines);

    /// <summary>Changes one setting of the running game. The name is a dotted one of <see cref="SettingsKeys.Names"/>.</summary>
    ControlResult Set(string key, string value);

    /// <summary>Takes back the change made to one setting, or every change when <paramref name="key"/> is null.</summary>
    ControlResult Unset(string? key);

    /// <summary>Switches conversion on or off.</summary>
    ControlResult Toggle();

    /// <summary>Writes the changes to the settings file: for every game, or into this game's profile.</summary>
    ControlResult Save(bool game);

    /// <summary>
    /// Writes a presented frame to files whose names begin with <paramref name="prefix"/> (an absolute path), or where
    /// the layer chooses when it is null. The text of the result says where.
    /// </summary>
    ControlResult DumpFrame(string? prefix);

    /// <summary>
    /// Opens or closes the menu drawn over the game, as its hotkey does: <c>open</c>, <c>close</c>, or null for
    /// whichever it is not. The text of the answer is what the menu then is, <c>open</c> or <c>closed</c>.
    /// </summary>
    ControlResult Menu(string? action);
}
