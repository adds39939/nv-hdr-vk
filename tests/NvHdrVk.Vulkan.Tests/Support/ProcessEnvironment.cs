using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace NvHdrVk.Vulkan.Tests.Support;

/// <summary>
/// Environment variables the Vulkan loader in this process must see. .NET keeps its own copy of the environment on
/// Unix: <see cref="Environment.SetEnvironmentVariable(string, string)"/> changes that copy and what child processes
/// inherit, but not what <c>getenv</c> answers native code here, so these go through <c>setenv</c> as well.
/// </summary>
internal static partial class ProcessEnvironment
{
    /// <summary>
    /// This project's own layer is implicit: installed in the user's home, the loader would put it between these
    /// tests and the driver. Its manifest's <c>disable_environment</c> keeps it out. (The isolated
    /// <c>XDG_DATA_HOME</c> of <c>IsolatedSettings</c> does not: it is set for .NET and child processes only.)
    /// </summary>
    /// <remarks>
    /// Nor does any other implicit layer the machine happens to have (overlays, frame generation, capture) belong
    /// between these tests and the driver: the loader is told to leave them all out. The validation layer is asked for
    /// by name, which this does not affect. A loader too old to know the variable ignores it.
    /// </remarks>
    [ModuleInitializer]
    internal static void KeepImplicitLayersOut()
    {
        Set("DISABLE_NV_HDR_VK", "1");
        Set("VK_LOADER_LAYERS_DISABLE", "~implicit~");
    }

    public static void Set(string name, string value)
    {
        Environment.SetEnvironmentVariable(name, value);
        if (!OperatingSystem.IsWindows())
        {
            _ = SetEnv(name, value, 1);
        }
    }

    /// <summary>What <c>getenv</c> answers native code in this process (not on Windows).</summary>
    public static string? Native(string name) => Marshal.PtrToStringUTF8(GetEnv(name));

    [LibraryImport("libc", EntryPoint = "setenv", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int SetEnv(string name, string value, int overwrite);

    [LibraryImport("libc", EntryPoint = "getenv", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint GetEnv(string name);
}
