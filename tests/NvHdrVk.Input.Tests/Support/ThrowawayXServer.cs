using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace NvHdrVk.Input.Tests.Support;

/// <summary>
/// An X server started for the tests and stopped after them, on a display number of its own: the only server the
/// tests ever send made-up keys to. The user's real display is never connected to.
/// <para>
/// <c>Xvfb</c> where it is installed (CI). Failing that, <c>Xwayland</c> as a client of the Wayland session, run
/// rootless: with no window manager in it to give its windows a surface, it shows nothing on the desktop and takes
/// no focus, and the session's real keyboard never reaches it. The made-up keys (XTEST) stay inside the server: an
/// Xwayland passes them on to its compositor only through an input-emulation service, which it finds through
/// <c>-enable-ei-portal</c> (not given) or <c>LIBEI_SOCKET</c> (taken out of its environment).
/// </para>
/// <para>
/// The server picks a free display number itself and writes it out when it is ready to be connected to
/// (<c>-displayfd</c>), so nothing here guesses a number or waits for a time.
/// </para>
/// </summary>
internal sealed partial class ThrowawayXServer : IDisposable
{
    private readonly Process _process;

    private ThrowawayXServer(Process process, string kind, string displayName)
    {
        _process = process;
        Kind = kind;
        DisplayName = displayName;
    }

    /// <summary><c>Xvfb</c> or <c>Xwayland</c>.</summary>
    public string Kind { get; }

    /// <summary>What to connect to: <c>:N</c>.</summary>
    public string DisplayName { get; }

    /// <summary>Starts a server, or says why there is none to be had.</summary>
    public static ThrowawayXServer? TryStart(out string whyNot)
    {
        if (!OperatingSystem.IsLinux())
        {
            whyNot = "X11 is tested on Linux";
            return null;
        }

        if (!NativeLibrary.TryLoad("libxcb.so.1", out _) || !NativeLibrary.TryLoad("libxcb-xtest.so.0", out _))
        {
            whyNot = "libxcb.so.1 and libxcb-xtest.so.0 are not both installed";
            return null;
        }

        if (Find("Xvfb") is { } xvfb)
        {
            return Start(xvfb, "Xvfb", ["-screen", "0", "640x480x24"], out whyNot);
        }

        if (Find("Xwayland") is { } xwayland && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")))
        {
            return Start(xwayland, "Xwayland", ["-rootless", "-shm"], out whyNot);
        }

        whyNot = "no X server to throw away: Xvfb is not installed, and there is no Wayland session with Xwayland";
        return null;
    }

    /// <summary>The server goes away under its clients.</summary>
    public void Terminate()
    {
        if (_process.HasExited)
        {
            return;
        }

        // SIGTERM, so that it removes its socket and lock file; SIGKILL if that is not enough.
        _ = Kill(_process.Id, 15);
        if (!_process.WaitForExit(TimeSpan.FromSeconds(10)))
        {
            _process.Kill();
            _process.WaitForExit();
        }
    }

    public void Dispose()
    {
        try
        {
            Terminate();
        }
        catch (InvalidOperationException)
        {
        }

        _process.Dispose();
    }

    private static ThrowawayXServer? Start(string path, string kind, string[] arguments, out string whyNot)
    {
        var start = new ProcessStartInfo(path)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };

        // Standard output is descriptor 1: the display number arrives there once the server listens.
        foreach (var argument in (string[])["-displayfd", "1", "-nolisten", "tcp", "-noreset", .. arguments])
        {
            start.ArgumentList.Add(argument);
        }

        start.Environment.Remove("LIBEI_SOCKET");
        var process = Process.Start(start);
        if (process is null)
        {
            whyNot = $"{kind} did not start";
            return null;
        }

        var errors = new StringBuilder();
        process.ErrorDataReceived += (_, e) =>
        {
            lock (errors)
            {
                errors.AppendLine(e.Data);
            }
        };
        process.BeginErrorReadLine();
        var line = process.StandardOutput.ReadLineAsync();
        if (!line.Wait(TimeSpan.FromSeconds(30)) || !int.TryParse(line.Result, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
        {
            try
            {
                process.Kill();
            }
            catch (InvalidOperationException)
            {
            }

            lock (errors)
            {
                whyNot = $"{kind} did not come up: {errors}";
            }

            process.Dispose();
            return null;
        }

        var server = new ThrowawayXServer(process, kind, string.Create(CultureInfo.InvariantCulture, $":{number}"));
        using (var user = new XClient(server.DisplayName))
        {
            if (!user.Prime())
            {
                server.Dispose();
                whyNot = $"keys made up with XTEST do not show in this {kind}'s keymap";
                return null;
            }
        }

        whyNot = "";
        return server;
    }

    private static string? Find(string program)
    {
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':', StringSplitOptions.RemoveEmptyEntries))
        {
            var path = Path.Combine(directory, program);
            if (File.Exists(path))
            {
                return path;
            }
        }

        return null;
    }

    [LibraryImport("libc", EntryPoint = "kill")]
    private static partial int Kill(int processId, int signal);
}

/// <summary>
/// One throwaway server for all the tests of a class. A class fixture cannot skip a test, so it only tries: each
/// test asks <see cref="Need"/>, which skips with the reason (or fails, where everything is required).
/// </summary>
public sealed class ThrowawayXServerFixture : IDisposable
{
    private readonly ThrowawayXServer? _server;
    private readonly string _whyNot;

    public ThrowawayXServerFixture() => _server = ThrowawayXServer.TryStart(out _whyNot);

    internal ThrowawayXServer Need()
    {
        if (_server is null)
        {
            Artifacts.Missing(_whyNot);
        }

        return _server!;
    }

    public void Dispose() => _server?.Dispose();
}
