using System.Drawing;
using System.Windows.Forms;
using DittoHopper.Core;
using Grasshopper.GUI;
using Grasshopper.GUI.Canvas;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Attributes;
using Part = DittoHopper.Grasshopper.ReviewPanel.Part;

namespace DittoHopper.Grasshopper;

/// <summary>
/// The Review component on the canvas: inputs on the left, outputs on the right, and the panel as its body
/// (<see cref="ReviewPanel"/>). Resized by dragging the bottom-right grip; the list scrolls with its scrollbar and
/// ▲ ▼, since the mouse wheel zooms the canvas. Clicks are handled in canvas units from the last paint's hit regions,
/// so they land right at any zoom. Below <see cref="ReviewPanel.DetailZoom"/> the panel is a summary and clicks fall
/// through to the canvas.
/// </summary>
public sealed class ReviewAttributes(ReviewComponent owner) : GH_ComponentAttributes(owner)
{
    /// <summary>How far the parameter names sit below the top, and their spacing, as in the mock.</summary>
    private const float ParamTop = 40, ParamStep = 26, ParamHeight = 20, Margin = 5;

    private new ReviewComponent Owner => (ReviewComponent)base.Owner;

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

    /// <summary>The panel's area inside the component: the content box, less a small margin.</summary>
    public RectangleF Body => RectangleF.Inflate(m_innerBounds, 0, -Margin);

    protected override void Layout()
    {
        var size = Owner.PanelSize;
        var pivot = new PointF((float)Math.Round(Pivot.X), (float)Math.Round(Pivot.Y));
        var box = new RectangleF(pivot.X, pivot.Y, size.Width, size.Height + 2 * Margin);
        LayoutInputParams(Owner, box);
        LayoutOutputParams(Owner, box);
        // GH spreads the parameters over the whole height; the mock lists them at the top, one per row.
        Stack(Owner.Params.Input, box);
        Stack(Owner.Params.Output, box);
        Bounds = LayoutBounds(Owner, box);
        m_innerBounds = box;
    }

    private static void Stack(List<IGH_Param> ps, RectangleF box)
    {
        for (int i = 0; i < ps.Count; i++)
        {
            var b = ps[i].Attributes.Bounds;
            var r = new RectangleF(b.X, box.Y + ParamTop + i * ParamStep, b.Width, ParamHeight);
            ps[i].Attributes.Bounds = r;
            ps[i].Attributes.Pivot = new PointF(r.X + r.Width / 2, r.Y + r.Height / 2);
        }
    }

    protected override void Render(GH_Canvas canvas, Graphics graphics, GH_CanvasChannel channel)
    {
        if (channel != GH_CanvasChannel.Objects)
        {
            base.Render(canvas, graphics, channel);
            return;
        }
        // The component box, its grips and parameter names; no name or icon box: the panel is the body.
        RenderComponentCapsule(canvas, graphics, true, false, false, true, true, false);
        // The drawn scale, not the canvas's viewport: an image tile draws through a viewport of its own.
        float zoom;
        using (var transform = graphics.Transform)
        {
            var m = transform.Elements;
            zoom = (float)Math.Sqrt(m[0] * m[0] + m[1] * m[1]);
        }
        float scroll = Scroll;
        Panel.Paint(graphics, Body, Owner.View, ref scroll, hover, zoom);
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

    /// <summary>The panel's part under a canvas point, or none when it is zoomed out to its summary.</summary>
    private ReviewPanel.Hit HitAt(GH_Canvas canvas, PointF p) =>
        canvas.Viewport.Zoom < ReviewPanel.DetailZoom || !Body.Contains(p) ? default : Panel.HitAt(p);

    public override GH_ObjectResponse RespondToMouseDown(GH_Canvas sender, GH_CanvasMouseEvent e)
    {
        if (e.Button != MouseButtons.Left) return base.RespondToMouseDown(sender, e);
        var hit = HitAt(sender, e.CanvasLocation);
        // A row as painted. If the component solved since that paint (a new result, a tick elsewhere), the row under the
        // mouse may be another one now: the click only repaints, and the next click acts on what is shown.
        if (hit.Row is not null && Panel.PaintedRevision != Owner.PanelRevision)
        {
            sender.Invalidate();
            return GH_ObjectResponse.Handled;
        }
        ReviewRow? Row() => hit.Row;
        switch (hit.Part)
        {
            case Part.Grip:
                Owner.RecordUndoEvent("Resize Review");
                drag = Drag.Resize;
                dragFrom = e.CanvasLocation;
                sizeFrom = Owner.PanelSize;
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
                Owner.ToggleFilter((RowFilter)hit.Index);
                return GH_ObjectResponse.Handled;
            case Part.Tab:
                Scroll = 0;
                Owner.SetTab((ReviewTab)hit.Index);
                return GH_ObjectResponse.Handled;
            case Part.Tick or Part.TickButton when Row() is { } row:
                Owner.ToggleTick(row);
                return GH_ObjectResponse.Handled;
            case Part.Row when Row() is { } row:
                Owner.Focus(row);
                return GH_ObjectResponse.Handled;
            case Part.Zoom:
                Owner.ZoomToFocus();
                return GH_ObjectResponse.Handled;
            case Part.Select:
                Owner.SelectInRhino();
                return GH_ObjectResponse.Handled;
            case Part.Prev or Part.Next:
                reveal = true;
                Owner.Move(hit.Part == Part.Next ? +1 : -1);
                sender.Invalidate();
                return GH_ObjectResponse.Handled;
            default:
                return base.RespondToMouseDown(sender, e);
        }
    }

    public override GH_ObjectResponse RespondToMouseDoubleClick(GH_Canvas sender, GH_CanvasMouseEvent e)
    {
        var hit = HitAt(sender, e.CanvasLocation);
        if (hit is { Part: Part.Row, Row: { } row } && Panel.PaintedRevision == Owner.PanelRevision)
        {
            Owner.Focus(row);
            Owner.ZoomToFocus();
            return GH_ObjectResponse.Handled;
        }
        // Anywhere else in the panel a double-click does nothing, rather than open an editor.
        return hit.Part != Part.None ? GH_ObjectResponse.Handled : base.RespondToMouseDoubleClick(sender, e);
    }

    public override GH_ObjectResponse RespondToMouseMove(GH_Canvas sender, GH_CanvasMouseEvent e)
    {
        switch (drag)
        {
            case Drag.Resize:
                Owner.PanelSize = new SizeF(sizeFrom.Width + e.CanvasX - dragFrom.X, sizeFrom.Height + e.CanvasY - dragFrom.Y);
                ExpireLayout();
                sender.Refresh();
                return GH_ObjectResponse.Handled;
            case Drag.Thumb:
                float track = Panel.TrackArea.Height - Panel.ThumbArea.Height;
                Scroll = scrollFrom + (track > 0 ? (e.CanvasY - dragFrom.Y) * Panel.MaxScroll / track : 0);
                sender.Invalidate();
                return GH_ObjectResponse.Handled;
        }
        var hit = HitAt(sender, e.CanvasLocation);
        var row = hit.Part is Part.Row or Part.Tick ? hit.Row : null;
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
        Body.Contains(canvasPoint) ? Panel.HitAt(canvasPoint).Part is Part.Row or Part.Verdict or Part.Select : base.IsTooltipRegion(canvasPoint);

    public override void SetupTooltip(PointF canvasPoint, GH_TooltipDisplayEventArgs e)
    {
        var hit = Body.Contains(canvasPoint) ? Panel.HitAt(canvasPoint) : default;
        var review = Owner.Review;
        switch (hit.Part)
        {
            case Part.Row when hit.Row is { } row:
                e.Title = row.Name;
                e.Text = row.Description + (row.Flags.Count > 0 ? Environment.NewLine + "Flagged: " + string.Join(", ", row.Flags) : "") +
                    Environment.NewLine + "Matched by " + row.Badge + ". Click to focus, double-click to zoom to it.";
                return;
            case Part.Verdict:
                e.Title = Owner.Verdict.Badge + " · " + Owner.Verdict.OkText;
                e.Text = Owner.Stale ? "B is the open document and it changed after this review, so the review and its gate no longer describe it. It clears when the diff is computed again."
                    : review?.Gate is { } gate ? string.Join(Environment.NewLine, gate.Why) : Owner.Verdict.Text;
                return;
            case Part.Select:
                e.Title = "Select in Rhino";
                e.Text = Owner.BDocument is null ? "B is a file: there is nothing in the document to select." : "Selects the focused row's objects in the open document.";
                return;
        }
        base.SetupTooltip(canvasPoint, e);
    }
}
