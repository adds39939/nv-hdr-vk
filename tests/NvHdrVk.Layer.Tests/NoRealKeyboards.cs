using System.Runtime.CompilerServices;

namespace NvHdrVk.Layer.Tests;

/// <summary>
/// The surfaces these tests make inside their own process are made up: a number where a <c>wl_display*</c> or an X11
/// window would be. The layer must not listen for hotkeys on them: a Wayland listener would follow the pointer, and an
/// X11 one would connect to the desktop the tests run on and watch its keyboard. Tests of the hotkeys give the layer a
/// keyboard of their own (<see cref="LayerControl.Attach"/>); the programs the tests start are not affected.
/// </summary>
internal static class NoRealKeyboards
{
    [ModuleInitializer]
    internal static void Apply() => LayerControl.ListensToSurfaces = false;
}
