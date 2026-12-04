namespace NvHdrVk.Tests.Shared;

/// <summary>
/// One test process at a time on the GPU. The test projects run side by side, and a stand-in game presenting as fast
/// as it can in one would stretch the run times another is measuring, so every collection of hardware tests holds
/// this (as a collection fixture) for as long as it runs. It is a file held open for nobody else to share, which the
/// system lets go of even when a test process is killed.
/// </summary>
public sealed class GpuMachineLock : IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(15);

    private readonly FileStream? _file;

    public GpuMachineLock()
    {
        var path = Path.Combine(Path.GetTempPath(), "nv-hdr-vk-tests-gpu.lock");
        var started = Environment.TickCount64;
        while (_file is null)
        {
            try
            {
                _file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (Environment.TickCount64 - started < Patience.TotalMilliseconds)
            {
                Thread.Sleep(100);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Not to be had (another user's file, or held for longer than any run takes): go on without it.
                return;
            }
        }
    }

    public void Dispose() => _file?.Dispose();
}
