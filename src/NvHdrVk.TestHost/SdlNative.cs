using System.Reflection;
using System.Runtime.InteropServices;

namespace NvHdrVk.TestHost;

/// <summary>
/// The few SDL3 entry points the test host needs, bound to the system library (<c>libSDL3.so.0</c> on Linux).
/// Signatures follow the SDL 3.4 headers; SDL's <c>bool</c> is one byte. Ported from frame-motion-plus.
/// </summary>
internal static unsafe partial class SdlNative
{
    private const string Library = "SDL3";

    public const uint InitVideo = 0x00000020;

    public const ulong WindowVulkan = 0x0000000010000000;
    public const ulong WindowResizable = 0x0000000000000020;
    public const ulong WindowHighPixelDensity = 0x0000000000002000;

    public const uint EventQuit = 0x100;
    public const uint EventWindowCloseRequested = 0x210;
    public const uint EventKeyDown = 0x300;

    public const uint KeycodeEscape = 0x1B;

    static SdlNative()
    {
        // The SONAME of the system library, so no -dev symlink is needed and nothing bundled is picked up instead.
        NativeLibrary.SetDllImportResolver(typeof(SdlNative).Assembly, Resolve);
    }

    [LibraryImport(Library, EntryPoint = "SDL_SetHint", StringMarshalling = StringMarshalling.Utf8)]
    [return: MarshalAs(UnmanagedType.U1)]
    public static partial bool SetHint(string name, string value);

    [LibraryImport(Library, EntryPoint = "SDL_Init")]
    [return: MarshalAs(UnmanagedType.U1)]
    public static partial bool Init(uint flags);

    [LibraryImport(Library, EntryPoint = "SDL_QuitSubSystem")]
    public static partial void QuitSubSystem(uint flags);

    [LibraryImport(Library, EntryPoint = "SDL_GetError")]
    public static partial byte* GetError();

    [LibraryImport(Library, EntryPoint = "SDL_GetCurrentVideoDriver")]
    public static partial byte* GetCurrentVideoDriver();

    [LibraryImport(Library, EntryPoint = "SDL_CreateWindow", StringMarshalling = StringMarshalling.Utf8)]
    public static partial nint CreateWindow(string title, int width, int height, ulong flags);

    [LibraryImport(Library, EntryPoint = "SDL_DestroyWindow")]
    public static partial void DestroyWindow(nint window);

    [LibraryImport(Library, EntryPoint = "SDL_GetWindowSizeInPixels")]
    [return: MarshalAs(UnmanagedType.U1)]
    public static partial bool GetWindowSizeInPixels(nint window, int* width, int* height);

    [LibraryImport(Library, EntryPoint = "SDL_SetWindowSize")]
    [return: MarshalAs(UnmanagedType.U1)]
    public static partial bool SetWindowSize(nint window, int width, int height);

    [LibraryImport(Library, EntryPoint = "SDL_SyncWindow")]
    [return: MarshalAs(UnmanagedType.U1)]
    public static partial bool SyncWindow(nint window);

    [LibraryImport(Library, EntryPoint = "SDL_PollEvent")]
    [return: MarshalAs(UnmanagedType.U1)]
    public static partial bool PollEvent(Event* sdlEvent);

    [LibraryImport(Library, EntryPoint = "SDL_Vulkan_GetInstanceExtensions")]
    public static partial byte** VulkanGetInstanceExtensions(uint* count);

    [LibraryImport(Library, EntryPoint = "SDL_Vulkan_CreateSurface")]
    [return: MarshalAs(UnmanagedType.U1)]
    public static partial bool VulkanCreateSurface(nint window, nint instance, nint allocator, ulong* surface);

    [LibraryImport(Library, EntryPoint = "SDL_Vulkan_DestroySurface")]
    public static partial void VulkanDestroySurface(nint instance, ulong surface, nint allocator);

    public static string LastError() => Marshal.PtrToStringUTF8((nint)GetError()) ?? "unknown SDL error";

    private static nint Resolve(string name, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (name == Library && OperatingSystem.IsLinux() && NativeLibrary.TryLoad("libSDL3.so.0", out var handle))
        {
            return handle;
        }

        return 0;
    }

    /// <summary>SDL_Event: a 128-byte union; only the type and the key are read.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 128)]
    public struct Event
    {
        [FieldOffset(0)]
        public uint Type;

        /// <summary>SDL_KeyboardEvent.key (SDL_Keycode).</summary>
        [FieldOffset(28)]
        public uint Key;
    }
}
