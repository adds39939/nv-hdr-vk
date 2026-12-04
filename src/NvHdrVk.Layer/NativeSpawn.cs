using System.Runtime.InteropServices;
using System.Text;

namespace NvHdrVk.Layer;

/// <summary>
/// Starting a helper program from inside a game, with <c>posix_spawn</c> and nothing else.
/// <para>
/// Not <c>System.Diagnostics.Process</c>: the first use of that class installs a <c>SIGCHLD</c> handler for the whole
/// process and reaps children through it, and a game (or Wine) has its own children and its own ideas about that
/// signal. Here nothing is installed: the child is asked for by process id, by the thread that started it.
/// </para>
/// <para>
/// The helper is written to detach (it starts its real work in a process of its own and exits at once), so the child
/// to reap lives for milliseconds, and the work goes on if the game does not.
/// </para>
/// </summary>
internal static unsafe partial class NativeSpawn
{
    /// <summary><c>WNOHANG</c>: <c>waitpid</c> returns at once when the child is still running.</summary>
    private const int NoHang = 1;

    /// <summary><c>posix_spawn_file_actions_t</c> is 80 bytes in glibc; this holds it with room to spare.</summary>
    private const int FileActionsBytes = 256;

    /// <summary>
    /// Starts <paramref name="path"/> with <paramref name="arguments"/> (the program's own name is added as the first)
    /// and the game's environment.
    /// </summary>
    /// <param name="path">The program, as an absolute path: nothing is searched for.</param>
    /// <param name="arguments">Its arguments.</param>
    /// <param name="processId">The child, to give to <see cref="TryReap"/> until it says the child is gone.</param>
    /// <returns>0, or the <c>errno</c> value <c>posix_spawn</c> returned.</returns>
    public static int Start(string path, ReadOnlySpan<string> arguments, out int processId)
    {
        processId = 0;
        if (!OperatingSystem.IsLinux())
        {
            return 38; // ENOSYS
        }

        var pathBytes = Utf8(path);
        var argumentBytes = new byte[arguments.Length + 1][];
        argumentBytes[0] = pathBytes;
        for (var i = 0; i < arguments.Length; i++)
        {
            argumentBytes[i + 1] = Utf8(arguments[i]);
        }

        var handles = new GCHandle[argumentBytes.Length];
        var argv = (byte**)NativeMemory.AllocZeroed((nuint)argumentBytes.Length + 1, (nuint)sizeof(byte*));
        var actions = NativeMemory.AllocZeroed(FileActionsBytes);
        var haveActions = false;
        try
        {
            for (var i = 0; i < argumentBytes.Length; i++)
            {
                handles[i] = GCHandle.Alloc(argumentBytes[i], GCHandleType.Pinned);
                argv[i] = (byte*)handles[i].AddrOfPinnedObject();
            }

            // The child keeps none of the game's files, sockets or devices open: everything from 3 up is closed in
            // it before the program starts. glibc 2.34 has this; without it the descriptors the game did not mark
            // close-on-exec stay open in the helper and in the process it starts, for as long as those live.
            haveActions = Libc.FileActionsInit(actions) == 0;
            if (haveActions && NativeLibrary.TryGetExport(Libc.Handle, "posix_spawn_file_actions_addclosefrom_np", out var closeFrom))
            {
                _ = ((delegate* unmanaged<void*, int, int>)closeFrom)(actions, 3);
            }

            int pid;
            var result = Libc.PosixSpawn(&pid, (byte*)handles[0].AddrOfPinnedObject(), haveActions ? actions : null, null, argv, Environment());
            if (result == 0)
            {
                processId = pid;
            }

            return result;
        }
        finally
        {
            if (haveActions)
            {
                _ = Libc.FileActionsDestroy(actions);
            }

            NativeMemory.Free(actions);
            NativeMemory.Free(argv);
            foreach (var handle in handles)
            {
                if (handle.IsAllocated)
                {
                    handle.Free();
                }
            }
        }
    }

    /// <summary>
    /// Asks, without waiting, whether the child has ended, and takes its exit status if so (which is what stops it
    /// being a zombie).
    /// </summary>
    /// <returns>
    /// True when there is nothing more to ask: the child ended (<paramref name="exitCode"/> is its code, or -1 when a
    /// signal ended it), or it is not this process's to wait for any more (something else in the game reaped it:
    /// <paramref name="exitCode"/> is null).
    /// </returns>
    public static bool TryReap(int processId, out int? exitCode)
    {
        exitCode = null;
        if (processId <= 0 || !OperatingSystem.IsLinux())
        {
            return true;
        }

        int status;
        var result = Libc.WaitPid(processId, &status, NoHang);
        if (result == 0)
        {
            return false;
        }

        if (result == processId)
        {
            // WIFEXITED: the low seven bits are zero; WEXITSTATUS: the next eight.
            exitCode = (status & 0x7F) == 0 ? (status >> 8) & 0xFF : -1;
        }

        return true;
    }

    private static byte[] Utf8(string text)
    {
        var bytes = new byte[Encoding.UTF8.GetByteCount(text) + 1];
        Encoding.UTF8.GetBytes(text, bytes);
        return bytes;
    }

    /// <summary>
    /// The process's <c>environ</c> as it is now: the game's environment, changes it made included.
    /// <para>
    /// Looked up from the main program outwards, as the dynamic linker does for the program itself. A program that
    /// names <c>environ</c> has a copy of the variable of its own (a copy relocation), and that copy is the one the C
    /// library keeps up to date; the variable inside <c>libc.so.6</c>, which a lookup in that library alone finds, is
    /// then null, and the helper would be started with no environment at all: no <c>HOME</c>, no <c>NV_HDR_VK_SDK</c>.
    /// </para>
    /// </summary>
    private static byte** Environment()
    {
        if (NativeLibrary.TryGetExport(NativeLibrary.GetMainProgramHandle(), "environ", out var address) && *(byte***)address != null)
        {
            return *(byte***)address;
        }

        return NativeLibrary.TryGetExport(Libc.Handle, "environ", out address) ? *(byte***)address : null;
    }

    private static partial class Libc
    {
        private static nint _handle;

        public static nint Handle
        {
            get
            {
                if (_handle == 0)
                {
                    _handle = NativeLibrary.Load("libc.so.6");
                }

                return _handle;
            }
        }

        [LibraryImport("libc", EntryPoint = "posix_spawn")]
        public static partial int PosixSpawn(int* pid, byte* path, void* fileActions, void* attributes, byte** argv, byte** envp);

        [LibraryImport("libc", EntryPoint = "posix_spawn_file_actions_init")]
        public static partial int FileActionsInit(void* actions);

        [LibraryImport("libc", EntryPoint = "posix_spawn_file_actions_destroy")]
        public static partial int FileActionsDestroy(void* actions);

        [LibraryImport("libc", EntryPoint = "waitpid")]
        public static partial int WaitPid(int pid, int* status, int options);
    }
}
