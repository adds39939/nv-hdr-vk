using System.Collections;
using System.Runtime.InteropServices;

namespace NvHdrVk.Cli;

/// <summary>
/// Starts a program that is to outlive this one and owe it nothing: its standard streams are <c>/dev/null</c> (it
/// holds no pipe of whoever started this process, and has nothing to read), every other descriptor this process has
/// is closed in it, and it leads a session of its own, so a signal sent to this process's group does not reach it.
/// Nobody waits for it: when this process exits it is the system's child.
/// <para>
/// <c>posix_spawn</c>, and not <see cref="System.Diagnostics.Process"/>, which can only give a child this process's
/// streams or pipes to it: pipes whose other end closes when this process exits.
/// </para>
/// </summary>
internal static unsafe partial class DetachedProcess
{
    private const string NullDevice = "/dev/null";

    // The sizes glibc gives these on x86-64 are 80, 336 and 128 bytes; they are filled in by the library, never here.
    private const int OpaqueBytes = 1024;

    private const int ReadOnly = 0;
    private const int WriteOnly = 1;
    private const short SetSignalMask = 0x08;
    private const short SetSession = 0x80;

    /// <summary>
    /// Starts <paramref name="program"/> (an absolute path) with <paramref name="arguments"/> and this process's
    /// environment. Returns null when it started, else why it did not, in a few words.
    /// </summary>
    public static string? Start(string program, IReadOnlyList<string> arguments)
    {
        ArgumentNullException.ThrowIfNull(program);
        ArgumentNullException.ThrowIfNull(arguments);
        if (!OperatingSystem.IsLinux())
        {
            return "a program is started on its own on Linux only";
        }

        var strings = new List<nint>();
        var actions = (byte*)NativeMemory.AllocZeroed(OpaqueBytes);
        var attributes = (byte*)NativeMemory.AllocZeroed(OpaqueBytes);
        var signals = (byte*)NativeMemory.AllocZeroed(OpaqueBytes);
        byte** argv = null;
        byte** envp = null;
        bool haveActions = false, haveAttributes = false;
        try
        {
            argv = Vector([program, .. arguments], strings);
            envp = Vector(EnvironmentStrings(), strings);

            if (Check(posix_spawn_file_actions_init(actions), "posix_spawn_file_actions_init") is { } error)
            {
                return error;
            }

            haveActions = true;
            error = Check(posix_spawn_file_actions_addopen(actions, 0, NullDevice, ReadOnly, 0), "opening the null device as standard input")
                ?? Check(posix_spawn_file_actions_addopen(actions, 1, NullDevice, WriteOnly, 0), "opening the null device as standard output")
                ?? Check(posix_spawn_file_actions_adddup2(actions, 1, 2), "making standard error the null device");
            if (error is not null)
            {
                return error;
            }

            try
            {
                // Whatever else this process was handed (a game's sockets and pipes, when the layer started it) is not
                // the new program's to hold. From glibc 2.34; without it, what was not marked close-on-exec stays.
                _ = posix_spawn_file_actions_addclosefrom_np(actions, 3);
            }
            catch (EntryPointNotFoundException)
            {
            }

            if (Check(posix_spawnattr_init(attributes), "posix_spawnattr_init") is { } attributeError)
            {
                return attributeError;
            }

            haveAttributes = true;
            _ = sigemptyset(signals);
            _ = posix_spawnattr_setsigmask(attributes, signals);
            if (posix_spawnattr_setflags(attributes, SetSignalMask | SetSession) != 0)
            {
                // A C library from before 2017 has no session flag: the program then stays in this one's session.
                _ = posix_spawnattr_setflags(attributes, SetSignalMask);
            }

            var result = posix_spawn(out _, program, actions, attributes, argv, envp);
            return result == 0 ? null : $"{program} did not start: {Marshal.GetPInvokeErrorMessage(result)}";
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            return $"this system's C library cannot start it: {e.Message.ReplaceLineEndings(" ").Trim()}";
        }
        finally
        {
            if (haveActions)
            {
                _ = posix_spawn_file_actions_destroy(actions);
            }

            if (haveAttributes)
            {
                _ = posix_spawnattr_destroy(attributes);
            }

            foreach (var text in strings)
            {
                Marshal.FreeCoTaskMem(text);
            }

            NativeMemory.Free(argv);
            NativeMemory.Free(envp);
            NativeMemory.Free(actions);
            NativeMemory.Free(attributes);
            NativeMemory.Free(signals);
        }
    }

    /// <summary>
    /// Makes this process <paramref name="program"/> (an absolute path) with <paramref name="arguments"/> and this
    /// process's environment, in which each of <paramref name="variables"/> is set to the value given. Its streams,
    /// its process id and whoever waits for it stay as they are. When that works the call does not return; it returns
    /// why it did not, in a few words.
    /// </summary>
    public static string? Replace(string program, IReadOnlyList<string> arguments, IReadOnlyList<KeyValuePair<string, string>> variables)
    {
        ArgumentNullException.ThrowIfNull(program);
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(variables);
        if (!OperatingSystem.IsLinux())
        {
            return "a program takes this one's place on Linux only";
        }

        var strings = new List<nint>();
        byte** argv = null;
        byte** envp = null;
        try
        {
            var environment = EnvironmentStrings();
            foreach (var variable in variables)
            {
                var prefix = variable.Key + "=";
                environment.RemoveAll(entry => entry.StartsWith(prefix, StringComparison.Ordinal));
                environment.Add(prefix + variable.Value);
            }

            argv = Vector([program, .. arguments], strings);
            envp = Vector(environment, strings);
            _ = execve(program, argv, envp);
            return $"{program} did not start: {Marshal.GetLastPInvokeErrorMessage()}";
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            return $"this system's C library cannot start it: {e.Message.ReplaceLineEndings(" ").Trim()}";
        }
        finally
        {
            foreach (var text in strings)
            {
                Marshal.FreeCoTaskMem(text);
            }

            NativeMemory.Free(argv);
            NativeMemory.Free(envp);
        }
    }

    private static string? Check(int result, string what) =>
        result == 0 ? null : $"{what} failed: {Marshal.GetPInvokeErrorMessage(result)}";

    private static List<string> EnvironmentStrings()
    {
        var variables = new List<string>();
        foreach (DictionaryEntry variable in Environment.GetEnvironmentVariables())
        {
            variables.Add($"{variable.Key}={variable.Value}");
        }

        return variables;
    }

    /// <summary>A null-terminated array of C strings, as <c>argv</c> and <c>envp</c> are. The strings are added to <paramref name="owned"/>.</summary>
    private static byte** Vector(List<string> values, List<nint> owned)
    {
        var vector = (byte**)NativeMemory.AllocZeroed((nuint)(values.Count + 1), (nuint)sizeof(byte*));
        for (var i = 0; i < values.Count; i++)
        {
            var text = Marshal.StringToCoTaskMemUTF8(values[i]);
            owned.Add(text);
            vector[i] = (byte*)text;
        }

        return vector;
    }

#pragma warning disable IDE1006 // The C library's own names.
    [LibraryImport("libc")]
    private static partial int posix_spawn(out int pid, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, byte* actions, byte* attributes, byte** argv, byte** envp);

    [LibraryImport("libc", SetLastError = true)]
    private static partial int execve([MarshalAs(UnmanagedType.LPUTF8Str)] string path, byte** argv, byte** envp);

    [LibraryImport("libc")]
    private static partial int posix_spawn_file_actions_init(byte* actions);

    [LibraryImport("libc")]
    private static partial int posix_spawn_file_actions_destroy(byte* actions);

    [LibraryImport("libc")]
    private static partial int posix_spawn_file_actions_addopen(byte* actions, int descriptor, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mode);

    [LibraryImport("libc")]
    private static partial int posix_spawn_file_actions_adddup2(byte* actions, int descriptor, int asDescriptor);

    [LibraryImport("libc")]
    private static partial int posix_spawn_file_actions_addclosefrom_np(byte* actions, int from);

    [LibraryImport("libc")]
    private static partial int posix_spawnattr_init(byte* attributes);

    [LibraryImport("libc")]
    private static partial int posix_spawnattr_destroy(byte* attributes);

    [LibraryImport("libc")]
    private static partial int posix_spawnattr_setflags(byte* attributes, short flags);

    [LibraryImport("libc")]
    private static partial int posix_spawnattr_setsigmask(byte* attributes, byte* signals);

    [LibraryImport("libc")]
    private static partial int sigemptyset(byte* signals);
#pragma warning restore IDE1006
}

/// <summary>
/// Descriptors 0, 1 and 2, which a program may be started without (a launcher that closed them, a shell's
/// <c>&gt;&amp;-</c>). The next files such a program opens get those numbers, and a line then written to "standard
/// error" lands in the middle of one of them.
/// </summary>
internal static partial class StandardStreams
{
    private const int GetDescriptorFlags = 1;
    private const int ReadWrite = 2;

    /// <summary>Opens the null device as each standard stream that is closed. Does nothing off Linux.</summary>
    public static void EnsureOpen()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        try
        {
            for (var descriptor = 0; descriptor <= 2; descriptor++)
            {
                // The lowest free number is the one handed out, which here is the closed stream's own: every lower
                // one is open by now.
                if (Fcntl(descriptor, GetDescriptorFlags, 0) == -1)
                {
                    var opened = Open("/dev/null", ReadWrite, 0);
                    if (opened > 2)
                    {
                        _ = Close(opened);
                    }
                }
            }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            // No C library by that name: the streams are left as they are.
        }
    }

    // fcntl and open are variadic; the optional argument is passed pointer-sized, which reads correctly as the int it is.
    [LibraryImport("libc", EntryPoint = "fcntl")]
    private static partial int Fcntl(int descriptor, int command, nint argument);

    [LibraryImport("libc", EntryPoint = "open", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Open(string path, int flags, nint mode);

    [LibraryImport("libc", EntryPoint = "close")]
    private static partial int Close(int descriptor);
}
