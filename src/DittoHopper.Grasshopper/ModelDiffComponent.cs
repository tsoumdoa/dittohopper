using System.Drawing;
using DittoHopper.Core;
using DittoHopper.Rhino;
using GH_IO.Serialization;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Types;
using Rhino;
using Rhino.Geometry;
using SceneStatus = DittoHopper.Rhino.DiffScene.Status;

namespace DittoHopper.Grasshopper;

/// <summary>
/// Model Diff: compares model A (before) with model B (after), and its body is the review panel. A and B are Snapshots
/// or .3dm paths; an empty B is the open document, live. The panel lists the changes grouped (Needs a look, Table events,
/// In scope), with filter chips, an Unchanged tab, a card for the focused row and a tick box per row; ticks are saved in
/// the .gh file (<see cref="ReviewChecklist"/> decides what a tick means). Outputs: the whole Result, the picked rows
/// (Changes), the focused row's geometry, Ok, and Pass (the gate alone). The preview draws only the focused row.
/// <para>
/// Caching: the diff is matched again only when A, B or the settings change (<see cref="MatchRuns"/>); a new Scope only
/// re-flags and regroups the matched diff (<see cref="FlagRuns"/>); a new Gate only re-checks the gate. Ticks, focus,
/// chips, tabs and Compact never touch the diff.
/// </para>
/// </summary>
public sealed class ModelDiffComponent : DittoComponent
{
    /// <summary>The panel's default and smallest size, in canvas units; the Compact card's size.</summary>
    public static readonly SizeF DefaultSize = new(466, 548), MinimumSize = new(320, 340), CompactSize = new(300, 164);

    private readonly SnapshotSource sources;
    // Each stage cached on what it depends on. Pattern lists compare item by item: ["A", "B"] and ["A\nB"] differ.
    private (RhinoSnapshot A, RhinoSnapshot B, DiffSettings Settings, MatchedDiff Matched)? matched;
    private (MatchedDiff Matched, IReadOnlyList<string> Scope, DiffRun Run)? flagged;
    private (DiffRun Run, IReadOnlyList<string> Gate, Review Review)? built;
    private List<DiffScene.Item> focusItems = [];
    private List<Polyline> ghostLines = [];
    /// <summary>Ghost items with no outline to dash (a point, a closed mesh, a SubD): drawn thin instead.</summary>
    private List<DiffScene.Item> ghostThin = [];
    private bool lastOk;
    private BoundingBox focusBox = BoundingBox.Empty;
    private uint? watched;
    private SizeF size = DefaultSize;

    public ModelDiffComponent()
        : base("Model Diff", "Diff",
            "Compares model A (before) with model B (after) and shows the result as a review panel on the canvas. A and B are " +
            "Snapshots or .3dm paths; leave B empty for the open document, live. Each change is reported once, at its root " +
            "cause, grouped with what needs a look first. Tick each row once you've checked it: ticks are saved in the .gh file " +
            "and clear when that change becomes a different one. Click a row to focus it, double-click to zoom to it; drag the " +
            "bottom-right corner to resize, or right-click for Compact. Changes passes on the ticked rows, or every row the " +
            "chips show when none is ticked. Ok is True when the gate passes, every row that needs a look is ticked and the " +
            "model hasn't changed since the diff; Pass is the gate alone.",
            DiffPanel)
    {
        sources = new SnapshotSource(this);
    }

    // 0a03 was the earlier Model Diff (outputs Added, Removed, Modified, Events, Result), 0a06 Assert Unchanged, 0a08
    // Open Review and 0a09 Review: none released, none reused.
    public override Guid ComponentGuid => new("5b0f7e21-3c4a-4f6e-9a51-2d8c1b7e0a0a");
    public override GH_Exposure Exposure => GH_Exposure.primary;
    protected override ComponentIcon IconKind => ComponentIcon.ModelDiff;

    public override void CreateAttributes() => m_attributes = new ReviewAttributes(this);

    protected override void RegisterInputParams(GH_InputParamManager p)
    {
        p.AddGenericParameter("A", "A", "The model before: a Snapshot, or the path of a .3dm file (read without opening it).", GH_ParamAccess.item);
        p.AddGenericParameter("B", "B",
            "The model after: a Snapshot, or the path of a .3dm file. Empty: the open Rhino document, live; the diff follows " +
            "your edits shortly after you make them.", GH_ParamAccess.item);
        p[1].Optional = true;
        p.AddGenericParameter("Settings", "Settings", "Optional Diff Settings. Empty: the defaults.", GH_ParamAccess.item);
        p[2].Optional = true;
        p.AddTextParameter("Scope", "Scope",
            "I meant to change: changes on other layers are flagged outside scope and need a look, and the summary says what " +
            "changed outside it. " + LayerPatterns.Help.Replace("Empty: every layer.", "Empty: no scope."),
            GH_ParamAccess.list);
        p[3].Optional = true;
        p.AddTextParameter("Gate", "Gate",
            "Layers that must not change: Pass is False, with reasons, if anything on them changed, if a fuzzy pairing there " +
            "needs review, or if any pattern matches no layer. * checks the whole model. " +
            LayerPatterns.Help.Replace("Empty: every layer.", "Empty: no gate."),
            GH_ParamAccess.list);
        p[4].Optional = true;
    }

    protected override void RegisterOutputParams(GH_OutputParamManager p)
    {
        p.AddGenericParameter("Result", "Result",
            "The whole diff. Connect to Diff Filter (the added, removed and modified objects, and the table events) or Diff " +
            "Preview; a Panel shows its summary.", GH_ParamAccess.item);
        p.AddGenericParameter("Changes", "Changes",
            "The rows you picked, as a result with only their change sets and table events: the ticked rows, or, when none is " +
            "ticked, every row the filter chips show. Connect to Diff Filter or Diff Preview.",
            GH_ParamAccess.item);
        p.AddGeometryParameter("Focus", "Focus",
            "The focused row's objects in the Rhino document's units (A's without one): as they are in B, or as they were in A " +
            "for removed ones. A block instance is its insertion point.",
            GH_ParamAccess.list);
        p.AddBooleanParameter("Ok", "Ok",
            "True only when the gate passes (or there is none), every row that needs a look is ticked, and the diff is not " +
            "stale: when B is the open document, it hasn't changed since. Use it to gate a Bake or a Data Dam.",
            GH_ParamAccess.item);
        p.AddBooleanParameter("Pass", "Pass",
            "The gate alone: True when nothing on the Gate's layers changed. No data without a Gate. The reasons are in the " +
            "verdict line's tooltip.", GH_ParamAccess.item);
    }

    /// <summary>How many times the diff was matched (snapshots and settings), flagged (a scope) and reviewed (a gate): for tests of the caching.</summary>
    public int MatchRuns { get; private set; }
    public int FlagRuns { get; private set; }
    public int ReviewBuilds { get; private set; }

    /// <summary>The snapshots this component takes itself (a path, the open document); <see cref="SnapshotSource.Taken"/> counts them.</summary>
    public SnapshotSource Sources => sources;

    /// <summary>The small card: the verdict, the counts and the progress, as when zoomed out. Saved with the component.</summary>
    public bool Compact { get; set; }

    /// <summary>Ticks, chips, tab and focus: saved with the component.</summary>
    public ReviewChecklist Checklist { get; } = new();

    public Review? Review => Run is null ? null : Checklist.Review;

    /// <summary>The diff shown: A against B with the settings and the Scope.</summary>
    public DiffRun? Run { get; private set; }

    /// <summary>The panel's size in canvas units, saved with the component; finite, and at least <see cref="MinimumSize"/>.</summary>
    public SizeF PanelSize
    {
        get => size;
        set => size = new SizeF(Clamp(value.Width, MinimumSize.Width, DefaultSize.Width), Clamp(value.Height, MinimumSize.Height, DefaultSize.Height));
    }

    /// <summary>The most the panel grows, in canvas units: far beyond any screen, short of breaking the layout's arithmetic.</summary>
    public const float MaximumSide = 20000;

    private static float Clamp(float v, float min, float fallback) => float.IsFinite(v) ? Math.Clamp(v, min, MaximumSide) : fallback;

    /// <summary>
    /// B is the open document and it changed since the review, or it has closed: the review no longer describes the
    /// model, so the panel says so and Ok is False until a solve with a new diff. Read live, so the panel shows it at once.
    /// </summary>
    public bool Stale => Run is { } run && (run.BOutOfDate || run.BDocumentClosed);

    /// <summary>
    /// The staleness Ok is judged by: as of the start of the current (or last) solution, so the verdict doesn't depend
    /// on which components run first. An edit made during the solution counts from the next one, which it schedules.
    /// </summary>
    private bool StaleAtStart(DiffRun run) =>
        start is { } moment && run.B.DocumentSerialNumber is uint sn && run.B.DocumentVersion is long v
            ? moment.Outdates(sn, v)
            : run.BOutOfDate || run.BDocumentClosed;

    /// <summary>The documents' change counts and closes as of the start of the current (or last) top-level solution.</summary>
    private DocumentChanges.Moment? start;

    /// <summary>The last action's note for the card: what Select in Rhino could not select, say.</summary>
    public string? Status
    {
        get => status;
        private set
        {
            if (status == value) return;
            status = value;
            revision++;
        }
    }

    private string? status;
    private int revision;

    /// <summary>The verdict line; "No result" while Result is empty, whatever was reviewed before.</summary>
    public Verdict Verdict => Run is null ? ReviewChecklist.NoResult : Checklist.Verdict(Stale);

    /// <summary>The open document that B is, live, or null when B is a file. Select in Rhino works only then.</summary>
    public RhinoDoc? BDocument => Run?.BDocument;

    /// <summary>
    /// Changes whenever what the panel shows changes: a solve, a tick, a chip, the tab, the focus, a note. A click on a
    /// part painted under another revision is ignored, so it can never act on a row that has since moved.
    /// </summary>
    public int PanelRevision => unchecked(Checklist.Revision * 397 + revision);

    /// <summary>What the panel paints: everything it reads from this component, in one place.</summary>
    public ReviewPanel.View View => new(
        Review, Checklist, Verdict,
        Run is { } run ? $"{Source(run.Result.A.Source)} → {(run.B.DocumentSerialNumber is null ? Source(run.Result.B.Source) : "this document")}" : "",
        BDocument is not null, Status, PanelRevision) { Compact = Compact };

    private static string Source(string s) => string.IsNullOrEmpty(s) ? "(unnamed)" : s;

    /// <summary>
    /// Runs on every expiry. The last result stays shown until the solve that follows (so a stale review keeps saying
    /// so), unless A has nothing connected or stored: then nothing will be solved, and it goes now.
    /// </summary>
    public override void ClearData()
    {
        revision++;
        if (Params.Input.Count > 0 && Params.Input[0] is GH_PersistentParam<global::Grasshopper.Kernel.Types.IGH_Goo> { SourceCount: 0 } result
            && result.PersistentData.IsEmpty)
        {
            Forget();
            Watch(null);
        }
        base.ClearData();
    }

    /// <summary>
    /// Drops the last result: its verdict, Ok and preview. The ticks stay in <see cref="Checklist"/>, for when a result
    /// comes back.
    /// </summary>
    private void Forget()
    {
        Run = null;
        lastOk = false;
        focusItems = [];
        ghostLines = [];
        ghostThin = [];
        focusBox = BoundingBox.Empty;
        revision++;
    }

    protected override void BeforeSolveInstance()
    {
        Message = null;
        solved = null;
        sources.Begin();
        base.BeforeSolveInstance();
    }

    /// <summary>A solve that diffed nothing (A empty, or not a model) leaves nothing of the last one shown.</summary>
    protected override void AfterSolveInstance()
    {
        sources.End();
        if (solved is null)
        {
            Forget();
            Watch(null);
        }
        base.AfterSolveInstance();
    }

    /// <summary>The run this solve reviewed; null until (or unless) it reviews one.</summary>
    private DiffRun? solved;

    protected override void SolveInstance(IGH_DataAccess da)
    {
        // One Model Diff, one diff. Further items (or branches) on A or B get no output, and nothing of theirs reaches the
        // checklist, the watch or Ok.
        if (da.Iteration > 0)
        {
            // No output at all for the others: not a null per item, which would pad Changes and Ok.
            da.DisableGapLogic();
            return;
        }
        Forget();
        da.SetData(3, false);
        foreach (var (index, name) in new[] { (0, "A"), (1, "B") })
            if (Params.Input[index].VolatileDataCount is int count and > 1)
                AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, $"Model Diff compares one A with one B; {name} has {count} items. Using the first.");

        RhinoSnapshot? a, b;
        DiffSettings settings;
        try
        {
            a = Side(da, 0, live: false);
            if (a is null) return;
            b = Side(da, 1, live: true);
            if (b is null) return;
            if (Settings(da) is not { } given) return;
            settings = given;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or InvalidDataException or UnauthorizedAccessException)
        {
            AddRuntimeMessage(GH_RuntimeMessageLevel.Error, ex.Message);
            return;
        }
        var scope = new LayerPatterns(Texts(da, 3));
        var gate = new LayerPatterns(Texts(da, 4));
        DiffRun run;
        try
        {
            run = Diffed(a, b, settings, scope.Text);
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException or ObjectDisposedException)
        {
            AddRuntimeMessage(GH_RuntimeMessageLevel.Error, ex.Message);
            return;
        }
        foreach (string note in run.Result.Header.Notes)
            AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, note);
        var doc = OnPingDocument()?.RhinoDocument ?? RhinoDoc.ActiveDoc;
        var units = run.OutputUnits(doc);
        if (units.Remark is { } remark) AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, remark);

        var review = Built(run, gate.Text);
        if (!ReferenceEquals(Checklist.Review, review) && Checklist.Attach(review) is int cleared and > 0)
            AddRuntimeMessage(GH_RuntimeMessageLevel.Remark,
                $"{Describe.Plural(cleared, "ticked change")} cleared: {(cleared == 1 ? "it is" : "they are")} different now, or gone.");
        Run = solved = run;
        Watch(run);
        if (!gate.MatchesAll && Gate.Unmatched(run, gate) is { Count: > 0 } unmatched)
            AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, $"No layer in A or B matches {string.Join(", ", unmatched)}.");
        if (run.BDocumentClosed)
            AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "B's document was closed, so this diff is out of date. Diff the model again.");

        da.SetData(0, new ResultGoo(run));
        da.SetData(1, new ResultGoo(Subset(run, Checklist.Picked)));
        if (Checklist.Focused is { } focus)
        {
            da.SetDataList(2, focus.Objects.Select(p => p.B is Guid id
                ? Geometry.ToGoo(run.B.GeometryOf(id), units.B)
                : Geometry.ToGoo(run.A.GeometryOf(p.A!.Value), units.A)));
            BuildFocus(run, focus, doc);
        }
        lastOk = Checklist.Verdict(StaleAtStart(run)).Ok;
        da.SetData(3, lastOk);
        if (review.Gate is { } verdict) da.SetData(4, verdict.Pass);
        Message = lastOk ? "Ok" : null;
    }

    /// <summary>
    /// A or B: a Snapshot as given, or the path of a .3dm file read (and cached) here. An empty B (<paramref name="live"/>)
    /// is the open document, live. Null after an error message, or for an empty A.
    /// </summary>
    private RhinoSnapshot? Side(IGH_DataAccess da, int index, bool live)
    {
        IGH_Goo? goo = null;
        string name = Params.Input[index].NickName;
        if (!da.GetData(index, ref goo) || goo is null || goo is GH_String { Value: null or "" } || (goo is GH_String t && string.IsNullOrWhiteSpace(t.Value)))
        {
            if (live) return sources.Document(saved: false, out _);
            return null;
        }
        if (Unwrap<RhinoSnapshot>(goo) is { } snapshot) return snapshot;
        if (goo is GH_String text || (goo.ScriptVariable() is string))
            return sources.File(goo is GH_String s ? s.Value : (string)goo.ScriptVariable(), out _);
        AddRuntimeMessage(GH_RuntimeMessageLevel.Error, $"{name} needs a Snapshot or the path of a .3dm file, not {goo.TypeName}.");
        return null;
    }

    private DiffSettings? Settings(IGH_DataAccess da)
    {
        IGH_Goo? cfg = null;
        if (!da.GetData(2, ref cfg) || cfg is null) return new DiffSettings();
        if (Unwrap<DiffSettings>(cfg) is { } given) return given;
        AddRuntimeMessage(GH_RuntimeMessageLevel.Error, $"Settings needs Diff Settings, not {cfg.TypeName}.");
        return null;
    }

    /// <summary>
    /// The diff, cached in two stages: matched (and compared) again only for other snapshots or settings, flagged again
    /// only for another Scope. The scope only flags and groups, so it never makes the diff match again.
    /// </summary>
    private DiffRun Diffed(RhinoSnapshot a, RhinoSnapshot b, DiffSettings settings, IReadOnlyList<string> scope)
    {
        // Scope is this component's input only: whatever a settings object says about it, the matched diff has none.
        var key = settings with { ScopeGlob = null, ScopeGlobs = null };
        if (matched is not { } m || !ReferenceEquals(m.A, a) || !ReferenceEquals(m.B, b) || m.Settings != key)
        {
            matched = m = (a, b, key, RhinoDiff.Match(a, b, key));
            MatchRuns++;
            flagged = null;
        }
        if (flagged is not { } f || !ReferenceEquals(f.Matched, m.Matched) || !f.Scope.SequenceEqual(scope, StringComparer.Ordinal))
        {
            flagged = f = (m.Matched, [.. scope], new DiffRun(ModelDiff.Flag(m.Matched, scope), a, b));
            FlagRuns++;
        }
        return f.Run;
    }

    private Review Built(DiffRun run, IReadOnlyList<string> gate)
    {
        if (built is { } c && ReferenceEquals(c.Run, run) && c.Gate.SequenceEqual(gate, StringComparer.Ordinal)) return c.Review;
        var review = Core.Review.Build(run, gate);
        built = (run, [.. gate], review);
        ReviewBuilds++;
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
    // Ticks and resizing are recorded for undo and mark the file modified. Tab, chips, focus and scrolling are view
    // state, like a GH Panel's scroll: saved with the next save, deliberately without making the file dirty.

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
        if (Run is null || Checklist.Focused is not { } row) return 0;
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

    /// <summary>True while this component listens to B's document: only with a live B, a solved result, and a loaded definition.</summary>
    public bool Watching => watched is not null;

    private void Watch(DiffRun? run)
    {
        // An unloaded or closing definition listens to nothing, even when forced to solve; loading it watches again.
        uint? sn = OnPingDocument()?.Context is GH_DocumentContext.Unloaded or GH_DocumentContext.Close ? null : run?.B.DocumentSerialNumber;
        if (sn == watched) return;
        if (watched is not null)
        {
            DocumentChanges.Changed -= OnDocumentChanged;
            DocumentChanges.Closed -= OnDocumentChanged;
        }
        watched = sn;
        if (sn is null) return;
        DocumentChanges.Start();
        DocumentChanges.Changed += OnDocumentChanged;
        DocumentChanges.Closed += OnDocumentChanged;
    }

    /// <summary>
    /// B's document changed or closed after the review: redraw the panel (it reads <see cref="Stale"/> live) and expire
    /// this component, so Ok turns False on the next solution, whichever triggers it, even when the snapshot upstream is
    /// held back.
    /// </summary>
    private void OnDocumentChanged(RhinoDoc doc)
    {
        if (doc.RuntimeSerialNumber != watched) return;
        global::Grasshopper.Instances.InvalidateCanvas();
        ExpireIfStale();
    }

    /// <summary>
    /// When the last solve output a True Ok that no longer holds, expires this component and asks for a solution.
    /// <para>
    /// Evaluation order: Ok describes the model as it was when the solution that computed it started. Review never
    /// changes its outputs during a solution: a change heard while one runs (a component editing the model, say) is
    /// picked up by the next solution, which this schedules. Outside a solution it expires at once, so any solution
    /// that follows, whatever triggers it, recomputes Ok. Pending callbacks are coalesced, and each one checks again
    /// that this component is still in that document, still unlocked, and still shows a True Ok that no longer holds.
    /// </para>
    /// <para>
    /// The solution it asks for waits <see cref="SnapshotSource.RefreshDelay"/>, the live snapshot's debounce:
    /// Grasshopper runs a schedule at its shortest delay, so a shorter one here would rebuild a live diff upstream on
    /// every keystroke of an edit.
    /// </para>
    /// </summary>
    private void ExpireIfStale()
    {
        if (!lastOk || !Stale || Locked || OnPingDocument() is not { } doc) return;
        if (!Solving(doc))
        {
            ExpireSolution(false);
            doc.ScheduleSolution(SnapshotSource.RefreshDelay);
            return;
        }
        if (expiryPending) return;
        expiryPending = true;
        doc.ScheduleSolution(SnapshotSource.RefreshDelay, scheduled =>
        {
            expiryPending = false;
            if (!ReferenceEquals(OnPingDocument(), scheduled) || Solving(scheduled)) return;
            if (lastOk && Stale && !Locked) ExpireSolution(false);
        });
    }

    private bool expiryPending;

    private static bool Solving(GH_Document doc) => doc.SolutionState == GH_ProcessStep.Process;

    public override void AddedToDocument(GH_Document document)
    {
        document.SolutionStart += OnSolutionStart;
        base.AddedToDocument(document);
    }

    /// <summary>
    /// The top-level solution start, before any object is computed: capture the documents' state that Ok is judged
    /// against in this solution, and preflight a cached True Ok. If the model it described has changed or closed since
    /// (even unheard, a document disposed without a close event), expire this component and its downstream now, so this
    /// very solution recomputes Ok before anything reads it. Never during a solution in progress.
    /// </summary>
    private void OnSolutionStart(object sender, GH_SolutionEventArgs e)
    {
        if (sender is not GH_Document doc || Solving(doc) || !ReferenceEquals(OnPingDocument(), doc)) return;
        start = DocumentChanges.Capture();
        if (lastOk && !Locked && Run is { } run && StaleAtStart(run)) ExpireSolution(false);
    }

    public override void RemovedFromDocument(GH_Document document)
    {
        document.SolutionStart -= OnSolutionStart;
        Watch(null);
        sources.Removed();
        matched = null;
        flagged = null;
        built = null;
        base.RemovedFromDocument(document);
    }

    public override void DocumentContextChanged(GH_Document document, GH_DocumentContext context)
    {
        sources.ContextChanged(context);
        if (context is GH_DocumentContext.Close or GH_DocumentContext.Unloaded) Watch(null);
        else if (context == GH_DocumentContext.Loaded && Run is not null)
        {
            // Edits (or a close) while this definition was in the background weren't heard: check now.
            Watch(Run);
            global::Grasshopper.Instances.InvalidateCanvas();
            ExpireIfStale();
        }
        base.DocumentContextChanged(document, context);
    }

    // ---- Preview: the focused row only, and nothing when the component's preview is off. ----

    public override bool IsPreviewCapable => true;

    public override BoundingBox ClippingBox => Hidden ? BoundingBox.Empty : focusBox;

    public override void DrawViewportMeshes(IGH_PreviewArgs args)
    {
        if (Hidden) return;
        foreach (var item in focusItems)
            if (item.Status != SceneStatus.Previous)
                DiffScene.DrawShaded(args.Display, item, DiffScene.ColorOf(item.Status), item.Status == SceneStatus.Removed ? 0.7 : 0.5);
    }

    public override void DrawViewportWires(IGH_PreviewArgs args)
    {
        if (Hidden) return;
        int bold = Attributes.Selected ? 4 : 3;
        var ghost = Color.FromArgb(210, DiffScene.Removed);
        foreach (var item in focusItems)
            if (item.Status != SceneStatus.Previous) DiffScene.DrawBold(args.Display, item, DiffScene.ColorOf(item.Status), bold);
        foreach (var item in ghostThin) DiffScene.DrawWires(args.Display, item, Color.FromArgb(140, ghost), 1);
        foreach (var line in ghostLines)
            args.Display.DrawPatternedPolyline(line, ghost, 0x00FF00FF, 1, line.IsClosed);
    }

    // ---- The menu: Compact. ----

    public override void AppendAdditionalMenuItems(System.Windows.Forms.ToolStripDropDown menu)
    {
        base.AppendAdditionalMenuItems(menu);
        Menu_AppendItem(menu, "Compact", (_, _) => SetCompact(!Compact), true, Compact);
    }

    /// <summary>The small card, or the full panel. Undoable, like a resize.</summary>
    public void SetCompact(bool compact)
    {
        if (compact == Compact) return;
        RecordUndoEvent(compact ? "Compact Model Diff" : "Full Model Diff");
        Compact = compact;
        revision++;
        Attributes?.ExpireLayout();
        global::Grasshopper.Instances.InvalidateCanvas();
    }

    // ---- Saved with the .gh file: ticks, chips, tab, focus, size and Compact. ----

    private const string Chunk = "DittoReview";

    /// <summary>The saved state's format. 1 (never released) stored whole-row ticks, which are not carried over.</summary>
    public const int SavedVersion = 2;

    public override bool Write(GH_IWriter writer)
    {
        var chunk = writer.CreateChunk(Chunk);
        chunk.SetInt32("Version", SavedVersion);
        chunk.SetSingle("Width", PanelSize.Width);
        chunk.SetSingle("Height", PanelSize.Height);
        chunk.SetInt32("Tab", (int)Checklist.Tab);
        chunk.SetBoolean("Compact", Compact);
        chunk.SetString("Hidden", string.Join(",", Checklist.Hidden.Order()));
        if (Checklist.FocusKey is { } focus) chunk.SetString("Focus", focus);
        int i = 0;
        foreach (var (key, print) in Checklist.Ticks.OrderBy(t => t.Key, StringComparer.Ordinal))
        {
            chunk.SetString("AckKey", i, key);
            chunk.SetString("AckPrint", i, print);
            i++;
        }
        return base.Write(writer);
    }

    public override bool Read(GH_IReader reader)
    {
        var saved = SavedState.Read(reader.FindChunk(Chunk));
        PanelSize = saved.Size;
        Compact = saved.Compact;
        Checklist.Restore(saved.Ticks, saved.Hidden, saved.Tab, saved.Focus);
        Attributes?.ExpireLayout();
        return base.Read(reader);
    }
}

/// <summary>
/// The Review component's saved state, read defensively: a missing, newer, older or corrupt chunk loads as defaults
/// (or whatever of it is sound) and never throws. Items are read by their stored type, and only the items actually in
/// the chunk are iterated, whatever count it claims.
/// </summary>
public sealed record SavedState(SizeF Size, ReviewTab Tab, IReadOnlyList<RowFilter> Hidden, string? Focus, IReadOnlyList<KeyValuePair<string, string>> Ticks)
{
    /// <summary>The small card instead of the full panel.</summary>
    public bool Compact { get; init; }

    public static SavedState Defaults => new(ModelDiffComponent.DefaultSize, ReviewTab.Changes, [], null, []);

    public static SavedState Read(GH_IReader? chunk)
    {
        if (chunk is null) return Defaults;
        try
        {
            var items = chunk.Items ?? [];
            GH_IO.Types.GH_Item? Find(string name) => items.FirstOrDefault(x => x is not null && x.Name == name && x.Index <= 0);
            int version = Find("Version") is { Type: GH_IO.Types.GH_Types.gh_int32 } v ? v._int32 : 0;
            float Single(string name, float fallback) => Find(name) is { Type: GH_IO.Types.GH_Types.gh_single } x && float.IsFinite(x._single) ? x._single : fallback;
            string? Text(string name) => Find(name) is { Type: GH_IO.Types.GH_Types.gh_string } x ? x._string : null;

            var size = new SizeF(Single("Width", ModelDiffComponent.DefaultSize.Width), Single("Height", ModelDiffComponent.DefaultSize.Height));
            var tab = Find("Tab") is { Type: GH_IO.Types.GH_Types.gh_int32 } t && Enum.IsDefined(typeof(ReviewTab), t._int32) ? (ReviewTab)t._int32 : ReviewTab.Changes;
            var hidden = (Text("Hidden") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(f => Enum.TryParse<RowFilter>(f, out var x) && Enum.IsDefined(x) ? x : (RowFilter?)null).OfType<RowFilter>().Distinct().ToList();
            string? focus = Text("Focus");

            // Ticks only in the format this build writes: anything else would never match a member anyway.
            var ticks = new List<KeyValuePair<string, string>>();
            if (version == ModelDiffComponent.SavedVersion)
            {
                var keys = new Dictionary<int, string>();
                var prints = new Dictionary<int, string>();
                foreach (var item in items)
                {
                    if (item is not { Type: GH_IO.Types.GH_Types.gh_string } || item._string is not { Length: > 0 } text) continue;
                    if (item.Name == "AckKey") keys[item.Index] = text;
                    else if (item.Name == "AckPrint") prints[item.Index] = text;
                }
                foreach (var (index, key) in keys.OrderBy(k => k.Key))
                    if (prints.TryGetValue(index, out var print)) ticks.Add(new(key, print));
            }
            bool compact = Find("Compact") is { Type: GH_IO.Types.GH_Types.gh_bool } c && c._bool;
            return new SavedState(size, tab, hidden, focus, ticks) { Compact = compact };
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return Defaults;
        }
    }
}
