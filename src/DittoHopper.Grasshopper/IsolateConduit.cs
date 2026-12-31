using System.Drawing;
using Rhino.Display;

namespace DittoHopper.Grasshopper;

/// <summary>
/// Isolation in the viewport (review round 3, coordinator decision): isolating is view state beside the focus
/// (<see cref="Core.PanelState.Isolating"/>), and the wash is a pure function of it, evaluated every frame. With B the open
/// document, Rhino draws the real objects at full opacity, so fading only Model Diff's own preview barely shows; the wash,
/// a translucent coat of the viewport's background colour over the whole view, fades everything under it (Rhino's
/// objects, other previews, Model Diff's own), and the isolated row is drawn on top. The document is never touched.
/// <para>
/// One isolation at a time: <see cref="Latest"/> is a weak reference to the most recent isolator, and an isolate click on
/// another component stops the previous one isolating. Nothing else clears anything: each frame the latest isolator says
/// whether the wash paints in a view (<see cref="ModelDiffComponent.WashFor"/>), so it stops when a condition stops
/// holding and comes back when it holds again.
/// </para>
/// </summary>
internal static class Isolation
{
    private static readonly IsolateConduit conduit = new();
    private static WeakReference<ModelDiffComponent>? latest;

    /// <summary>The most recent isolator, while it is alive.</summary>
    public static ModelDiffComponent? Latest => latest is not null && latest.TryGetTarget(out var c) ? c : null;

    /// <summary>An isolate click on <paramref name="isolator"/>: it is the latest now, and the previous one stops isolating.</summary>
    public static void Isolated(ModelDiffComponent isolator)
    {
        if (Latest is { } previous && !ReferenceEquals(previous, isolator)) previous.StopIsolating();
        latest = new WeakReference<ModelDiffComponent>(isolator);
        // On from the first isolation: whether it paints is decided each frame. Off and on again at each one, since Rhino
        // runs the conduit enabled last first: the wash then goes under the cards other plug-ins (Conduit+) already show in
        // the foreground, however long ago the session's first isolation was, rather than over the ones shown since.
        conduit.Enabled = false;
        conduit.Enabled = true;
    }

    /// <summary>
    /// The drawing for a view of <paramref name="doc"/> this frame, or null. Any failure getting it paints nothing (review
    /// round 3, item 4): the conduit asks before it paints anything.
    /// </summary>
    internal static ModelDiffComponent.Scene? Prepare(Func<ModelDiffComponent.Scene?> wash)
    {
        try { return wash(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return null; }
    }

    // ---- Grasshopper decides whether the preview draws (review round 4, item 1). GH_Document draws its objects' previews
    // (DrawViewportWires) in the PreDrawTransparentObjects stage, after PreDrawObjects and before DrawForeground, so the
    // conduit clears a viewport's flag at PreDrawObjects, the latest isolator sets it as its wires are drawn there, and
    // DrawForeground paints only where it is set. Whatever keeps Grasshopper from drawing the preview (a hidden or disabled
    // component, a disabled definition, a closed editor, the preview off) keeps the wash off with it. ----

    private static readonly HashSet<Guid> previewed = [];

    /// <summary>A frame of <paramref name="viewport"/> starts: nothing is drawn in it yet.</summary>
    internal static void FrameStarted(Guid viewport) => previewed.Remove(viewport);

    /// <summary>Grasshopper drew <paramref name="component"/>'s preview in <paramref name="viewport"/>, this frame.</summary>
    internal static void PreviewDrawn(ModelDiffComponent component, Guid viewport)
    {
        if (ReferenceEquals(Latest, component)) previewed.Add(viewport);
    }

    /// <summary>The latest isolator's preview was drawn in <paramref name="viewport"/> this frame.</summary>
    internal static bool Previewed(Guid viewport) => previewed.Contains(viewport);

    /// <summary>The latest isolator's drawing for a view of <paramref name="doc"/>, or null.</summary>
    internal static ModelDiffComponent.Scene? For(global::Rhino.RhinoDoc? doc, Guid viewport) => Latest is { } c ? Prepare(() => c.WashFor(doc, viewport)) : null;
}

internal sealed class IsolateConduit : DisplayConduit
{
    /// <summary>The wash's opacity: about 80 %.</summary>
    public const int WashAlpha = 205;

    protected override void PreDrawObjects(DrawEventArgs e) => Isolation.FrameStarted(e.Viewport.Id);

    protected override void DrawForeground(DrawEventArgs e)
    {
        // The isolated items first: without them nothing is painted.
        if (Isolation.For(e.RhinoDoc, e.Viewport.Id) is not { } scene) return;
        var back = global::Rhino.ApplicationSettings.AppearanceSettings.ViewportBackgroundColor;
        e.Display.Draw2dRectangle(e.Viewport.Bounds, Color.Transparent, 0, Color.FromArgb(WashAlpha, back));
        // On top of the wash, whatever is in front; the depth state as it was afterwards.
        e.Display.PushDepthTesting(false);
        try { ModelDiffComponent.DrawBold(e.Display, scene); }
        finally { e.Display.PopDepthTesting(); }
    }
}
