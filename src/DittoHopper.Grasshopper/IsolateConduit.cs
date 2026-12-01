using System.Drawing;
using Rhino.Display;

namespace DittoHopper.Grasshopper;

/// <summary>
/// Isolation in the viewport: one at a time, across every Model Diff (review round 2, item 3). With B the open document,
/// Rhino draws the real objects at full opacity, so fading only Model Diff's own preview barely shows; while a row is
/// isolated, one conduit paints a translucent wash of the viewport's background colour over the whole view (Rhino's
/// objects, other previews and Model Diff's own fade under it), then draws the isolated row on top in full colour. The
/// document is never touched.
/// <para>
/// <see cref="Owner"/> is the component whose row is isolated. Only an isolate click sets it (<see cref="Start"/>), which
/// ends any other component's isolation; <see cref="End"/> clears it. Whether the wash draws is decided each frame by the
/// owner (<see cref="ModelDiffComponent.WashFor"/>) against its cached isolated items.
/// </para>
/// </summary>
internal static class Isolation
{
    private static readonly IsolateConduit conduit = new();
    private static bool listening;

    /// <summary>The Model Diff whose row is isolated, or null.</summary>
    public static ModelDiffComponent? Owner { get; private set; }

    /// <summary>An isolate click on <paramref name="owner"/>: it owns the isolation now; another owner's ends.</summary>
    public static void Start(ModelDiffComponent owner)
    {
        if (Owner is { } previous && !ReferenceEquals(previous, owner)) previous.EndIsolation();
        Owner = owner;
        if (!listening)
        {
            // A Rhino document closing ends an isolation drawn for it.
            global::Rhino.RhinoDoc.CloseDocument += (_, e) => Owner?.DocumentClosing(e.Document);
            listening = true;
        }
        conduit.Enabled = true;
    }

    /// <summary>Ends <paramref name="owner"/>'s isolation, if it is the one: no owner, the conduit off.</summary>
    public static void End(ModelDiffComponent owner)
    {
        if (!ReferenceEquals(Owner, owner)) return;
        Owner = null;
        conduit.Enabled = false;
    }

    /// <summary>The conduit is on: for tests.</summary>
    internal static bool Enabled => conduit.Enabled;
}

internal sealed class IsolateConduit : DisplayConduit
{
    /// <summary>The wash's opacity: about 80 %.</summary>
    public const int WashAlpha = 205;

    protected override void DrawForeground(DrawEventArgs e)
    {
        // The isolated items first: if they can't be had, nothing is painted (review round 2, item 4).
        ModelDiffComponent.Scene? scene;
        try { scene = Isolation.Owner?.WashFor(e.RhinoDoc); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { scene = null; }
        if (scene is null) return;
        var back = global::Rhino.ApplicationSettings.AppearanceSettings.ViewportBackgroundColor;
        e.Display.Draw2dRectangle(e.Viewport.Bounds, Color.Transparent, 0, Color.FromArgb(WashAlpha, back));
        // On top of the wash, whatever is in front; the depth state as it was afterwards.
        e.Display.PushDepthTesting(false);
        try { ModelDiffComponent.DrawBold(e.Display, scene); }
        finally { e.Display.PopDepthTesting(); }
    }
}
