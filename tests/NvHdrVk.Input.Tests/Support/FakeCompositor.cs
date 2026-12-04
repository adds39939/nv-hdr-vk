using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace NvHdrVk.Input.Tests.Support;

/// <summary>
/// The stand-in compositor of <c>tools/wayland-keys</c>, running on a socket in a directory of the test's own. Each
/// command is answered once its events are on their way, so nothing here sleeps for a guessed time.
/// </summary>
internal sealed class FakeCompositor : IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private readonly Process _process;
    private readonly BlockingCollection<string> _lines = [];
    private readonly StringBuilder _errors = new();
    private readonly string _directory;
    private readonly Thread _reader;

    private FakeCompositor(Process process, string directory, string socketPath)
    {
        _process = process;
        _directory = directory;
        SocketPath = socketPath;
        _reader = new Thread(() =>
        {
            try
            {
                while (_process.StandardOutput.ReadLine() is { } line)
                {
                    _lines.Add(line);
                }

                _lines.CompleteAdding();
            }
            catch (Exception e) when (e is ObjectDisposedException or IOException or InvalidOperationException)
            {
                // Disposed of while this was still reading: there is nobody left to tell.
            }
        })
        {
            IsBackground = true,
            Name = "wayland-keys output",
        };
        _reader.Start();
        _process.ErrorDataReceived += (_, e) =>
        {
            lock (_errors)
            {
                _errors.AppendLine(e.Data);
            }
        };
        _process.BeginErrorReadLine();
    }

    /// <summary>The socket's absolute path, which is what the game connects to.</summary>
    public string SocketPath { get; }

    /// <summary>Starts the compositor and waits until it is listening. Skips the test when it has not been built.</summary>
    public static FakeCompositor Start()
    {
        Artifacts.NeedWaylandKeys();
        var directory = Artifacts.SocketDirectory();
        var socketPath = Path.Combine(directory, "wayland-test");
        var start = new ProcessStartInfo(Artifacts.WaylandKeys)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.ArgumentList.Add(socketPath);

        // Nothing of the session's: the tool is given its socket by path and looks for no other.
        start.Environment["XDG_RUNTIME_DIR"] = directory;
        start.Environment.Remove("WAYLAND_DISPLAY");
        start.Environment.Remove("WAYLAND_SOCKET");
        start.Environment.Remove("DISPLAY");
        var process = Process.Start(start) ?? throw new InvalidOperationException("wayland-keys did not start");
        var compositor = new FakeCompositor(process, directory, socketPath);
        compositor.Expect("ready", pump: null);
        return compositor;
    }

    /// <summary>
    /// Sends a command and waits for its acknowledgement.
    /// </summary>
    /// <param name="command">One line, as <c>tools/wayland-keys/compositor.c</c> lists them.</param>
    /// <param name="pump">
    /// Called while waiting, for the commands that are only answered once the client has done something
    /// (<c>await</c>): the test's presents.
    /// </param>
    public void Command(string command, Action? pump = null)
    {
        Write(command);
        Expect("ok " + command, pump);
    }

    /// <summary>Sends a command that answers with more than its acknowledgement, and returns the answer.</summary>
    public string Query(string command)
    {
        Write(command);
        var line = Take(pump: null);
        Assert.True(line.StartsWith("ok " + command + " ", StringComparison.Ordinal), $"wayland-keys answered '{line}' to {command}\n{Errors()}");
        return line;
    }

    /// <summary>How many <c>wl_seat</c> and <c>wl_keyboard</c> objects the clients have on a seat right now.</summary>
    public (int Seats, int Keyboards) Count(int seat)
    {
        Write(string.Create(CultureInfo.InvariantCulture, $"count {seat}"));
        var line = Take(pump: null);
        var words = line.Split(' ');
        Assert.True(words.Length == 5 && words[0] == "ok" && words[1] == "count", $"wayland-keys answered '{line}' to count");
        return (int.Parse(words[3]["seats=".Length..], CultureInfo.InvariantCulture), int.Parse(words[4]["keyboards=".Length..], CultureInfo.InvariantCulture));
    }

    /// <summary>The compositor is gone, abruptly: the clients' socket closes under them.</summary>
    public void Kill()
    {
        _process.Kill();
        _process.WaitForExit();
    }

    public void Dispose()
    {
        try
        {
            if (!_process.HasExited)
            {
                // The end of its input is its signal to go.
                _process.StandardInput.Close();
                if (!_process.WaitForExit(TimeSpan.FromSeconds(5)))
                {
                    _process.Kill();
                    _process.WaitForExit();
                }
            }
        }
        catch (Exception e) when (e is IOException or InvalidOperationException)
        {
        }

        // The reader ends with the compositor's output; only then is what it writes to taken away.
        _reader.Join(TimeSpan.FromSeconds(5));
        _process.Dispose();
        _lines.Dispose();
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    private void Write(string command)
    {
        _process.StandardInput.Write(command + "\n");
        _process.StandardInput.Flush();
    }

    private void Expect(string expected, Action? pump)
    {
        var line = Take(pump);
        Assert.True(line == expected, $"wayland-keys said '{line}' where '{expected}' was expected\n{Errors()}");
    }

    private string Take(Action? pump)
    {
        var started = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(started) < Patience)
        {
            if (_lines.TryTake(out var line, pump is null ? 50 : 1))
            {
                return line;
            }

            if (_lines.IsCompleted)
            {
                Assert.Fail($"wayland-keys ended without answering\n{Errors()}");
            }

            pump?.Invoke();
        }

        Assert.Fail($"wayland-keys did not answer within {Patience.TotalSeconds:0} s\n{Errors()}");
        return "";
    }

    public string Errors()
    {
        lock (_errors)
        {
            return _errors.ToString();
        }
    }
}
