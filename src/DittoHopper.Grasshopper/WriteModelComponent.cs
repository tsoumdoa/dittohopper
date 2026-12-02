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
/// review's counts. A file's row expands into the full review panel. Nothing reaches disk until the Write button is
/// clicked, and never during a solution: the write happens on Rhino's UI thread after the solution ends (see
/// docs/design.md, Evaluation order for writes). Nothing else writes: Write on every change and the Run input were
/// removed from v3a.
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
            "written until you click Write in the body. Writes go " +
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

    /// <summary>
    /// A definition saved by an earlier v3a head asked for a write this version doesn't make: Write on every change on, its
    /// exclusions, or a Run input. Ignored (nothing is written by it), with a remark.
    /// </summary>
    internal bool LegacyAutoIgnored { get; private set; }

    public const string LegacyAutoNote = "Write on every change and Run were removed in 0.3.0-beta.1; use the Write button.";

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
                (backup ? "keeps name.bak.3dm" : "no backup: can't be undone") + " · temp file, then swap · no render meshes", Status) { Good = statusGood };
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

    private bool refreshPending, followUp, followUpExpired, fromFollowUp;
    private string? pendingClick;

    protected override void BeforeSolveInstance()
    {
        Message = null;
        fromFollowUp = followUpExpired;
        followUpExpired = false;
        disk.Begin();
        base.BeforeSolveInstance();
    }

    protected override void AfterSolveInstance()
    {
        disk.End();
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
        if (LegacyAutoIgnored) AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, LegacyAutoNote);
        Files = [];
        var goos = new List<IGH_Goo>();
        da.GetDataList(0, goos);
        var paths = Texts(da, 1);
        pathText = string.Join(", ", paths);
        var scope = new LayerPatterns(Texts(da, 3));
        var gate = new LayerPatterns(Texts(da, 4));
        hasGate = gate.Text.Count > 0;
        gateKey = string.Join("\n", gate.Text.Select(t => $"{t.Length}:{t}"));
        da.GetData(5, ref backup);
        int v = 8;
        da.GetData(6, ref v);
        Summary = new([], false, hasGate);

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

        var files = new List<FileEntry>(models.Count);
        for (int i = 0; i < models.Count; i++) files.Add(Plan(i, models[i], resolved[i], settings, scope, gate));
        foreach (var key in diffs.Keys.Where(k => !files.Any(f => string.Equals(f.Path, k, StringComparison.OrdinalIgnoreCase))).ToList()) diffs.Remove(key);
        Files = files;
        Summary = new WriteSummary([.. files.Select(f => f.Plan)], files.Any(f => f.Model.OutOfDate), hasGate);

        foreach (var f in files)
        {
            string name = System.IO.Path.GetFileName(f.Path);
            if (f.Plan.Status == FileStatus.Error) AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, $"{name}: {f.Plan.Summary}");
            if (f.Plan.Facts.GateFailure is { } why && f.Plan.Status != FileStatus.NoChange)
                AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, $"{name} fails the gate, so nothing is written: {why}");
            foreach (var loss in f.Model.LossesFor(version)) AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, $"{name}: {loss}.");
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
        // What Merge Models and Split Model said about this Model (renames, conversions), which travels on it (v3b).
        foreach (var line in model.Report.Take(ReportNotes)) notes.Add("made: " + line);
        if (model.Report.Count > ReportNotes) notes.Add($"made: and {Describe.Count(model.Report.Count - ReportNotes)} more lines: see the Report of Merge Models, Split Model or Nest Layers");
        if (model.OutOfDate) notes.Add("the Model's document changed since this review");
        if (unconfirmed) notes.Add("this drive can't confirm file identity; aliases may not be detected");
        return new FileEntry(index, model, path, plan, run, review, notes, upstream) { IdentityUnconfirmed = unconfirmed, Leftover = leftover };
    }

    /// <summary>How many lines of a Model's Report (from Merge or Split) a file's row lists.</summary>
    private const int ReportNotes = 3;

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
        Post(PlanKey, null);
    }

    /// <summary>A click waiting for the solution in progress to end.</summary>
    public bool ClickPending => pendingClick is not null;

    /// <summary>
    /// The end of a solution of this component's definition. Nothing is written here (an outer definition may still be
    /// solving): a click made during the solution is posted with the plan it saw, and checked again when it runs.
    /// </summary>
    protected override void SolutionEnded(GH_Document document)
    {
        if (Locked || document.Context is GH_DocumentContext.Unloaded or GH_DocumentContext.Close)
        {
            pendingClick = null;
            return;
        }
        if (pendingClick is { } click)
        {
            pendingClick = null;
            if (click != PlanKey) Say("The review changed: check it and press Write again.");
            else Post(click, null);
        }
    }

    /// <summary>
    /// A write asked for, bound to what authorised it: the definition and this component, the review generation (any
    /// expiry, input change, edit or removal since moves it), the plan seen, and the live document a blank-path Open Model
    /// read with the active-document switch count then. It runs only if all of them still hold.
    /// </summary>
    private sealed record WriteRequest(GH_Document Document, long Generation, string Key, IReadOnlyList<string>? Only,
        IReadOnlyList<uint> LiveDocuments, long ActiveEpoch)
    {
        /// <summary>The Undo and Redo count of the definition when it was asked for: any since drops it, plan unchanged or not.</summary>
        public long Undos { get; init; }
    }

    /// <summary>
    /// How many Undos and Redos this component's definition has seen (v3b follow-up). An Undo or Redo drops a click still
    /// waiting for its solution to end and a write already posted, even when the plan is unchanged (a display-only undo):
    /// the user is going back, so the click no longer stands for what is on the canvas.
    /// </summary>
    private long undos;

    protected override void UndoneOrRedone(GH_Document document)
    {
        undos++;
        if (pendingClick is not null)
        {
            pendingClick = null;
            Say("The write was dropped: an Undo or Redo happened before it ran. Check the review and press Write again.");
        }
    }

    /// <summary>Moves on every expiry, input change, edit, removal and unload: a write asked for before it is dropped.</summary>
    private long generation;

    /// <summary>How many times this component expired: for tests.</summary>
    internal long Expiries { get; private set; }

    public override void ExpireSolution(bool recompute)
    {
        Expiries++;
        generation++;
        base.ExpireSolution(recompute);
    }

    /// <summary>Posts a write of the plan <paramref name="key"/> (only <paramref name="only"/>'s paths, when given) to the UI queue.</summary>
    private void Post(string key, IReadOnlyList<string>? only)
    {
        if (OnPingDocument() is not { } doc) return;
        PostedWrites++;
        var live = Files.Select(f => f.Model.LiveSource?.Document).OfType<uint>().Distinct().ToList();
        var request = new WriteRequest(doc, generation, key, only, live, UiQueue.ActiveDocumentEpoch) { Undos = undos };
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
        if (r.Undos != undos) return "an Undo or Redo happened after it was asked for";
        if (r.Generation != generation) return "the definition changed after it was asked for";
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
    /// written.
    /// </summary>
    private void Commit(WriteRequest request)
    {
        if (Invalid(request) is { } stale)
        {
            if (ReferenceEquals(OnPingDocument(), request.Document)) Say($"The write was dropped: {stale}. Check the review and press Write again.");
            return;
        }
        var (key, only) = (request.Key, request.Only);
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
                if (!e.Model.OutOfDate)
                    foreach (var origin in e.Model.Sources)
                        if (origin.Document is uint sn && RhinoDoc.FromRuntimeSerialNumber(sn) is { } live) DocumentChanges.Note(live);
            Say("Model changed since this review: Write waits for the next solution.");
            return;
        }
        var targets = entries.Where(e => e.Plan.WillWrite).ToList();
        if (targets.Count == 0)
        {
            Say("Every file is up to date: nothing to write.");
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
        Say(ModelWrite.CleanUp(Files[index].Path));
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

    public void SetGrouping(ObjectGrouping grouping)
    {
        State.Grouping = grouping;
        global::Grasshopper.Instances.InvalidateCanvas();
    }

    public void ToggleSection(string key)
    {
        State.ToggleCollapsed(key);
        global::Grasshopper.Instances.InvalidateCanvas();
    }

    public void ToggleChildren(ReviewRow row)
    {
        State.ToggleExpanded(row);
        global::Grasshopper.Instances.InvalidateCanvas();
    }

    /// <summary>Write Model has no preview to isolate in: a double-click focuses the row and zooms to it, as before.</summary>
    public void Isolate(ReviewRow? row)
    {
        if (row is null) return;
        Focus(row);
        ZoomToFocus();
    }

    public bool ZoomToFocus()
    {
        var doc = SnapshotSource.OpenDocument(this);
        if (ExpandedFile?.Run is not { } run || State.Focused is not { } row || doc?.Views.ActiveView is not { } view)
            return false;
        var status = row.Status switch { ReviewStatus.Added => SceneStatus.Added, ReviewStatus.Removed => SceneStatus.Removed, ReviewStatus.Event => SceneStatus.Event, _ => SceneStatus.Modified };
        var box = BoundingBox.Empty;
        foreach (var item in DiffScene.Of(run, State.ShownObjects(row), status, ghost: false, doc)) box.Union(item.Box);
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
        refreshPending = followUp = followUpExpired = fromFollowUp = false;
        disk.Moved();
    }

    public override void RemovedFromDocument(GH_Document document)
    {
        (Attributes as ReviewAttributes)?.Disarm();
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

    // ---- Saved with the .gh file: size, chips, tab, focus, By change / By object (format 2) and the expanded file. ----

    private const string Chunk = "DittoWrite";
    public const int SavedVersion = 2;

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
        chunk.SetInt32("Grouping", (int)State.Grouping);
        return base.Write(writer);
    }

    public override bool Read(GH_IReader reader)
    {
        var found = reader.FindChunk(Chunk);
        var saved = SavedState.Read(found);
        PanelSize = found is null ? DefaultSize : saved.Size;
        State.Restore(saved.Hidden, saved.Tab, saved.Focus, saved.Grouping);
        try
        {
            var items = found?.Items ?? [];
            expandedPath = items.FirstOrDefault(x => x is not null && x.Name == "Expanded" && x.Type == GH_IO.Types.GH_Types.gh_string)?._string;
            // Saved by an earlier head: Write on every change on ("Auto"), or its per-target exclusions ("ManualOnly"). Both
            // are ignored (their paths never resolved), with a remark: there is no automatic write any more.
            LegacyAutoIgnored = items.Any(x => x is not null && (x.Name == "Auto" && (x.Type != GH_IO.Types.GH_Types.gh_bool || x._bool)
                || x.Name == "ManualOnly" && (x.Type != GH_IO.Types.GH_Types.gh_string || !string.IsNullOrWhiteSpace(x._string))));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            expandedPath = null;
        }
        // Saved by an earlier v3a head in another input layout (Run, Backup, Version; Run, Version; Run alone…). Grasshopper
        // reads inputs by index, so the saved input chunks are put in this version's order by name first: absent inputs get
        // their defaults, and Run, with its wire, is dropped. No input ever reads another input's value or source.
        if (NormaliseInputs(reader)) LegacyAutoIgnored = true;
        Attributes?.ExpireLayout();
        return base.Read(reader);
    }

    /// <summary>
    /// Puts the saved input chunks (<c>param_input</c>) in this version's order, by each chunk's saved Name, before
    /// Grasshopper reads them by index: an input saved elsewhere moves to its own index, an input not saved gets a chunk of
    /// its default (Backup False, Version 8: what a new component has), and a chunk of an input this version doesn't have
    /// (Run) is dropped, with its source. Returns whether a Run input was saved. An archive whose input chunks don't all
    /// have names is read as it is.
    /// </summary>
    internal bool NormaliseInputs(GH_IReader reader)
    {
        if (reader is not GH_Chunk root) return false;
        var saved = root.Chunks.OfType<GH_Chunk>().Where(c => c.Name == "param_input").ToList();
        static string? NameOf(GH_Chunk c) => c.ItemExists("Name") ? c.GetString("Name") : null;
        bool run = saved.Any(c => NameOf(c) == "Run");
        var current = Params.Input.Select(p => p.Name).ToList();
        bool inOrder = saved.Count == current.Count && saved.OrderBy(c => c.Index).Select(c => (c.Index, NameOf(c)))
            .SequenceEqual(current.Select((n, i) => (i, (string?)n)));
        if (inOrder || saved.Any(c => NameOf(c) is null)) return run;
        var byName = new Dictionary<string, GH_Chunk>(StringComparer.Ordinal);
        foreach (var c in saved.OrderBy(c => c.Index)) byName.TryAdd(NameOf(c)!, c);
        WriteModelComponent? defaults = null; // a new component's inputs: their defaults, and no source
        var chunks = new List<GH_LooseChunk>();
        for (int i = 0; i < current.Count; i++)
        {
            var copy = new GH_LooseChunk("param_input");
            if (byName.TryGetValue(current[i], out var own)) copy.CopyValuesFromChunk(own);
            else if (!(defaults ??= new WriteModelComponent()).Params.Input[i].Write(copy)) return run;
            chunks.Add(copy);
        }
        foreach (var c in saved) root.RemoveChunk(c);
        for (int i = 0; i < chunks.Count; i++) ((GH_Chunk)root.CreateChunk("param_input", i)).CopyValuesFromChunk(chunks[i]);
        return run;
    }

}
