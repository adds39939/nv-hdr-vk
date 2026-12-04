using System.Text.Json;

namespace NvHdrVk.Core.Settings;

/// <summary>What reading the settings file found.</summary>
public sealed class SettingsLoadResult
{
    internal SettingsLoadResult(SettingsFile file, bool exists, string? error, IReadOnlyList<string> unknown, bool hasComments = false)
    {
        File = file;
        Exists = exists;
        Error = error;
        Unknown = unknown;
        HasComments = hasComments;
    }

    /// <summary>The file's contents, or the defaults when there is no file or it could not be used.</summary>
    public SettingsFile File { get; }

    public bool Exists { get; }

    /// <summary>Why the file was not used (not JSON, a wrong type, unreadable), or null. The defaults apply then.</summary>
    public string? Error { get; }

    /// <summary>Dotted names in the file that this build does not know. They were skipped.</summary>
    public IReadOnlyList<string> Unknown { get; }

    /// <summary>The file has comments. They do not survive <see cref="SettingsStore.Save"/>, which writes the file afresh.</summary>
    public bool HasComments { get; }

    /// <summary>
    /// Why saving over this file would lose something of the user's (it could not be read, it has settings this
    /// version does not know, or it has comments), or null when it is safe to save.
    /// </summary>
    public string? WhyNotToOverwrite =>
        Error is not null ? $"it is not usable: {Error}"
        : Unknown.Count > 0 ? $"it has settings this version does not know ({string.Join(", ", Unknown)}), which saving would remove"
        : HasComments ? "it has comments, which saving would remove"
        : null;
}

/// <summary>Reads and writes the settings file. Reading never throws: a game must start whatever is in the file.</summary>
public static class SettingsStore
{
    public static SettingsLoadResult Load(string? path)
    {
        if (path is null || !System.IO.File.Exists(path))
        {
            return new SettingsLoadResult(new SettingsFile(), false, null, []);
        }

        try
        {
            var unknown = new List<string>();
            var text = System.IO.File.ReadAllText(path);
            var file = SettingsSerializer.DeserializeLenient(text, unknown);
            return new SettingsLoadResult(file, true, null, unknown, SettingsSerializer.HasComments(text));
        }
        catch (JsonException e)
        {
            return new SettingsLoadResult(new SettingsFile(), true, Describe(e), []);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new SettingsLoadResult(new SettingsFile(), true, e.Message, []);
        }
    }

    /// <summary>
    /// Writes the file whole, through a temporary file in the same directory and a rename, so a reader never sees half
    /// of it and a crash leaves the old one. When the path is a symbolic link (a dotfiles setup) the file it points to
    /// is the one replaced, and the link stays. Throws <see cref="IOException"/> or
    /// <see cref="UnauthorizedAccessException"/> when the file cannot be written.
    /// </summary>
    public static void Save(string path, SettingsFile file)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(file);
        var text = SettingsSerializer.Serialize(file) + "\n";
        path = FollowLink(Path.GetFullPath(path));
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, $".{Path.GetFileName(path)}.{Environment.ProcessId}.tmp");
        try
        {
            System.IO.File.WriteAllText(temporary, text);
            System.IO.File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            System.IO.File.Delete(temporary);
        }
    }

    private static string FollowLink(string path)
    {
        try
        {
            return System.IO.File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? path;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Not there yet, or a link that cannot be followed: write where the caller said.
            return path;
        }
    }

    // System.Text.Json's message already carries the path, line and byte position.
    private static string Describe(JsonException e) => e.Message.ReplaceLineEndings(" ").Trim();
}
