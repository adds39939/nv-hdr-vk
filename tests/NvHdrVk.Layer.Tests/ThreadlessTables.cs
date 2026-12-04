using System.Runtime.CompilerServices;

namespace NvHdrVk.Layer.Tests;

/// <summary>
/// In this test process the layer's helper thread is never started: the made-up device below the layer is one
/// thread's, and the tests of TrueHDR's table say themselves when the helper's work is done
/// (<see cref="TableWorker.RunOnce"/>). The thread itself runs in the tests that load the published layer into the
/// test host.
/// </summary>
internal static class ThreadlessTables
{
    [ModuleInitializer]
    internal static void Set() => TableWorker.Threadless = true;
}
