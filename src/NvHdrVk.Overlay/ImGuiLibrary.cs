using System.Runtime.InteropServices;
using Hexa.NET.ImGui;
using HexaGen.Runtime;

namespace NvHdrVk.Overlay;

/// <summary>
/// Dear ImGui's library (<c>cimgui.so</c>, from the Hexa.NET.ImGui package), loaded once for the process, by the full
/// name of its file and with its own definitions before the process's.
/// <para>
/// The library exports every function of Dear ImGui and calls its own through the PLT. In a process that already
/// exports those names (a game built with its own Dear ImGui, another overlay that does not hide its copy) the
/// dynamic linker would bind this library's calls to the other copy, which is another version with other structures.
/// <c>RTLD_DEEPBIND</c> makes the library look in itself first.
/// </para>
/// </summary>
public static partial class ImGuiLibrary
{
    /// <summary>
    /// The Dear ImGui the binding was generated from. The binding reads and writes the toolkit's structures by their
    /// layout in this version, so a library of any other is refused.
    /// </summary>
    public const string Version = "1.92.2b";

    private const int Now = 0x2;
    private const int DeepBind = 0x8;

    private static readonly Lock Gate = new();
    private static nint _handle;
    private static string? _problem;

    /// <summary>The library is loaded and Dear ImGui can be called.</summary>
    public static bool IsLoaded => Volatile.Read(ref _handle) != 0;

    /// <summary>
    /// Loads the library from <paramref name="path"/>, which must be the full name of the file: nothing is searched
    /// for. Once loaded it stays, and later calls return true whatever they name. A failure is remembered too: the
    /// file is tried once in the life of the process.
    /// </summary>
    /// <param name="path">The full name of <c>cimgui.so</c>.</param>
    /// <param name="problem">Why it could not be loaded, in a sentence for the log.</param>
    public static bool TryLoad(string path, out string? problem)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        lock (Gate)
        {
            if (_handle != 0 || _problem is not null)
            {
                problem = _problem;
                return _handle != 0;
            }

            if (!OperatingSystem.IsLinux())
            {
                problem = _problem = "Dear ImGui's library is loaded on Linux only";
                return false;
            }

            if (!Path.IsPathFullyQualified(path))
            {
                problem = _problem = $"{path} is not the full name of a file";
                return false;
            }

            var handle = Open(path, Now | DeepBind);
            if (handle == 0)
            {
                var error = Error();
                problem = _problem = error == 0 ? $"{path} could not be loaded" : Marshal.PtrToStringUTF8(error);
                return false;
            }

#pragma warning disable CA1031 // Whatever the binding throws while it looks up its functions: the menu is not to be had, and the game goes on.
            try
            {
                LibraryLoader.InterceptLibraryLoad += Intercept;
                _handle = handle;
                // The binding looks up every function when it is first touched: here, not in the middle of a frame.
                var version = ImGui.GetVersionS();
                if (version != Version)
                {
                    // Left loaded and never called again: closing it would run destructors for nothing.
                    _handle = 0;
                    problem = _problem = $"{path} is Dear ImGui {version}, and this was built for {Version}";
                    return false;
                }
            }
            catch (Exception e)
            {
                _handle = 0;
                problem = _problem = $"{path} is not the Dear ImGui this was built for: {e.GetType().Name}";
                return false;
            }
#pragma warning restore CA1031

            problem = null;
            return true;
        }
    }

    private static bool Intercept(string libraryName, out nint pointer)
    {
        pointer = _handle;
        return pointer != 0 && libraryName.Contains("cimgui", StringComparison.Ordinal);
    }

    [LibraryImport("libc", EntryPoint = "dlopen", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint Open(string path, int flags);

    [LibraryImport("libc", EntryPoint = "dlerror")]
    private static partial nint Error();
}
