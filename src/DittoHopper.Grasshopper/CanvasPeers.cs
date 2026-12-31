using System.Runtime.InteropServices;

namespace DittoHopper.Grasshopper;

/// <summary>What the other Hopper plug-ins say about a canvas, by the window messages they publish. Without them: nothing.</summary>
internal static class CanvasPeers
{
    // HopperDraw's published query, as HopperGroup asks it. Never change the name.
    private static readonly int drawingActive = RegisterWindowMessage("Hopper.Grasshopper.CanvasShortcut.DrawingActive.v1");

    /// <summary>
    /// HopperDraw has a tool, a draft or a text open on <paramref name="canvas"/>: between two points too, when Grasshopper
    /// reports no interaction.
    /// </summary>
    public static bool DrawingActive(Control? canvas) =>
        drawingActive != 0 && canvas is { IsHandleCreated: true } && SendMessage(canvas.Handle, drawingActive, 0, 0) == 1;

    [DllImport("user32.dll", EntryPoint = "RegisterWindowMessageW", CharSet = CharSet.Unicode)]
    private static extern int RegisterWindowMessage(string name);

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendMessage(nint window, int message, nint wParam, nint lParam);
}
