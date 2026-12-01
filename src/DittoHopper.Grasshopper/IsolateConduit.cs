using System.Drawing;
using Rhino.Display;

namespace DittoHopper.Grasshopper;

/// <summary>
/// Isolation in the viewport (review round 1, item 8). With B the open document, Rhino draws the real objects at full
/// opacity, so fading only Model Diff's own preview barely shows. While a row is isolated and the component's preview is
/// on, this conduit paints a translucent wash of the viewport's background colour over the whole view, which fades
/// everything under it (Rhino's objects, other previews and Model Diff's own), then draws the isolated row on top in full
/// colour. It never touches the document. Model Diff enables it while a row is isolated; each frame it checks again that
/// it should draw (<see cref="ModelDiffComponent.FadesIn"/>), so a hidden preview, a closed or other document, or a removed
/// component draws nothing even before it is disabled.
/// </summary>
internal sealed class IsolateConduit(ModelDiffComponent owner) : DisplayConduit
{
    /// <summary>The wash's opacity: about 80 %.</summary>
    public const int WashAlpha = 205;

    protected override void DrawForeground(DrawEventArgs e)
    {
        if (!owner.FadesIn(e.RhinoDoc)) return;
        var back = global::Rhino.ApplicationSettings.AppearanceSettings.ViewportBackgroundColor;
        e.Display.Draw2dRectangle(e.Viewport.Bounds, Color.Transparent, 0, Color.FromArgb(WashAlpha, back));
        // On top of the wash, whatever is in front: the isolated row in full colour.
        e.Display.EnableDepthTesting(false);
        try { owner.DrawIsolated(e.Display); }
        finally { e.Display.EnableDepthTesting(true); }
    }
}
