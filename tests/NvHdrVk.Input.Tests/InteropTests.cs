using System.Diagnostics;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using NvHdrVk.Input.Interop;
using NvHdrVk.Input.Tests.Support;

namespace NvHdrVk.Input.Tests;

/// <summary>
/// What the listeners assume about the libraries and the kernel under them: the layout of the few C structures they
/// read, and that a forked child can be told from its parent.
/// </summary>
[Collection(NativeKeyboardTestsDefinition.Name)]
public sealed unsafe partial class InteropTests
{
    /// <summary>The sizes and offsets <c>wayland-util.h</c> and <c>poll.h</c> give on a 64-bit platform.</summary>
    [Fact]
    public void The_structures_match_the_headers()
    {
        Assert.Equal(40, sizeof(WlInterface));
        WlInterface description;
        Assert.Equal(0, (int)((byte*)&description.Name - (byte*)&description));
        Assert.Equal(8, (int)((byte*)&description.Version - (byte*)&description));
        Assert.Equal(12, (int)((byte*)&description.MethodCount - (byte*)&description));
        Assert.Equal(16, (int)((byte*)&description.Methods - (byte*)&description));
        Assert.Equal(24, (int)((byte*)&description.EventCount - (byte*)&description));
        Assert.Equal(32, (int)((byte*)&description.Events - (byte*)&description));

        Assert.Equal(8, sizeof(WlArgument));
        Assert.Equal(24, sizeof(WlArray));
        WlArray array;
        Assert.Equal(16, (int)((byte*)&array.Data - (byte*)&array));
    }

    /// <summary>
    /// The same, by use: the installed libwayland's own descriptions of the three interfaces, read through
    /// <see cref="WlInterface"/>, say what the protocol says. The listener tables are laid out by these counts.
    /// </summary>
    [Fact]
    public void The_installed_libwayland_describes_the_interfaces_as_the_listener_expects()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "libwayland is a Linux library");
        if (!NativeLibrary.TryLoad("libwayland-client.so.0", out _))
        {
            Artifacts.Missing("libwayland-client.so.0 is not installed");
        }

        // Loaded by this process just now, as a game has it loaded: so it is found.
        var wl = WaylandClient.TryGet();
        Assert.NotNull(wl);
        Assert.Same(wl, WaylandClient.Loaded);

        Assert.Equal("wl_registry", Marshal.PtrToStringUTF8((nint)wl.RegistryInterface->Name));
        Assert.Equal(1, wl.RegistryInterface->MethodCount);
        Assert.Equal(2, wl.RegistryInterface->EventCount);

        // libwayland 1.20 has wl_seat at 7; this listener speaks up to 9 and never more than the library does.
        Assert.Equal("wl_seat", Marshal.PtrToStringUTF8((nint)wl.SeatInterface->Name));
        Assert.True(wl.SeatInterface->Version >= 7, $"wl_seat is at version {wl.SeatInterface->Version}");
        Assert.Equal(4, wl.SeatInterface->MethodCount);
        Assert.Equal(2, wl.SeatInterface->EventCount);

        Assert.Equal("wl_keyboard", Marshal.PtrToStringUTF8((nint)wl.KeyboardInterface->Name));
        Assert.Equal(wl.SeatInterface->Version, wl.KeyboardInterface->Version);
        Assert.Equal(1, wl.KeyboardInterface->MethodCount);
        Assert.Equal(6, wl.KeyboardInterface->EventCount);

        Assert.False(wl.Owns(null));
    }

    [Fact]
    public void A_library_that_is_not_loaded_is_not_found_and_not_loaded()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "shared libraries by soname are a Linux matter");
        Assert.Equal(0, LoadedLibrary.Find("libnvhdr-no-such-library.so.9\0"u8));

        // The C library is always there.
        Assert.NotEqual(0, LoadedLibrary.Find("libc.so.6\0"u8));
    }

    /// <summary>As in the other test projects: without background collections the thread's allocation counter is exact.</summary>
    [Fact]
    public void The_test_host_collects_without_background_collections()
    {
        Assert.False(GCSettings.IsServerGC);
        Assert.Equal(GCLatencyMode.Batch, GCSettings.LatencyMode);
    }

    /// <summary>
    /// A real fork of this process: the child looks at the canary, says what it saw with its exit code, and is gone.
    /// It runs nothing of the runtime's on the way (no allocation, no transition to native code that a collection
    /// could hold up), because in a child the other threads, the collector's included, do not exist.
    /// </summary>
    [Fact]
    public void The_child_of_a_fork_knows_that_it_is_one()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "fork is tested on Linux");
        Assert.SkipUnless(ForkCanary.Page != null, "this kernel has no MADV_WIPEONFORK (Linux 4.14): a child cannot be told from its parent");
        Assert.False(ForkCanary.InChild);

        var libc = NativeLibrary.Load("libc.so.6");
        var fork = (delegate* unmanaged[SuppressGCTransition]<int>)NativeLibrary.GetExport(libc, "fork");
        var exit = (delegate* unmanaged[SuppressGCTransition]<int, int>)NativeLibrary.GetExport(libc, "_exit");
        const int SawChild = 42;
        const int SawParent = 43;

        // Unoptimized code calls a function pointer through a stub the runtime compiles at the first call of that
        // shape, and a child cannot compile. So the shape _exit is called with (it is declared here as returning an
        // int, which it never does) is called once in the parent first, on a function that does nothing.
        var harmless = (delegate* unmanaged[SuppressGCTransition]<int, int>)NativeLibrary.GetExport(libc, "abs");
        Assert.Equal(SawChild, harmless(-SawChild));

        // A child that is stopped by a collection that was about to start in the parent never answers: it is
        // killed and another one made.
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var child = fork();
            if (child == 0)
            {
                _ = exit(ForkCanary.InChild ? SawChild : SawParent);
            }

            Assert.True(child > 0, "fork failed");
            if (Reap(child, TimeSpan.FromSeconds(10)) is { } status)
            {
                Assert.Equal(SawChild, status);
                Assert.False(ForkCanary.InChild);
                return;
            }
        }

        Assert.Fail("five forked children in a row did not answer");
    }

    /// <summary>Waits for a child to exit and returns its exit code; kills it and returns null when it does not in time.</summary>
    private static int? Reap(int child, TimeSpan patience)
    {
        const int NoHang = 1;
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            int status;
            var result = Native.WaitPid(child, &status, NoHang);
            if (result == child)
            {
                // WIFEXITED: the low seven bits are zero; WEXITSTATUS: the next eight.
                return (status & 0x7F) == 0 ? (status >> 8) & 0xFF : -1;
            }

            Assert.True(result == 0, "waitpid failed");
            if (Stopwatch.GetElapsedTime(started) > patience)
            {
                _ = Native.Kill(child, 9);
                _ = Native.WaitPid(child, &status, 0);
                return null;
            }

            Thread.Sleep(1);
        }
    }

    private static partial class Native
    {
        [LibraryImport("libc", EntryPoint = "waitpid")]
        public static partial int WaitPid(int processId, int* status, int options);

        [LibraryImport("libc", EntryPoint = "kill")]
        public static partial int Kill(int processId, int signal);
    }
}
