using System.Numerics;
using Hexa.NET.ImGui;

namespace NvHdrVk.Overlay.Tests;

/// <summary>
/// A Dear ImGui context of the tests' own with nothing in it but what a test draws: rectangles of known colours at
/// known places, which is what the renderer's arithmetic can be checked against. Dispose of it after the renderer
/// that drew its frames.
/// </summary>
internal sealed unsafe class Painter : IDisposable
{
    private ImGuiContextPtr _context;

    public Painter()
    {
        MenuSupport.NeedLibrary();
        _context = ImGui.CreateContext();
        ImGui.SetCurrentContext(_context);
        var io = ImGui.GetIO();
        io.IniFilename = null;
        io.LogFilename = null;
        io.BackendFlags |= ImGuiBackendFlags.RendererHasTextures | ImGuiBackendFlags.RendererHasVtxOffset;
    }

    /// <summary>Dear ImGui's packed colour: red in the low byte, alpha in the high.</summary>
    public static uint Colour(uint red, uint green, uint blue, uint alpha = 255) => red | (green << 8) | (blue << 16) | (alpha << 24);

    /// <summary>One frame holding what <paramref name="paint"/> draws, for a picture of the given size.</summary>
    public ImDrawData* Frame(int width, int height, Action<ImDrawListPtr> paint)
    {
        ImGui.SetCurrentContext(_context);
        var io = ImGui.GetIO();
        io.DisplaySize = new Vector2(width, height);
        io.DeltaTime = 1f / 60;
        ImGui.NewFrame();
        paint(ImGui.GetForegroundDrawList());
        ImGui.Render();
        return ImGui.GetDrawData().Handle;
    }

    public void Dispose()
    {
        if (!_context.IsNull)
        {
            ImGui.DestroyContext(_context);
            _context = default;
        }
    }
}
