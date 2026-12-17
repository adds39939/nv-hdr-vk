using System.Diagnostics;
using System.Globalization;
using NvHdrVk.Vulkan;
using NvVkCommon.Vulkan.Dispatch;
using Vortice.Vulkan;

namespace NvHdrVk.TestHost;

internal static class Program
{
    private const int Done = 0;
    private const int Failed = 1;
    private const int UsageError = 2;
    private const int CannotRunHere = 3;
    private const int StoppedByWindow = 4;

    private static int Main(string[] args)
    {
        var options = Options.Parse(args, out var error);
        if (options is null)
        {
            Console.Error.WriteLine($"nvhdr-testhost: {error}");
            return UsageError;
        }

        if (options.Help)
        {
            Console.Out.WriteLine(Options.Usage);
            return Done;
        }

        try
        {
            return Run(options);
        }
        catch (CannotRunHereException e)
        {
            Console.Error.WriteLine($"nvhdr-testhost: cannot run here: {e.Message}");
            return CannotRunHere;
        }
        catch (DllNotFoundException)
        {
            // The only library looked for by name is SDL (Vulkan's absence is reported before anything is called).
            Console.Error.WriteLine("nvhdr-testhost: cannot run here: SDL 3 is not installed (libSDL3.so.0)");
            return CannotRunHere;
        }
        catch (InvalidOperationException e)
        {
            Console.Error.WriteLine($"nvhdr-testhost: {e.Message}");
            return Failed;
        }
    }

    private static int Run(Options options)
    {
        var library = VulkanLibrary.TryLoad() ?? throw new CannotRunHereException("no Vulkan loader (libvulkan.so.1)");
        var started = Stopwatch.GetTimestamp();

        // What launchers and translation layers do before the real thing: make an instance and a device, look, and
        // throw them away.
        for (var i = 0; i < options.Cycles; i++)
        {
            using var context = VulkanContext.Create(library, options.Validate, []);
            context.CreateDevice(default);
        }

        long frames = 0;
        var stoppedByWindow = false;
        var swapchains = 0;
        var hostCollections = 0;
        var surfaceFormats = 0;
        if (!options.NoWindow)
        {
            using var game = Game.Create(options, library);
            Console.Out.WriteLine($"testhost: {game.Describe()}");
            game.Run();
            frames = game.Frames;
            stoppedByWindow = game.StoppedByWindow;
            swapchains = game.Swapchains;
            hostCollections = game.HostCollections;
            surfaceFormats = game.SurfaceFormats;
        }

        var seconds = Stopwatch.GetElapsedTime(started).TotalSeconds;
        Console.Out.WriteLine(string.Create(CultureInfo.InvariantCulture, $"frames={frames} swapchains={swapchains} cycles={options.Cycles} surface_formats={surfaceFormats} validation_messages={VulkanContext.ValidationMessages} host_collections={hostCollections} seconds={seconds:0.00}"));
        if (stoppedByWindow)
        {
            // Somebody at the desktop closed the window or pressed Escape in it: what was asked for was not all presented,
            // and a test that counts on it must not take this run for a whole one.
            Console.Error.WriteLine($"testhost: stopped after {frames} frames by its window being closed or the Escape key, before all that was asked for");
            return StoppedByWindow;
        }

        return Done;
    }
}
