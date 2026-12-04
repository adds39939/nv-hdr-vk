namespace NvHdrVk.Input.Tests.Support;

/// <summary>
/// The built things and installed programs the native tests need: the stand-in compositor
/// (<c>tools/wayland-keys/build.sh</c>) and an X server to throw away. A test whose requirement is not there is
/// skipped with the reason, unless <c>NV_HDR_VK_TEST_REQUIRE_ARTIFACTS=1</c> says it must be there (CI's NativeAOT job),
/// as in the layer's tests.
/// </summary>
internal static class Artifacts
{
    public static string RepositoryRoot { get; } = FindRoot();

    public static string WaylandKeys => Path.Combine(RepositoryRoot, "artifacts", "wayland-keys", "wayland-keys");

    public static bool Required => Environment.GetEnvironmentVariable("NV_HDR_VK_TEST_REQUIRE_ARTIFACTS") == "1";

    /// <summary>Skips the test (or fails it, where everything is required) for want of something.</summary>
    public static void Missing(string why)
    {
        Assert.False(Required, why);
        Assert.Skip(why);
    }

    /// <summary>Skips the test when the stand-in compositor has not been built, and fails it when the build is older than its source.</summary>
    public static void NeedWaylandKeys()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Wayland is a Linux window system");
        const string HowToBuild = "tools/wayland-keys/build.sh";
        if (!File.Exists(WaylandKeys))
        {
            Missing($"{Path.GetRelativePath(RepositoryRoot, WaylandKeys)} is not built: {HowToBuild}");
        }

        var built = File.GetLastWriteTimeUtc(WaylandKeys);
        foreach (var source in Directory.EnumerateFiles(Path.Combine(RepositoryRoot, "tools", "wayland-keys")))
        {
            if (File.GetLastWriteTimeUtc(source) > built)
            {
                Assert.Fail($"{Path.GetRelativePath(RepositoryRoot, WaylandKeys)} is older than {Path.GetRelativePath(RepositoryRoot, source)}: build it again with {HowToBuild}");
            }
        }
    }

    /// <summary>
    /// A new directory for a test's sockets, with a short path: a Unix socket's path has to fit in 108 bytes, which a
    /// temporary directory set by the environment can already use up.
    /// </summary>
    public static string SocketDirectory()
    {
        var name = $"nvhdr-in-{Environment.ProcessId}-{Interlocked.Increment(ref _directories)}";
        var path = Path.Combine(Path.GetTempPath(), name);
        if (path.Length > 80)
        {
            path = Path.Combine("/tmp", name);
        }

        Directory.CreateDirectory(path);
        return path;
    }

    private static int _directories;

    private static string FindRoot()
    {
        for (var directory = AppContext.BaseDirectory; !string.IsNullOrEmpty(directory); directory = Path.GetDirectoryName(directory))
        {
            if (File.Exists(Path.Combine(directory, "NvHdrVk.slnx")))
            {
                return directory;
            }
        }

        throw new InvalidOperationException("The tests are not running from inside the repository.");
    }
}

/// <summary>
/// The tests that drive a real connection run one at a time, after the parallel ones: they measure allocation and
/// time, and they start processes.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class NativeKeyboardTestsDefinition
{
    public const string Name = "Native keyboards (serial)";
}
