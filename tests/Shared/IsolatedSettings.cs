using System.Runtime.CompilerServices;

namespace NvHdrVk.Tests.Shared;

/// <summary>
/// Every test process (and every nvhdr it starts) looks for saved settings, state and installed files in directories of
/// its own, never in the user's home: the XDG base directories (Linux) and APPDATA and LOCALAPPDATA (Windows) point at
/// a temporary directory before any test runs, and that directory is removed when the process ends.
/// <para>
/// The NVIDIA driver's cache of compiled CUDA code, which it otherwise keeps under <c>~/.nv</c>, goes there too.
/// </para>
/// <para>
/// No layer of a test's takes the desktop's keyboard and pointer when its menu opens (<c>NV_HDR_VK_MENU_CAPTURE=0</c>):
/// the tests run on the user's desktop, and the tests of the capture use a compositor of their own.
/// </para>
/// <para>
/// <c>XDG_RUNTIME_DIR</c> is left alone: it is where the Wayland socket is, which the hardware tests need, and
/// nothing of nv-hdr-vk's is kept there (a game's control socket is in the state directory, beside its log).
/// </para>
/// </summary>
internal static class IsolatedSettings
{
    /// <summary>The directory everything a test writes belongs under.</summary>
    internal static string Directory { get; } = Path.Combine(Path.GetTempPath(), $"nvhdr-test-{Environment.ProcessId}");

    [ModuleInitializer]
    internal static void Isolate()
    {
        Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", Path.Combine(Directory, "config"));
        Environment.SetEnvironmentVariable("XDG_DATA_HOME", Path.Combine(Directory, "data"));
        Environment.SetEnvironmentVariable("XDG_STATE_HOME", Path.Combine(Directory, "state"));
        Environment.SetEnvironmentVariable("XDG_CACHE_HOME", Path.Combine(Directory, "cache"));
        Environment.SetEnvironmentVariable("APPDATA", Path.Combine(Directory, "appdata"));
        Environment.SetEnvironmentVariable("LOCALAPPDATA", Path.Combine(Directory, "localappdata"));
        Environment.SetEnvironmentVariable("CUDA_CACHE_PATH", Path.Combine(Directory, "cuda-cache"));
        Environment.SetEnvironmentVariable("NV_HDR_VK_MENU_CAPTURE", "0");
        AppDomain.CurrentDomain.ProcessExit += static (_, _) =>
        {
            try
            {
                System.IO.Directory.Delete(Directory, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Best effort: a file still open elsewhere must not turn a passing run into a failing one.
            }
        };
    }
}
