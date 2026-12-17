using NvVkCommon.Overlay;

namespace NvHdrVk.Overlay.Tests;

/// <summary>What the menu's tests share: Dear ImGui's library as the package ships it, and the menu's font.</summary>
internal static class MenuSupport
{
    /// <summary>
    /// Loads Dear ImGui for the test process, from where the build put the package's library. Skips the calling test
    /// where it cannot be loaded (a C library older than the package's was built against), saying why.
    /// </summary>
    public static void NeedLibrary()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "runtimes", "linux-x64", "native", "cimgui.so");
        if (!ImGuiLibrary.TryLoad(path, out var problem))
        {
            Assert.Skip($"These tests need Dear ImGui's library: {problem}.");
        }
    }

    public static ImGuiMenu NewMenu()
    {
        NeedLibrary();
        return ImGuiMenu.Create();
    }
}
