using NvHdrVk.Core.Settings;

namespace NvHdrVk.Cli;

/// <summary>
/// Everything a command reaches outside itself: where it writes, the environment, the directory the binary is in and
/// the machine it asks questions of. The real one is <see cref="Real"/>; tests build their own, so a command can be run
/// in-process against a made-up machine.
/// </summary>
internal sealed class CliHost
{
    public required TextWriter Out { get; init; }

    public required TextWriter Error { get; init; }

    public required Func<string, string?> Environment { get; init; }

    public required ISystemProbe System { get; init; }

    /// <summary>The directory of the running binary: where a development checkout's SDK is searched upward from.</summary>
    public required string BaseDirectory { get; init; }

    public bool IsWindows { get; init; }

    /// <summary>
    /// The file of this program when the process is the program (<c>nvhdr</c>, published or built), so that it can be
    /// run again and installed; null when something else is running its code (a test host, <c>dotnet nvhdr.dll</c>).
    /// </summary>
    public string? ProgramFile { get; init; }

    /// <summary>
    /// Starts a program that outlives this one and shares nothing with it: no standard stream, no session. Returns
    /// null when it started, else why it did not.
    /// </summary>
    public Func<string, IReadOnlyList<string>, string?> StartDetached { get; init; } = DetachedProcess.Start;

    /// <summary>
    /// Reads one line that the person at the terminal types, in answer to a question; null at the end of the input.
    /// Null itself when standard input is not a terminal (a script, a pipe): then nothing is asked.
    /// </summary>
    public Func<string?>? Ask { get; init; }

    /// <summary>Standard input and output as bytes, for pictures piped through <c>nvhdr convert</c>.</summary>
    public Func<Stream> StandardInput { get; init; } = Console.OpenStandardInput;

    public Func<Stream> StandardOutput { get; init; } = OpenStandardOutput;

    /// <summary>The file standard input was redirected from, when it is one and that can be known; otherwise null.</summary>
    public Func<string?> StandardInputFile { get; init; } = static () => null;

    /// <summary>How long <c>nvhdr ctl</c> gives a running game to answer.</summary>
    public TimeSpan ControlTimeout { get; init; } = NvHdrVk.Core.Control.ControlClient.DefaultTimeout;

    public SettingsPaths Paths => SettingsPaths.From(Environment, IsWindows);

    public static CliHost Real(TextWriter output, TextWriter error) => new()
    {
        Out = output,
        Error = error,
        Environment = global::System.Environment.GetEnvironmentVariable,
        System = new RealSystemProbe(),
        BaseDirectory = AppContext.BaseDirectory,
        IsWindows = OperatingSystem.IsWindows(),
        ProgramFile = RunningProgram(),
        StandardInputFile = FileBehindStandardInput,
        Ask = Console.IsInputRedirected ? null : Console.ReadLine,
    };

    /// <summary>This process's executable when it is <c>nvhdr</c> itself; null when it is a host running nvhdr's code.</summary>
    internal static string? RunningProgram() =>
        global::System.Environment.ProcessPath is { } self && Path.GetFileNameWithoutExtension(self).Equals("nvhdr", StringComparison.Ordinal) ? self : null;

    /// <summary>
    /// Standard output as a stream that fails when its reader has gone. <see cref="Console.OpenStandardOutput()"/>
    /// swallows a broken pipe, so a clip piped to an encoder that died at once would be converted to the end and
    /// reported as written.
    /// </summary>
    private static Stream OpenStandardOutput() =>
        OperatingSystem.IsWindows()
            ? Console.OpenStandardOutput()
            : new FileStream(new Microsoft.Win32.SafeHandles.SafeFileHandle(1, ownsHandle: false), FileAccess.Write, bufferSize: 1);

    private static string? FileBehindStandardInput()
    {
        if (!OperatingSystem.IsLinux())
        {
            return null;
        }

        try
        {
            // A pipe or a terminal resolves to a name that is no file's ("pipe:[1234]"), which matches nothing.
            return File.ResolveLinkTarget("/proc/self/fd/0", returnFinalTarget: false)?.FullName;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
