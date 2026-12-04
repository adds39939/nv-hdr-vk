using System.Globalization;
using System.Runtime.InteropServices;
using NvHdrVk.Core.Diagnostics;
using NvHdrVk.Core.Settings;

namespace NvHdrVk.Layer;

/// <summary>
/// The layer's log. Lines go into a fixed buffer from any thread without allocating or waiting; they are written to
/// <c>$XDG_STATE_HOME/nv-hdr-vk/layer.log</c> (and to stderr with <c>NV_HDR_VK_LOG=1</c>) by <see cref="Flush"/>, which the
/// layer calls on the calling thread when an instance or device is created or destroyed: moments a game expects to
/// take time, never a frame. The layer starts no thread for it.
/// </summary>
/// <remarks>
/// Every process with the layer in it appends to the one file, so each line starts with the process id (the child of
/// a <c>fork</c> gets its own), and one process writes at most <see cref="RotateAtBytes"/> to it. The time in a line
/// is the monotonic clock's (seconds since boot); the first line a process writes gives the date.
/// </remarks>
internal static partial class LayerLog
{
    public const string FileName = LayerLogReport.LogFileName;

    /// <summary>
    /// Past this size the file is set aside as <c>layer.log.1</c> the next time a process starts logging. It is also
    /// the most one process writes to the file: a program that creates instances all day must not fill the disk.
    /// </summary>
    public const long RotateAtBytes = 2 * 1024 * 1024;

    /// <summary>How many instances and devices have their creation and destruction logged; later ones are not.</summary>
    public const int LifecyclesLogged = 8;

    public static readonly LogBuffer Buffer = new(256, LogLevel.Info);

    private static Lock _drainLock = new();
    private static Sink? _sink;
    private static int _processId;

    /// <summary>Whether lines also go to stderr (<c>NV_HDR_VK_LOG=1</c>). Without it the layer writes nothing there.</summary>
    internal static bool WritesToStderr => Volatile.Read(ref _sink) is { Stderr: >= 0 };

    /// <summary>Whether the log file could be opened.</summary>
    internal static bool WritesToFile => Volatile.Read(ref _sink) is { File: >= 0 };

    /// <summary>Opens the log's destinations. Called once per process; again only by tests, to point it elsewhere.</summary>
    public static void Start(string? stateDirectory, bool alsoStderr)
    {
        var file = -1;
        if (OperatingSystem.IsLinux())
        {
            file = OpenFile(stateDirectory);
        }

        lock (_drainLock)
        {
            var before = _sink;
            Volatile.Write(ref _processId, CurrentProcessId());
            // Lines dropped before these destinations existed are not theirs to report.
            Volatile.Write(ref _sink, new Sink(file, alsoStderr && OperatingSystem.IsLinux() ? 2 : -1) { DroppedReported = Buffer.Dropped });
            if (before is { File: >= 0 } && OperatingSystem.IsLinux())
            {
                _ = Libc.Close(before.File);
            }
        }
    }

    /// <summary>Writes out what is waiting. For the moments that are not per-frame: creation, destruction, a failure.</summary>
    public static void Flush()
    {
        try
        {
            if (Volatile.Read(ref _sink) is null)
            {
                return;
            }

            // In the child of a fork the locks may be held by threads that only exist in the parent, and the lines
            // are this process's, not the parent's. Whichever thread notices first puts both right.
            var processId = CurrentProcessId();
            if (Interlocked.Exchange(ref _processId, processId) != processId)
            {
                Volatile.Write(ref _drainLock, new Lock());
                Buffer.ReleaseAfterFork();
            }

            lock (Volatile.Read(ref _drainLock))
            {
                if (_sink is { } sink)
                {
                    sink.ProcessId = processId;
                    Buffer.DrainTo(sink);
                    var dropped = Buffer.Dropped;
                    if (dropped != sink.DroppedReported)
                    {
                        Buffer.Write(LogLevel.Warning, $"{dropped - sink.DroppedReported} log lines were dropped: the buffer was full");
                        sink.DroppedReported = dropped;
                        Buffer.DrainTo(sink);
                    }
                }
            }
        }
#pragma warning disable CA1031 // Logging must never be what breaks a game.
        catch (Exception)
#pragma warning restore CA1031
        {
        }
    }

    /// <summary>This process's id, asked each time: the runtime's own answer is remembered from before a fork.</summary>
    private static int CurrentProcessId() => OperatingSystem.IsLinux() ? Libc.GetPid() : Environment.ProcessId;

    private static int OpenFile(string? stateDirectory)
    {
        if (stateDirectory is null)
        {
            return -1;
        }

        try
        {
            Directory.CreateDirectory(stateDirectory);
            var path = Path.Combine(stateDirectory, FileName);
            var info = new FileInfo(path);
            if (info.Exists && info.Length > RotateAtBytes)
            {
                File.Move(path, path + ".1", overwrite: true);
            }

            const int WriteOnly = 0x1, Create = 0x40, Append = 0x400, CloseOnExec = 0x80000;
            return Libc.Open(path, WriteOnly | Create | Append | CloseOnExec, 0x1A4 /* 0644 */);
        }
#pragma warning disable CA1031 // No log file is not a reason to fail: stderr may still be on, and the game must start.
        catch (Exception)
#pragma warning restore CA1031
        {
            return -1;
        }
    }

    /// <summary>The two file descriptors as one stream, for <see cref="LogBuffer.DrainTo"/>. One <c>write</c> per line, in append mode, so lines from several processes do not interleave.</summary>
    private sealed class Sink(int file, int stderr) : Stream
    {
        private long _fileBytes;

        public int File => file;

        public int Stderr => stderr;

        public int ProcessId { get; set; }

        public long DroppedReported { get; set; }

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            // "nvhdr[1234] " in front, and the whole line in one write.
            Span<byte> line = stackalloc byte[buffer.Length + 24];
            "nvhdr["u8.CopyTo(line);
            var at = 6;
            ProcessId.TryFormat(line[at..], out var digits, default, CultureInfo.InvariantCulture);
            at += digits;
            line[at++] = (byte)']';
            line[at++] = (byte)' ';
            buffer.CopyTo(line[at..]);
            line = line[..(at + buffer.Length)];

            WriteTo(stderr, line);
            if (_fileBytes <= RotateAtBytes)
            {
                _fileBytes += line.Length;
                WriteTo(file, _fileBytes > RotateAtBytes ? "nvhdr: this process has written its share of the log; nothing more from it here\n"u8 : line);
            }
        }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        private static unsafe void WriteTo(int fd, ReadOnlySpan<byte> bytes)
        {
            if (fd < 0 || !OperatingSystem.IsLinux())
            {
                return;
            }

            fixed (byte* p = bytes)
            {
                // A short or failed write loses that line; there is nowhere to report it.
                _ = Libc.Write(fd, p, (nuint)bytes.Length);
            }
        }
    }

    /// <summary>
    /// libc directly, and not <c>System.Console</c> or <c>FileStream</c>: the console class sets up terminal handling
    /// and signal handlers of its own, which have no place in a game's process.
    /// </summary>
    private static unsafe partial class Libc
    {
        [LibraryImport("libc", EntryPoint = "open", StringMarshalling = StringMarshalling.Utf8)]
        public static partial int Open(string path, int flags, int mode);

        [LibraryImport("libc", EntryPoint = "write")]
        public static partial nint Write(int fd, byte* buffer, nuint count);

        [LibraryImport("libc", EntryPoint = "close")]
        public static partial int Close(int fd);

        [LibraryImport("libc", EntryPoint = "getpid")]
        public static partial int GetPid();
    }
}
