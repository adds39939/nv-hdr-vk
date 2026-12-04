using System.Globalization;
using System.Text;

namespace NvHdrVk.Core.Telemetry;

/// <summary>
/// Writes frame records as CSV (invariant culture, LF line endings) straight to a stream through a reusable UTF-8
/// buffer, so a record costs no allocations.
/// </summary>
public sealed class TelemetryCsvWriter : IDisposable
{
    public const string Header = "frame,present_ns,layer_cpu_ns,convert_gpu_ns,truehdr,width,height,fell_back,settings_changed,menu_open";

    private const int MaxRecordBytes = 256;

    private readonly Stream _stream;
    private readonly bool _leaveOpen;
    private readonly byte[] _buffer;
    private int _used;
    private bool _disposed;

    public TelemetryCsvWriter(Stream stream, bool leaveOpen = false, int bufferSize = 64 * 1024)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentOutOfRangeException.ThrowIfLessThan(bufferSize, MaxRecordBytes);
        _stream = stream;
        _leaveOpen = leaveOpen;
        _buffer = new byte[bufferSize];
    }

    public long RecordsWritten { get; private set; }

    public void WriteHeader()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        FlushBuffer();
        _stream.Write(Encoding.UTF8.GetBytes(Header + "\n"));
    }

    public void Write(in FrameRecord r)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_buffer.Length - _used < MaxRecordBytes)
        {
            FlushBuffer();
        }

        var span = _buffer.AsSpan(_used);
        var pos = 0;
        Long(span, ref pos, r.Frame);
        Long(span, ref pos, r.PresentNs);
        Long(span, ref pos, r.LayerCpuNs);
        Long(span, ref pos, r.ConvertGpuNs);
        span[pos++] = r.TrueHdr ? (byte)'1' : (byte)'0';
        span[pos++] = (byte)',';
        Long(span, ref pos, r.Width);
        Long(span, ref pos, r.Height);
        Flag(span, ref pos, r.Events, FrameEvents.FellBack, (byte)',');
        Flag(span, ref pos, r.Events, FrameEvents.SettingsChanged, (byte)',');
        Flag(span, ref pos, r.Events, FrameEvents.MenuOpen, (byte)'\n');
        _used += pos;
        RecordsWritten++;
    }

    public void Flush()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        FlushBuffer();
        _stream.Flush();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        FlushBuffer();
        _stream.Flush();
        _disposed = true;
        if (!_leaveOpen)
        {
            _stream.Dispose();
        }
    }

    private void FlushBuffer()
    {
        if (_used > 0)
        {
            _stream.Write(_buffer, 0, _used);
            _used = 0;
        }
    }

    private static void Long(Span<byte> span, ref int pos, long value)
    {
        value.TryFormat(span[pos..], out var written, default, CultureInfo.InvariantCulture);
        pos += written;
        span[pos++] = (byte)',';
    }

    private static void Flag(Span<byte> span, ref int pos, FrameEvents events, FrameEvents flag, byte terminator)
    {
        span[pos++] = (events & flag) != 0 ? (byte)'1' : (byte)'0';
        span[pos++] = terminator;
    }
}
