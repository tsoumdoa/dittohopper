using System.Drawing;
using DittoHopper.Core;
using DittoHopper.Rhino;
using GH_IO.Serialization;
using Grasshopper.Kernel;
using Rhino;
using Rhino.Geometry;
using SceneStatus = DittoHopper.Rhino.DiffScene.Status;

namespace DittoHopper.Grasshopper;

/// <summary>
/// The review panel on the canvas: the component's body lists a diff's changes, grouped (Needs a look, Table events,
/// In scope), with filter chips, an Unchanged tab, an inline card for the focused row and a tick box per row. Ticks are
/// saved in the .gh file (<see cref="ReviewChecklist"/> decides what a tick means). Outputs: the picked rows as a
/// result, the focused row's geometry, and Ok. The viewport preview draws only the focused row: bold in its colour,
/// with A's version as a dashed ghost. Clicking and ticking expire only this component: Model Diff is not recomputed.
/// </summary>
public sealed class ReviewComponent : DittoComponent
{
    /// <summary>The panel's default and smallest size, in canvas units: the body, without the parameter columns.</summary>
    public static readonly SizeF DefaultSize = new(466, 548), MinimumSize = new(320, 340);

    private (DiffRun Source, string Scope, DiffRun Run)? scoped;
    private (DiffRun Run, string Gate, Review Review)? built;
    private List<DiffScene.Item> focusItems = [];
    private List<Polyline> ghostLines = [];
    /// <summary>Ghost items with no outline to dash (a point, a closed mesh, a SubD): drawn thin instead.</summary>
    private List<DiffScene.Item> ghostThin = [];
    private bool lastOk;
    private BoundingBox focusBox = BoundingBox.Empty;
    private uint? watched;
    private SizeF size = DefaultSize;

    public ReviewComponent()
        : base("Review", "Review",
            "A review panel on the canvas: the changes of a diff, grouped (Needs a look first), with filter chips, an " +
            "Unchanged tab and a card for the focused row. Tick each row once you've checked it; ticks are saved in the .gh " +
            "file and clear when that change becomes a different one. Click a row to focus it (Focus, and the viewport " +
            "preview), double-click to zoom to it. Drag the bottom-right corner to resize. Changes passes on the ticked " +
            "rows, or every row the chips show when none is ticked. Ok is True when the gate passes, every row that needs " +
            "a look is ticked and the model hasn't changed since the review.",
            ReviewPanel)
    { }

    public override Guid ComponentGuid => new("5b0f7e21-3c4a-4f6e-9a51-2d8c1b7e0a09");
    public override GH_Exposure Exposure => GH_Exposure.primary;
    protected override ComponentIcon IconKind => ComponentIcon.Review;

    public override void CreateAttributes() => m_attributes = new ReviewAttributes(this);

    protected override void RegisterInputParams(GH_InputParamManager p)
    {
        p.AddGenericParameter("Result", "Result", "Result of Model Diff.", GH_ParamAccess.item);
        p.AddTextParameter("Scope", "Scope",
            "I meant to change: changes on other layers are flagged outside scope and need a look. Overrides the Scope of " +
            "Diff Settings for this review only; this component diffs the same snapshots again, Model Diff is not " +
            "recomputed. " + LayerPatterns.Help.Replace("Empty: every layer.", "Empty: Diff Settings' Scope, if any."),
            GH_ParamAccess.list);
        p[1].Optional = true;
        p.AddTextParameter("Gate", "Gate",
            "Layers that must not change, checked as Assert Unchanged checks them; Ok is False when it fails. " +
            LayerPatterns.Help.Replace("Empty: every layer.", "Empty: no gate."),
            GH_ParamAccess.list);
        p[2].Optional = true;
    }

    protected override void RegisterOutputParams(GH_OutputParamManager p)
    {
        p.AddGenericParameter("Changes", "Changes",
            "The rows you picked, as a Model Diff result with only their change sets and table events: the ticked rows, or, " +
            "when none is ticked, every row the filter chips show. Connect to Diff Filter, Diff Preview or Assert Unchanged.",
            GH_ParamAccess.item);
        p.AddGeometryParameter("Focus", "Focus",
            "The focused row's objects in the Rhino document's units (A's without one): as they are in B, or as they were in A " +
            "for removed ones. A block instance is its insertion point.",
            GH_ParamAccess.list);
        p.AddBooleanParameter("Ok", "Ok",
            "True only when the gate passes (or there is none), every row that needs a look is ticked, and the review is not " +
            "stale: when B is the open document, it hasn't changed since this review. Use it to gate a Bake or a Data Dam.",
            GH_ParamAccess.item);
    }

    /// <summary>Ticks, chips, tab and focus: saved with the component.</summary>
    public ReviewChecklist Checklist { get; } = new();

    public Review? Review => Run is null ? null : Checklist.Review;

    /// <summary>The diff under review: Model Diff's, or the same snapshots diffed again with this component's Scope.</summary>
    public DiffRun? Run { get; private set; }

    /// <summary>The panel's size in canvas units, saved with the component; at least <see cref="MinimumSize"/>.</summary>
    public SizeF PanelSize
    {
        get => size;
        set => size = new SizeF(Math.Max(MinimumSize.Width, value.Width), Math.Max(MinimumSize.Height, value.Height));
    }

    /// <summary>
    /// B is the open document and it changed since the review, or it has closed: the review no longer describes the
    /// model, so the panel says so and Ok is False until a solve with a new diff. Read live, so the panel shows it at once.
    /// </summary>
    public bool Stale => Run is { } run && (run.BOutOfDate || run.BDocumentClosed);

    /// <summary>The last action's note for the card: what Select in Rhino could not select, say.</summary>
    public string? Status { get; private set; }

    public Verdict Verdict => Checklist.Verdict(Stale);

    /// <summary>The open document that B is, live, or null when B is a file. Select in Rhino works only then.</summary>
    public RhinoDoc? BDocument => Run?.BDocument;

    protected override void BeforeSolveInstance()
    {
        Message = null;
        base.BeforeSolveInstance();
    }

    protected override void SolveInstance(IGH_DataAccess da)
    {
        Run = null;
        lastOk = false;
        focusItems = [];
        ghostLines = [];
        ghostThin = [];
        focusBox = BoundingBox.Empty;
        da.SetData(2, false);
        var source = Input<DiffRun>(da, 0, "a Model Diff Result");
        if (source is null)
        {
            Watch(null);
            return;
        }
        string scope = string.Join(", ", new LayerPatterns(Texts(da, 1)).Text);
        var gatePatterns = new LayerPatterns(Texts(da, 2));
        string gate = string.Join(", ", gatePatterns.Text);
        DiffRun run;
        try
        {
            run = Scoped(source, scope);
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException or ObjectDisposedException)
        {
            AddRuntimeMessage(GH_RuntimeMessageLevel.Error, ex.Message);
            return;
        }
        var review = Built(run, gate);
        if (!ReferenceEquals(Checklist.Review, review) && Checklist.Attach(review) is int cleared and > 0)
            AddRuntimeMessage(GH_RuntimeMessageLevel.Remark,
                $"{Describe.Plural(cleared, "tick")} cleared: {(cleared == 1 ? "its change is" : "their changes are")} different now, or gone.");
        Run = run;
        Watch(run);
        if (!gatePatterns.MatchesAll && Gate.Unmatched(run, gatePatterns) is { Count: > 0 } unmatched)
            AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, $"No layer in A or B matches {string.Join(", ", unmatched)}.");
        if (run.BDocumentClosed)
            AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "B's document was closed, so this review is out of date. Diff the model again.");

        da.SetData(0, new ResultGoo(Subset(run, Checklist.Picked)));
        var doc = OnPingDocument()?.RhinoDocument ?? RhinoDoc.ActiveDoc;
        var units = run.OutputUnits(doc);
        if (Checklist.Focused is { } focus)
        {
            da.SetDataList(1, focus.Objects.Select(p => p.B is Guid b
                ? Geometry.ToGoo(run.B.GeometryOf(b), units.B)
                : Geometry.ToGoo(run.A.GeometryOf(p.A!.Value), units.A)));
            BuildFocus(run, focus, doc);
        }
        lastOk = Verdict.Ok;
        da.SetData(2, lastOk);
        Message = lastOk ? "Ok" : null;
    }

    /// <summary>Diffs the snapshots again when this component's Scope differs from the result's; cached per result and scope.</summary>
    private DiffRun Scoped(DiffRun source, string scope)
    {
        if (scope.Length == 0 || string.Equals(scope, source.Result.Settings.ScopeGlob?.Trim(), StringComparison.Ordinal)) return source;
        if (scoped is { } c && ReferenceEquals(c.Source, source) && c.Scope == scope) return c.Run;
        var run = new DiffRun(RhinoDiff.Diff(source.A, source.B, source.Result.Settings with { ScopeGlob = scope }), source.A, source.B);
        scoped = (source, scope, run);
        return run;
    }

    private Review Built(DiffRun run, string gate)
    {
        if (built is { } c && ReferenceEquals(c.Run, run) && c.Gate == gate) return c.Review;
        var review = Core.Review.Build(run, gate);
        built = (run, gate, review);
        return review;
    }

    /// <summary>
    /// A result with only the picked rows' change sets and table events (and the layer rows' references to them), over
    /// the same snapshots. The whole result when every row is picked.
    /// </summary>
    public static DiffRun Subset(DiffRun run, IReadOnlyList<ReviewRow> rows)
    {
        var r = run.Result;
        var sets = rows.Select(x => x.Set?.Id).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var events = rows.Select(x => x.Event?.Id).OfType<string>().ToHashSet(StringComparer.Ordinal);
        if (sets.Count == r.ChangeSets.Count && events.Count == r.TableEvents.Count) return run;
        var result = r with
        {
            ChangeSets = [.. r.ChangeSets.Where(s => sets.Contains(s.Id))],
            TableEvents = [.. r.TableEvents.Where(e => events.Contains(e.Id))],
            Layers = [.. r.Layers.Select(l => l with { ChangeSets = [.. l.ChangeSets.Where(sets.Contains)], Events = [.. l.Events.Where(events.Contains)] })],
        };
        return new DiffRun(result, run.A, run.B);
    }

    private void BuildFocus(DiffRun run, ReviewRow row, RhinoDoc? doc)
    {
        var status = row.Status switch
        {
            ReviewStatus.Added => SceneStatus.Added,
            ReviewStatus.Removed => SceneStatus.Removed,
            ReviewStatus.Event => SceneStatus.Event,
            _ => SceneStatus.Modified,
        };
        // A table event's objects are drawn as they are; only a change set has an A version worth a ghost.
        focusItems = DiffScene.Of(run, row.Objects, status, ghost: row.Event is null, doc);
        foreach (var item in focusItems)
        {
            focusBox.Union(item.Geometry.GetBoundingBox(item.Xform));
            if (item.Status != SceneStatus.Previous) continue;
            var outline = DiffScene.Outline(item);
            if (outline.Count == 0) ghostThin.Add(item);
            ghostLines.AddRange(outline);
        }
    }

    /// <summary>The focused row's drawing: B's objects, and A's as the ghost.</summary>
    public IReadOnlyList<DiffScene.Item> FocusItems => focusItems;

    // ---- Actions from the panel. Each expires only this component, or only redraws the canvas. ----

    public void ToggleTick(ReviewRow row)
    {
        RecordUndoEvent(Checklist.IsTicked(row) ? "Untick review row" : "Tick review row");
        Checklist.Toggle(row);
        Changed(expire: true);
    }

    public void Focus(ReviewRow? row)
    {
        if (ReferenceEquals(row, Checklist.Focused)) return;
        Checklist.Focus(row);
        Status = null;
        Changed(expire: true);
    }

    public void Move(int delta)
    {
        var before = Checklist.Focused;
        if (!ReferenceEquals(before, Checklist.Move(delta)))
        {
            Status = null;
            Changed(expire: true);
        }
    }

    public void ToggleFilter(RowFilter filter)
    {
        Checklist.ToggleFilter(filter);
        // The chips decide what Changes passes on when nothing is ticked.
        Changed(expire: Checklist.Ticked == 0);
    }

    public void SetTab(ReviewTab tab)
    {
        Checklist.Tab = tab;
        Changed(expire: false);
    }

    private void Changed(bool expire)
    {
        if (expire && OnPingDocument() is not null) ExpireSolution(true);
        else global::Grasshopper.Instances.InvalidateCanvas();
    }

    /// <summary>Zooms the active Rhino view to the focused row, with some room around it. False when it has nothing to draw.</summary>
    public bool ZoomToFocus()
    {
        var doc = BDocument ?? OnPingDocument()?.RhinoDocument ?? RhinoDoc.ActiveDoc;
        if (!focusBox.IsValid || doc?.Views.ActiveView is not { } view)
        {
            Status = Checklist.Focused is null ? null : "Nothing to zoom to: the focused row has no geometry to draw.";
            global::Grasshopper.Instances.InvalidateCanvas();
            return false;
        }
        var box = focusBox;
        // A tiny nudge's box is almost a point: give the zoom some room.
        box.Inflate(Math.Max(box.Diagonal.Length * 0.5, 50 * doc.ModelAbsoluteTolerance));
        view.ActiveViewport.ZoomBoundingBox(box);
        view.Redraw();
        return true;
    }

    /// <summary>Selects the focused row's objects in the document; only when B is the open document, since removed objects aren't in it.</summary>
    public int SelectInRhino()
    {
        if (Checklist.Focused is not { } row) return 0;
        if (BDocument is not { } doc)
        {
            Status = "B is a file, so there is nothing in the document to select.";
            global::Grasshopper.Instances.InvalidateCanvas();
            return 0;
        }
        doc.Objects.UnselectAll();
        var inB = row.Objects.Select(p => p.B).OfType<Guid>().Distinct().ToList();
        int onlyInA = row.Objects.Count(p => p.B is null);
        int selected = doc.Objects.Select(inB.Where(id => doc.Objects.FindId(id) is not null));
        var missed = new List<string>();
        if (onlyInA > 0) missed.Add($"{Describe.Count(onlyInA)} only in A");
        if (inB.Count > selected) missed.Add($"{Describe.Count(inB.Count - selected)} locked, hidden or deleted since the review");
        Status = missed.Count == 0 ? null : $"Selected {Describe.Plural(selected, "object")}; not selected: {string.Join(", ", missed)}.";
        doc.Views.Redraw();
        global::Grasshopper.Instances.InvalidateCanvas();
        return selected;
    }

    // ---- Stale: follow B's document while it is the open document. ----

    private void Watch(DiffRun? run)
    {
        uint? sn = run?.B.DocumentSerialNumber;
        if (sn == watched) return;
        if (watched is not null) DocumentChanges.Changed -= OnDocumentChanged;
        watched = sn;
        if (sn is null) return;
        DocumentChanges.Start();
        DocumentChanges.Changed += OnDocumentChanged;
    }

    /// <summary>
    /// B's document changed after the review: redraw the panel (it reads <see cref="Stale"/> live) and solve this
    /// component again, so Ok turns False at once even if the snapshot upstream is held back.
    /// </summary>
    private void OnDocumentChanged(RhinoDoc doc)
    {
        if (doc.RuntimeSerialNumber != watched || Run is null || Locked) return;
        global::Grasshopper.Instances.InvalidateCanvas();
        // Only a True Ok needs a new solve: the other outputs don't depend on it.
        if (lastOk && Stale) OnPingDocument()?.ScheduleSolution(5, _ => ExpireSolution(false));
    }

    public override void RemovedFromDocument(GH_Document document)
    {
        Watch(null);
        scoped = null;
        built = null;
        base.RemovedFromDocument(document);
    }

    public override void DocumentContextChanged(GH_Document document, GH_DocumentContext context)
    {
        if (context is GH_DocumentContext.Close or GH_DocumentContext.Unloaded) Watch(null);
        else if (context == GH_DocumentContext.Loaded && Run is not null) Watch(Run);
        base.DocumentContextChanged(document, context);
    }

    // ---- Preview: the focused row only. ----

    public override bool IsPreviewCapable => true;

    public override BoundingBox ClippingBox => focusBox;

    public override void DrawViewportMeshes(IGH_PreviewArgs args)
    {
        foreach (var item in focusItems)
            if (item.Status != SceneStatus.Previous)
                DiffScene.DrawShaded(args.Display, item, DiffScene.ColorOf(item.Status), item.Status == SceneStatus.Removed ? 0.7 : 0.5);
    }

    public override void DrawViewportWires(IGH_PreviewArgs args)
    {
        int bold = Attributes.Selected ? 4 : 3;
        var ghost = Color.FromArgb(210, DiffScene.Removed);
        foreach (var item in focusItems)
            if (item.Status != SceneStatus.Previous) DiffScene.DrawBold(args.Display, item, DiffScene.ColorOf(item.Status), bold);
        foreach (var item in ghostThin) DiffScene.DrawWires(args.Display, item, Color.FromArgb(140, ghost), 1);
        foreach (var line in ghostLines)
            args.Display.DrawPatternedPolyline(line, ghost, 0x00FF00FF, 1, line.IsClosed);
    }

    // ---- Saved with the .gh file: ticks, chips, tab, focus and size. ----

    private const string Chunk = "DittoReview";

    public override bool Write(GH_IWriter writer)
    {
        var chunk = writer.CreateChunk(Chunk);
        chunk.SetInt32("Version", 1);
        chunk.SetSingle("Width", PanelSize.Width);
        chunk.SetSingle("Height", PanelSize.Height);
        chunk.SetInt32("Tab", (int)Checklist.Tab);
        chunk.SetString("Hidden", string.Join(",", Checklist.Hidden.Order()));
        if (Checklist.FocusKey is { } focus) chunk.SetString("Focus", focus);
        var ticks = Checklist.Ticks.OrderBy(t => t.Key, StringComparer.Ordinal).ToList();
        chunk.SetInt32("TickCount", ticks.Count);
        for (int i = 0; i < ticks.Count; i++)
        {
            chunk.SetString("TickRow", i, ticks[i].Key);
            chunk.SetString("TickChange", i, ticks[i].Value);
        }
        return base.Write(writer);
    }

    public override bool Read(GH_IReader reader)
    {
        if (reader.FindChunk(Chunk) is { } chunk)
        {
            float w = DefaultSize.Width, h = DefaultSize.Height;
            chunk.TryGetSingle("Width", ref w);
            chunk.TryGetSingle("Height", ref h);
            PanelSize = new SizeF(w, h);
            int tab = 0, count = 0;
            chunk.TryGetInt32("Tab", ref tab);
            chunk.TryGetInt32("TickCount", ref count);
            string hidden = "", focus = "";
            chunk.TryGetString("Hidden", ref hidden);
            chunk.TryGetString("Focus", ref focus);
            var ticks = new List<KeyValuePair<string, string>>();
            for (int i = 0; i < count; i++)
                if (chunk.ItemExists("TickRow", i) && chunk.ItemExists("TickChange", i))
                    ticks.Add(new(chunk.GetString("TickRow", i), chunk.GetString("TickChange", i)));
            var filters = hidden.Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(f => Enum.TryParse<RowFilter>(f, out var x) ? x : (RowFilter?)null).OfType<RowFilter>();
            Checklist.Restore(ticks, filters, Enum.IsDefined(typeof(ReviewTab), tab) ? (ReviewTab)tab : ReviewTab.Changes, focus);
            Attributes?.ExpireLayout();
        }
        return base.Read(reader);
    }
}
