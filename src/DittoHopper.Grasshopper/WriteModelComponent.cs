using System.Drawing;
using DittoHopper.Core;
using DittoHopper.Rhino;
using GH_IO.Serialization;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Types;
using Rhino;
using Rhino.FileIO;
using Rhino.Geometry;
using Model = DittoHopper.Rhino.Model;
using SceneStatus = DittoHopper.Rhino.DiffScene.Status;
using Part = DittoHopper.Grasshopper.ReviewPanel.Part;

namespace DittoHopper.Grasshopper;

/// <summary>
/// Write Model: writes each Model to its .3dm file, and its body is the review of each write. Per file it diffs the file
/// on disk (A) against the Model (B) and shows what the write will change: a new file, no change (skipped), or the
/// review's counts. A file's row expands into the full review panel. Nothing reaches disk until Write is pressed, Run is
/// True, or the opt-in auto-write is on, and never during a solution: the write happens on Rhino's UI thread after the
/// solution ends (see docs/design.md, Evaluation order for writes).
/// <para>
/// Skipping is decided by the exact fingerprint (<see cref="ModelFingerprint"/>), never by the tolerant review. A write
/// writes every temp file first and then swaps them in (<see cref="ModelWrite"/>); a file that changed on disk since the
/// review, is open in Rhino, has a lock file beside it or is held by another program is not written.
/// </para>
/// </summary>
public sealed class WriteModelComponent : DittoComponent, IReviewHost
{
    /// <summary>The panel's default and smallest size, in canvas units.</summary>
    public static readonly SizeF DefaultSize = new(466, 440), MinimumSize = new(320, 280);

    private readonly SnapshotSource disk;
    private SizeF size = DefaultSize;
    private int revision;
    private string pathText = "";
    private bool backup, hasGate;
    private int version = 8;
    private string gateKey = "";

    /// <summary>One target: its Model, path and plan, the review against the file on disk (when there is one), and its notes.</summary>
    public sealed record FileEntry(int Index, Model Model, string Path, FilePlan Plan, DiffRun? Run, Review? Review, IReadOnlyList<string> Notes, bool ReadUpstream)
    {
        /// <summary>The drive can't confirm file identity for the target or a source, so the upstream guard can't be confirmed.</summary>
        public bool IdentityUnconfirmed { get; init; }

        /// <summary>What an earlier, interrupted write left at this target (it isn't written until resolved); null when nothing.</summary>
        public ModelWrite.Leftover? Leftover { get; init; }
    }

    public WriteModelComponent()
        : base("Write Model", "Write",
            "Writes each Model to a .3dm file, and its body shows what each write will change against the file on disk: a new " +
            "file, no change (skipped, never rewritten), or the review's counts; click a file to open its full review. Nothing is " +
            "written until you press Write in the body, Run is True, or you turn on Write on every change (right-click). Writes go " +
            "through a temp file and a swap, after the solution ends.",
            WritePanel)
    {
        disk = new SnapshotSource(this);
    }

    public override Guid ComponentGuid => new("5b0f7e21-3c4a-4f6e-9a51-2d8c1b7e0a0d");
    public override GH_Exposure Exposure => GH_Exposure.primary;
    protected override ComponentIcon IconKind => ComponentIcon.WriteModel;

    public override void CreateAttributes() => m_attributes = new ReviewAttributes(this);

    protected override void RegisterInputParams(GH_InputParamManager p)
    {
        p.AddGenericParameter("Model", "Model", "The Models to write, one file each. Empty: nothing is written and nothing is deleted.", GH_ParamAccess.list);
        p[0].Optional = true;
        p.AddTextParameter("Path", "Path",
            "One .3dm path per Model, or one template for all, such as out/{Name}.3dm. Tokens: {File} (the Model's source file name), " +
            "{Name} (its name), {Index} (from 0); {{ and }} are braces. A relative path is relative to this Grasshopper file, which " +
            "must be saved. Missing folders are created on write.", GH_ParamAccess.list);
        p.AddGenericParameter("Settings", "Settings", "Optional Diff Settings for the review of each write. Empty: the defaults.", GH_ParamAccess.item);
        p[2].Optional = true;
        p.AddTextParameter("Scope", "Scope", "As in Model Diff: what you meant to change. " + LayerPatterns.Help.Replace("Empty: every layer.", "Empty: no scope."), GH_ParamAccess.list);
        p[3].Optional = true;
        p.AddTextParameter("Gate", "Gate",
            "Layers that must not change: if any file's review fails the gate, nothing is written (an issue set is all or nothing). " +
            LayerPatterns.Help.Replace("Empty: every layer.", "Empty: no gate."), GH_ParamAccess.list);
        p[4].Optional = true;
        p.AddBooleanParameter("Run", "Run",
            "True (a Button) writes the plan of that solution once it ends, if Write Model had no error in it.", GH_ParamAccess.item, false);
        p.AddBooleanParameter("Backup", "Backup", "True keeps the replaced file as name.bak.3dm (one generation). A write isn't on any undo stack.", GH_ParamAccess.item, false);
        p.AddIntegerParameter("Version", "Version", "The .3dm version to write: 8 (the default) or 7.", GH_ParamAccess.item, 8);
    }

    protected override void RegisterOutputParams(GH_OutputParamManager p)
    {
        p.AddGenericParameter("Result", "Result",
            "One diff per file: the file on disk (A) against the Model (B); null for a new file or an unchanged one. Connect to Diff Filter or Diff Preview.",
            GH_ParamAccess.list);
        p.AddTextParameter("Paths", "Paths", "The resolved full paths, one per Model.", GH_ParamAccess.list);
        p.AddBooleanParameter("Written", "Written", "Per file, whether the last write wrote it.", GH_ParamAccess.list);
    }

    // ---- State ----

    public IReadOnlyList<FileEntry> Files { get; private set; } = [];

    public WriteSummary Summary { get; private set; } = new([], false, false);

    /// <summary>The expanded file's chips, tab and focus: saved with the component.</summary>
    public PanelState State { get; } = new();

    /// <summary>Write on every change (opt-in) and its loop rules. Saved with the component.</summary>
    public AutoWritePolicy Auto { get; } = new();

    /// <summary>The disk reads this component makes; <see cref="SnapshotSource.Taken"/> counts them.</summary>
    public SnapshotSource Disk => disk;

    /// <summary>The expanded file's index, or null for the file list.</summary>
    public int? Expanded { get; private set; }

    /// <summary>The expanded file's path, kept across solves and saved, so the same file stays open.</summary>
    private string? expandedPath;

    /// <summary>The last action's note for the Write bar: what the last write did, or why it didn't.</summary>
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

    /// <summary>Per path: what the last write that included it did.</summary>
    private readonly Dictionary<string, string> outcomes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The files the last write wrote: the Written output.</summary>
    private readonly HashSet<string> written = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Files written by the last write, checked by the next plan: each should say no change.</summary>
    private readonly HashSet<string> verify = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>How many writes ran (each writes one or more files), and how many files they wrote: for tests.</summary>
    public int WriteRuns { get; private set; }
    public int FilesWritten { get; private set; }

    /// <summary>What a write would commit to: every file's plan, the version, the gate and Backup.</summary>
    public string PlanKey => string.Join("\n", Files.Select(f => f.Plan.Key)) + $"\n{version}|{backup}|{gateKey}";

    public bool Compact => false;

    SizeF IReviewHost.CompactPanelSize => ModelDiffComponent.CompactSize;

    public SizeF PanelSize
    {
        get => size;
        set => size = new SizeF(Clamp(value.Width, MinimumSize.Width, DefaultSize.Width), Clamp(value.Height, MinimumSize.Height, DefaultSize.Height));
    }

    private static float Clamp(float v, float min, float fallback) => float.IsFinite(v) ? Math.Clamp(v, min, ModelDiffComponent.MaximumSide) : fallback;

    public int PanelRevision => unchecked(State.Revision * 397 + revision);

    private FileEntry? ExpandedFile => Expanded is int i && i < Files.Count ? Files[i] : null;

    public Review? Review => ExpandedFile?.Review;

    /// <summary>The verdict line: the expanded file's review verdict, or what the write will do.</summary>
    public Verdict Verdict
    {
        get
        {
            if (ExpandedFile is { Review: not null } && Review is not null) return State.Verdict(Summary.Stale);
            var (tone, badge, text) = Summary.Verdict;
            return new Verdict(tone, badge, text, null, "");
        }
    }

    public bool Stale => Summary.Stale;

    public RhinoDoc? BDocument => null;

    public ReviewPanel.View View
    {
        get
        {
            string? ghFolder = SnapshotSource.GhFolder(this);
            var rows = Files.Select(f => new ReviewPanel.FileRow(
                System.IO.Path.GetFileName(f.Path), Folder(f.Path, ghFolder), f.Plan.Status, f.Plan.Summary, f.Notes,
                outcomes.GetValueOrDefault(f.Path), f.Run is not null, f.Leftover?.CanCleanUp == true)).ToList();
            var bar = new ReviewPanel.WriteBar(Summary.Button, Summary.CanWrite,
                (backup ? "keeps name.bak.3dm" : "no backup: can't be undone") + " · temp file, then swap · no render meshes", Auto.On, Status) { Good = statusGood };
            var files = new ReviewPanel.FileList(rows, bar, ExpandedFile is { Review: not null } ? Expanded : null);
            if (ExpandedFile is { Review: { } review } file)
                return new ReviewPanel.View(review, State, Verdict, $"{System.IO.Path.GetFileName(file.Path)} on disk → Model", false, cardStatus, PanelRevision)
                { Title = "Write Model", Files = files };
            string source = Files.Count switch
            {
                0 => pathText,
                1 => Folder(Files[0].Path, ghFolder) is { Length: > 0 } dir ? $"{dir}/{System.IO.Path.GetFileName(Files[0].Path)}" : System.IO.Path.GetFileName(Files[0].Path),
                _ => $"{pathText} · {Files.Count} files",
            };
            return new ReviewPanel.View(null, State, Verdict, source, false, null, PanelRevision)
            {
                Title = "Write Model",
                Files = files,
                SummaryCounts = Files.Count == 0 ? "No model" : $"{Describe.Plural(Files.Count, "file")} · {Describe.Count(Summary.ToWrite)} to write",
            };
        }
    }

    private string? cardStatus;

    /// <summary>A file's folder as the row shows it: relative to the .gh file's folder when it is inside it.</summary>
    private static string Folder(string path, string? ghFolder)
    {
        string dir = System.IO.Path.GetDirectoryName(path) ?? "";
        if (ghFolder is not null)
        {
            string rel = System.IO.Path.GetRelativePath(ghFolder, dir);
            if (rel == ".") return "";
            if (!rel.StartsWith("..", StringComparison.Ordinal) && !System.IO.Path.IsPathRooted(rel)) return rel.Replace('\\', '/');
        }
        return dir;
    }

    // ---- Solving: plan only. Nothing is written here. ----

    private bool fromOwnRefresh, solveFromOwnRefresh, refreshPending, runRequested, runErrored, followUp, followUpExpired, fromFollowUp;
    private string? pendingClick;
    private bool? lastRun;
    private string? autoWarning;

    protected override void BeforeSolveInstance()
    {
        Message = null;
        solveFromOwnRefresh = fromOwnRefresh;
        fromOwnRefresh = false;
        fromFollowUp = followUpExpired;
        followUpExpired = false;
        runRequested = false;
        disk.Begin();
        base.BeforeSolveInstance();
    }

    protected override void AfterSolveInstance()
    {
        disk.End();
        runErrored = RuntimeMessageLevel == GH_RuntimeMessageLevel.Error;
        // A target that changed during this solution, before it was read: one follow-up plans again (never chained).
        if (disk.StaleRead && !fromFollowUp && !followUp && OnPingDocument() is { } doc)
        {
            followUp = true;
            doc.ScheduleSolution(SnapshotSource.RefreshDelay, scheduled =>
            {
                followUp = false;
                if (!ReferenceEquals(OnPingDocument(), scheduled) || Locked) return;
                followUpExpired = true;
                ExpireSolution(false);
            });
        }
        revision++;
        base.AfterSolveInstance();
    }

    public override void ClearData()
    {
        revision++;
        if (Params.Input.Count > 0 && Params.Input[0] is GH_PersistentParam<IGH_Goo> { SourceCount: 0 } models && models.PersistentData.IsEmpty)
        {
            Files = [];
            Summary = new([], false, hasGate);
            State.Detach();
            disk.Release();
        }
        base.ClearData();
    }

    protected override void SolveInstance(IGH_DataAccess da)
    {
        if (da.Iteration > 0)
        {
            da.DisableGapLogic();
            return;
        }
        Files = [];
        var goos = new List<IGH_Goo>();
        da.GetDataList(0, goos);
        var paths = Texts(da, 1);
        pathText = string.Join(", ", paths);
        var scope = new LayerPatterns(Texts(da, 3));
        var gate = new LayerPatterns(Texts(da, 4));
        hasGate = gate.Text.Count > 0;
        gateKey = string.Join("\n", gate.Text.Select(t => $"{t.Length}:{t}"));
        bool run = false;
        da.GetData(5, ref run);
        // Run is edge-triggered: each False → True press is consumed once, after the solution ends (and only if this solve has
        // no error). The first solve takes Run as it finds it (a toggle saved True doesn't write on open), and a solution this
        // component's own write started never runs it, so holding Run True can't loop.
        runRequested = run && lastRun == false && !solveFromOwnRefresh;
        lastRun = run;
        da.GetData(6, ref backup);
        int v = 8;
        da.GetData(7, ref v);
        Summary = new([], false, hasGate);
        if (autoWarning is { } warning) AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, warning);

        var models = new List<Model>();
        foreach (var goo in goos)
        {
            if (goo is null) continue;
            if (Unwrap<Model>(goo) is not { } m)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, $"Model needs DittoHopper Models (Open Model), not {goo.TypeName}.");
                return;
            }
            models.Add(m);
        }
        if (!ModelWriter.Versions.Contains(v))
        {
            AddRuntimeMessage(GH_RuntimeMessageLevel.Error, $"Version must be 8 or 7, not {v}: older versions can't hold SubD and other data.");
            return;
        }
        version = v;
        if (Settings(da) is not { } settings) return;
        if (models.Count == 0)
        {
            AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, "No model in, so nothing is written. Files already on disk are left alone.");
            Attach();
            return;
        }
        IReadOnlyList<string> resolved;
        try
        {
            resolved = WritePaths.Resolve(paths, [.. models.Select((m, i) => Values(m, i))], SnapshotSource.GhFolder(this));
        }
        catch (TemplateException ex)
        {
            AddRuntimeMessage(GH_RuntimeMessageLevel.Error, ex.Message);
            return;
        }

        ResolveSaved(resolved);
        var files = new List<FileEntry>(models.Count);
        for (int i = 0; i < models.Count; i++) files.Add(Plan(i, models[i], resolved[i], settings, scope, gate));
        foreach (var key in diffs.Keys.Where(k => !files.Any(f => string.Equals(f.Path, k, StringComparison.OrdinalIgnoreCase))).ToList()) diffs.Remove(key);
        Files = files;
        Summary = new WriteSummary([.. files.Select(f => f.Plan)], files.Any(f => f.Model.OutOfDate), hasGate);

        if (unresolved.Count > 0) AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, char.ToUpperInvariant(UnresolvedNote[0]) + UnresolvedNote[1..] + ".");
        foreach (var f in files)
        {
            string name = System.IO.Path.GetFileName(f.Path);
            if (f.Plan.Status == FileStatus.Error) AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, $"{name}: {f.Plan.Summary}");
            if (f.Plan.Facts.GateFailure is { } why && f.Plan.Status != FileStatus.NoChange)
                AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, $"{name} fails the gate, so nothing is written: {why}");
            foreach (var loss in f.Model.LossesFor(version)) AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, $"{name}: {loss}.");
            if (f.ReadUpstream && Auto.On) AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, $"{name} is read upstream, so it is never written automatically: press Write.");
            else if (manualOnly.Contains(f.Path) && Auto.On)
                AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, $"{name}: a write here was interrupted, so it isn't written automatically until you press Write.");
            else if (f.IdentityUnconfirmed && Auto.On)
                AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, $"{name}: its drive can't confirm file identity, so whether it is read upstream can't be confirmed; it is never written automatically: press Write.");
            if (verify.Contains(f.Path) && f.Plan.Status != FileStatus.NoChange && f.Plan.Status != FileStatus.Error)
                AddRuntimeMessage(GH_RuntimeMessageLevel.Warning,
                    $"{name} was written, but read back it differs from the Model (a round-trip loss): {f.Plan.Summary}.");
        }
        verify.Clear();
        Age();
        if (Summary.Stale) AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, "Model changed since this review: Write waits for the next solution.");
        Attach();

        da.SetDataList(0, files.Select(f => f.Run is null ? null : new ResultGoo(f.Run)));
        da.SetDataList(1, files.Select(f => f.Path));
        da.SetDataList(2, files.Select(f => written.Contains(f.Path)));
        Message = Summary.CanWrite ? Summary.Button : Summary.ToWrite == 0 && !Summary.AnyError ? "No change" : "Blocked";
    }

    /// <summary>The plan a note was first shown with: a note goes once the plan it describes is gone.</summary>
    private string? statusKey;
    private readonly Dictionary<string, string?> failureKeys = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The Write bar's note, and a file's failed outcome, stay through the solution that follows them (a write's refresh)
    /// and go once the plan changes after that: they describe a plan that is gone. A file's last successful write stays.
    /// </summary>
    private void Age()
    {
        string key = PlanKey;
        if (status is not null)
        {
            if (statusKey is null) statusKey = key;
            else if (statusKey != key) { status = null; statusKey = null; }
        }
        foreach (var f in Files)
        {
            if (!failureKeys.TryGetValue(f.Path, out var was)) continue;
            if (was is null) failureKeys[f.Path] = f.Plan.Key;
            else if (was != f.Plan.Key) { failureKeys.Remove(f.Path); outcomes.Remove(f.Path); }
        }
    }

    private DiffSettings? Settings(IGH_DataAccess da)
    {
        IGH_Goo? cfg = null;
        if (!da.GetData(2, ref cfg) || cfg is null) return new DiffSettings();
        if (Unwrap<DiffSettings>(cfg) is { } given) return given;
        AddRuntimeMessage(GH_RuntimeMessageLevel.Error, $"Settings needs Diff Settings, not {cfg.TypeName}.");
        return null;
    }

    /// <summary>The tokens' values for a Model: its source file's name, its name, its index.</summary>
    private static TemplateValues Values(Model m, int index) =>
        new(m.SourceFiles.FirstOrDefault() is { } file ? System.IO.Path.GetFileNameWithoutExtension(file) : null, m.Name, index);

    /// <summary>Re-attaches the expanded file's review (by path), or goes back to the list when it is gone.</summary>
    private void Attach()
    {
        int index = expandedPath is null ? -1 : Files.ToList().FindIndex(f => string.Equals(f.Path, expandedPath, StringComparison.OrdinalIgnoreCase));
        if (index >= 0 && Files[index].Review is { } review)
        {
            Expanded = index;
            if (!ReferenceEquals(State.Review, review)) State.Attach(review);
        }
        else
        {
            Expanded = null;
            State.Detach();
        }
    }

    // Per path: the diff (matched for other snapshots or settings, flagged for another scope) and its review (another gate).
    private readonly Dictionary<string, (RhinoSnapshot A, RhinoSnapshot B, DiffSettings Settings, MatchedDiff Matched, string Scope, DiffRun Run, string Gate, Review Review)> diffs =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>How many times a review was matched (snapshots and settings): for tests of the caching.</summary>
    public int MatchRuns { get; private set; }

    private readonly Dictionary<string, (FileVersion Version, int Archive)> archives = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Targets whose only difference from the Model is in SubD objects (rewritten every time; not a round-trip loss).</summary>


    private FileEntry Plan(int index, Model model, string path, DiffSettings settings, LayerPatterns scope, LayerPatterns gate)
    {
        bool upstream = model.SourceFiles.Any(s => PathIdentity.Same(s, path));
        // A drive that can't give a stable file identity (FAT, exFAT, some servers): paths are compared as text instead.
        bool unconfirmed = !PathIdentity.Confirmed(path) || model.SourceFiles.Any(s => !PathIdentity.Confirmed(s));
        var notes = new List<string>();
        // An earlier write's side files beside the target say it was interrupted: nothing is written until that is resolved,
        // and after that only by a press of Write (never automatically) until one has written it.
        var leftover = ModelWrite.Interrupted(path);
        if (leftover is not null) manualOnly.Add(path);
        string? error = leftover is null ? null
            : leftover.Message + (leftover.CanCleanUp ? $". Clean up moves DittoHopper's own files into {ModelWrite.RecoveredFolder} beside it (it deletes nothing)" : "");
        Model? onDisk = null;
        try
        {
            onDisk = disk.TryFileModel(path);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            error ??= "can't read the file on disk: " + ex.Message;
        }
        // Open in Rhino or locked by another Rhino: never written. A file another program holds is caught at write time.
        error ??= ModelWrite.Refusal(path, held: false);
        // RhinoCommon's file writer can't write custom units: the file would get another scale. Never silently.
        if (model.Settings.Units == global::Rhino.UnitSystem.CustomUnits)
            error ??= "the Model uses custom units, whose name and scale RhinoCommon's file writer can't write (the file would be rescaled): not written; use a standard unit";
        if (model.Carried.PageUnits == global::Rhino.UnitSystem.CustomUnits)
            error ??= "the Model uses custom page (layout) units, whose name and scale RhinoCommon's file writer can't write (the layouts would be rescaled): not written; use a standard unit";
        // The candidate: the file this write would put on disk, in the chosen version, as read back.
        var candidate = model.FingerprintFor(version);
        var facts = new FileFacts
        {
            Path = path,
            ModelFingerprint = candidate.Value,
            ModelObjects = model.Objects.Count,
            Disk = disk.Files.TryGetValue(path, out var dv) ? dv : FileVersion.Of(path),
            Error = error,
            CreatesFolder = !Directory.Exists(System.IO.Path.GetDirectoryName(path)),
            WriteVersion = version,
        };
        DiffRun? run = null;
        Review? review = null;
        Fingerprint? onDiskPrint = null;
        if (onDisk is not null && error is null)
        {
            // The file on disk as it is, never rebuilt through the writer: it is skipped only when it already holds exactly
            // what the write would put there, so data the writer would drop from it shows as a difference.
            try
            {
                onDiskPrint = DiskPrint(path, facts.Disk);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                facts = facts with { Error = "can't read the file on disk: " + ex.Message };
            }
            facts = facts with { DiskFingerprint = onDiskPrint?.Value, DiskArchiveVersion = Archive(path, facts.Disk) };
            if (facts.Error is null && facts.DiskFingerprint != facts.ModelFingerprint)
            {
                try
                {
                    (run, review) = Reviewed(path, onDisk.Snapshot, model.Snapshot, settings, scope, gate);
                    facts = facts with
                    {
                        Review = new ReviewCounts(run.Added.Count, run.Removed.Count, run.Modified.Count, run.Result.TableEvents.Count, run.Result.UnchangedObjects),
                        DifferingObjects = onDiskPrint is null ? 0 : Fingerprint.Differing(onDiskPrint, candidate, ModelFingerprint.Objects).Count,
                        DifferingSections = onDiskPrint is null ? null : Fingerprint.DifferingSections(onDiskPrint, candidate),
                        GateFailure = review.Gate is { Pass: false } g ? g.Why.FirstOrDefault() ?? $"{g.Layers} changed" : null,
                    };
                }
                catch (Exception ex) when (ex is InvalidDataException or ArgumentException or ObjectDisposedException)
                {
                    facts = facts with { Error = "can't review it: " + ex.Message };
                }
            }
        }
        var plan = FilePlan.Decide(facts, version);
        notes.AddRange(plan.Notes);
        if (onDisk is not null && plan.WillWrite)
        {
            // What the file on disk has that this write would remove: listed before Write is pressed.
            foreach (var lost in onDisk.Carried.Lost) notes.Add($"warning: the file on disk: {lost}; this write removes it");
            notes.Add("not checked: the file on disk's model views (its viewport layout): RhinoCommon's file reader can't list them; a written file opens with Rhino's default views");
            // What the file on disk has that the Model doesn't: named views this write removes.
            if (onDiskPrint is not null)
                foreach (var (section, kind) in new[] { ("named-view", "named view") })
                {
                    var ours = candidate.Section(section);
                    var gone = onDiskPrint.Section(section).Keys.Where(k => !ours.ContainsKey(k)).ToList();
                    if (gone.Count > 0)
                        notes.Add($"warning: the file on disk has {Describe.Plural(gone.Count, kind)}{(section == "named-view" ? $" ({string.Join(", ", gone)})" : "")} this Model doesn't; this write removes {(gone.Count == 1 ? "it" : "them")}");
                }
        }
        foreach (var loss in model.LossesFor(version)) notes.Add("warning: " + loss);
        if (model.OutOfDate) notes.Add("the Model's document changed since this review");
        if (upstream && Auto.On) notes.Add("read upstream: written only when you press Write");
        if (unconfirmed) notes.Add("this drive can't confirm file identity; aliases may not be detected");
        if (manualOnly.Contains(path) && leftover is null) notes.Add("a write here was interrupted: it is written only when you press Write");
        return new FileEntry(index, model, path, plan, run, review, notes, upstream) { IdentityUnconfirmed = unconfirmed, Leftover = leftover };
    }

    /// <summary>
    /// Targets that were in an interrupted state, or that Clean up touched: never written by Run or auto-write, only by a
    /// press of Write (or Run), until one has written them.
    /// </summary>
    private readonly HashSet<string> manualOnly = new(PathIdentity.Comparer);

    /// <summary>
    /// Exclusions saved with the definition that match no target here yet, as saved (relative to the .gh file's folder, or
    /// full). While any is unresolved, nothing is written automatically by this component (fail safe: a moved definition
    /// or a changed layout must never let auto-write resume on a recovered file); a press of Write or Run clears them.
    /// </summary>
    private readonly List<string> unresolved = [];

    private string UnresolvedNote =>
        $"a write was interrupted at {string.Join(", ", unresolved)} (saved with this definition), which matches no file here, so nothing is written automatically until you press Write or Run";

    /// <summary>The .gh file's folder, full, or null when it isn't saved.</summary>
    private string? DefinitionFolder() => SnapshotSource.GhFolder(this) is { } f ? System.IO.Path.GetFullPath(f) : null;

    /// <summary>Saved exclusions matched to this solution's targets become exclusions of those targets; the rest stay unresolved.</summary>
    private void ResolveSaved(IReadOnlyList<string> targets)
    {
        if (unresolved.Count == 0) return;
        string? folder = DefinitionFolder();
        foreach (string entry in unresolved.ToList())
        {
            string? full = System.IO.Path.IsPathFullyQualified(entry) ? entry
                : folder is null ? null : System.IO.Path.GetFullPath(System.IO.Path.Combine(folder, entry));
            if (full is null || targets.FirstOrDefault(t => PathIdentity.Comparer.Equals(t, full)) is not { } target) continue;
            manualOnly.Add(target);
            unresolved.Remove(entry);
        }
    }

    /// <summary>
    /// How a target is saved: relative to the .gh file's folder when it is inside it (so a moved or renamed project folder
    /// still matches, and the definition names no local folder), else full.
    /// </summary>
    private string Saved(string path)
    {
        string full = System.IO.Path.GetFullPath(path);
        if (DefinitionFolder() is not { } folder) return full;
        string rel = System.IO.Path.GetRelativePath(folder, full);
        bool inside = !System.IO.Path.IsPathRooted(rel) && rel != "." && rel != ".." && !rel.StartsWith(".." + System.IO.Path.DirectorySeparatorChar, StringComparison.Ordinal);
        return inside ? rel : full;
    }

    // Per path: the file on disk's own fingerprint, for the version it was taken of.
    private readonly Dictionary<string, (FileVersion Version, Fingerprint Print)> diskPrints = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The fingerprint of the file on disk as it is (cached per version); null when it changed while being read.</summary>
    private Fingerprint? DiskPrint(string path, FileVersion? v)
    {
        if (v is not { } version) return null;
        if (diskPrints.TryGetValue(path, out var p) && p.Version == version) return p.Print;
        byte[] bytes = File.ReadAllBytes(path);
        if (FileVersion.Of(path) != version) return null; // changed meanwhile: the next solution reviews it again
        var print = ModelFingerprint.OfBytes(bytes);
        diskPrints[path] = (version, print);
        return print;
    }

    private int? Archive(string path, FileVersion? v)
    {
        if (v is not { } version) return null;
        if (archives.TryGetValue(path, out var a) && a.Version == version) return a.Archive;
        int archive = File3dm.ReadArchiveVersion(path) / 10;
        archives[path] = (version, archive);
        return archive;
    }

    private (DiffRun Run, Review Review) Reviewed(string path, RhinoSnapshot a, RhinoSnapshot b, DiffSettings settings, LayerPatterns scope, LayerPatterns gate)
    {
        var key = settings with { ScopeGlob = null, ScopeGlobs = null };
        string scopeKey = string.Join("\n", scope.Text.Select(t => $"{t.Length}:{t}"));
        string gateText = string.Join("\n", gate.Text.Select(t => $"{t.Length}:{t}"));
        diffs.TryGetValue(path, out var c);
        if (c.Matched is null || !ReferenceEquals(c.A, a) || !ReferenceEquals(c.B, b) || c.Settings != key)
        {
            c = (a, b, key, RhinoDiff.Match(a, b, key), "\0", null!, "\0", null!);
            MatchRuns++;
        }
        if (c.Run is null || c.Scope != scopeKey)
            c = c with { Scope = scopeKey, Run = new DiffRun(ModelDiff.Flag(c.Matched, scope.Text), a, b), Gate = "\0" };
        if (c.Review is null || c.Gate != gateText)
            c = c with { Gate = gateText, Review = Core.Review.Build(c.Run, gate.Text) };
        diffs[path] = c;
        return (c.Run, c.Review);
    }

    // ---- Writing: on the UI thread, once every solution has unwound. ----

    /// <summary>
    /// The Write button. Never writes on the spot: the write is posted to the UI thread (<see cref="UiQueue"/>) and runs once
    /// no solution is running, nested ones included, against the plan as it was when the button was pressed; if a solution
    /// changed the plan meanwhile, it is dropped ("the review changed; check it and press Write again").
    /// </summary>
    public void ClickWrite()
    {
        if (OnPingDocument() is not { } doc) return;
        if (doc.SolutionState == GH_ProcessStep.Process)
        {
            pendingClick = PlanKey;
            return;
        }
        Post(PlanKey, null, Cause.Click);
    }

    /// <summary>A click waiting for the solution in progress to end.</summary>
    public bool ClickPending => pendingClick is not null;

    private enum Cause { Click, Run, Auto }

    /// <summary>
    /// The end of a solution of this component's definition. Nothing is written here (an outer definition may still be
    /// solving): a click, a Run press or an auto-write is posted with the plan it saw, and checked again when it runs.
    /// </summary>
    protected override void SolutionEnded(GH_Document document)
    {
        bool own = solveFromOwnRefresh;
        solveFromOwnRefresh = false;
        bool run = runRequested;
        runRequested = false;
        if (Locked || document.Context is GH_DocumentContext.Unloaded or GH_DocumentContext.Close)
        {
            pendingClick = null;
            return;
        }
        if (pendingClick is { } click)
        {
            pendingClick = null;
            if (click != PlanKey) Say("The review changed: check it and press Write again.");
            else Post(click, null, Cause.Click);
            return;
        }
        if (run)
        {
            if (runErrored) Say("Run was True, but Write Model had an error in that solution: nothing was written.");
            else Post(PlanKey, null, Cause.Run);
            return;
        }
        if (!Auto.On || !Summary.CanWrite) return;
        // Read upstream, or on a drive where that can't be confirmed: never written automatically.
        var decision = Auto.Decide([.. Files.Select(f => new AutoCandidate(f.Path, f.Plan.Facts.ModelFingerprint, f.Plan.Key,
            f.ReadUpstream || f.IdentityUnconfirmed || manualOnly.Contains(f.Path) || unresolved.Count > 0, f.Plan.WillWrite))],
            own, SnapshotSource.Clock());
        if (decision.Warning is { } warning)
        {
            autoWarning = warning;
            Say(warning);
            ExpireSolution(false);
            return;
        }
        if (decision.Write.Count > 0) Post(PlanKey, [.. decision.Write], Cause.Auto);
    }

    /// <summary>
    /// A write asked for, bound to what authorised it: the definition and this component, the review generation (any
    /// expiry, input change, edit or removal since moves it), the plan seen, and the live document a blank-path Open Model
    /// read with the active-document switch count then. It runs only if all of them still hold.
    /// </summary>
    private sealed record WriteRequest(GH_Document Document, long Generation, string Key, IReadOnlyList<string>? Only, Cause Cause,
        IReadOnlyList<uint> LiveDocuments, long ActiveEpoch);

    /// <summary>Moves on every expiry, input change, edit, removal and unload: a write asked for before it is dropped.</summary>
    private long generation;

    public override void ExpireSolution(bool recompute)
    {
        generation++;
        base.ExpireSolution(recompute);
    }

    /// <summary>Posts a write of the plan <paramref name="key"/> (only <paramref name="only"/>'s paths, when given) to the UI queue.</summary>
    private void Post(string key, IReadOnlyList<string>? only, Cause cause)
    {
        if (OnPingDocument() is not { } doc) return;
        PostedWrites++;
        var live = Files.Select(f => f.Model.LiveSource?.Document).OfType<uint>().Distinct().ToList();
        var request = new WriteRequest(doc, generation, key, only, cause, live, UiQueue.ActiveDocumentEpoch);
        UiQueue.Post(() => Commit(request), why =>
        {
            Say($"The write was dropped: {why}. Check the review and press Write again.");
            AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, $"A write was dropped: {why}.");
        });
    }

    /// <summary>Why a request no longer stands, or null.</summary>
    private string? Invalid(WriteRequest r)
    {
        if (!ReferenceEquals(OnPingDocument(), r.Document) || r.Document.Context is GH_DocumentContext.Unloaded or GH_DocumentContext.Close)
            return "its definition was closed, or the component removed";
        if (r.Generation != generation) return "the definition changed after it was asked for";
        if (r.Cause == Cause.Auto && !Auto.On) return "Write on every change was turned off";
        if (r.LiveDocuments.Count > 0 && (r.ActiveEpoch != UiQueue.ActiveDocumentEpoch
            || r.LiveDocuments.Any(sn => RhinoDoc.FromRuntimeSerialNumber(sn) is null)
            || r.LiveDocuments.Any(sn => RhinoDoc.ActiveDoc?.RuntimeSerialNumber != sn)))
            return "the open Rhino document it was reviewed against isn't the active one any more";
        return null;
    }

    /// <summary>How many writes were posted (run or not): for tests.</summary>
    internal int PostedWrites { get; private set; }

    private bool statusGood;

    private void Say(string text, bool good = false)
    {
        Status = text;
        statusGood = good;
        statusKey = null;
        global::Grasshopper.Instances.InvalidateCanvas();
    }

    /// <summary>
    /// Writes the plan shown, if it is still the one <paramref name="key"/> names and Write can act: each target is checked
    /// again before and after staging and just before its swap, and the result is per file. Then this component expires
    /// and asks for one solution after the file debounce; that solution's plan should say no change for every file
    /// written. Run and auto-writes count towards the five-a-minute limit per file.
    /// </summary>
    private void Commit(WriteRequest request)
    {
        if (Invalid(request) is { } stale)
        {
            if (ReferenceEquals(OnPingDocument(), request.Document)) Say($"The write was dropped: {stale}. Check the review and press Write again.");
            return;
        }
        var (key, only, cause) = (request.Key, request.Only, request.Cause);
        if (OnPingDocument() is not { } doc || Locked || doc.SolutionState == GH_ProcessStep.Process) return; // never during a solution
        if (key != PlanKey)
        {
            Say("The review changed: check it and press Write again.");
            return;
        }
        if (!Summary.CanWrite)
        {
            Say(Summary.Blocked ?? "Nothing to write.");
            return;
        }
        var entries = only is null ? Files : [.. Files.Where(f => only.Contains(f.Path, StringComparer.OrdinalIgnoreCase))];
        // A live document's Model that changed since this review (its objects and tables, or a setting the writer writes)
        // is stale now, even if it wasn't when the plan was made.
        var recaptured = new Dictionary<uint, string>(); // each live document captured and fingerprinted once for this commit
        var changed = entries.Where(e => e.Model.OutOfDate || ModelReader.LiveSettingsChanged(e.Model, recaptured)).ToList();
        if (changed.Count > 0)
        {
            // A setting changed without an event to count it: count it now, so the live copy is taken again and the next
            // solution reviews the document as it is.
            foreach (var e in changed)
                if (e.Model.LiveSource is { Document: uint sn } && RhinoDoc.FromRuntimeSerialNumber(sn) is { } live && !e.Model.OutOfDate)
                    DocumentChanges.Note(live);
            Say("Model changed since this review: Write waits for the next solution.");
            return;
        }
        if (cause != Cause.Auto) unresolved.Clear(); // a press: the saved exclusions that matched nothing are let go
        var targets = entries.Where(e => e.Plan.WillWrite).ToList();
        if (targets.Count == 0)
        {
            Say("Every file is up to date: nothing to write.");
            return;
        }
        long now = SnapshotSource.Clock();
        if (cause is Cause.Run or Cause.Auto && targets.FirstOrDefault(t => !Auto.Allows(t.Path, now)) is { } busy)
        {
            Auto.On = false;
            autoWarning = $"{System.IO.Path.GetFileName(busy.Path)} was written {AutoWritePolicy.Limit} times within a minute by Run or auto-write, " +
                "so nothing more is written that way for now: look for a loop, then press Write.";
            Say(autoWarning);
            ExpireSolution(false);
            return;
        }
        var results = ModelWrite.WriteAll([.. targets.Select(t => new WriteJob(t.Model, t.Path, t.Plan.Facts.Disk))], backup, version,
            planned: Files.Select(f => f.Path));
        WriteRuns++;
        string at = DateTime.Now.ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
        written.Clear();
        for (int i = 0; i < results.Count; i++)
        {
            var r = results[i];
            if (r.Written)
            {
                outcomes[r.Path] = $"{r.Message} at {at}";
                written.Add(r.Path);
                failureKeys.Remove(r.Path);
                if (cause != Cause.Auto) manualOnly.Remove(r.Path); // a press (Write or Run) wrote it: automatic writes may resume
                Auto.Wrote(r.Path, targets[i].Plan.Facts.ModelFingerprint, now, auto: cause is not Cause.Click);
                verify.Add(r.Path);
                FilesWritten++;
            }
            else
            {
                outcomes[r.Path] = r.Message;
                failureKeys[r.Path] = null;
            }
        }
        int wrote = results.Count(r => r.Written);
        Say(wrote == results.Count ? $"Wrote {Describe.Plural(wrote, "file")} at {at}." : $"Wrote {Describe.Count(wrote)} of {Describe.Plural(results.Count, "file")}: see each file.", good: wrote == results.Count);
        ExpireSolution(false);
        if (!refreshPending)
        {
            refreshPending = true;
            doc.ScheduleSolution(SnapshotSource.RefreshDelay, scheduled =>
            {
                refreshPending = false;
                if (!ReferenceEquals(OnPingDocument(), scheduled) || Locked) return;
                // The solution this starts never auto-writes, nor runs Run: follow-ups never chain.
                fromOwnRefresh = true;
                ExpireSolution(false);
            });
        }
    }

    // ---- The panel's actions ----

    /// <summary>
    /// A row's Clean up: resolves what an interrupted write left at that target that is safe to (its staging file and
    /// placeholders moved into .dittohopper-recovered, an original whose target is missing moved back), then reviews
    /// again. It deletes nothing.
    /// </summary>
    public void CleanUp(int index)
    {
        if (index < 0 || index >= Files.Count || Files[index].Leftover is not { CanCleanUp: true }) return;
        manualOnly.Add(Files[index].Path);
        Say(ModelWrite.CleanUp(Files[index].Path));
        fromOwnRefresh = true; // the review after a clean up never writes: neither Run nor auto-write acts on it
        ExpireSolution(true);
    }

    public void OpenFile(int? index)
    {
        if (index == -1) index = Files.ToList().FindIndex(f => f.Review is not null && f.Plan.WillWrite) is int w and >= 0 ? w : Files.ToList().FindIndex(f => f.Review is not null);
        if (index is int i && (i < 0 || i >= Files.Count || Files[i].Review is not { } review))
        {
            if (index is int j && j >= 0 && j < Files.Count)
                Say(Files[j].Plan.Status switch
                {
                    FileStatus.New => "A new file has nothing on disk to review against.",
                    FileStatus.NoChange => "This file is up to date: nothing to review.",
                    _ => "There is no review for this file.",
                });
            return;
        }
        expandedPath = index is int k ? Files[k].Path : null;
        cardStatus = null;
        Attach();
        revision++;
        global::Grasshopper.Instances.InvalidateCanvas();
    }

    public void Focus(ReviewRow? row)
    {
        if (ReferenceEquals(row, State.Focused)) return;
        State.Focus(row);
        cardStatus = null;
        global::Grasshopper.Instances.InvalidateCanvas();
    }

    public void Move(int delta)
    {
        State.Move(delta);
        cardStatus = null;
        global::Grasshopper.Instances.InvalidateCanvas();
    }

    public void ToggleFilter(RowFilter filter)
    {
        State.ToggleFilter(filter);
        global::Grasshopper.Instances.InvalidateCanvas();
    }

    public void SetTab(ReviewTab tab)
    {
        State.Tab = tab;
        global::Grasshopper.Instances.InvalidateCanvas();
    }

    public bool ZoomToFocus()
    {
        var doc = SnapshotSource.OpenDocument(this);
        if (ExpandedFile?.Run is not { } run || State.Focused is not { } row || doc?.Views.ActiveView is not { } view)
            return false;
        var status = row.Status switch { ReviewStatus.Added => SceneStatus.Added, ReviewStatus.Removed => SceneStatus.Removed, ReviewStatus.Event => SceneStatus.Event, _ => SceneStatus.Modified };
        var box = BoundingBox.Empty;
        foreach (var item in DiffScene.Of(run, row.Objects, status, ghost: false, doc)) box.Union(item.Box);
        if (!box.IsValid)
        {
            cardStatus = "Nothing to zoom to: the focused row has no geometry to draw.";
            revision++;
            global::Grasshopper.Instances.InvalidateCanvas();
            return false;
        }
        box.Inflate(Math.Max(box.Diagonal.Length * 0.5, 50 * doc.ModelAbsoluteTolerance));
        view.ActiveViewport.ZoomBoundingBox(box);
        view.Redraw();
        return true;
    }

    public int SelectInRhino()
    {
        cardStatus = "B is the Model being written, not the open document: there is nothing in the document to select.";
        revision++;
        global::Grasshopper.Instances.InvalidateCanvas();
        return 0;
    }

    (string Title, string Text)? IReviewHost.Tooltip(ReviewPanel.Part part, int index)
    {
        switch (part)
        {
            case Part.File when index >= 0 && index < Files.Count:
                var f = Files[index];
                var lines = new List<string> { f.Path, f.Plan.Summary };
                lines.AddRange(f.Notes);
                if (outcomes.TryGetValue(f.Path, out var o)) lines.Add("Last write: " + o);
                if (f.Review is not null) lines.Add("Click to open its review: the file on disk (A) against the Model (B).");
                return (System.IO.Path.GetFileName(f.Path), string.Join(Environment.NewLine, lines));
            case Part.Write:
                return (Summary.Button, Summary.Blocked ??
                    $"Writes {Describe.Plural(Summary.ToWrite, "file")} once no solution is running: each to a temp file beside it, then swapped in. " +
                    "A file that changed on disk since this review is not written. Unchanged files are never rewritten.");
            case Part.Auto:
                return ("Write on every change", "On: writes after every solution that changes a file's plan, except files read upstream, the " +
                    "solution a write starts, and content it last wrote. Five writes of one file within a minute turn it off. Right-click to turn it off.");
            case Part.Verdict when ExpandedFile is null:
                return (Summary.Verdict.Badge, Summary.Blocked ?? Summary.Verdict.Text);
        }
        return null;
    }

    // ---- Solution-start record, removal, context ----

    protected override void SolutionStarted(GH_Document document)
    {
        if (disk.Preflight() && !Locked) ExpireSolution(false);
    }

    protected override void DocumentMoved()
    {
        pendingClick = null;
        runRequested = refreshPending = fromOwnRefresh = followUp = followUpExpired = fromFollowUp = false;
        lastRun = null;
        disk.Moved();
    }

    public override void RemovedFromDocument(GH_Document document)
    {
        generation++;
        disk.Removed();
        diffs.Clear();
        base.RemovedFromDocument(document);
    }

    public override void DocumentContextChanged(GH_Document document, GH_DocumentContext context)
    {
        if (context is GH_DocumentContext.Unloaded or GH_DocumentContext.Close) generation++;
        disk.ContextChanged(context);
        base.DocumentContextChanged(document, context);
    }

    // ---- The menu: write on every change. ----

    public override void AppendAdditionalMenuItems(System.Windows.Forms.ToolStripDropDown menu)
    {
        base.AppendAdditionalMenuItems(menu);
        Menu_AppendItem(menu, "Write on every change", (_, _) => SetAuto(!Auto.On), true, Auto.On);
    }

    /// <summary>Turns the opt-in auto-write on or off. Undoable; saved with the file.</summary>
    public void SetAuto(bool on)
    {
        if (on == Auto.On) return;
        RecordUndoEvent(on ? "Write on every change" : "Write only when asked");
        generation++; // an edit: a write asked for before it is dropped, even with the solver off
        Auto.On = on;
        autoWarning = null;
        revision++;
        ExpireSolution(true);
    }

    // ---- Saved with the .gh file: size, chips, tab, focus, the expanded file, auto-write and the manual-only targets. ----

    private const string Chunk = "DittoWrite";
    public const int SavedVersion = 1;

    public override bool Write(GH_IWriter writer)
    {
        var chunk = writer.CreateChunk(Chunk);
        chunk.SetInt32("Version", SavedVersion);
        chunk.SetSingle("Width", PanelSize.Width);
        chunk.SetSingle("Height", PanelSize.Height);
        chunk.SetInt32("Tab", (int)State.Tab);
        chunk.SetString("Hidden", string.Join(",", State.Hidden.Order()));
        if (State.FocusKey is { } focus) chunk.SetString("Focus", focus);
        if (expandedPath is not null) chunk.SetString("Expanded", expandedPath);
        chunk.SetBoolean("Auto", Auto.On);
        // Targets written only by a press (an interrupted write's): kept with the definition, so reopening it never lets
        // auto-write resume on one (round 7). One per line (a line break can't be in a Windows path): relative to the .gh
        // file's folder when inside it (round 8), else full; saved entries still unresolved are kept as they were.
        var manual = manualOnly.Select(Saved).Concat(unresolved).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();
        if (manual.Count > 0) chunk.SetString("ManualOnly", string.Join("\n", manual));
        return base.Write(writer);
    }

    public override bool Read(GH_IReader reader)
    {
        var found = reader.FindChunk(Chunk);
        var saved = SavedState.Read(found);
        PanelSize = found is null ? DefaultSize : saved.Size;
        State.Restore(saved.Hidden, saved.Tab, saved.Focus);
        try
        {
            var items = found?.Items ?? [];
            expandedPath = items.FirstOrDefault(x => x is not null && x.Name == "Expanded" && x.Type == GH_IO.Types.GH_Types.gh_string)?._string;
            Auto.On = items.FirstOrDefault(x => x is not null && x.Name == "Auto" && x.Type == GH_IO.Types.GH_Types.gh_bool)?._bool == true;
            // Matched to targets when the next solution resolves them (the .gh file's folder may not be known yet).
            manualOnly.Clear();
            unresolved.Clear();
            string? manual = items.FirstOrDefault(x => x is not null && x.Name == "ManualOnly" && x.Type == GH_IO.Types.GH_Types.gh_string)?._string;
            foreach (string path in (manual ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                unresolved.Add(path); // kept even if odd: an entry that can't match anything keeps auto-write off (fail safe)
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            expandedPath = null;
            Auto.On = false; // unreadable: auto-write off, so nothing is written automatically
        }
        Attributes?.ExpireLayout();
        return base.Read(reader);
    }
}
