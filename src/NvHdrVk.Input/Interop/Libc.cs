using System.Runtime.InteropServices;

namespace NvHdrVk.Input.Interop;

/// <summary>The few things of the C library the listeners need. Only ever called on Linux.</summary>
internal static unsafe partial class Libc
{
    [LibraryImport("libc", EntryPoint = "close")]
    public static partial int Close(int descriptor);

    /// <summary><c>free</c>: what libxcb hands out (replies, errors, events) was allocated with <c>malloc</c>.</summary>
    [LibraryImport("libc", EntryPoint = "free")]
    public static partial void Free(void* memory);

    [LibraryImport("libc", EntryPoint = "mmap")]
    public static partial void* Map(void* address, nuint length, int protection, int flags, int descriptor, long offset);

    [LibraryImport("libc", EntryPoint = "madvise")]
    public static partial int Advise(void* address, nuint length, int advice);

    public const ushort AddressFamilyUnix = 1;
    public const int SocketStream = 1;
    public const int SocketCloseOnExec = 0x80000;
    public const short PollIn = 1;
    public const uint MemoryFileCloseOnExec = 1;

    [LibraryImport("libc", EntryPoint = "socket")]
    public static partial int Socket(int domain, int type, int protocol);

    [LibraryImport("libc", EntryPoint = "connect")]
    public static partial int ConnectSocket(int descriptor, UnixAddress* address, uint length);

    [LibraryImport("libc", EntryPoint = "poll")]
    public static partial int Poll(PollDescriptor* descriptors, nuint count, int timeoutMilliseconds);

    [LibraryImport("libc", EntryPoint = "memfd_create")]
    public static partial int MemoryFile(ReadOnlySpan<byte> nameWithTerminator, uint flags);

    [LibraryImport("libc", EntryPoint = "ftruncate")]
    public static partial int Truncate(int descriptor, long length);

    /// <summary><c>struct sockaddr_un</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct UnixAddress
    {
        public const int PathLength = 108;
        public ushort Family;
        public fixed byte Path[PathLength];
    }

    /// <summary><c>struct pollfd</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct PollDescriptor
    {
        public int Descriptor;
        public short Events;
        public short Returned;
    }
}

/// <summary>
/// Tells the child of a <c>fork</c> from the process that made the listeners, at the cost of reading one byte.
/// <para>
/// A game that forks (to start a launcher, a crash reporter, a browser) gives the child a copy of everything here,
/// and the same sockets. A listener that went on in the child would send requests on the parent's Wayland
/// connection (binding seats, releasing keyboards), or read replies off its X11 one, which would be lost to the
/// parent. So every listener asks here first and does nothing in a child: it does not poll, and when disposed it
/// sends nothing, closes nothing and waits for nothing.
/// </para>
/// <para>
/// The answer is a page of memory that the kernel empties in a child (<c>MADV_WIPEONFORK</c>, Linux 4.14): it holds a
/// one here and reads as zero there. No <c>getpid</c> per present, no <c>pthread_atfork</c> handler in somebody
/// else's process. On a kernel without it the page is not made and every process counts as the parent.
/// </para>
/// </summary>
internal static unsafe class ForkCanary
{
    private const int PageBytes = 4096;
    private const int ProtectionReadWrite = 0x1 | 0x2;
    private const int MapPrivateAnonymous = 0x02 | 0x20;
    private const int WipeOnFork = 18;

    /// <summary>The page, or null where there is none. The tests empty it to play the child.</summary>
    internal static readonly byte* Page = Create();

    /// <summary>This process is the child of a fork made after the first listener was asked for.</summary>
    public static bool InChild => Page != null && *Page == 0;

    private static byte* Create()
    {
        if (!OperatingSystem.IsLinux())
        {
            return null;
        }

        try
        {
            var page = (byte*)Libc.Map(null, PageBytes, ProtectionReadWrite, MapPrivateAnonymous, -1, 0);
            if (page == null || (nint)page == -1)
            {
                return null;
            }

            // Marked before it is written: a page that could not be marked is left unused (it stays zero, and is
            // never looked at), which costs one page and is told apart from "in a child" by the null.
            if (Libc.Advise(page, PageBytes, WipeOnFork) != 0)
            {
                return null;
            }

            *page = 1;
            return page;
        }
#pragma warning disable CA1031 // A C library without these functions: no canary, and no exception out of a type initialiser.
        catch (Exception)
#pragma warning restore CA1031
        {
            return null;
        }
    }
}

/// <summary>Finds a shared library that the game has already loaded, without loading one.</summary>
internal static unsafe class LoadedLibrary
{
    private const int Lazy = 0x1;

    /// <summary><c>RTLD_NOLOAD</c>: give the library only if it is already in the process.</summary>
    private const int NoLoad = 0x4;

    /// <summary>
    /// The handle of the library with this soname if the process has it loaded, else 0. The handle is never closed:
    /// the count it adds keeps the library where it is.
    /// </summary>
    public static nint Find(ReadOnlySpan<byte> sonameWithTerminator)
    {
        // dlopen itself is looked up from the main program outwards: it is in the C library (glibc 2.34) or in
        // libdl, and one of the two is in every dynamically linked program.
        if (!NativeLibrary.TryGetExport(NativeLibrary.GetMainProgramHandle(), "dlopen", out var open)
            && !(NativeLibrary.TryLoad("libdl.so.2", out var libdl) && NativeLibrary.TryGetExport(libdl, "dlopen", out open)))
        {
            return 0;
        }

        fixed (byte* name = sonameWithTerminator)
        {
            return ((delegate* unmanaged<byte*, int, nint>)open)(name, Lazy | NoLoad);
        }
    }
}
