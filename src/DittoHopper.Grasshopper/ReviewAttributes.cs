using DittoHopper.Core;
using Grasshopper.GUI;
using Grasshopper.GUI.Canvas;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Attributes;
using Part = DittoHopper.Grasshopper.ReviewPanel.Part;

namespace DittoHopper.Grasshopper;

/// <summary>
/// Model Diff on the canvas. There is no component capsule: the panel card (<see cref="ReviewPanel"/>) is
/// the whole component and its <see cref="GH_Attributes{T}.Bounds"/>. Grips sit on the card's edges, inputs left and
/// outputs right, near the top; their names are drawn outside the card, just above each grip's line so a wire doesn't
/// strike through them. The card's border shows the state GH's capsule would: selected, warning, error; a disabled
/// component is faded. Resized by dragging the bottom-right grip; the list scrolls with its scrollbar and ▲ ▼, since
/// the mouse wheel zooms the canvas. Clicks are handled in canvas units from the last paint's hit regions, so they land
/// right at any zoom. Below <see cref="ReviewPanel.DetailZoom"/> the panel is a summary, the names are left out, and
/// clicks fall through to the canvas.
/// </summary>
/// <summary>
/// What the panel's attributes need from the component they draw: Model Diff, or Write Model (whose body is the review of
/// each write). Write Model's file list, Write button and back arrow act through the last three members.
/// </summary>
public interface IReviewHost
{
    bool Compact { get; }
    SizeF PanelSize { get; set; }
    SizeF CompactPanelSize { get; }
    ReviewPanel.View View { get; }
    int PanelRevision { get; }
    Verdict Verdict { get; }
    bool Stale { get; }
    Review? Review { get; }
    global::Rhino.RhinoDoc? BDocument { get; }
    void Focus(ReviewRow? row);
    void Move(int delta);
    void ToggleFilter(RowFilter filter);
    void SetTab(ReviewTab tab);
    bool ZoomToFocus();
    int SelectInRhino();
    /// <summary>Expands a file's review (an index into the file list), or goes back to the list (null).</summary>
    void OpenFile(int? index);
    /// <summary>The Write button.</summary>
    void ClickWrite();
    /// <summary>A file row's Clean up button (an interrupted write's leftovers).</summary>
    void CleanUp(int index) { }
    /// <summary>By change or By object, for the Objects section.</summary>
    void SetGrouping(ObjectGrouping grouping);
    /// <summary>Collapses or expands a section or a sub-group (its <see cref="PanelState.KeyOf(ReviewGroup)"/> key).</summary>
    void ToggleSection(string key);
    /// <summary>Shows or hides a row's children.</summary>
    void ToggleChildren(ReviewRow row);
    /// <summary>A double-click or the card's button: isolates the row (and focuses it), or, for the isolated row or null, exits isolation.</summary>
    void Isolate(ReviewRow? row);
    /// <summary>The Unchanged chip: draws the unchanged objects too, or not.</summary>
    void ToggleUnchanged() { }
    /// <summary>Drills into a specific layer (or clears the filter when null).</summary>
    void SetLayerFilter(string? layerPath);
    /// <summary>Toggles comparing an unconnected B against the open Rhino document live.</summary>
    void ToggleCompareWithOpenDoc() { }
    /// <summary>Cancels an in-flight background diff.</summary>
    void CancelDiff() { }
    /// <summary>A file row's or the verdict's tooltip; null for the review's own.</summary>
    (string Title, string Text)? Tooltip(ReviewPanel.Part part, int index);
}

public sealed class ReviewAttributes(GH_Component owner) : GH_ComponentAttributes(owner)
{
    internal const float MaximumPanelSide = 20000;

    internal static SizeF ConstrainPanelSize(SizeF size, SizeF minimum, SizeF fallback) =>
        new(ConstrainSide(size.Width, minimum.Width, fallback.Width), ConstrainSide(size.Height, minimum.Height, fallback.Height));

    private static float ConstrainSide(float value, float minimum, float fallback) =>
        float.IsFinite(value) ? Math.Clamp(value, minimum, MaximumPanelSide) : fallback;

    /// <summary>Where the first grip sits below the card's top, the grips' spacing, and each parameter's name box.</summary>
    private const float ParamTop = 50, CompactTop = 26, ParamStep = 26, ParamHeight = 20, NameGap = 7, GripRadius = 3.5f;

    private IReviewHost Host => (IReviewHost)base.Owner;

    public ReviewPanel Panel { get; } = new();

    /// <summary>The list's scroll offset in canvas units.</summary>
    public float Scroll { get; set; }

    private enum Drag { None, Resize, Thumb }
    private Drag drag;
    private PointF dragFrom;
    private SizeF sizeFrom;
    private float scrollFrom;
    private ReviewRow? hover;
    /// <summary>Set by ▲ ▼: the next paint scrolls the focused row into view.</summary>
    private bool reveal;
    /// <summary>
    /// A double-click on a row in progress (review rounds 5 to 8): the row its first press landed on, whether that row was
    /// the focused and isolated one before the press, the canvas, and how far the pair has got. It follows the canvas's
    /// own mouse sequence, never a clock or a place: only a first press (Grasshopper's Clicks 1) on a row arms it; the
    /// canvas's next left release is that press's own, after which the next press, if it is ours and Windows calls it a
    /// double-click's second (Clicks 2), is consumed (a repaint between the presses can't redirect it), and the double-click
    /// callback, which WinForms raises before that press's release, completes it on the recorded row. Any other release
    /// ends it: the second press's (the pair is over, completed or not, say released off the canvas), or a release after a
    /// press that went to another component. So a double-click begun elsewhere, or one whose presses the panel never saw,
    /// never completes an earlier row's.
    /// </summary>
    private Gesture? gesture;

    private sealed record Gesture(ReviewRow Row, bool WasIsolated, GH_Canvas Canvas, bool Released, bool Second);

    /// <summary>A left release on the canvas (its MouseUp; tests call it directly): see <see cref="gesture"/>.</summary>
    internal void Release()
    {
        if (gesture is { } g) gesture = g.Released || g.Second ? null : g with { Released = true };
    }

    private void OnCanvasMouseUp(object? sender, MouseEventArgs e)
    {
        if (Gone(sender)) return;
        if (e.Button == MouseButtons.Left) Release();
    }

    /// <summary>
    /// The canvas lost the mouse capture (review rounds 9 and 10). WinForms releases it after a press's MouseUp, so a
    /// gesture whose first press the canvas has seen released, and that waits for its second press, is kept; any other
    /// gesture has a press whose release the canvas may never see (WM_CANCELMODE, say) and ends here. A pair's own second
    /// release completes it (MouseDoubleClick, then MouseUp) before the capture goes.
    /// </summary>
    internal void CaptureLost()
    {
        if (gesture is not { Released: true, Second: false }) gesture = null;
    }

    /// <summary>
    /// The canvas shows another definition (review rounds 10 and 11): stop listening, and forget any gesture, at once. By
    /// the event's own new document, not the canvas's: a switch made inside another switch (a definition's solution end
    /// switching back, say) delivers both events with the canvas already back on this one.
    /// </summary>
    private void OnCanvasDocumentChanged(GH_Canvas sender, GH_CanvasDocumentChangedEventArgs e) => CanvasShows(e.NewDocument);

    /// <summary>The canvas now shows <paramref name="document"/>: unless it is this panel's, it stops listening.</summary>
    internal void CanvasShows(GH_Document? document)
    {
        if (Owner.OnPingDocument() is not { } doc || !ReferenceEquals(document, doc)) Disarm();
    }

    private void OnCanvasCaptureChanged(object? sender, EventArgs e)
    {
        if (!Gone(sender)) CaptureLost();
    }

    /// <summary>
    /// The panel is no longer on that canvas's definition (deleted, or another file shown): it stops listening, and a
    /// click arms it again. True when it was gone.
    /// </summary>
    private bool Gone(object? sender)
    {
        if (sender is GH_Canvas c && Owner.OnPingDocument() is { } doc && ReferenceEquals(c.Document, doc)) return false;
        Disarm();
        return true;
    }

    // ---- Keys. Grasshopper gives a component's attributes no key events, so the panel listens to its canvas's KeyDown,
    // and acts only while armed: from a click in the panel until a click anywhere else on the canvas. ----

    private GH_Canvas? keyCanvas;
    private bool armed;

    /// <summary>The panel's keys are on: the last click on the canvas was in it.</summary>
    public bool Armed => armed;

    private void Arm(GH_Canvas canvas)
    {
        if (!ReferenceEquals(keyCanvas, canvas))
        {
            Disarm();
            keyCanvas = canvas;
            canvas.KeyDown += OnKeyDown;
            canvas.MouseDown += OnCanvasMouseDown;
            canvas.MouseUp += OnCanvasMouseUp;
            canvas.MouseCaptureChanged += OnCanvasCaptureChanged;
            canvas.DocumentChanged += OnCanvasDocumentChanged;
        }
        armed = true;
    }

    /// <summary>Stops listening to the canvas and forgets any gesture: on a click elsewhere's document, or removal.</summary>
    internal void Disarm()
    {
        armed = false;
        Panel.ReleaseCache();
        if (keyCanvas is null) return;
        keyCanvas.KeyDown -= OnKeyDown;
        keyCanvas.MouseDown -= OnCanvasMouseDown;
        keyCanvas.MouseUp -= OnCanvasMouseUp;
        keyCanvas.MouseCaptureChanged -= OnCanvasCaptureChanged;
        keyCanvas.DocumentChanged -= OnCanvasDocumentChanged;
        keyCanvas = null;
        gesture = null;
    }

    private void OnCanvasMouseDown(object? sender, MouseEventArgs e)
    {
        if (Gone(sender)) return;
        if (sender is GH_Canvas c && !Body.Contains(c.Viewport.UnprojectPoint(e.Location))) armed = false;
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (Gone(sender)) return;
        // A key another plug-in took first (HopperGroup's Esc for a pending GG) or a drawing tool wants isn't the panel's.
        if (!armed || e.Handled || e.Modifiers != Keys.None || CanvasPeers.DrawingActive(keyCanvas)) return;
        if (Key(e.KeyCode)) e.Handled = true;
    }

    /// <summary>A key while the panel is armed: Esc exits isolation, Z zooms to the focused row. True when it acted.</summary>
    public bool Key(Keys key)
    {
        var state = Host.View.State;
        switch (key)
        {
            case Keys.Escape when state.Isolating:
                Host.Isolate(null);
                return true;
            case Keys.Z when state.Focused is not null:
                Host.ZoomToFocus();
                return true;
        }
        return false;
    }

    /// <summary>The card: the panel, and the whole component.</summary>
    public RectangleF Body => m_innerBounds;

    /// <summary>The card and the parameter names outside it: what must be on screen for any of it to show.</summary>
    public RectangleF Extent { get; private set; }

    protected override void Layout()
    {
        var size = Host.Compact ? Host.CompactPanelSize : Host.PanelSize;
        var card = new RectangleF((float)Math.Round(Pivot.X), (float)Math.Round(Pivot.Y), size.Width, size.Height);
        var extent = card;
        Place(Owner.Params.Input, card, input: true, ref extent);
        Place(Owner.Params.Output, card, input: false, ref extent);
        m_innerBounds = card;
        Bounds = card;
        Extent = extent;
    }

    /// <summary>
    /// Puts each parameter's grip on the card's edge, one per row near the top, and its own bounds over its name outside
    /// the card, where GH looks for the parameter's tooltip and context menu.
    /// </summary>
    private void Place(List<IGH_Param> ps, RectangleF card, bool input, ref RectangleF extent)
    {
        for (int i = 0; i < ps.Count; i++)
        {
            var p = ps[i];
            float y = card.Y + (Host.Compact ? CompactTop : ParamTop) + i * ParamStep;
            float name = global::Grasshopper.Kernel.GH_FontServer.StringWidth(p.NickName, NameFont) + NameGap + GripRadius + 2;
            var r = input ? new RectangleF(card.Left - name, y - ParamHeight / 2, name, ParamHeight)
                : new RectangleF(card.Right, y - ParamHeight / 2, name, ParamHeight);
            var grip = new PointF(input ? card.Left : card.Right, y);
            if (p.Attributes is not EdgeParamAttributes edge || !ReferenceEquals(edge.Parent, this))
                p.Attributes = edge = new EdgeParamAttributes(p, this);
            edge.Grip = grip;
            edge.Bounds = r;
            edge.Pivot = new PointF(r.X + r.Width / 2, y);
            extent = RectangleF.Union(extent, r);
        }
    }

    /// <summary>
    /// The names' font: GH's own family at the size its parameter names read on the canvas, in canvas units (GH's
    /// Small font is in points and draws larger on the canvas than the names on a component).
    /// </summary>
    private static readonly Font NameFont = new(global::Grasshopper.Kernel.GH_FontServer.FamilyStandard, 10.5f, FontStyle.Regular, GraphicsUnit.Pixel);

    /// <summary>GH's message balloon would cover the card; the card shows the message itself.</summary>
    public override bool AllowMessageBalloon => false;

    /// <summary>
    /// The card picks the component (select, drag, box-select by its Bounds). Outside it, only each parameter's own name
    /// box counts, and Grasshopper resolves a point there to that parameter (tooltip, menu, wiring): it looks into a
    /// component's parameters only where the component picks. The empty canvas around the names, beside the card, is
    /// empty canvas.
    /// </summary>
    public override bool IsPickRegion(PointF point) =>
        Body.Contains(point) || Owner.Params.Input.Concat(Owner.Params.Output).Any(p => p.Attributes.Bounds.Contains(point));

    protected override void Render(GH_Canvas canvas, Graphics graphics, GH_CanvasChannel channel)
    {
        if (channel != GH_CanvasChannel.Objects)
        {
            base.Render(canvas, graphics, channel);
            return;
        }
        // The drawn scale, not the canvas's viewport: an image tile draws through a viewport of its own.
        float zoom;
        using (var transform = graphics.Transform)
        {
            var m = transform.Elements;
            zoom = (float)Math.Sqrt(m[0] * m[0] + m[1] * m[1]);
        }
        float scroll = Scroll;
        Panel.Paint(graphics, Body, Host.View with { Frame = FrameOf((GH_Component)Owner) }, ref scroll, hover, zoom);
        RenderGrips(graphics, names: zoom >= ReviewPanel.DetailZoom);
        if (reveal && !Panel.Summary)
        {
            reveal = false;
            var extent = Panel.FocusExtent;
            if (!extent.IsEmpty)
            {
                float view = Panel.ListArea.Height;
                if (extent.Top < scroll) scroll = extent.Top - 4;
                else if (extent.Bottom > scroll + view) scroll = Math.Min(extent.Top - 4, extent.Bottom - view + 4);
                scroll = Math.Clamp(scroll, 0, Panel.MaxScroll);
                if (scroll != Scroll) canvas.Invalidate();
            }
        }
        Scroll = scroll;
    }

    /// <summary>
    /// The state GH's capsule would show, for the card's border: an error or warning (with its message, shown in the
    /// card), selected, and faded when the component is disabled; and whether its preview is off.
    /// </summary>
    public static ReviewPanel.Frame FrameOf(GH_Component c)
    {
        var level = c.RuntimeMessageLevel;
        bool message = level is GH_RuntimeMessageLevel.Warning or GH_RuntimeMessageLevel.Error;
        bool selected = c.Attributes?.Selected == true;
        var border = level == GH_RuntimeMessageLevel.Error ? GH_Skin.palette_error_standard.Fill
            : level == GH_RuntimeMessageLevel.Warning ? GH_Skin.palette_warning_standard.Fill
            : selected ? GH_Skin.palette_normal_selected.Fill
            : Color.Empty;
        return new ReviewPanel.Frame(
            border, selected && message ? 3 : selected || message ? 2 : 1, c.Locked,
            message ? string.Join(" · ", c.RuntimeMessages(level)) : null, level == GH_RuntimeMessageLevel.Error, c.Hidden);
    }

    /// <summary>
    /// The grips on the card's edges and, unless zoomed out, the parameter names outside it: right-aligned to the left
    /// of an input grip, left-aligned to the right of an output grip, sitting just above the grip's line.
    /// </summary>
    private void RenderGrips(Graphics g, bool names)
    {
        var state = g.Save();
        try
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
            using var fill = new SolidBrush(Color.White);
            using var edge = new Pen(Color.FromArgb(60, 60, 60), 1);
            using var ink = new SolidBrush(Owner.Locked ? Color.FromArgb(150, 150, 150) : Color.FromArgb(55, 58, 64));
            using var back = new SolidBrush(Color.FromArgb(235, GH_Skin.canvas_back));
            var font = NameFont;
            float height = font.GetHeight(g);
            foreach (var (p, input) in Owner.Params.Input.Select(p => (p, true)).Concat(Owner.Params.Output.Select(p => (p, false))))
            {
                if (p.Attributes is not EdgeParamAttributes a) continue;
                var at = a.Grip;
                var dot = new RectangleF(at.X - GripRadius, at.Y - GripRadius, 2 * GripRadius, 2 * GripRadius);
                g.FillEllipse(fill, dot);
                g.DrawEllipse(edge, dot);
                if (!names) continue;
                float width = g.MeasureString(p.NickName, font).Width;
                float x = input ? at.X - NameGap - width + 2 : at.X + NameGap - 2;
                // A pill in the canvas colour behind the name, so a wire passing under it doesn't strike it through.
                using (var pill = ReviewPanel.Round(new RectangleF(x - 1, at.Y - height - 0.5f, width - 1, height), height / 2))
                    g.FillPath(back, pill);
                g.DrawString(p.NickName, font, ink, x, at.Y - height - 0.5f);
            }
        }
        finally { g.Restore(state); }
    }

    /// <summary>The panel's part under a canvas point, or none when it is zoomed out to its summary.</summary>
    private ReviewPanel.Hit HitAt(GH_Canvas canvas, PointF p) =>
        canvas.Viewport.Zoom < ReviewPanel.DetailZoom || !Body.Contains(p) ? default : Panel.HitAt(p);

    public override GH_ObjectResponse RespondToMouseDown(GH_Canvas sender, GH_CanvasMouseEvent e)
    {
        if (e.Button != MouseButtons.Left)
        {
            gesture = null;
            return base.RespondToMouseDown(sender, e);
        }
        // A double-click's second press: consumed, so it can't act on whatever is under the pointer now. The double-click
        // that follows completes the gesture the first press began.
        if (gesture is { Released: true, Second: false } g && e.Clicks >= 2 && ReferenceEquals(sender, g.Canvas))
        {
            gesture = g with { Second = true };
            return GH_ObjectResponse.Handled;
        }
        gesture = null;
        var hit = HitAt(sender, e.CanvasLocation);
        // A row as painted. If the component solved since that paint (a new result, a new focus), the row under the
        // mouse may be another one now: the click only repaints, and the next click acts on what is shown.
        // So is a file row, and the Write button: what it would write is what was painted, or nothing.
        if ((hit.Row is not null || hit.Part is Part.File or Part.Write or Part.Open or Part.CleanUp
            or Part.LayerRow or Part.ClearLayer or Part.LiveToggle or Part.CancelRun) && Panel.PaintedRevision != Host.PanelRevision)
        {
            sender.Invalidate();
            return GH_ObjectResponse.Handled;
        }
        ReviewRow? Row() => hit.Row;
        // A click in the panel arms its keys (Esc, Z) until a click lands elsewhere on the canvas.
        if (Body.Contains(e.CanvasLocation)) Arm(sender);
        switch (hit.Part)
        {
            case Part.Section when hit.Key is { } key:
                Host.ToggleSection(key);
                return GH_ObjectResponse.Handled;
            case Part.Grouping:
                Scroll = 0;
                Host.SetGrouping((ObjectGrouping)hit.Index);
                return GH_ObjectResponse.Handled;
            case Part.Twisty when Row() is { } parent:
                Host.ToggleChildren(parent);
                return GH_ObjectResponse.Handled;
            case Part.Isolate when Row() is { } target:
                // The card's button: Exit isolate on the isolated row, Isolate on any other.
                var state = Host.View.State;
                Host.Isolate(state.Isolating && ReferenceEquals(target, state.Focused) ? null : target);
                return GH_ObjectResponse.Handled;
            case Part.Unchanged:
                Host.ToggleUnchanged();
                return GH_ObjectResponse.Handled;
            case Part.LayerRow when hit.Key is { } layerPath:
                Scroll = 0;
                Host.SetLayerFilter(layerPath);
                return GH_ObjectResponse.Handled;
            case Part.ClearLayer:
                Scroll = 0;
                Host.SetLayerFilter(null);
                return GH_ObjectResponse.Handled;
            case Part.LiveToggle:
                Host.ToggleCompareWithOpenDoc();
                return GH_ObjectResponse.Handled;
            case Part.CancelRun:
                Host.CancelDiff();
                return GH_ObjectResponse.Handled;
            case Part.Grip:
                Owner.RecordUndoEvent("Resize Review");
                drag = Drag.Resize;
                dragFrom = e.CanvasLocation;
                sizeFrom = Host.PanelSize;
                return GH_ObjectResponse.Capture;
            case Part.Thumb:
                drag = Drag.Thumb;
                dragFrom = e.CanvasLocation;
                scrollFrom = Scroll;
                return GH_ObjectResponse.Capture;
            case Part.Track:
                Scroll += (e.CanvasY < Panel.ThumbArea.Top ? -1 : 1) * Math.Max(20, Panel.ListArea.Height - 30);
                sender.Invalidate();
                return GH_ObjectResponse.Handled;
            case Part.Chip:
                Host.ToggleFilter((RowFilter)hit.Index);
                return GH_ObjectResponse.Handled;
            case Part.Tab:
                Scroll = 0;
                Host.SetTab((ReviewTab)hit.Index);
                return GH_ObjectResponse.Handled;
            case Part.Row when Row() is { } row:
                // A gesture's first press: the row, and the focus and isolation as they were before this press moved them.
                // A press that is already some double-click's second (a twisty's, say) arms nothing.
                if (e.Clicks == 1)
                    gesture = new Gesture(row, Host.View.State.Isolating && ReferenceEquals(row, Host.View.State.Focused), sender, Released: false, Second: false);
                Host.Focus(row);
                return GH_ObjectResponse.Handled;
            case Part.Zoom:
                Host.ZoomToFocus();
                return GH_ObjectResponse.Handled;
            case Part.Select:
                Host.SelectInRhino();
                return GH_ObjectResponse.Handled;
            case Part.Prev or Part.Next:
                reveal = true;
                Host.Move(hit.Part == Part.Next ? +1 : -1);
                sender.Invalidate();
                return GH_ObjectResponse.Handled;
            case Part.File:
                Scroll = 0;
                Host.OpenFile(hit.Index);
                return GH_ObjectResponse.Handled;
            case Part.Open:
                Scroll = 0;
                Host.OpenFile(-1);
                return GH_ObjectResponse.Handled;
            case Part.Back:
                Scroll = 0;
                Host.OpenFile(null);
                return GH_ObjectResponse.Handled;
            case Part.Write:
                Host.ClickWrite();
                sender.Invalidate();
                return GH_ObjectResponse.Handled;
            case Part.CleanUp:
                Host.CleanUp(hit.Index);
                sender.Invalidate();
                return GH_ObjectResponse.Handled;
            default:
                return base.RespondToMouseDown(sender, e);
        }
    }

    public override GH_ObjectResponse RespondToMouseDoubleClick(GH_Canvas sender, GH_CanvasMouseEvent e)
    {
        // The gesture's row, if it is still a row of the review shown (a solve between the presses may have replaced it).
        // From the focus as it was when the gesture began (review round 4, item 4), since its first press already moved
        // it: a double-click on the row that was focused and isolated exits; on any other row it isolates that row.
        // Only the left button's double-click: WinForms also raises one for a right press and release in time (round 9).
        if (e.Button == MouseButtons.Left && gesture is { Second: true } g && ReferenceEquals(sender, g.Canvas) && Host.View.State.Contains(g.Row))
        {
            gesture = null;
            Host.Isolate(g.WasIsolated ? null : g.Row);
            return GH_ObjectResponse.Handled;
        }
        gesture = null;
        var hit = HitAt(sender, e.CanvasLocation);
        // Anywhere else in the panel a double-click does nothing, rather than open an editor.
        return hit.Part != Part.None ? GH_ObjectResponse.Handled : base.RespondToMouseDoubleClick(sender, e);
    }

    public override GH_ObjectResponse RespondToMouseMove(GH_Canvas sender, GH_CanvasMouseEvent e)
    {
        switch (drag)
        {
            case Drag.Resize:
                Host.PanelSize = new SizeF(sizeFrom.Width + e.CanvasX - dragFrom.X, sizeFrom.Height + e.CanvasY - dragFrom.Y);
                ExpireLayout();
                sender.Invalidate();
                return GH_ObjectResponse.Handled;
            case Drag.Thumb:
                float track = Panel.TrackArea.Height - Panel.ThumbArea.Height;
                Scroll = scrollFrom + (track > 0 ? (e.CanvasY - dragFrom.Y) * Panel.MaxScroll / track : 0);
                sender.Invalidate();
                return GH_ObjectResponse.Handled;
        }
        var hit = HitAt(sender, e.CanvasLocation);
        var row = hit.Part is Part.Row ? hit.Row : null;
        sender.Cursor = hit.Part == Part.Grip ? Cursors.SizeNWSE : hit.Part is Part.None or Part.Verdict ? Cursors.Default : Cursors.Hand;
        if (!ReferenceEquals(row, hover))
        {
            hover = row;
            sender.Invalidate();
        }
        return base.RespondToMouseMove(sender, e);
    }

    public override GH_ObjectResponse RespondToMouseUp(GH_Canvas sender, GH_CanvasMouseEvent e)
    {
        if (drag == Drag.None) return base.RespondToMouseUp(sender, e);
        drag = Drag.None;
        sender.Refresh();
        return GH_ObjectResponse.Release;
    }

    public override bool IsTooltipRegion(PointF canvasPoint) =>
        Body.Contains(canvasPoint) ? Panel.HitAt(canvasPoint).Part is Part.Row or Part.Verdict or Part.Select or Part.Message or Part.File or Part.Write or Part.CleanUp or Part.Unchanged or Part.Grouping or Part.LayerRow or Part.ClearLayer or Part.LiveToggle or Part.CancelRun
        : NameAt(canvasPoint) is not null || base.IsTooltipRegion(canvasPoint);

    /// <summary>The parameter whose name, outside the card, is under a canvas point.</summary>
    private IGH_Param? NameAt(PointF point) =>
        Body.Contains(point) ? null : Owner.Params.Input.Concat(Owner.Params.Output).FirstOrDefault(p => p.Attributes.Bounds.Contains(point));

    public override void SetupTooltip(PointF canvasPoint, GH_TooltipDisplayEventArgs e)
    {
        // On a name outside the card, the parameter's own tooltip: its name, description and data.
        if (NameAt(canvasPoint) is { } param)
        {
            param.Attributes.SetupTooltip(canvasPoint, e);
            return;
        }
        var hit = Body.Contains(canvasPoint) ? Panel.HitAt(canvasPoint) : default;
        var review = Host.Review;
        if (hit.Part != Part.None && Host.Tooltip(hit.Part, hit.Index) is { } own)
        {
            (e.Title, e.Text) = own;
            return;
        }
        switch (hit.Part)
        {
            case Part.Row when hit.Row is { } row:
                e.Title = row.Name;
                e.Text = row.Description + (row.Flags.Count > 0 ? Environment.NewLine + "Flagged: " + string.Join(", ", row.Flags) : "") +
                    Environment.NewLine + "Matched by " + row.Badge + ". Click to focus, double-click to isolate it (again, or Esc, to exit); Z zooms to it.";
                return;
            case Part.Verdict:
                e.Title = Host.Verdict.Badge + (Host.Verdict.Pass is bool pass ? " · Pass = " + (pass ? "true" : "false") : "");
                e.Text = Host.Stale ? "B is the open document and it changed after this diff, so the diff and its gate no longer describe it, and Pass is False. It clears when the diff is computed again."
                    : review?.Gate is { } gate ? string.Join(Environment.NewLine, gate.Why) : Host.Verdict.Text;
                return;
            case Part.Message:
                e.Title = Owner.RuntimeMessageLevel.ToString();
                e.Text = string.Join(Environment.NewLine, Owner.RuntimeMessages(Owner.RuntimeMessageLevel));
                return;
            case Part.Unchanged:
                e.Title = "Unchanged objects in the viewport";
                e.Text = "Click to draw the unchanged objects too, in slate, as context (faded while a row is isolated); click again to hide them.";
                return;
            case Part.Grouping:
                e.Title = hit.Index == (int)ObjectGrouping.ByObject ? "By object" : "By change";
                e.Text = hit.Index == (int)ObjectGrouping.ByObject
                    ? "One row per object, its changes joined. Under Geometry if any of them is a geometry change, else under Attributes only."
                    : "One row per change: objects that share a change are one row; an object that moved and was renamed is in both sub-groups.";
                return;
            case Part.Select:
                e.Title = "Select in Rhino";
                e.Text = Host.BDocument is null ? "B is a file: there is nothing in the document to select." : "Selects the focused row's objects in the open document.";
                return;
            case Part.LayerRow when hit.Key is { } lp:
                e.Title = lp;
                e.Text = "Click to drill into changes on this layer (and its sublayers).";
                return;
            case Part.ClearLayer:
                e.Title = "Clear layer filter";
                e.Text = "Show changes across all layers.";
                return;
            case Part.LiveToggle:
                e.Title = "Compare with open document";
                e.Text = "Diff A against the active Rhino document, live (updated shortly after you edit).";
                return;
            case Part.CancelRun:
                e.Title = "Cancel diff";
                e.Text = "Stop the running background diff.";
                return;
        }
        base.SetupTooltip(canvasPoint, e);
    }
}

/// <summary>
/// A Review parameter's attributes: its own bounds cover its name outside the card (tooltip, menu, picking), while its
/// grip, where wires attach, sits on the card's edge.
/// </summary>
public sealed class EdgeParamAttributes(IGH_Param param, IGH_Attributes parent) : GH_LinkedParamAttributes(param, parent)
{
    /// <summary>The grip's point on the card's edge, set by the component's layout.</summary>
    public PointF Grip { get; set; }

    public override PointF InputGrip => Grip;
    public override PointF OutputGrip => Grip;
}
