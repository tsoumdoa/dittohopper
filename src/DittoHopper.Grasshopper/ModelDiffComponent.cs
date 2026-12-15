using DittoHopper.Core;
using DittoHopper.Rhino;
using GH_IO.Serialization;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Types;
using Rhino;
using Rhino.Geometry;
using SceneStatus = DittoHopper.Rhino.DiffScene.Status;
using Model = DittoHopper.Rhino.Model;

namespace DittoHopper.Grasshopper;

/// <summary>
/// Model Diff: compares model A (before) with model B (after), and its body is the review panel. A and B are Models
/// or .3dm paths; an empty B uses the open document only when enabled. The panel lists the changes grouped (Needs a look, Table events,
/// In scope), with filter chips, an Unchanged tab and a card for the focused row; the chips, tab and focus are saved in
/// the .gh file (<see cref="PanelState"/>). Outputs: the whole Result, the visible rows (Changes), the focused row's
/// geometry, and Pass: the gate's verdict while the diff is current. The preview highlights the focused row.
/// <para>
/// Caching: the diff is matched again only when A, B or the settings change (<see cref="MatchRuns"/>); a new Scope only
/// re-flags and regroups the matched diff (<see cref="FlagRuns"/>); a new Gate only re-checks the gate. Focus, chips,
/// tabs and Compact never touch the diff.
/// </para>
/// </summary>
public sealed class ModelDiffComponent : DittoComponent, IReviewHost
{
    /// <summary>The panel's default and smallest size, in canvas units; the Compact card's size.</summary>
    public static readonly SizeF DefaultSize = new(466, 548), MinimumSize = new(320, 340), CompactSize = new(300, 164);

    private readonly SnapshotSource sources;
    private readonly DiffReviewCache diffCache = new();
    // The tally (two or more Models on B), cached on the whole's and the parts' snapshots, the settings and the gate.
    private (RhinoSnapshot Whole, IReadOnlyList<RhinoSnapshot> Parts, string Names, DiffSettings Settings, IReadOnlyList<string> Gate, TallyRun Run, Review Review)? tallied;
    private List<DiffScene.Item> focusItems = [];
    /// <summary>The units the last solve drew in: the open document then.</summary>
    private RhinoDoc? sceneDoc;
    /// <summary>The last solve output Pass = True: the stale checks watch for it to stop holding.</summary>
    private bool lastPass;
    private BoundingBox focusBox = BoundingBox.Empty;
    /// <summary>The live documents this component listens to: a live B's, or every live source of a tally's whole and parts.</summary>
    private readonly HashSet<uint> watched = [];
    private bool subscribed;
    private SizeF size = DefaultSize;

    // Layers-filtered Model cache per side (avoids re-filtering the same Model on re-solve).
    private (Model Source, string LayersKey, Model Filtered)? filteredA, filteredB;
    private readonly (RhinoSnapshot Source, string Layers, RhinoSnapshot View)?[] projections = new (RhinoSnapshot, string, RhinoSnapshot)?[2];

    // Async background execution state (active in interactive Rhino; headless runs synchronously unless AsyncOverride is set).
    private readonly object jobGate = new();
    private Job? job;
    private long generation;
    private bool needsB, inProgress, resumeOnLoad;

    // Model and RhinoSnapshot are sealed reference types with identity equality. A file's
    // identity stays fixed even when a read promotes it from a cache miss to a hit.
    private sealed record SideKey(Model? Model, RhinoSnapshot? Snapshot, string? Path, FileVersion? Version);
    private sealed record JobKey(SideKey A, SideKey B, DiffSettings Settings, string Layers);
    private sealed class Job(JobKey key, long generation)
    {
        public readonly JobKey Key = key;
        public readonly long Generation = generation;
        public readonly CancellationTokenSource Cancellation = new();
        public Task? Worker;
        public string? Progress;
        public CompletedJob? Result;
    }

    private sealed record CompletedJob(
        RhinoSnapshot? A,
        RhinoSnapshot? B,
        MatchedDiff? Matched,
        DiffResult? Flagged,
        string? AFileKey,
        bool ADidRead,
        string? BFileKey,
        bool BDidRead,
        Exception? Error);

    private sealed record PreparedSide(
        string Label,
        RhinoSnapshot? Snapshot,
        Model? Model,
        SnapshotSource.PreparedFile? File)
    {
        public SideKey Identity => new(Model, Model is null && File is null ? Snapshot : null, File?.FullPath, File?.Version);
    }

    /// <summary>When set in tests, forces async (true) or synchronous (false) diffing; null uses async in interactive Rhino and sync headless.</summary>
    internal bool? AsyncOverride { get; set; }

    /// <summary>The currently running background diff task, if any (for tests).</summary>
    internal Task? ActiveTask { get { lock (jobGate) return job?.Worker; } }

    /// <summary>True while a background diff is running.</summary>
    public bool IsRunning { get { lock (jobGate) return job is { Result: null }; } }

    /// <summary>Whether an unconnected B compares against the open Rhino document live. Saved with the component.</summary>
    public bool CompareWithOpenDoc { get; private set; }

    private bool UseBackground => AsyncOverride ?? !RhinoApp.IsRunningHeadless;

    public ModelDiffComponent()
        : base("Model Diff", "Diff",
            "Compares model A (before) with model B (after) and shows the result as a review panel on the canvas. A and B are " +
            "Models or .3dm paths; enable 'Compare with open doc' to use the live document for an unconnected B. Each change is reported once, at its root " +
            "cause: model (table and document) changes apart from object changes, by change or by object, with what needs a " +
            "look first. Click a row to focus it; double-click it to isolate it in the viewport (the rest fades; double-click " +
            "again or Esc to exit), and Z zooms to it. Drag the " +
            "bottom-right corner to resize, or right-click for Compact. Changes passes on the rows the chips and layer filter show. " +
            "Pass is True when nothing on the Gate's layers changed and the model hasn't changed since the diff.",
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
        p.AddGenericParameter("A", "A", "The model before: a DittoHopper Model (Open Model, Filter Model), or the path of a .3dm file (read without opening it).", GH_ParamAccess.item);
        // Optional so that a connected A with no model still solves: it says so, and Pass is False rather than absent.
        p[0].Optional = true;
        p.AddGenericParameter("B", "B",
            "The model after: a DittoHopper Model, or the path of a .3dm file. Leave unconnected and click 'Compare with open doc' " +
            "(or enable it in the menu) to diff against the open Rhino document, live. Connected but empty (an Open Model that failed, " +
            "say) is an error, never the open document.", GH_ParamAccess.item);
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
            "needs review, or if any pattern matches no layer. * checks the whole model. Without a Gate, Pass has no data. " +
            LayerPatterns.Help.Replace("Empty: every layer.", "Empty: no gate."),
            GH_ParamAccess.list);
        p[4].Optional = true;
        p.AddTextParameter("Layers", "Layers",
            "Only compare these layers (and the block definitions they use): other layers are skipped before hashing and matching " +
            "for much faster diffs on large models. " + LayerPatterns.Help,
            GH_ParamAccess.list);
        p[5].Optional = true;
    }

    protected override void RegisterOutputParams(GH_OutputParamManager p)
    {
        p.AddGenericParameter("Result", "Result",
            "The whole diff. Connect to Diff Filter (the added, removed and modified objects, and the table events) or Diff " +
            "Preview; a Panel shows its summary.", GH_ParamAccess.item);
        p.AddGenericParameter("Changes", "Changes",
            "The rows the chips and layer filter show, as a result with only their change sets and table events (the whole diff with " +
            "every chip on and no layer filter). Connect to Diff Filter or Diff Preview.",
            GH_ParamAccess.item);
        p.AddGeometryParameter("Focus", "Focus",
            "The focused row's objects in the Rhino document's units (A's without one): as they are in B, or as they were in A " +
            "for removed ones. A block instance is its insertion point.",
            GH_ParamAccess.list);
        p.AddBooleanParameter("Pass", "Pass",
            "True when nothing on the Gate's layers changed and the diff is current. False when the gate fails, or when B is " +
            "the open document and it changed since the diff (stale), as of the start of this solution. No data without a " +
            "Gate. The reasons are in the verdict line's tooltip. Use it to gate a Bake or a Data Dam.", GH_ParamAccess.item);
    }

    /// <summary>How many times the diff was matched (snapshots and settings), flagged (a scope) and reviewed (a gate): for tests of the caching.</summary>
    public int MatchRuns => diffCache.MatchRuns;
    public int FlagRuns => diffCache.FlagRuns;
    public int ReviewBuilds => diffCache.ReviewBuilds;

    /// <summary>The snapshots this component takes itself (a path, the open document); <see cref="SnapshotSource.Taken"/> counts them.</summary>
    public SnapshotSource Sources => sources;

    /// <summary>The small card: the verdict and the counts, as when zoomed out. Saved with the component.</summary>
    public bool Compact { get; set; }

    SizeF IReviewHost.CompactPanelSize => CompactSize;

    void IReviewHost.OpenFile(int? index) { }

    void IReviewHost.ClickWrite() { }

    (string Title, string Text)? IReviewHost.Tooltip(ReviewPanel.Part part, int index) => null;

    /// <summary>Chips, tab and focus: saved with the component.</summary>
    public PanelState State { get; } = new();

    public Review? Review => Run is null && Tally is null ? null : State.Review;

    /// <summary>The tally shown (two or more Models on B), or null for a diff.</summary>
    public TallyRun? Tally { get; private set; }

    /// <summary>How many times a tally was run (not counting cache hits): for tests of the caching.</summary>
    public int TallyRuns { get; private set; }

    /// <summary>The diff shown: A against B with the settings and the Scope.</summary>
    public DiffRun? Run { get; private set; }

    /// <summary>The panel's size in canvas units, saved with the component; finite, and at least <see cref="MinimumSize"/>.</summary>
    public SizeF PanelSize
    {
        get => size;
        set => size = ReviewAttributes.ConstrainPanelSize(value, MinimumSize, DefaultSize);
    }

    /// <summary>The most the panel grows, in canvas units: far beyond any screen, short of breaking the layout's arithmetic.</summary>
    public const float MaximumSide = ReviewAttributes.MaximumPanelSide;

    /// <summary>
    /// B is the open document and it changed since the diff, or it has closed, or another document is the open one now;
    /// or the diff was of a model newer than the one its solution started with: the diff doesn't describe the model as
    /// the verdict needs, so the panel says so and Pass is False until a solve with a new diff. Read live, so the panel
    /// shows it at once.
    /// </summary>
    public bool Stale => Run is { } run ? staleAtSolve || run.BOutOfDate || run.BDocumentClosed || SwitchedAway(run)
        : Tally is { } t && (staleAtSolve || t.OutOfDate);

    /// <summary>B is the open document itself, and the open document now is another one.</summary>
    private bool SwitchedAway(DiffRun run) => liveB && run.B.DocumentSerialNumber != SnapshotSource.OpenDocument(this)?.RuntimeSerialNumber;

    /// <summary>
    /// The staleness Pass is judged by: the model as of the start of the current (or last) solution, so the verdict
    /// doesn't depend on which components run first. A snapshot of B taken at another change count than the one the
    /// solution started with, or of a document that wasn't open then, is stale; so is a direct live B of another document
    /// than the one open at the start. Judged from the solution-start record, never by looking documents up now.
    /// </summary>
    private bool StaleAtStart(DiffRun run)
    {
        // A live B in a solution with no start record for this component (it was just pasted, say): the model as of the
        // start is unknown, so the result fails closed.
        if (liveB && !InRecordedSolution) return true;
        if (start is not { } moment) return run.BOutOfDate || run.BDocumentClosed;
        if (liveB && run.B.DocumentSerialNumber != startOpen) return true;
        if (run.B.DocumentSerialNumber is uint sn && run.B.DocumentVersion is long v && moment.Outdates(sn, v)) return true;
        // Every live origin of a B Model built from several documents (Sol's review round 2, item 1).
        return run.B.LiveOrigins.Any(o => moment.Outdates(o.Document, o.Version));
    }

    /// <summary>The documents' change counts, opens and closes as of the start of the current (or last) top-level solution.</summary>
    private DocumentChanges.Moment? start;

    /// <summary>The open document (<see cref="SnapshotSource.OpenDocument"/>) as of that start.</summary>
    private uint? startOpen;

    /// <summary>B was the open document itself (nothing connected to B) in the last solve.</summary>
    private bool liveB;

    /// <summary>
    /// Follow-ups never chain: <see cref="followUpExpired"/> is set when this component's own follow-up expires it, and
    /// <see cref="fromFollowUp"/> holds it for the solve that follows, which then asks for no further follow-up. Any
    /// other solve (an input change, a refresh, a document event, the user) clears it.
    /// </summary>
    private bool followUpExpired, fromFollowUp;

    /// <summary>The last solve's diff was already stale against its own solution's start (an edit during the solution).</summary>
    private bool staleAtSolve;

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

    /// <summary>The verdict line; "No result" while A is empty, whatever was diffed before.</summary>
    public Verdict Verdict => Run is null && Tally is null ? PanelState.NoResult : State.Verdict(Stale);

    /// <summary>The open document that B is, live, or null when B is a file. Select in Rhino works only then.</summary>
    public RhinoDoc? BDocument => Run?.BDocument;

    /// <summary>
    /// Changes whenever what the panel shows changes: a solve, a chip, the tab, the focus, a note. A click on a
    /// part painted under another revision is ignored, so it can never act on a row that has since moved.
    /// </summary>
    public int PanelRevision => unchecked(State.Revision * 397 + revision);

    /// <summary>What the panel paints: everything it reads from this component, in one place.</summary>
    public ReviewPanel.View View
    {
        get
        {
            string? progress;
            lock (jobGate) progress = job?.Progress;
            return new(
                Review, State, Verdict,
                Run is { } run ? $"{Source(run.Result.A.Source)} → {(run.B.DocumentSerialNumber is null ? Source(run.Result.B.Source) : "this document")}"
                    : Tally is { } t ? $"{Source(t.Result.Whole.Source)} → {Describe.Plural(t.Parts.Count, "part")}" : "",
                BDocument is not null, Status, PanelRevision)
            {
                Compact = Compact,
                Preview = true,
                Isolated = IsolationDraws ? State.Focused : null,
                NeedsB = needsB,
                CompareWithOpenDoc = CompareWithOpenDoc,
                Progress = progress,
            };
        }
    }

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
            // Even with the solver off: nothing will solve, so nothing listens any more.
            CancelActiveJob();
            ClearResult();
            sources.Release();
        }
        base.ClearData();
    }

    /// <summary>
    /// Drops the last result: its verdict, Pass and preview. The chips, tab and focus stay in <see cref="State"/>, for
    /// when a result comes back.
    /// </summary>
    private void Forget()
    {
        Run = null;
        Tally = null;
        lastPass = false;
        staleAtSolve = false;
        focusItems = [];
        focusBox = BoundingBox.Empty;
        scene = null;
        revision++;
    }

    protected override void BeforeSolveInstance()
    {
        Message = null;
        producedResult = false;
        needsB = false;
        inProgress = false;
        fromFollowUp = followUpExpired;
        followUpExpired = false;
        sources.Begin();
        base.BeforeSolveInstance();
    }

    /// <summary>A solve that diffed nothing (A empty, or not a model) leaves nothing of the last one shown.</summary>
    protected override void AfterSolveInstance()
    {
        sources.End();
        if (!producedResult && !inProgress)
        {
            ClearResult();
            if (needsB) Message = "Connect B";
        }
        base.AfterSolveInstance();
    }

    private bool producedResult;

    // Unlike starting another solve, losing the result must release the snapshots and preview geometry.
    private void ClearResult()
    {
        Forget();
        ClearCaches();
        sceneDoc = null;
        State.Detach();
        Watch(null);
        (Attributes as ReviewAttributes)?.Panel.ReleaseCache();
    }

    private void ClearCaches()
    {
        diffCache.Clear();
        tallied = null;
        Array.Clear(projections);
        filteredA = null;
        filteredB = null;
        subsetCache = null;
        scene = null;
        sceneKey = default;
        baseScene = null;
        baseSceneKey = default;
        itemsKey = default;
        rowItems.Clear();
        unchangedItems = null;
    }

    private void CancelActiveJob()
    {
        lock (jobGate)
        {
            generation++;
            if (job is not { } current) return;
            job = null;
            if (current.Result is null) current.Cancellation.Cancel();
            revision++;
        }
    }

    protected override void SolveInstance(IGH_DataAccess da)
    {
        // One Model Diff, one diff. Further items (or branches) on A or B get no output, and nothing of theirs reaches the
        // panel, the watch or Pass.
        if (da.Iteration > 0)
        {
            // No output at all for the others: not a null per item, which would pad Changes and Pass.
            da.DisableGapLogic();
            return;
        }
        Forget();
        liveB = false;
        var gate = new LayerPatterns(Texts(da, 4));
        var layers = Params.Input.Count > 5 ? new LayerPatterns(Texts(da, 5)) : new LayerPatterns([]);
        // A with nothing connected or stored: nothing to diff, and no verdict.
        if (Params.Input[0].SourceCount == 0 && Params.Input[0].VolatileDataCount == 0)
        {
            CancelActiveJob();
            AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "Connect a Model (Open Model) or the path of a .3dm file to A.");
            return;
        }
        // Two or more Models on B are a tally of A (the whole) against them (the parts): one verdict, always a Pass.
        var onB = Params.Input[1].VolatileData.AllData(true).ToList();
        if (onB.Count >= 2)
        {
            CancelActiveJob();
            State.SetLayerFilter(null);
            da.SetData(3, false);
            if (Params.Input.Count > 5 && (Params.Input[5].SourceCount > 0 || layers.Text.Count > 0))
                AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, "Layers is ignored in tally mode. Use Gate to limit the tally.");
            SolveTally(da, onB, gate);
            return;
        }
        // With a Gate, a diff that fails is no pass: False until a diff says otherwise. Without one, no data.
        if (gate.Text.Count > 0) da.SetData(3, false);
        foreach (var (index, name) in new[] { (0, "A"), (1, "B") })
            if (Params.Input[index].VolatileDataCount is int count and > 1)
                AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, $"Model Diff compares one A with one B; {name} has {count} items. Using the first.");

        // Do not read A or snapshot the open Rhino document when B is unconnected and live comparison wasn't opted into.
        if (Params.Input[1].SourceCount == 0 && Params.Input[1].VolatileDataCount == 0 && !CompareWithOpenDoc)
        {
            CancelActiveJob();
            needsB = true;
            revision++;
            return;
        }

        PreparedSide? prepA, prepB;
        DiffSettings settings;
        try
        {
            prepA = PrepareSide(da, 0, live: false, layers, ref filteredA);
            if (prepA is null) { CancelActiveJob(); return; }
            prepB = PrepareSide(da, 1, live: true, layers, ref filteredB);
            if (prepB is null) { CancelActiveJob(); return; }
            if (ReadDiffSettings(da, 2) is not { } given) { CancelActiveJob(); return; }
            settings = given;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or InvalidDataException or UnauthorizedAccessException)
        {
            CancelActiveJob();
            AddRuntimeMessage(GH_RuntimeMessageLevel.Error, ex.Message);
            return;
        }

        var scope = new LayerPatterns(Texts(da, 3));
        var matchKey = settings with { ScopeGlob = null, ScopeGlobs = null };
        var jobKey = new JobKey(prepA.Identity, prepB.Identity, matchKey, LayersKey(layers));

        DiffRun run;
        Review review;

        // Fast path 1: both snapshots are already materialized and matched in diffCache (Scope/Gate/Focus/chip change).
        if (prepA.Snapshot is { } readyA && prepB.Snapshot is { } readyB && diffCache.HasMatch(readyA, readyB, settings))
        {
            CancelActiveJob();
            try { (run, review) = diffCache.Get(readyA, readyB, settings, scope.Text, gate.Text); }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentException or ObjectDisposedException)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, ex.Message);
                return;
            }
            PublishDiff(da, run, review, gate);
            return;
        }

        // Fast path 2: a background worker already finished this exact job.
        CompletedJob? done;
        lock (jobGate)
        {
            done = job?.Key == jobKey ? job.Result : null;
            if (done is not null) { job = null; generation++; }
        }
        if (done is not null)
        {
            if (done.Error is { } err)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, err.Message);
                return;
            }
            if (done.AFileKey is not null) sources.NoteBackgroundRead(done.AFileKey, done.ADidRead);
            if (done.BFileKey is not null) sources.NoteBackgroundRead(done.BFileKey, done.BDidRead);
            try { (run, review) = diffCache.Commit(done.A!, done.B!, settings, done.Matched!, done.Flagged!, scope.Text, gate.Text); }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentException or ObjectDisposedException)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, ex.Message);
                return;
            }
            PublishDiff(da, run, review, gate);
            return;
        }

        // Synchronous path (headless Rhino / Rhino.Compute / synchronous tests).
        if (!UseBackground)
        {
            CancelActiveJob();
            RhinoSnapshot a, b;
            try
            {
                a = MaterializeSync(prepA);
                b = MaterializeSync(prepB);
                (run, review) = diffCache.Get(a, b, settings, scope.Text, gate.Text);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or InvalidDataException or UnauthorizedAccessException or ArgumentException or ObjectDisposedException)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, ex.Message);
                return;
            }
            PublishDiff(da, run, review, gate);
            return;
        }

        // Background async path (interactive Rhino/Grasshopper): never freeze the UI thread.
        StartBackgroundDiff(jobKey, prepA, prepB, scope.Text);
        inProgress = true;
        Message = "Diffing…";
    }

    internal Action<Action<GH_Document>>? ScheduleOverride { get; set; }
    internal Action<Action>? DispatchOverride { get; set; }
    internal Action<string, CancellationToken>? WorkerStage { get; set; }

    private void StartBackgroundDiff(JobKey key, PreparedSide a, PreparedSide b, IReadOnlyList<string> scope)
    {
        var owner = OnPingDocument();
        Job current;
        CancellationToken token;
        lock (jobGate)
        {
            if (job?.Key == key) return;
            CancelActiveJob();
            current = job = new Job(key, generation) { Progress = "Preparing models…" };
            token = current.Cancellation.Token;
            current.Worker = Task.Run(Work);
            _ = current.Worker.ContinueWith(t => System.Diagnostics.Trace.TraceError(t.Exception!.ToString()),
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }
        revision++;

        bool Current()
        {
            lock (jobGate)
                return generation == current.Generation && job == current && !token.IsCancellationRequested;
        }

        void Dispatch(Action callback)
        {
            if (DispatchOverride is { } dispatch) dispatch(callback);
            else RhinoApp.InvokeOnUiThread(callback);
        }

        void Stage(string message)
        {
            token.ThrowIfCancellationRequested();
            WorkerStage?.Invoke(message, token);
            token.ThrowIfCancellationRequested();
            lock (jobGate) current.Progress = message;
            Dispatch(() =>
            {
                if (!Current() || Locked || owner is null || !ReferenceEquals(owner, OnPingDocument()) || !InContext(owner)) return;
                revision++;
                global::Grasshopper.Instances.InvalidateCanvas();
            });
        }

        RhinoSnapshot ReadSide(PreparedSide side, out string? fileKey, out bool read)
        {
            fileKey = null;
            read = false;
            token.ThrowIfCancellationRequested();
            if (side.Snapshot is { } snapshot) return snapshot;
            if (side.Model is { } model)
            {
                Stage($"Preparing {side.Label}…");
                return model.Snapshot;
            }
            Stage($"Reading {side.Label}…");
            int before = ModelFiles.Reads;
            var file = side.File!;
            var loaded = ModelFiles.GetSnapshot(file.FullPath, file.Version, null, file.Layers, out fileKey, token);
            read = ModelFiles.Reads != before;
            return loaded;
        }

        void Work()
        {
            CompletedJob result;
            try
            {
                var left = ReadSide(a, out var aKey, out var aRead);
                var right = ReadSide(b, out var bKey, out var bRead);
                Stage("Comparing models…");
                var matched = RhinoDiff.Match(left, right, key.Settings, token);
                token.ThrowIfCancellationRequested();
                var flagged = ModelDiff.Flag(matched, scope);
                result = new(left, right, matched, flagged, aKey, aRead, bKey, bRead, null);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                result = new(null, null, null, null, null, false, null, false, ex.GetBaseException());
            }
            lock (jobGate)
            {
                current.Result = result;
                current.Progress = null;
                current.Cancellation.Dispose();
                if (!Current()) return;
            }
            Dispatch(() =>
            {
                if (!Current() || Locked || owner is null || !ReferenceEquals(owner, OnPingDocument()) || !InContext(owner)) return;
                revision++;
                global::Grasshopper.Instances.InvalidateCanvas();
                void Publish(GH_Document scheduled)
                {
                    if (Current() && !Locked && ReferenceEquals(owner, scheduled) &&
                        ReferenceEquals(owner, OnPingDocument()) && InContext(owner)) ExpireSolution(false);
                }
                if (ScheduleOverride is { } schedule) schedule(Publish);
                else owner.ScheduleSolution(1, scheduled => Publish(scheduled));
            });
        }
    }

    private RhinoSnapshot MaterializeSync(PreparedSide side)
    {
        if (side.Snapshot is { } snap) return snap;
        if (side.Model is { } model) return model.Snapshot;
        var f = side.File!;
        int before = ModelFiles.Reads;
        var loaded = ModelFiles.GetSnapshot(f.FullPath, f.Version, null, f.Layers, out string key);
        sources.NoteBackgroundRead(key, ModelFiles.Reads != before);
        return loaded;
    }

    private void PublishDiff(IGH_DataAccess da, DiffRun run, Review review, LayerPatterns gate)
    {
        foreach (string note in run.Result.Header.Notes)
            AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, note);
        var doc = sceneDoc = SnapshotSource.OpenDocument(this);
        var units = run.OutputUnits(doc);
        if (units.Remark is { } remark) AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, remark);

        if (!ReferenceEquals(State.Review, review)) State.Attach(review);
        Run = run;
        producedResult = true;
        Watch(run);
        if (!gate.MatchesAll && Gate.Unmatched(run, gate) is { Count: > 0 } unmatched)
            AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, $"No layer in A or B matches {string.Join(", ", unmatched)}.");
        if (run.BDocumentClosed)
            AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "B's document was closed, so this diff is out of date. Diff the model again.");

        da.SetData(0, new ResultGoo(run));
        DiffRun changes;
        if (subsetCache is { } sc && ReferenceEquals(sc.Run, run) && sc.FilterRevision == State.FilterRevision)
            changes = sc.Subset;
        else
        {
            changes = Subset(run, State.Changes);
            subsetCache = (run, State.FilterRevision, changes);
        }
        da.SetData(1, new ResultGoo(changes));
        if (State.Focused is { } focus)
        {
            da.SetDataList(2, State.ShownObjects(focus).Select(p => p.B is Guid id
                ? Geometry.ToGooOwned(run.B.GeometryOf(id), units.B)
                : Geometry.ToGooOwned(run.A.GeometryOf(p.A!.Value), units.A)));
            AddFocus(ShownItems(focus));
        }
        // Pass as of the start of this solution: a model edited since, or during it before B was read, is never a pass.
        staleAtSolve = StaleAtStart(run) || sources.StaleRead;
        lastPass = State.Verdict(staleAtSolve).Pass is true;
        // A live B read after an edit made during this solution, a direct file read after it changed during it, or a
        // solution with no start record: the next solution, with a start that includes the change, reads it again. Never
        // from a solve its own follow-up started: follow-ups don't chain. A change during the follow-up is caught by the
        // event-driven paths (the document watch, the folder watcher's refresh, the solution-start check).
        if (staleAtSolve && (liveB || sources.StaleRead) && OnPingDocument() is { } owner) FollowUp(owner);
        if (review.Gate is not null) da.SetData(3, lastPass);
        Message = review.Gate is null ? null : lastPass ? "Pass" : "Fail";
    }

    private static string LayersKey(LayerPatterns layers) =>
        layers.MatchesAll ? "" : string.Join("\n", layers.Text.Select(t => $"{t.Length}:{t}"));

    private static Model FilterCached(Model model, LayerPatterns layers, ref (Model Source, string LayersKey, Model Filtered)? slot)
    {
        if (layers.MatchesAll) return model;
        string key = LayersKey(layers);
        if (slot is { } c && ReferenceEquals(c.Source, model) && c.LayersKey == key) return c.Filtered;
        var filtered = ModelFilter.Layers(model, layers);
        slot = (model, key, filtered);
        return filtered;
    }

    private PreparedSide? PrepareSide(IGH_DataAccess da, int index, bool live, LayerPatterns layers, ref (Model Source, string LayersKey, Model Filtered)? filterSlot)
    {
        IGH_Goo? goo = null;
        var param = Params.Input[index];
        string name = param.NickName;
        if (!da.GetData(index, ref goo) || goo is null || (goo is GH_String t && string.IsNullOrWhiteSpace(t.Value)))
        {
            if (live && param.SourceCount == 0 && CompareWithOpenDoc)
            {
                liveB = true;
                var liveSnap = sources.Document(saved: false, out _, layers);
                return new PreparedSide("this document", liveSnap, null, null);
            }
            AddRuntimeMessage(GH_RuntimeMessageLevel.Error, param.SourceCount > 0
                ? $"{name} is connected but gets no model: check what feeds it (an Open Model of a missing file, say)."
                : $"{name} holds no model: give it a Model (Open Model) or the path of a .3dm file.");
            return null;
        }
        if (Unwrap<Model>(goo) is { } model)
        {
            var effective = FilterCached(model, layers, ref filterSlot);
            var existingSnap = effective.HasSnapshot ? effective.Snapshot : null;
            return new PreparedSide(effective.Label.Length > 0 ? effective.Label : name, existingSnap, effective, null);
        }
        if (Unwrap<RhinoSnapshot>(goo) is { } snapshot)
        {
            if (!layers.MatchesAll)
            {
                var key = LayersKey(layers);
                if (projections[index] is not { } cached || !ReferenceEquals(cached.Source, snapshot) || cached.Layers != key)
                    projections[index] = cached = (snapshot, key, snapshot.Filter(layers));
                snapshot = cached.View;
            }
            return new PreparedSide(snapshot.Model.Info.Source, snapshot, null, null);
        }
        string? rawPath = goo is GH_String text ? text.Value : goo.ScriptVariable() as string;
        if (rawPath is not null)
        {
            var prepared = sources.PrepareFile(rawPath, layers);
            return new PreparedSide(prepared.Label, prepared.Cached, null, prepared);
        }
        AddRuntimeMessage(GH_RuntimeMessageLevel.Error, $"{name} needs a DittoHopper Model or the path of a .3dm file, not {goo.TypeName}.");
        return null;
    }

    /// <summary>
    /// The tally: A, the whole, against the Models (or .3dm paths) on B, the parts, each matched with the certain passes
    /// only. Its review is the panel (TALLY PASS or TALLY FAIL); Pass is always set, False when it fails or is stale. A Gate
    /// limits it to objects on matching layers; Scope isn't used.
    /// </summary>
    private void SolveTally(IGH_DataAccess da, List<IGH_Goo> onB, LayerPatterns gate)
    {
        if (Params.Input[0].VolatileDataCount is int count and > 1)
            AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, $"A tally has one whole on A; A has {count} items. Using the first.");
        RhinoSnapshot? whole;
        DiffSettings settings;
        var parts = new List<(string Name, RhinoSnapshot Part, Model? Model)>();
        IGH_Goo? wholeGoo = null;
        da.GetData(0, ref wholeGoo);
        var wholeModel = Unwrap<Model>(wholeGoo);
        try
        {
            whole = Side(da, 0, live: false);
            if (whole is null) return;
            if (ReadDiffSettings(da, 2) is not { } given) return;
            settings = given;
            foreach (var goo in onB)
            {
                if (Unwrap<Model>(goo) is { } model) parts.Add((model.Name.Length > 0 ? model.Name : model.Label, model.Snapshot, model));
                else if (goo is GH_String { Value: { Length: > 0 } path } && !string.IsNullOrWhiteSpace(path))
                    parts.Add((System.IO.Path.GetFileNameWithoutExtension(path.Trim()), sources.File(path, out _), null));
                else
                {
                    AddRuntimeMessage(GH_RuntimeMessageLevel.Error, $"B's parts need DittoHopper Models (Split Model, Open Model) or .3dm paths, not {goo?.TypeName ?? "nothing"}.");
                    return;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or InvalidDataException or UnauthorizedAccessException)
        {
            AddRuntimeMessage(GH_RuntimeMessageLevel.Error, ex.Message);
            return;
        }
        if (Texts(da, 3).Any(t => !string.IsNullOrWhiteSpace(t)))
            AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, "A tally doesn't use Scope: it checks that every object is in exactly one part. Gate limits it to layers.");
        TallyRun run;
        Review review;
        // The input kind is part of the key: a path and a wired Model can give the same snapshot and name, and only the Model
        // carries provenance (Sol's review of PR #16, item 3).
        string names = string.Join('\u001f', parts.Select(p => (p.Model is null ? "path:" : "model:") + p.Name));
        var key = settings with { ScopeGlob = null, ScopeGlobs = null };
        if (tallied is { } c && ReferenceEquals(c.Whole, whole) && c.Parts.Count == parts.Count && c.Parts.Zip(parts).All(z => ReferenceEquals(z.First, z.Second.Part))
            && c.Names == names && c.Settings == key && c.Gate.SequenceEqual(gate.Text, StringComparer.Ordinal))
            (run, review) = (c.Run, c.Review);
        else
        {
            try
            {
                run = TallyRun.Run(whole, parts, wholeModel, key, gate.Text);
            }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentException or ObjectDisposedException)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, ex.Message);
                return;
            }
            review = Core.Review.Tally(run.Result, Source(whole.Model.Info.Source));
            tallied = (whole, [.. parts.Select(p => p.Part)], names, key, [.. gate.Text], run, review);
            TallyRuns++;
        }
        foreach (string note in run.Result.Notes) AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, note);
        if (run.Result.GateUnmatched.Count > 0)
            AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, $"No layer of the whole or a part matches {string.Join(", ", run.Result.GateUnmatched)}.");
        if (!ReferenceEquals(State.Review, review)) State.Attach(review);
        Tally = run;
        producedResult = true;
        WatchDocuments(LiveSources(run));
        var doc = sceneDoc = SnapshotSource.OpenDocument(this);
        da.SetData(0, new TallyGoo(run));
        da.SetData(1, new TallyGoo(run.Subset(State.Visible)));
        if (State.Focused is { } focus)
        {
            // What the row shows (PanelState.ShownObjects): a tally's rows show all their objects while their chip is on.
            if (State.ShownObjects(focus).Count > 0) da.SetDataList(2, run.GeometryOf(focus, doc).Select(g => Geometry.ToGooOwned(g)));
            AddFocus(ShownItems(focus));
        }
        // Pass as of the start of this solution, as for a live B (v3b review, item 5).
        staleAtSolve = sources.StaleRead || TallyStaleAtStart(run);
        lastPass = State.Verdict(staleAtSolve).Pass is true;
        if (staleAtSolve && OnPingDocument() is { } owner) FollowUp(owner);
        da.SetData(3, lastPass);
        Message = lastPass ? "Tally pass" : "Tally fail";
    }

    /// <summary>
    /// A or B: a Model (its snapshot, derived once) as given, or the path of a .3dm file read (and cached) here. An empty B (<paramref name="live"/>)
    /// is the open document, live, but only with nothing connected to it: a connected input with no model is an error,
    /// never a fallback. Null after an error message.
    /// </summary>
    private RhinoSnapshot? Side(IGH_DataAccess da, int index, bool live)
    {
        IGH_Goo? goo = null;
        var param = Params.Input[index];
        string name = param.NickName;
        if (!da.GetData(index, ref goo) || goo is null || (goo is GH_String t && string.IsNullOrWhiteSpace(t.Value)))
        {
            if (live && param.SourceCount == 0)
            {
                liveB = true;
                return sources.Document(saved: false, out _);
            }
            AddRuntimeMessage(GH_RuntimeMessageLevel.Error, param.SourceCount > 0
                ? $"{name} is connected but gets no model: check what feeds it (an Open Model of a missing file, say)."
                : $"{name} holds no model: give it a Model (Open Model) or the path of a .3dm file.");
            return null;
        }
        if (Unwrap<Model>(goo) is { } model) return model.Snapshot;
        if (Unwrap<RhinoSnapshot>(goo) is { } snapshot) return snapshot;
        if (goo is GH_String text) return sources.File(text.Value, out _);
        if (goo.ScriptVariable() is string path) return sources.File(path, out _);
        AddRuntimeMessage(GH_RuntimeMessageLevel.Error, $"{name} needs a DittoHopper Model or the path of a .3dm file, not {goo.TypeName}.");
        return null;
    }

    /// <summary>
    /// A result with only the given change sets and table events (and the layer rows' references to them), over the same
    /// snapshots: the ones the chips let through (<see cref="PanelState.Changes"/>). The whole result when all are given.
    /// </summary>
    public static DiffRun Subset(DiffRun run, (IReadOnlyList<ChangeSet> Sets, IReadOnlyList<TableEvent> Events) given)
    {
        var r = run.Result;
        var sets = given.Sets.ToDictionary(s => s.Id, StringComparer.Ordinal);
        var events = given.Events.Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
        if (sets.Count == r.ChangeSets.Count && events.Count == r.TableEvents.Count
            && r.ChangeSets.All(s => ReferenceEquals(s, sets[s.Id]))) return run;
        var result = r with
        {
            ChangeSets = [.. r.ChangeSets.Where(s => sets.ContainsKey(s.Id)).Select(s => sets[s.Id])],
            TableEvents = [.. r.TableEvents.Where(e => events.Contains(e.Id))],
            Layers = [.. r.Layers.Select(l => l with { ChangeSets = [.. l.ChangeSets.Where(sets.ContainsKey)], Events = [.. l.Events.Where(events.Contains)] })],
        };
        return new DiffRun(result, run.A, run.B);
    }

    /// <summary>The focused row's drawing and its box, for Zoom.</summary>
    private void AddFocus(List<DiffScene.Item> items)
    {
        focusItems = items;
        foreach (var item in focusItems) focusBox.Union(item.Box);
    }

    /// <summary>The focused row's drawing: B's objects, and A's as the ghost.</summary>
    public IReadOnlyList<DiffScene.Item> FocusItems => focusItems;

    // ---- The viewport: every row shown, built once per result and per change of what is shown, never per frame. ----

    /// <summary>One thing the preview draws: an item, bold (the focused row's), or faded (isolating, and not the focused row's).</summary>
    public readonly record struct Drawn(DiffScene.Item Item, bool Bold, bool Faded);

    /// <summary>
    /// What the preview draws: the rows shown, and unchanged objects when the Unchanged chip is on; the bold row's A ghost;
    /// the document it was drawn for (the isolate wash paints only in its views).
    /// </summary>
    public sealed record Scene(IReadOnlyList<Drawn> Items, IReadOnlyList<Polyline> GhostLines, IReadOnlyList<DiffScene.Item> GhostThin,
        BoundingBox Box, RhinoDoc? Doc)
    {
        private sealed class SharedGhosts(IReadOnlyList<Polyline> shared)
        {
            private IReadOnlyList<Polyline>? cloned;
            public IReadOnlyList<Polyline> Shared { get; } = shared;
            public IReadOnlyList<Polyline> Cloned
            {
                get
                {
                    if (cloned is { } existing) return existing;
                    var copy = ClonePolylines(Shared);
                    return Interlocked.CompareExchange(ref cloned, copy, null) ?? copy;
                }
            }
        }

        private IReadOnlyList<Drawn> items = Items;
        private IReadOnlyList<Polyline> passedGhostLines = GhostLines;
        private SharedGhosts? sharedGhosts;
        private IReadOnlyList<Drawn>? bold;
        private IReadOnlyList<Drawn>? shaded;
        private DiffScene.ChunkedRender? boldRender;
        private DiffScene.ChunkedRender<(int Source, bool A, Guid Id)>? baseRender;
        private HashSet<(int Source, bool A, Guid Id)>? dirtyKeys;
        private HashSet<int>? dirtyChunks;
        private Dictionary<int, DiffScene.RenderChunk?>? cleanFilteredChunks;
        private (int Start, int Count, BoundingBox Box)[]? ghostChunks;

        private Scene(Scene original)
        {
            items = original.items;
            passedGhostLines = original.passedGhostLines;
            sharedGhosts = original.sharedGhosts;
            GhostThin = original.GhostThin;
            Box = original.Box;
            Doc = original.Doc;
            Fading = original.Fading;
            baseRender = original.baseRender;
            dirtyKeys = original.dirtyKeys;
            dirtyChunks = original.dirtyChunks;
        }

        public IReadOnlyList<Drawn> Items
        {
            get => items;
            init
            {
                items = value;
                bold = null;
                shaded = null;
                boldRender = null;
                baseRender = null;
                dirtyKeys = null;
                dirtyChunks = null;
                cleanFilteredChunks = null;
            }
        }

        /// <summary>Defensive copies of A's dashed ghost outlines so public callers cannot mutate shared caches.</summary>
        public IReadOnlyList<Polyline> GhostLines
        {
            get => sharedGhosts is null ? passedGhostLines : sharedGhosts.Cloned;
            init
            {
                passedGhostLines = value;
                sharedGhosts = null;
                ghostChunks = null;
            }
        }

        internal IReadOnlyList<Polyline>? SharedGhostLines
        {
            get => sharedGhosts?.Shared;
            init
            {
                sharedGhosts = value is null ? null : new SharedGhosts(value);
                ghostChunks = null;
            }
        }

        internal DiffScene.ChunkedRender<(int Source, bool A, Guid Id)>? BaseRender
        {
            get => baseRender;
            init { baseRender = value; cleanFilteredChunks = null; }
        }

        internal HashSet<(int Source, bool A, Guid Id)>? DirtyKeys
        {
            get => dirtyKeys;
            init { dirtyKeys = value; cleanFilteredChunks = null; }
        }

        internal HashSet<int>? DirtyChunks
        {
            get => dirtyChunks;
            init { dirtyChunks = value; cleanFilteredChunks = null; }
        }

        internal bool Fading { get; init; }

        public bool Equals(Scene? other) =>
            other is not null &&
            EqualityComparer<IReadOnlyList<Drawn>>.Default.Equals(items, other.items) &&
            EqualityComparer<IReadOnlyList<Polyline>>.Default.Equals(GhostLines, other.GhostLines) &&
            EqualityComparer<IReadOnlyList<DiffScene.Item>>.Default.Equals(GhostThin, other.GhostThin) &&
            Box.Equals(other.Box) &&
            EqualityComparer<RhinoDoc?>.Default.Equals(Doc, other.Doc);

        public override int GetHashCode() =>
            HashCode.Combine(items, GhostLines, GhostThin, Box, Doc);

        private static IReadOnlyList<Polyline> ClonePolylines(IReadOnlyList<Polyline> src)
        {
            if (src.Count == 0) return [];
            var copy = new Polyline[src.Count];
            for (int i = 0; i < src.Count; i++) copy[i] = new Polyline(src[i]);
            return copy;
        }

        /// <summary>The bold row's items, cached with the rest: what the isolate wash draws on top each frame.</summary>
        public IReadOnlyList<Drawn> Bold => bold ??= [.. items.Where(i => i.Bold)];

        /// <summary>The shaded items (Brep, Mesh, SubD in Added/Modified/Removed), cached for DrawViewportMeshes.</summary>
        public IReadOnlyList<Drawn> Shaded => shaded ??= [.. items.Where(i => i.Item.HasFaces && i.Item.Status is SceneStatus.Added or SceneStatus.Modified or SceneStatus.Removed)];

        private DiffScene.ChunkedRender? GetBoldRender()
        {
            if (boldRender is not null) return boldRender;
            if (Bold.Count == 0) return null;
            var raw = new DiffScene.Item[Bold.Count];
            for (int i = 0; i < Bold.Count; i++) raw[i] = Bold[i].Item;
            return boldRender = DiffScene.ChunkedRender.Build(raw);
        }

        private DiffScene.RenderChunk? GetEffectiveChunk(int i)
        {
            var baseRender = BaseRender!;
            if (DirtyChunks is null || !DirtyChunks.Contains(i)) return baseRender.Chunks[i];
            cleanFilteredChunks ??= new Dictionary<int, DiffScene.RenderChunk?>(DirtyChunks.Count);
            if (!cleanFilteredChunks.TryGetValue(i, out var filtered))
                cleanFilteredChunks[i] = filtered = baseRender.BuildFilteredChunk(i, DirtyKeys!);
            return filtered;
        }

        internal void DrawMeshes(global::Rhino.Display.DisplayPipeline display)
        {
            if (BaseRender is { } br)
            {
                for (int i = 0; i < br.Chunks.Count; i++)
                {
                    if (display.InterruptDrawing()) return;
                    var chunk = GetEffectiveChunk(i);
                    if (chunk is null) continue;
                    if (chunk.Status is not (SceneStatus.Added or SceneStatus.Modified or SceneStatus.Removed)) continue;
                    chunk.DrawShaded(display, DiffScene.ColorOf(chunk.Status),
                        Fading ? 0.94 : chunk.Status == SceneStatus.Removed ? 0.75 : 0.6);
                }
            }
            else
            {
                foreach (var d in Shaded)
                {
                    if (display.InterruptDrawing()) return;
                    if (!d.Bold)
                        DiffScene.DrawShaded(display, d.Item, DiffScene.ColorOf(d.Item.Status),
                            d.Faded ? 0.94 : d.Item.Status == SceneStatus.Removed ? 0.75 : 0.6);
                }
            }
            if (GetBoldRender() is { } boldR)
            {
                for (int i = 0; i < boldR.Chunks.Count; i++)
                {
                    if (display.InterruptDrawing()) return;
                    var chunk = boldR.Chunks[i];
                    if (chunk.Status is not (SceneStatus.Added or SceneStatus.Modified or SceneStatus.Removed)) continue;
                    chunk.DrawShaded(display, DiffScene.ColorOf(chunk.Status), chunk.Status == SceneStatus.Removed ? 0.75 : 0.45);
                }
            }
        }

        internal void DrawWires(global::Rhino.Display.DisplayPipeline display, int boldWidth, int fadedAlpha)
        {
            if (GetBoldRender() is { } boldR)
            {
                for (int i = 0; i < boldR.Chunks.Count; i++)
                {
                    if (display.InterruptDrawing()) return;
                    var chunk = boldR.Chunks[i];
                    chunk.DrawWires(display, DiffScene.ColorOf(chunk.Status), boldWidth, isBold: true);
                }
            }
            if (BaseRender is { } br)
            {
                for (int i = 0; i < br.Chunks.Count; i++)
                {
                    if (display.InterruptDrawing()) return;
                    var chunk = GetEffectiveChunk(i);
                    if (chunk is null) continue;
                    var color = DiffScene.ColorOf(chunk.Status);
                    if (Fading) color = Color.FromArgb(fadedAlpha, color);
                    chunk.DrawWires(display, color, chunk.Status == SceneStatus.Unchanged ? 1 : 2, isBold: false);
                }
            }
            else
            {
                foreach (var d in items)
                {
                    if (display.InterruptDrawing()) return;
                    if (d.Bold) continue;
                    var color = DiffScene.ColorOf(d.Item.Status);
                    if (d.Faded) color = Color.FromArgb(fadedAlpha, color);
                    DiffScene.DrawWires(display, d.Item, color, d.Item.Status == SceneStatus.Unchanged ? 1 : 2);
                }
            }
            var ghost = Color.FromArgb(210, DiffScene.Removed);
            if (GhostThin.Count > 0)
            {
                if (display.InterruptDrawing()) return;
                DiffScene.DrawVisibleItemsWires(display, GhostThin, Color.FromArgb(140, ghost), 1);
            }
            var drawGhostLines = SharedGhostLines ?? passedGhostLines;
            if (drawGhostLines.Count > 0)
            {
                if (display.InterruptDrawing()) return;
                ghostChunks ??= DiffScene.ChunkPolylines(drawGhostLines);
                DiffScene.DrawGhostLines(display, drawGhostLines, ghostChunks, ghost);
            }
        }

        internal void DrawBoldOverlay(global::Rhino.Display.DisplayPipeline display)
        {
            if (GetBoldRender() is { } boldR)
            {
                for (int i = 0; i < boldR.Chunks.Count; i++)
                {
                    if (display.InterruptDrawing()) return;
                    var chunk = boldR.Chunks[i];
                    var color = DiffScene.ColorOf(chunk.Status);
                    if (chunk.Status is SceneStatus.Added or SceneStatus.Modified or SceneStatus.Removed)
                        chunk.DrawShaded(display, color, chunk.Status == SceneStatus.Removed ? 0.75 : 0.45);
                    chunk.DrawWires(display, color, 3, isBold: true);
                }
            }
            var drawGhostLines = SharedGhostLines ?? passedGhostLines;
            if (drawGhostLines.Count > 0)
            {
                if (display.InterruptDrawing()) return;
                ghostChunks ??= DiffScene.ChunkPolylines(drawGhostLines);
                DiffScene.DrawGhostLines(display, drawGhostLines, ghostChunks, Color.FromArgb(210, DiffScene.Removed));
            }
        }
    }

    private readonly record struct BaseItem(DiffScene.Item Item, (int Source, bool A, Guid Id) Key);
    private sealed record BaseScene(IReadOnlyList<BaseItem> Items, BoundingBox Box, DiffScene.ChunkedRender<(int Source, bool A, Guid Id)> Render);

    private Scene? scene;
    private (int Revision, object? Shown, global::Rhino.UnitSystem? Units, RhinoDoc? Doc, bool Latest) sceneKey;
    private (object? Shown, int StructureRevision, bool ShowUnchanged, global::Rhino.UnitSystem? Units, RhinoDoc? Doc) baseSceneKey;
    private BaseScene? baseScene;
    private (DiffRun Run, int FilterRevision, DiffRun Subset)? subsetCache;
    private (Review? Review, global::Rhino.UnitSystem? Units) itemsKey;
    private readonly Dictionary<ReviewRow, List<DiffScene.Item>> rowItems = new(ReferenceEqualityComparer.Instance);
    private (DiffRun Run, global::Rhino.UnitSystem? Units, List<DiffScene.Item> Items)? unchangedItems;

    /// <summary>How many times the preview's drawing was built: for tests that it isn't per frame.</summary>
    public int SceneBuilds { get; private set; }

    /// <summary>A test seam: run while a scene is prepared, before it is published, to make the preparation fail.</summary>
    internal static Action? ScenePreparation;

    /// <summary>The units the drawing is converted to: the document's (A's without one). Every cache of items is keyed by them.</summary>
    private global::Rhino.UnitSystem? SceneUnits => sceneDoc?.ModelUnitSystem;

    private static SceneStatus StatusOf(ReviewRow row) => row.Status switch
    {
        ReviewStatus.Added => SceneStatus.Added,
        ReviewStatus.Removed => SceneStatus.Removed,
        ReviewStatus.Event => SceneStatus.Event,
        _ => SceneStatus.Modified,
    };

    /// <summary>
    /// A row's items for what it shows (<see cref="PanelState.ShownObjects"/>, the one place that decides it): drawing, the
    /// bold overlay, the isolate wash, Zoom and Focus all draw these. Built from the shown pairs themselves, so each item
    /// belongs to its own pair and side: with GUIDs crossed between A and B, a hidden pair's geometry is never drawn
    /// (review round 3, item 1). All of a row's objects shown: its cached items.
    /// </summary>
    private List<DiffScene.Item> ShownItems(ReviewRow row)
    {
        var shown = State.ShownObjects(row);
        if (shown.Count == 0) return [];
        if (ReferenceEquals(shown, row.Objects) || shown.Count == row.Objects.Count) return ItemsOf(row);
        // Only a diff's rows show part of their objects (a tally's show all or none).
        return Run is { } run ? DiffScene.Of(run, shown, StatusOf(row), ghost: row.Events.Count == 0, sceneDoc) : [];
    }

    /// <summary>
    /// A row's objects in the status colours, B's (A's for removed ones) and A's ghost of a modified one; kept per review
    /// and per output units, so the same result solved in a document in other units draws at its scale (review round 1, item 4).
    /// </summary>
    private List<DiffScene.Item> ItemsOf(ReviewRow row)
    {
        var key = (State.Review, SceneUnits);
        if (itemsKey != key)
        {
            rowItems.Clear();
            itemsKey = key;
        }
        if (rowItems.TryGetValue(row, out var known)) return known;
        List<DiffScene.Item> items = Tally is { } t ? t.Of(row, sceneDoc)
            // A table event's objects are drawn as they are: no ghost.
            : Run is { } run ? DiffScene.Of(run, row.Objects, StatusOf(row), ghost: row.Events.Count == 0, sceneDoc)
            : [];
        return rowItems[row] = items;
    }

    /// <summary>
    /// The preview's drawing, built again only when what the panel shows changed (<see cref="PanelState.Revision"/>), the
    /// result, the output units or the document did, or which component isolated last: the focused row bold first (unless
    /// it shows nothing or is collapsed away), then every row drawn (<see cref="PanelState.Drawn"/>), Objects before Model
    /// so an object is drawn in its own change's colour, then the unchanged objects when the Unchanged chip is on. Each
    /// object is drawn by one row: a row's batch claims its objects (by source, side and id) and draws every item of them,
    /// so a block instance keeps every member. While this component isolates, all but the bold row is faded. The scene and
    /// its key are published together, only once it is built (review round 3, item 2).
    /// </summary>
    public Scene CurrentScene
    {
        get
        {
            bool latest = ReferenceEquals(Isolation.Latest, this);
            var key = (State.Revision, (object?)Run ?? Tally, SceneUnits, sceneDoc, latest);
            if (scene is not null && sceneKey == key) return scene;
            var built = Build(latest);
            SceneBuilds++;
            (scene, sceneKey) = (built, key);
            return built;
        }
    }

    private BaseScene GetBaseScene()
    {
        var key = ((object?)Run ?? Tally, State.StructureRevision, State.ShowUnchanged, SceneUnits, sceneDoc);
        if (baseScene is not null && baseSceneKey == key) return baseScene;
        var items = new List<BaseItem>();
        var box = BoundingBox.Empty;
        var claimed = new HashSet<(int Source, bool A, Guid Id)>();
        var mine = new HashSet<(int Source, bool A, Guid Id)>();
        void Batch(IReadOnlyList<DiffScene.Item> batch, int source)
        {
            mine.Clear();
            for (int i = 0; i < batch.Count; i++)
            {
                var item = batch[i];
                var k = (source, item.Status is SceneStatus.Removed or SceneStatus.Previous, item.Id);
                if (claimed.Contains(k)) continue;
                mine.Add(k);
                if (item.Status == SceneStatus.Previous) continue;
                items.Add(new BaseItem(item, k));
                box.Union(item.Box);
            }
            claimed.UnionWith(mine);
        }
        var drawn = State.Drawn;
        for (int i = 0; i < drawn.Count; i++)
            if (drawn[i].Section != ReviewSection.Model) Batch(ShownItems(drawn[i]), drawn[i].Part ?? -1);
        for (int i = 0; i < drawn.Count; i++)
            if (drawn[i].Section == ReviewSection.Model) Batch(ShownItems(drawn[i]), drawn[i].Part ?? -1);
        if (State.ShowUnchanged && Run is { } run)
        {
            if (unchangedItems is not { } u || !ReferenceEquals(u.Run, run) || u.Units != SceneUnits)
                unchangedItems = u = (run, SceneUnits, DiffScene.Unchanged(run, sceneDoc));
            Batch(State.LayerFilter is { } path
                ? u.Items.Where(i => DiffIndex.IsUnder(run.LayerOfB(i.Id), path)).ToList() : u.Items, -1);
        }
        var render = DiffScene.ChunkedRender<(int Source, bool A, Guid Id)>.Build(items, static b => b.Item, static b => b.Key);
        var built = new BaseScene(items, box, render);
        (baseScene, baseSceneKey) = (built, key);
        return built;
    }

    private Scene Build(bool latest)
    {
        if (Run is null && Tally is null) return new Scene([], [], [], BoundingBox.Empty, sceneDoc);
        ScenePreparation?.Invoke();
        var baseResult = GetBaseScene();
        // The focused row bold, unless it shows nothing or is collapsed away (review round 1, item 5).
        var bold = State.Focused;
        if (bold is not null && !State.IsDrawn(bold)) bold = null;
        bool fading = latest && State.Isolating && bold is not null;
        if (bold is null)
        {
            var all = new List<Drawn>(baseResult.Items.Count);
            for (int i = 0; i < baseResult.Items.Count; i++)
                all.Add(new Drawn(baseResult.Items[i].Item, false, false));
            return new Scene(all, [], [], baseResult.Box, sceneDoc) { BaseRender = baseResult.Render };
        }

        var boldBatch = ShownItems(bold);
        int boldSource = bold.Part ?? -1;
        var boldClaimed = new HashSet<(int Source, bool A, Guid Id)>(boldBatch.Count);
        var items = new List<Drawn>(baseResult.Items.Count + boldBatch.Count);
        var lines = new List<Polyline>();
        var thin = new List<DiffScene.Item>();
        var box = baseResult.Box;
        for (int i = 0; i < boldBatch.Count; i++)
        {
            var item = boldBatch[i];
            var k = (boldSource, item.Status is SceneStatus.Removed or SceneStatus.Previous, item.Id);
            boldClaimed.Add(k);
            if (item.Status == SceneStatus.Previous)
            {
                // A's version of the bold row's modified objects: dashed where it has an outline, thin where not.
                var outline = DiffScene.OutlineShared(item);
                if (outline.Count == 0) thin.Add(item);
                else lines.AddRange(outline);
                box.Union(item.Box);
            }
            else
            {
                items.Add(new Drawn(item, true, false));
                box.Union(item.Box);
            }
        }
        for (int i = 0; i < baseResult.Items.Count; i++)
        {
            var b = baseResult.Items[i];
            if (!boldClaimed.Contains(b.Key))
                items.Add(new Drawn(b.Item, false, fading));
        }
        var dirtyChunks = baseResult.Render.CollectAffectedChunks(boldClaimed);
        return new Scene(items, [], thin, box, sceneDoc)
        {
            SharedGhostLines = lines,
            BaseRender = baseResult.Render,
            DirtyKeys = dirtyChunks is null ? null : boldClaimed,
            DirtyChunks = dirtyChunks,
            Fading = fading,
        };
    }

    // ---- Actions from the panel. Each expires only this component, or only redraws the canvas. ----
    // Resizing and Compact are recorded for undo and mark the file modified. Tab, chips, focus and scrolling are view
    // state, like a GH Panel's scroll: saved with the next save, deliberately without making the file dirty.

    public void Focus(ReviewRow? row)
    {
        if (ReferenceEquals(row, State.Focused)) return;
        State.Focus(row);
        Status = null;
        Changed(expire: true);
    }

    public void Move(int delta)
    {
        var before = State.Focused;
        if (!ReferenceEquals(before, State.Move(delta)))
        {
            Status = null;
            Changed(expire: true);
        }
    }

    public void ToggleFilter(RowFilter filter)
    {
        State.ToggleFilter(filter);
        // The chips decide what Changes passes on.
        Changed(expire: true);
    }

    public void SetTab(ReviewTab tab)
    {
        State.Tab = tab;
        Changed(expire: false);
    }

    /// <summary>
    /// By change or By object: view state, saved. The focus moves to the row in the new grouping that holds its first object
    /// (<see cref="PanelState.Grouping"/>); only when that changes what Focus outputs does the switch expire this component,
    /// as a focus click does (review round 1, item 6).
    /// </summary>
    public void SetGrouping(ObjectGrouping grouping)
    {
        var before = State.Focused is { } b ? State.ShownObjects(b) : null;
        State.Grouping = grouping;
        var after = State.Focused is { } a ? State.ShownObjects(a) : null;
        Changed(expire: !(before is null ? after is null : after is not null && before.SequenceEqual(after)));
        RedrawViews();
    }

    /// <summary>Collapses or expands a section or sub-group: the list and the viewport follow, Changes doesn't.</summary>
    public void ToggleSection(string key)
    {
        State.ToggleCollapsed(key);
        Changed(expire: false);
        RedrawViews();
    }

    public void ToggleChildren(ReviewRow row)
    {
        State.ToggleExpanded(row);
        Changed(expire: false);
        // A child shows only while its parent is expanded: the bold row and the wash follow (review round 4, item 2).
        RedrawViews();
    }

    /// <summary>
    /// Isolates a row: drawn bold, everything else faded (not hidden); the row is focused, so Focus carries it. The
    /// isolated row again, or null (Esc), exits. Transient: never saved.
    /// </summary>
    public void Isolate(ReviewRow? row)
    {
        var before = State.Focused;
        if (!State.Isolate(row))
        {
            // Nothing shown to isolate: a document change, or everything hidden by the chips.
            Status = "Nothing to isolate: this row has no geometry shown (a document change, or hidden by the chips).";
            Changed(expire: false);
            return;
        }
        Status = null;
        if (State.Isolating) Isolation.Isolated(this);
        Changed(expire: !ReferenceEquals(before, State.Focused));
        RedrawViews();
    }

    /// <summary>The Unchanged chip: draws the unchanged objects as slate context, or not. View state, saved; Changes doesn't change.</summary>
    public void ToggleUnchanged()
    {
        State.ShowUnchanged = !State.ShowUnchanged;
        Changed(expire: false);
        RedrawViews();
    }

    /// <summary>Drills into a layer in the panel (or clears the filter when null); updates the list and viewport without re-diffing.</summary>
    public void SetLayerFilter(string? layerPath)
    {
        var before = State.Focused is { } b ? State.ShownObjects(b) : [];
        int filter = State.FilterRevision;
        State.SetLayerFilter(layerPath);
        var after = State.Focused is { } a ? State.ShownObjects(a) : [];
        bool changed = !before.SequenceEqual(after);
        if (changed)
        {
            focusBox = BoundingBox.Empty;
            AddFocus(State.Focused is { } row ? ShownItems(row) : []);
            if (after.Count == 0) StopIsolating();
        }
        Changed(expire: changed || filter != State.FilterRevision);
        RedrawViews();
    }

    /// <summary>Toggles comparing an unconnected B against the open Rhino document live.</summary>
    public void ToggleCompareWithOpenDoc() => SetCompareWithOpenDoc(!CompareWithOpenDoc);

    /// <summary>Enables or disables comparing an unconnected B against the open Rhino document live. Undoable.</summary>
    public void SetCompareWithOpenDoc(bool enabled)
    {
        if (CompareWithOpenDoc == enabled) return;
        RecordUndoEvent(enabled ? "Compare with open doc" : "Stop comparing with open doc");
        CompareWithOpenDoc = enabled;
        revision++;
        Changed(expire: true);
    }

    /// <summary>Cancels an active background diff.</summary>
    public void CancelDiff()
    {
        resumeOnLoad = false;
        CancelActiveJob();
        inProgress = false;
        Message = "Cancelled";
        global::Grasshopper.Instances.InvalidateCanvas();
    }

    /// <summary>The preview follows the panel without a solve: redraw the Rhino views.</summary>
    private void RedrawViews() => (OnPingDocument()?.RhinoDocument ?? RhinoDoc.ActiveDoc)?.Views.Redraw();

    private void Changed(bool expire)
    {
        if (expire && OnPingDocument() is not null) ExpireSolution(true);
        else global::Grasshopper.Instances.InvalidateCanvas();
    }

    /// <summary>Zooms the active Rhino view to the focused row, with some room around it. False when it has nothing to draw.</summary>
    public bool ZoomToFocus()
    {
        var doc = BDocument ?? SnapshotSource.OpenDocument(this);
        if (!focusBox.IsValid || doc?.Views.ActiveView is not { } view)
        {
            Status = State.Focused is null ? null : "Nothing to zoom to: the focused row has no geometry to draw.";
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
        if (Run is null || State.Focused is not { } row) return 0;
        if (BDocument is not { } doc)
        {
            Status = "B is a file, so there is nothing in the document to select.";
            global::Grasshopper.Instances.InvalidateCanvas();
            return 0;
        }
        doc.Objects.UnselectAll();
        var inB = State.ShownObjects(row).Select(p => p.B).OfType<Guid>().Distinct().ToList();
        int onlyInA = State.ShownObjects(row).Count(p => p.B is null);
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
    public bool Watching => watched.Count > 0;

    private void Watch(DiffRun? run) =>
        WatchDocuments(run is null ? [] : run.B.LiveOrigins.Select(o => o.Document).Concat(run.B.DocumentSerialNumber is uint sn ? [sn] : []));

    /// <summary>
    /// The live documents a tally's whole and parts were copied from (v3b review, item 5): a tally is stale when any of
    /// them changes, as a diff is when its live B does.
    /// </summary>
    private static IEnumerable<uint> LiveSources(TallyRun t) => t.LiveOrigins.Select(o => o.Document).Distinct();

    /// <summary>Listens to what is shown: the diff's live B, the tally's live sources, or nothing.</summary>
    private void Rewatch()
    {
        if (Run is { } run) Watch(run);
        else WatchDocuments(Tally is { } t ? LiveSources(t) : []);
    }

    private void WatchDocuments(IEnumerable<uint> serials)
    {
        // An unloaded or closing definition listens to nothing, even when forced to solve; loading it watches again.
        var set = OnPingDocument()?.Context is GH_DocumentContext.Unloaded or GH_DocumentContext.Close ? [] : serials.ToHashSet();
        if (set.SetEquals(watched)) return;
        watched.Clear();
        watched.UnionWith(set);
        if (watched.Count > 0 && !subscribed)
        {
            DocumentChanges.Start();
            DocumentChanges.Changed += OnDocumentChanged;
            DocumentChanges.Closed += OnDocumentChanged;
            RhinoDoc.ActiveDocumentChanged += OnActiveDocumentChanged;
            subscribed = true;
        }
        else if (watched.Count == 0 && subscribed)
        {
            DocumentChanges.Changed -= OnDocumentChanged;
            DocumentChanges.Closed -= OnDocumentChanged;
            RhinoDoc.ActiveDocumentChanged -= OnActiveDocumentChanged;
            subscribed = false;
        }
    }

    /// <summary>
    /// The tally's staleness as of the solution's start, judged as a live B's is: a live source whose document changed or
    /// closed since it was copied, or a solution with no start record for this component, is stale.
    /// </summary>
    private bool TallyStaleAtStart(TallyRun t)
    {
        // Every live origin of the whole and of each part, a Model merged from several documents included (round 2, item 1).
        var live = t.LiveOrigins;
        if (live.Count == 0) return false;
        if (!InRecordedSolution) return true;
        if (start is not { } moment) return t.OutOfDate;
        return live.Any(o => moment.Outdates(o.Document, o.Version));
    }

    /// <summary>Another document is the open one: a live B's card turns STALE at once (it reads it live), and a True Pass expires.</summary>
    private void OnActiveDocumentChanged(object? sender, DocumentEventArgs e)
    {
        SwitchesHeard++;
        global::Grasshopper.Instances.InvalidateCanvas();
        ExpireIfStale();
    }

    /// <summary>How many active-document switches this component reacted to: for tests.</summary>
    internal int SwitchesHeard { get; private set; }

    /// <summary>
    /// B's document changed or closed after the diff: redraw the panel (it reads <see cref="Stale"/> live) and expire
    /// this component, so Pass turns False on the next solution, whichever triggers it, even when the snapshot upstream is
    /// held back.
    /// </summary>
    private void OnDocumentChanged(RhinoDoc doc)
    {
        if (!watched.Contains(doc.RuntimeSerialNumber)) return;
        global::Grasshopper.Instances.InvalidateCanvas();
        ExpireIfStale();
    }

    /// <summary>
    /// When the last solve output a True Pass that no longer holds, expires this component and asks for a solution.
    /// <para>
    /// Evaluation order: Pass describes the model as it was when the solution that computed it started. Model Diff never
    /// changes its outputs during a solution: a change heard while one runs (a component editing the model, say) is
    /// picked up by the next solution, which this schedules. Outside a solution it expires at once, so any solution
    /// that follows, whatever triggers it, recomputes Pass. Pending callbacks are coalesced, and each one checks again
    /// that this component is still in that document, still unlocked, and still shows a True Pass that no longer holds.
    /// </para>
    /// <para>
    /// The solution it asks for waits <see cref="SnapshotSource.RefreshDelay"/>, the live snapshot's debounce:
    /// Grasshopper runs a schedule at its shortest delay, so a shorter one here would rebuild a live diff upstream on
    /// every keystroke of an edit. With B the open document itself, it asks for none: its own snapshot source refreshes
    /// once edits pause, and any solution before that recomputes Pass at its start.
    /// </para>
    /// </summary>
    private void ExpireIfStale()
    {
        if (!lastPass || !Stale || Locked || OnPingDocument() is not { } doc || !InContext(doc)) return;
        if (!Solving(doc))
        {
            ExpireSolution(false);
            if (!liveB) doc.ScheduleSolution(SnapshotSource.RefreshDelay);
            return;
        }
        if (liveB || expiryPending) return;
        expiryPending = true;
        doc.ScheduleSolution(SnapshotSource.RefreshDelay, scheduled =>
        {
            expiryPending = false;
            if (!ReferenceEquals(OnPingDocument(), scheduled) || Solving(scheduled) || !InContext(scheduled)) return;
            if (lastPass && Stale && !Locked) ExpireSolution(false);
        });
    }

    private bool expiryPending, followUpPending;

    /// <summary>How many follow-up solutions this component asked for: for tests of the bound.</summary>
    internal int FollowUps { get; private set; }

    /// <summary>
    /// A solution after this one, to diff again once the solution start includes the change. Not from a solve that this
    /// component's own follow-up started: at most one follow-up in a row.
    /// </summary>
    private void FollowUp(GH_Document doc)
    {
        if (followUpPending || fromFollowUp) return;
        FollowUps++;
        followUpPending = true;
        doc.ScheduleSolution(SnapshotSource.RefreshDelay, scheduled =>
        {
            followUpPending = false;
            if (!ReferenceEquals(OnPingDocument(), scheduled) || Locked || !InContext(scheduled)) return;
            followUpExpired = true;
            ExpireSolution(false);
        });
    }

    private static bool InContext(GH_Document doc) => doc.Context is not (GH_DocumentContext.Unloaded or GH_DocumentContext.Close);

    private static bool Solving(GH_Document doc) => doc.SolutionState == GH_ProcessStep.Process;

    /// <summary>
    /// The top-level solution start, before any object is computed: capture the documents' state that Pass is judged
    /// against in this solution, and preflight the cached result. If a True Pass describes a model that has changed or
    /// closed since (even unheard, a document disposed without a close event), or another document is now the open one
    /// that a live B reads, or a file A or B read has another version now, expire this component and its downstream,
    /// so this very solution recomputes before anything reads it. Never during a solution in progress.
    /// </summary>
    protected override void SolutionStarted(GH_Document document)
    {
        start = DocumentChanges.Capture();
        startOpen = SnapshotSource.OpenDocument(this)?.RuntimeSerialNumber;
        bool filesChanged = sources.Preflight();
        if (Locked) return;
        // A file read last time changed (or came back): even with no result shown, so a missing file is read again.
        // A different solution can preempt a scheduled completion in Grasshopper.
        // Consume the pending result in that solution too.
        bool ready;
        lock (jobGate) ready = job?.Result is not null;
        if (ready || filesChanged || (lastPass && Run is { } run && StaleAtStart(run)) || (lastPass && Tally is { } t && TallyStaleAtStart(t))) ExpireSolution(false);
    }

    /// <summary>Pasted into another definition: the old one's solution-start record and pending callbacks don't apply.</summary>
    protected override void DocumentMoved()
    {
        start = null;
        startOpen = null;
        expiryPending = followUpPending = false;
        followUpExpired = fromFollowUp = false;
        CancelActiveJob();
        sources.Moved();
        Rewatch();
    }

    public override void RemovedFromDocument(GH_Document document)
    {
        CancelActiveJob();
        (Attributes as ReviewAttributes)?.Disarm();
        Watch(null);
        sources.Removed();
        ClearCaches();
        base.RemovedFromDocument(document);
    }

    public override void DocumentContextChanged(GH_Document document, GH_DocumentContext context)
    {
        sources.ContextChanged(context);
        if (context is GH_DocumentContext.Close or GH_DocumentContext.Unloaded)
        {
            lock (jobGate) resumeOnLoad |= job is not null && context == GH_DocumentContext.Unloaded;
            CancelActiveJob();
            Watch(null);
        }
        else if (context == GH_DocumentContext.Loaded && resumeOnLoad && !Locked)
        {
            resumeOnLoad = false;
            ExpireSolution(false);
            document.ScheduleSolution(1);
        }
        else if (context == GH_DocumentContext.Loaded && (Run is not null || Tally is not null))
        {
            // Edits (or a close) while this definition was in the background weren't heard: check now.
            Rewatch();
            global::Grasshopper.Instances.InvalidateCanvas();
            ExpireIfStale();
        }
        base.DocumentContextChanged(document, context);
    }

    // ---- Preview: every row shown, the focused (or isolated) row bold; nothing when the component's preview is off. ----

    public override bool IsPreviewCapable => true;

    public override BoundingBox ClippingBox => Hidden ? BoundingBox.Empty : CurrentScene.Box;

    /// <summary>The faded alpha while isolating: about 12 %.</summary>
    private const int FadedAlpha = 30;

    public override void DrawViewportMeshes(IGH_PreviewArgs args)
    {
        if (Hidden || args?.Display is null) return;
        CurrentScene.DrawMeshes(args.Display);
    }

    // ---- Isolation: view state, and the wash a pure function of it, checked every frame (review round 3). ----

    /// <summary>
    /// Another component isolated: this one stops isolating (its tag goes). The only way an isolation ends besides Esc and
    /// a second double-click; everything else just stops the wash from painting while it doesn't hold.
    /// </summary>
    internal void StopIsolating()
    {
        if (!State.Isolating) return;
        State.Isolate(null);
        revision++;
        global::Grasshopper.Instances.InvalidateCanvas();
    }

    /// <summary>
    /// The isolation can draw: this component is the latest isolator, is in a definition that isn't closing or unloaded,
    /// is isolating, and the cached scene holds a bold item for the focused row (built from what it shows). The panel shows
    /// the "isolated" tag only then, so it never claims an isolation that can't draw.
    /// </summary>
    internal bool IsolationDraws =>
        State.Isolating && ReferenceEquals(Isolation.Latest, this)
        && OnPingDocument() is { Context: not (GH_DocumentContext.Close or GH_DocumentContext.Unloaded) }
        && CurrentScene.Bold.Count > 0;

    /// <summary>
    /// The isolate wash's drawing for <paramref name="doc"/>'s <paramref name="viewport"/> this frame, or null when it
    /// doesn't paint. All must hold: <see cref="IsolationDraws"/>; Grasshopper drew this component's preview in that
    /// viewport this frame (it decides: a hidden or disabled component, a disabled definition, a closed editor or the
    /// preview off draw nothing, and so no wash); and <paramref name="doc"/> is the scene's document, still alive.
    /// Nothing is cleared when one stops holding: the wash comes back when it holds again.
    /// </summary>
    internal Scene? WashFor(RhinoDoc? doc, Guid viewport)
    {
        if (!Isolation.Previewed(viewport) || !IsolationDraws) return null;
        var scene = CurrentScene;
        if (doc is null || !ReferenceEquals(doc, scene.Doc) || RhinoDoc.FromRuntimeSerialNumber(doc.RuntimeSerialNumber) is null) return null;
        return scene;
    }

    /// <summary>The bold row in full colour, for the wash to draw on top: shaded, bold, and A's dashed ghost.</summary>
    internal static void DrawBold(global::Rhino.Display.DisplayPipeline display, Scene scene) =>
        scene.DrawBoldOverlay(display);

    public override void DrawViewportWires(IGH_PreviewArgs args)
    {
        if (Hidden || args is null) return;
        // Grasshopper drew this preview in this viewport this frame: the isolate wash may paint there (review round 4).
        if (args.Viewport is { } viewport) Isolation.PreviewDrawn(this, viewport.Id);
        if (args.Display is null) return;
        CurrentScene.DrawWires(args.Display, Attributes.Selected ? 4 : 3, FadedAlpha);
    }

    // ---- The menu: Compact. ----

    public override void AppendAdditionalMenuItems(System.Windows.Forms.ToolStripDropDown menu)
    {
        base.AppendAdditionalMenuItems(menu);
        Menu_AppendItem(menu, "Compare with open doc", (_, _) => SetCompareWithOpenDoc(!CompareWithOpenDoc), true, CompareWithOpenDoc);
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

    // ---- Saved with the .gh file: chips, tab, focus, size, Compact, By change / By object and the Unchanged chip. ----

    private const string Chunk = "DittoReview";

    /// <summary>
    /// The saved state's format. 1 and 2 (never released) also stored ticks; their tick items are ignored on read, and the
    /// rest (size, tab, chips, focus, Compact) loads as before. 4 (0.3.0-beta.3) adds Grouping and Unchanged; a format 3
    /// chunk reads them as By change and off. 5 adds LiveB (explicit opt-in to compare unconnected B with the open doc).
    /// </summary>
    public const int SavedVersion = 5;

    public override bool Write(GH_IWriter writer)
    {
        var chunk = writer.CreateChunk(Chunk);
        chunk.SetInt32("Version", SavedVersion);
        chunk.SetSingle("Width", PanelSize.Width);
        chunk.SetSingle("Height", PanelSize.Height);
        chunk.SetInt32("Tab", (int)State.Tab);
        chunk.SetBoolean("Compact", Compact);
        chunk.SetString("Hidden", string.Join(",", State.Hidden.Order()));
        if (State.FocusKey is { } focus) chunk.SetString("Focus", focus);
        chunk.SetInt32("Grouping", (int)State.Grouping);
        chunk.SetBoolean("Unchanged", State.ShowUnchanged);
        chunk.SetBoolean("LiveB", CompareWithOpenDoc);
        return base.Write(writer);
    }

    public override bool Read(GH_IReader reader)
    {
        var saved = SavedState.Read(reader.FindChunk(Chunk));
        PanelSize = saved.Size;
        Compact = saved.Compact;
        CompareWithOpenDoc = saved.CompareWithOpenDoc;
        State.Restore(saved.Hidden, saved.Tab, saved.Focus, saved.Grouping, saved.ShowUnchanged);
        Attributes?.ExpireLayout();
        return base.Read(reader);
    }
}

/// <summary>
/// Model Diff's saved state, read defensively: a missing, newer, older or corrupt chunk loads as defaults (or whatever of
/// it is sound) and never throws. Items are read by their stored type, and only the items actually in the chunk are
/// iterated, whatever count it claims. Items this build doesn't know (an older format's ticks) are ignored.
/// </summary>
public sealed record SavedState(SizeF Size, ReviewTab Tab, IReadOnlyList<RowFilter> Hidden, string? Focus)
{
    /// <summary>The small card instead of the full panel.</summary>
    public bool Compact { get; init; }

    /// <summary>The Objects section by change or by object (format 4); By change before.</summary>
    public ObjectGrouping Grouping { get; init; }

    /// <summary>The Unchanged chip: unchanged objects drawn as context (format 4); off before.</summary>
    public bool ShowUnchanged { get; init; }

    /// <summary>Explicit opt-in to compare an unconnected B with the open Rhino document live (format 5); off by default.</summary>
    public bool CompareWithOpenDoc { get; init; }

    public static SavedState Defaults => new(ModelDiffComponent.DefaultSize, ReviewTab.Changes, [], null);

    public static SavedState Read(GH_IReader? chunk)
    {
        if (chunk is null) return Defaults;
        try
        {
            var items = chunk.Items ?? [];
            GH_IO.Types.GH_Item? Find(string name) => items.FirstOrDefault(x => x is not null && x.Name == name && x.Index <= 0);
            float Single(string name, float fallback) => Find(name) is { Type: GH_IO.Types.GH_Types.gh_single } x && float.IsFinite(x._single) ? x._single : fallback;
            string? Text(string name) => Find(name) is { Type: GH_IO.Types.GH_Types.gh_string } x ? x._string : null;

            var size = new SizeF(Single("Width", ModelDiffComponent.DefaultSize.Width), Single("Height", ModelDiffComponent.DefaultSize.Height));
            var tab = Find("Tab") is { Type: GH_IO.Types.GH_Types.gh_int32 } t && Enum.IsDefined(typeof(ReviewTab), t._int32) ? (ReviewTab)t._int32 : ReviewTab.Changes;
            var hidden = (Text("Hidden") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(f => Enum.TryParse<RowFilter>(f, out var x) && Enum.IsDefined(x) ? x : (RowFilter?)null).OfType<RowFilter>().Distinct().ToList();
            string? focus = Text("Focus");
            bool compact = Find("Compact") is { Type: GH_IO.Types.GH_Types.gh_bool } c && c._bool;
            var grouping = Find("Grouping") is { Type: GH_IO.Types.GH_Types.gh_int32 } gr && Enum.IsDefined(typeof(ObjectGrouping), gr._int32) ? (ObjectGrouping)gr._int32 : ObjectGrouping.ByChange;
            bool unchanged = Find("Unchanged") is { Type: GH_IO.Types.GH_Types.gh_bool } u && u._bool;
            bool liveB = Find("LiveB") is { Type: GH_IO.Types.GH_Types.gh_bool } lb ? lb._bool
                : Find("LiveB") is null && Find("Version") is { Type: GH_IO.Types.GH_Types.gh_int32 } version
                    && version._int32 is >= 1 and < ModelDiffComponent.SavedVersion;
            return new SavedState(size, tab, hidden, focus) { Compact = compact, Grouping = grouping, ShowUnchanged = unchanged, CompareWithOpenDoc = liveB };
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return Defaults;
        }
    }
}
