using System.Drawing;
using DittoHopper.Core;
using DittoHopper.Rhino;
using DittoHopper.Rhino.Tests;
using GH_IO.Serialization;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Types;
using Rhino;
using Rhino.FileIO;
using Rhino.Geometry;
using Xunit;
using Xunit.Abstractions;
using Model = DittoHopper.Rhino.Tests.Model;
using DModel = DittoHopper.Rhino.Model;

namespace DittoHopper.Grasshopper.Tests;

/// <summary>
/// v3a in real definitions: Open Model → Write Model → Open Model round trips; unchanged files skipped untouched; a file
/// changed on disk after the review not overwritten; a failed temp file leaving every target alone; auto-write with and
/// without a loop; no write during a solution (a queued click, Run); a reader of the written file expiring once; the
/// obsolete Snapshot in a v2 definition; Filter Model's caching and the shared file cache; and the body's hit regions and
/// saved state. Fixtures are generated into temp folders; no .3dm is committed.
/// </summary>
[Collection("Rhino")]
[Trait("Category", "RhinoIntegration")]
public sealed class WriteModelTests(RhinoHost host, ITestOutputHelper output)
{
    private static string Folder(string name) =>
        Directory.CreateDirectory(Path.Combine(FixturePair.RunDirectory, "write-" + name + "-" + Guid.NewGuid().ToString("N")[..6])).FullName;

    private static string Rich(string folder, string name = "rich.3dm", bool subd = false)
    {
        string path = Path.Combine(folder, name);
        using var f = new File3dm();
        RichModel.Build(f, subd);
        Assert.True(f.WriteWithLog(path, new File3dmWriteOptions(), out var log), log);
        return path;
    }

    /// <summary>A small model: a column on Structure, a wall on Walls.</summary>
    private static string Small(string folder, string name, double columnZ = 0)
    {
        string path = Path.Combine(folder, name);
        using var f = new File3dm();
        Model.Setup(f);
        int structure = Model.Layer(f, "Structure");
        int columns = Model.Layer(f, "Columns", parent: structure);
        int walls = Model.Layer(f, "Walls");
        var column = Model.Attr(columns, "column");
        column.ObjectId = Model.NameGuid("column");
        f.Objects.AddBrep(Brep.CreateFromBox(new BoundingBox(new Point3d(0, 0, columnZ), new Point3d(400, 400, 3000 + columnZ))), column);
        var wall = Model.Attr(walls, "wall");
        wall.ObjectId = Model.NameGuid("wall");
        f.Objects.AddCurve(new LineCurve(new Point3d(0, 1000, 0), new Point3d(4000, 1000, 0)), wall);
        Assert.True(f.Write(path, 8));
        return path;
    }

    private sealed record Def(GH_Document Doc, OpenModelComponent Open, WriteModelComponent Write) : IDisposable
    {
        public void Dispose() => Doc.Dispose();
    }

    /// <summary>Open Model on <paramref name="source"/> → Write Model to <paramref name="target"/>, in a .gh saved in <paramref name="folder"/>.</summary>
    private static Def Build(string folder, string source, string target, Action<WriteModelComponent>? setup = null)
    {
        var doc = new GH_Document { Enabled = true, FilePath = Path.Combine(folder, "definition.gh") };
        var open = Gh.Add<OpenModelComponent>(doc);
        Gh.Set(open.Params.Input[0], new GH_String(source));
        var write = Gh.Add<WriteModelComponent>(doc);
        Gh.Wire(open.Params.Output[0], write.Params.Input[0]);
        Gh.Set(write.Params.Input[1], new GH_String(target));
        setup?.Invoke(write);
        Gh.Solve(doc);
        return new Def(doc, open, write);
    }

    private static void Unrelated(GH_Document doc)
    {
        doc.NewSolution(false, GH_SolutionMode.Silent);
        Gh.Idle();
    }

    /// <summary>Runs what is scheduled: the write's own refresh and any follow-up, past their debounce.</summary>
    private static void Settle(GH_Document doc, ref long now)
    {
        now += 10_000;
        Unrelated(doc);
        now += 10_000;
        Unrelated(doc);
    }

    private static FileStatus Status(WriteModelComponent w, int i = 0) => w.Files[i].Plan.Status;

    private static (byte[] Bytes, DateTime Time) Disk(string path) => (File.ReadAllBytes(path), File.GetLastWriteTimeUtc(path));

    private T Clocked<T>(Func<Func<long>, T> body)
    {
        long now = 0;
        SnapshotSource.Clock = () => now;
        try { return body(() => now += 10_000); }
        finally { SnapshotSource.Clock = () => Environment.TickCount64; }
    }

    /// <summary>
    /// Acceptance: Open → Write to a new path, then Open that file again: Model Diff between the two reports 0 changes,
    /// the fingerprints are equal, and the next plan says no change.
    /// </summary>
    [RhinoFact]
    public void OpenWriteOpenRoundTripsWithNoChanges() => host.Run(() =>
    {
        Gh.Load();
        string folder = Folder("roundtrip");
        string source = Rich(folder);
        using var d = Build(folder, source, "out/{Name}-issued.3dm");
        Assert.True(Gh.Errors(d.Write).Length == 0, Gh.Errors(d.Write));
        string target = Path.Combine(folder, "out", "rich-issued.3dm");
        Assert.Equal([target], Gh.Texts(d.Write, 1));
        Assert.Equal(FileStatus.New, Status(d.Write));
        Assert.Contains("creates its folder", d.Write.Files[0].Plan.Notes);
        Assert.True(d.Write.Summary.CanWrite);
        Assert.False(File.Exists(target)); // nothing is written by solving

        d.Write.ClickWrite(); Gh.Idle();
        Assert.True(File.Exists(target));
        Assert.Equal(1, d.Write.FilesWritten);
        Assert.StartsWith("Wrote 1 file", d.Write.Status);
        Gh.Solve(d.Doc);
        Assert.Equal(FileStatus.NoChange, Status(d.Write));
        Assert.Equal([true], Gh.Out(d.Write, 2).Select(g => ((GH_Boolean)g).Value));
        Assert.DoesNotContain("round-trip loss", Gh.Errors(d.Write));

        // Open the written file again and diff it against the source: nothing changed.
        var reopen = Gh.Add<OpenModelComponent>(d.Doc);
        Gh.Set(reopen.Params.Input[0], new GH_String(target));
        var diff = Gh.Add<ModelDiffComponent>(d.Doc);
        Gh.Wire(d.Open.Params.Output[0], diff.Params.Input[0]);
        Gh.Wire(reopen.Params.Output[0], diff.Params.Input[1]);
        Gh.Set(diff.Params.Input[4], new GH_String("*"));
        Gh.Solve(d.Doc);
        var a = ((ModelGoo)Assert.Single(Gh.Out(d.Open, 0))).Value;
        var b = ((ModelGoo)Assert.Single(Gh.Out(reopen, 0))).Value;
        Assert.Equal(a.Fingerprint.Value, b.Fingerprint.Value);
        Assert.Equal(0, diff.Run!.Result.ChangeSets.Count + diff.Run.Result.TableEvents.Count);
        Assert.True(((GH_Boolean)Assert.Single(Gh.Out(diff, 3))).Value);
    });

    /// <summary>Acceptance: writing an unchanged Model skips the file and leaves its bytes and modified time alone.</summary>
    [RhinoFact]
    public void AnUnchangedModelSkipsTheFileAndLeavesItAlone() => host.Run(() =>
    {
        Gh.Load();
        string folder = Folder("unchanged");
        string source = Small(folder, "a.3dm");
        string target = Path.Combine(folder, "copy.3dm");
        using var d = Build(folder, source, target);
        d.Write.ClickWrite(); Gh.Idle();
        Gh.Solve(d.Doc);
        Assert.Equal(FileStatus.NoChange, Status(d.Write));
        Assert.Equal("no change · skipped", d.Write.Files[0].Plan.Summary);
        Assert.False(d.Write.Summary.CanWrite);
        var before = Disk(target);
        int runs = d.Write.WriteRuns;

        d.Write.ClickWrite(); Gh.Idle();
        Gh.Set(d.Write.Params.Input[5], new GH_Boolean(true)); // Run True as well
        Gh.Solve(d.Doc);
        Gh.Set(d.Write.Params.Input[5], new GH_Boolean(false));
        Gh.Solve(d.Doc);
        Assert.Equal(runs, d.Write.WriteRuns);
        Assert.Equal(before.Bytes, File.ReadAllBytes(target));
        Assert.Equal(before.Time, File.GetLastWriteTimeUtc(target));
        Assert.Equal("NO CHANGE", d.Write.Verdict.Badge);
    });

    /// <summary>Acceptance: a file changed on disk after the review is not overwritten; the row says so.</summary>
    [RhinoFact]
    public void AFileChangedOnDiskAfterTheReviewIsNotOverwritten() => host.Run(() =>
    {
        Gh.Load();
        string folder = Folder("raced");
        string source = Small(folder, "a.3dm", columnZ: 500);
        string target = Small(folder, "target.3dm");
        using var d = Build(folder, source, target);
        Assert.Equal(FileStatus.Changed, Status(d.Write));
        Assert.Contains("~1", d.Write.Files[0].Plan.Summary);
        Assert.True(d.Write.Files[0].Run is not null);

        // Someone saves the target after the review, before Write is pressed.
        File.WriteAllBytes(target, File.ReadAllBytes(source)[..200]);
        var raced = Disk(target);
        d.Write.ClickWrite(); Gh.Idle();
        Assert.Equal(raced.Bytes, File.ReadAllBytes(target));
        Assert.Equal(0, d.Write.FilesWritten);
        Assert.Contains("changed on disk since this review", d.Write.View.Files!.Rows[0].Outcome);
        Gh.Solve(d.Doc);
        Assert.Equal([false], Gh.Out(d.Write, 2).Select(g => ((GH_Boolean)g).Value));
        Assert.Contains("changed on disk since this review", d.Write.View.Files!.Rows[0].Outcome);
    });

    /// <summary>Acceptance: a failure while writing a temp file leaves every target untouched.</summary>
    [RhinoFact]
    public void AFailedTempFileLeavesEveryTargetUntouched() => host.Run(() =>
    {
        Gh.Load();
        string folder = Folder("temp-fault");
        string a = Small(folder, "a.3dm", columnZ: 500), b = Small(folder, "b.3dm", columnZ: 700);
        string ta = Small(folder, "ta.3dm"), tb = Small(folder, "tb.3dm");
        using var doc = new GH_Document { Enabled = true, FilePath = Path.Combine(folder, "definition.gh") };
        var oa = Gh.Add<OpenModelComponent>(doc);
        Gh.Set(oa.Params.Input[0], new GH_String(a));
        var ob = Gh.Add<OpenModelComponent>(doc);
        Gh.Set(ob.Params.Input[0], new GH_String(b));
        var write = Gh.Add<WriteModelComponent>(doc);
        Gh.Wire(oa.Params.Output[0], write.Params.Input[0]);
        Gh.Wire(ob.Params.Output[0], write.Params.Input[0]);
        Gh.Set(write.Params.Input[1], new GH_String("ta.3dm"), new GH_String("tb.3dm"));
        Gh.Solve(doc);
        Assert.Equal(2, write.Summary.ToWrite);
        Assert.Equal("Write 2 files", write.Summary.Button);
        var before = new[] { Disk(ta), Disk(tb) };
        ModelWrite.AfterTemp = p => { if (p.EndsWith("tb.3dm", StringComparison.OrdinalIgnoreCase)) throw new IOException("disk full (injected)"); };
        try { write.ClickWrite(); Gh.Idle(); }
        finally { ModelWrite.AfterTemp = null; }
        foreach (var (path, was) in new[] { ta, tb }.Zip(before))
        {
            Assert.Equal(was.Bytes, File.ReadAllBytes(path));
            Assert.Equal(was.Time, File.GetLastWriteTimeUtc(path));
        }
        Assert.Empty(Directory.EnumerateFiles(folder, "*.dittohopper-*"));
        Assert.All(write.View.Files!.Rows, r => Assert.Contains("no file was changed", r.Outcome));
        Assert.Equal(0, write.FilesWritten);
    });

    /// <summary>
    /// Acceptance: a Write Model writing a file that an Open Model upstream of it reads, with auto-write on, writes at most
    /// once and then stops with its remark. Here it never auto-writes it (the target is in its own provenance); a manual
    /// Write writes it once, and the next review says no change, so nothing loops.
    /// </summary>
    [RhinoFact]
    public void AutoWriteOnAFileReadUpstreamWritesAtMostOnce() => host.Run(() => Clocked(tick =>
    {
        Gh.Load();
        string folder = Folder("loop");
        string target = Small(folder, "a.3dm");
        var doc = new GH_Document { Enabled = true, FilePath = Path.Combine(folder, "definition.gh") };
        using var _ = doc;
        var open = Gh.Add<OpenModelComponent>(doc);
        Gh.Set(open.Params.Input[0], new GH_String(target));
        var filter = Gh.Add<FilterModelComponent>(doc);
        Gh.Wire(open.Params.Output[0], filter.Params.Input[0]);
        Gh.Set(filter.Params.Input[1], new GH_String("Structure*"));
        var write = Gh.Add<WriteModelComponent>(doc);
        Gh.Wire(filter.Params.Output[0], write.Params.Input[0]);
        Gh.Set(write.Params.Input[1], new GH_String("a.3dm"));
        write.SetAuto(true);
        Gh.Solve(doc);
        Assert.Equal(FileStatus.Changed, Status(write)); // the filter drops the wall
        Assert.True(write.Files[0].ReadUpstream);
        for (int i = 0; i < 4; i++) { tick(); Unrelated(doc); }
        Assert.Equal(0, write.FilesWritten);
        Assert.Contains(write.RuntimeMessages(GH_RuntimeMessageLevel.Remark), m => m.Contains("a.3dm is read upstream") && m.Contains("press Write"));

        write.ClickWrite(); Gh.Idle();
        Assert.Equal(1, write.FilesWritten);
        for (int i = 0; i < 6; i++) { tick(); Unrelated(doc); }
        Gh.Solve(doc);
        Assert.Equal(1, write.FilesWritten);
        Assert.Equal(FileStatus.NoChange, Status(write));
        Assert.Single(((ModelGoo)Assert.Single(Gh.Out(open, 0))).Value.Objects); // Open Model read the written file
        return 0;
    }));

    /// <summary>
    /// Auto-write without a loop: it writes after a solution that changes the plan, the solution its write starts never
    /// writes again, content it last wrote is never rewritten, and a reader of the written file expires once.
    /// </summary>
    [RhinoFact]
    public void AutoWriteWritesEachChangeOnceAndAReaderOfTheFileExpiresOnce() => host.Run(() => Clocked(tick =>
    {
        Gh.Load();
        string folder = Folder("auto");
        string source = Small(folder, "a.3dm");
        string target = Path.Combine(folder, "b.3dm");
        using var d = Build(folder, source, target, w => w.SetAuto(true));
        // The first solution with auto on wrote the new file after it ended.
        Assert.Equal(1, d.Write.FilesWritten);
        Assert.True(File.Exists(target));
        // A reader of the written file in the same definition.
        var reader = Gh.Add<OpenModelComponent>(d.Doc);
        Gh.Set(reader.Params.Input[0], new GH_String(target));
        Gh.Solve(d.Doc);
        int solves = reader.Solves;
        for (int i = 0; i < 4; i++) { tick(); Unrelated(d.Doc); }
        Assert.Equal(1, d.Write.FilesWritten);
        Assert.Equal(FileStatus.NoChange, Status(d.Write));
        Assert.Equal(solves, reader.Solves);

        // The source changes on disk: the next solution plans a change, and it is written once.
        File.Copy(Small(folder, "a2.3dm", columnZ: 250), source, overwrite: true);
        tick();
        Unrelated(d.Doc);
        for (int i = 0; i < 4; i++) { tick(); Unrelated(d.Doc); }
        Assert.Equal(2, d.Write.FilesWritten);
        Assert.Equal(FileStatus.NoChange, Status(d.Write));
        // The reader expired once for the write, read the new file, and settled.
        Assert.Equal(solves + 1, reader.Solves);
        int settled = reader.Solves;
        for (int i = 0; i < 3; i++) { tick(); Unrelated(d.Doc); }
        Assert.Equal(settled, reader.Solves);
        Assert.Equal(2, d.Write.WriteRuns);
        return 0;
    }));

    /// <summary>Five auto-writes of one target within a minute turn auto-write off, with a warning.</summary>
    [RhinoFact]
    public void TheAutoWriteSafetyNetTurnsItselfOff() => host.Run(() =>
    {
        Gh.Load();
        string folder = Folder("net");
        string source = Small(folder, "a.3dm");
        long now = 0;
        SnapshotSource.Clock = () => now;
        try
        {
            using var d = Build(folder, source, "b.3dm", w => w.SetAuto(true));
            for (int i = 1; i <= 6; i++)
            {
                // Something outside the definition's provenance keeps changing the source (another definition, say).
                File.Copy(Small(folder, $"v{i}.3dm", columnZ: 100 * i), source, overwrite: true);
                now += 2_000; // well within a minute
                Unrelated(d.Doc);
                Unrelated(d.Doc);
            }
            Assert.Equal(AutoWritePolicy.Limit, d.Write.FilesWritten);
            Assert.False(d.Write.Auto.On);
            Gh.Solve(d.Doc);
            Assert.Contains("5 times within a minute", Gh.Errors(d.Write));
        }
        finally { SnapshotSource.Clock = () => Environment.TickCount64; }
    });

    /// <summary>A component that presses Write Model's button while the solution runs, and checks the target isn't written then.</summary>
    private sealed class Clicker : GH_Component
    {
        public WriteModelComponent? Writer;
        public string? Target;
        public bool ExistedAtClick = true, Clicked;
        /// <summary>Upstream of Write Model's Path: the path it passes on after clicking, so the click's solution changes the plan.</summary>
        public string? OutPath;
        public Clicker() : base("Clicker", "Click", "Test only.", "Test", "Test") { }
        public override Guid ComponentGuid => new("6f0a3c1e-2b4d-4e6f-8a9b-1c2d3e4f5a61");
        protected override void RegisterInputParams(GH_InputParamManager p) { }
        protected override void RegisterOutputParams(GH_OutputParamManager p) => p.AddTextParameter("Path", "Path", "Test only.", GH_ParamAccess.item);

        protected override void SolveInstance(IGH_DataAccess da)
        {
            if (OutPath is not null) da.SetData(0, OutPath);
            if (Writer is null || Clicked) return;
            Clicked = true;
            Writer.ClickWrite(); Gh.Idle();
            ExistedAtClick = File.Exists(Target);
        }
    }

    /// <summary>
    /// No write during a solution: a click while a solution runs waits for it to end, and is dropped when that solution
    /// changed the plan; a True on Run writes that solution's plan after it ends.
    /// </summary>
    [RhinoFact]
    public void NoWriteHappensDuringASolution() => host.Run(() =>
    {
        Gh.Load();
        string folder = Folder("evaluation");
        string source = Small(folder, "a.3dm");
        string target = Path.Combine(folder, "b.3dm");
        using var d = Build(folder, source, target);

        // A click during a solution that doesn't change the plan: written after the solution ends, not during it.
        var clicker = new Clicker { Writer = d.Write, Target = target };
        clicker.CreateAttributes();
        d.Doc.AddObject(clicker, false);
        Gh.Solve(d.Doc);
        Assert.True(clicker.Clicked);
        Assert.False(clicker.ExistedAtClick);
        Assert.True(File.Exists(target));
        Assert.Equal(1, d.Write.FilesWritten);
        d.Doc.RemoveObject(clicker, false);

        // A click during a solution that changes the plan (another target): dropped, nothing written.
        string other = Path.Combine(folder, "c.3dm");
        var changer = new Clicker { Writer = d.Write, Target = other, OutPath = other };
        changer.CreateAttributes();
        d.Doc.AddObject(changer, false);
        d.Write.Params.Input[1].RemoveAllSources();
        ((GH_PersistentParam<GH_String>)d.Write.Params.Input[1]).PersistentData.Clear();
        Gh.Wire(changer.Params.Output[0], d.Write.Params.Input[1]);
        Gh.Solve(d.Doc);
        Assert.True(changer.Clicked);
        Assert.Equal(1, d.Write.FilesWritten);
        Assert.False(File.Exists(other));
        Assert.Contains("The review changed", d.Write.Status);
        changer.Writer = null;
        Gh.Solve(d.Doc);
        Assert.Equal(FileStatus.New, Status(d.Write));

        // Run True: written after that solution, and only then.
        var probe = new Clicker { Target = other };
        probe.CreateAttributes();
        d.Doc.AddObject(probe, false);
        Gh.Set(d.Write.Params.Input[5], new GH_Boolean(true));
        Gh.Solve(d.Doc);
        Assert.True(File.Exists(other));
        Assert.Equal(2, d.Write.FilesWritten);
        Gh.Set(d.Write.Params.Input[5], new GH_Boolean(false));
        Gh.Solve(d.Doc);
        Assert.Equal(2, d.Write.FilesWritten);

        // Run True in a solution with an error writes nothing.
        Gh.Set(d.Write.Params.Input[7], new GH_Integer(6));
        Gh.Set(d.Write.Params.Input[5], new GH_Boolean(true));
        Gh.Solve(d.Doc);
        Assert.Contains("Version must be 8 or 7", Gh.Errors(d.Write));
        Assert.Equal(2, d.Write.FilesWritten);
        Assert.Contains("Run was True, but Write Model had an error", d.Write.Status);
    });

    [RhinoFact]
    public void PathsResolveWithTokensAndRelativePathsNeedASavedDefinition() => host.Run(() =>
    {
        Gh.Load();
        string folder = Folder("paths");
        string a = Small(folder, "a.3dm"), b = Small(folder, "b.3dm", columnZ: 10);
        var doc = new GH_Document { Enabled = true };
        using var _ = doc;
        var oa = Gh.Add<OpenModelComponent>(doc);
        Gh.Set(oa.Params.Input[0], new GH_String(a));
        var ob = Gh.Add<OpenModelComponent>(doc);
        Gh.Set(ob.Params.Input[0], new GH_String(b));
        var write = Gh.Add<WriteModelComponent>(doc);
        Gh.Wire(oa.Params.Output[0], write.Params.Input[0]);
        Gh.Wire(ob.Params.Output[0], write.Params.Input[0]);
        Gh.Set(write.Params.Input[1], new GH_String("out/{Name}-{Index}.3dm"));
        Gh.Solve(doc);
        // The .gh file isn't saved: a relative path is an error, and so is a relative Source on Open Model.
        Assert.Contains("isn't saved yet", Gh.Errors(write));
        doc.FilePath = Path.Combine(folder, "def.gh");
        Gh.Solve(doc);
        Assert.Equal([Path.Combine(folder, "out", "a-0.3dm"), Path.Combine(folder, "out", "b-1.3dm")], Gh.Texts(write, 1));
        Gh.Set(write.Params.Input[1], new GH_String("out/same.3dm"));
        Gh.Solve(doc);
        Assert.Contains("use a token", Gh.Errors(write));
        Gh.Set(write.Params.Input[1], new GH_String("out/{Part}.3dm"));
        Gh.Solve(doc);
        Assert.Contains("{Part}", Gh.Errors(write));

    });

    [RhinoFact]
    public void VersionBackupGateAndAnOpenTargetAreHonoured() => host.Run(() =>
    {
        Gh.Load();
        string folder = Folder("options");
        string source = Small(folder, "a.3dm", columnZ: 500);
        string target = Small(folder, "t.3dm");
        // An older file on disk: the row warns before writing 8.
        using (var old = File3dm.Read(target)) Assert.True(old.Write(target, 7));
        using var d = Build(folder, source, target);
        Assert.Contains(d.Write.Files[0].Plan.Notes, n => n.Contains("file on disk is version 7; writing 8"));
        // Backup, Version 7.
        Gh.Set(d.Write.Params.Input[6], new GH_Boolean(true));
        Gh.Set(d.Write.Params.Input[7], new GH_Integer(7));
        Gh.Solve(d.Doc);
        Assert.DoesNotContain(d.Write.Files[0].Plan.Notes, n => n.Contains("version 7"));
        var before = File.ReadAllBytes(target);
        d.Write.ClickWrite(); Gh.Idle();
        Assert.Equal(70, File3dm.ReadArchiveVersion(target));
        Assert.Equal(before, File.ReadAllBytes(ModelWrite.BackupPath(target)));
        Gh.Solve(d.Doc);
        Assert.Equal(FileStatus.NoChange, Status(d.Write));

        // A failing gate blocks the write.
        File.Copy(Small(folder, "moved.3dm", columnZ: 900), source, overwrite: true);
        Gh.Set(d.Write.Params.Input[4], new GH_String("Structure::*"));
        Gh.Solve(d.Doc);
        Assert.Equal("FAIL", d.Write.Verdict.Badge);
        Assert.False(d.Write.Summary.CanWrite);
        int written = d.Write.FilesWritten;
        d.Write.ClickWrite(); Gh.Idle();
        Assert.Equal(written, d.Write.FilesWritten);
        Assert.Contains("fails the gate", d.Write.Status);

        // A target open as a document in this Rhino is refused.
        Gh.Set(d.Write.Params.Input[4], new GH_String("Walls"));
        var rhino = RhinoDoc.OpenHeadless(target);
        try
        {
            Gh.Solve(d.Doc);
            Assert.Equal(FileStatus.Error, Status(d.Write));
            Assert.Contains("open in Rhino", d.Write.Files[0].Plan.Summary);
            Assert.False(d.Write.Summary.CanWrite);
        }
        finally { rhino.Dispose(); }
        Gh.Solve(d.Doc);
        Assert.True(d.Write.Summary.CanWrite);
    });

    /// <summary>A live document's Model that changed since the review is stale: Write waits for the next solution.</summary>
    [RhinoFact]
    public void AModelOfTheOpenDocumentThatChangedIsStale() => host.Run(() =>
    {
        Gh.Load();
        string folder = Folder("live");
        string source = Small(folder, "a.3dm");
        var rhino = RhinoDoc.OpenHeadless(source);
        var previous = RhinoDoc.ActiveDoc;
        RhinoDoc.ActiveDoc = rhino;
        try
        {
            using var d = Build(folder, "", "b.3dm");
            Assert.Equal("Live", d.Open.Message);
            Assert.True(d.Write.Summary.CanWrite);
            rhino.Objects.AddPoint(new Point3d(1, 2, 3));
            DocumentChanges.Note(rhino);
            Assert.True(d.Write.Files[0].Model.OutOfDate);
            // The review was of the model before the edit: Write waits for the next solution, and writes nothing now.
            d.Write.ClickWrite(); Gh.Idle();
            Assert.False(File.Exists(Path.Combine(folder, "b.3dm")));
            Assert.Contains("Write waits for the next solution", d.Write.Status);
            Gh.Solve(d.Doc);
            Assert.False(d.Write.Summary.Stale);
            d.Write.ClickWrite(); Gh.Idle();
            Assert.True(File.Exists(Path.Combine(folder, "b.3dm")), d.Write.Status);
            Assert.Equal(3, ModelReader.FromFile(Path.Combine(folder, "b.3dm")).Objects.Count);
        }
        finally
        {
            RhinoDoc.ActiveDoc = previous;
            rhino.Dispose();
        }
    });

    /// <summary>Acceptance: a v2 definition with a Snapshot still opens and solves, its Layers filter included.</summary>
    [RhinoFact]
    public void AV2DefinitionWithASnapshotOpensAndSolves() => host.Run(() =>
    {
        Gh.Load();
        Gh.Register();
        string folder = Folder("v2");
        string a = Small(folder, "a.3dm"), b = Small(folder, "b.3dm", columnZ: 500);
        string gh = Path.Combine(folder, "v2.gh");
        using (var doc = new GH_Document { Enabled = true })
        {
            var sa = Gh.Add<SnapshotComponent>(doc);
            Gh.Set(sa.Params.Input[0], new GH_String(a));
            Gh.Set(sa.Params.Input[1], new GH_String("Structure::*"));
            var sb = Gh.Add<SnapshotComponent>(doc);
            Gh.Set(sb.Params.Input[0], new GH_String(b));
            Gh.Set(sb.Params.Input[1], new GH_String("Structure::*"));
            var diff = Gh.Add<ModelDiffComponent>(doc);
            Gh.Wire(sa.Params.Output[0], diff.Params.Input[0]);
            Gh.Wire(sb.Params.Output[0], diff.Params.Input[1]);
            var archive = new GH_Archive();
            Assert.True(archive.AppendObject(doc, "Definition"));
            Assert.True(archive.WriteToFile(gh, true, false));
        }
        var opened = new GH_Archive();
        Assert.True(opened.ReadFromFile(gh));
        using var reopened = new GH_Document { Enabled = true };
        Assert.True(opened.ExtractObject(reopened, "Definition"));
        Gh.Solve(reopened);
        var snapshots = reopened.Objects.OfType<SnapshotComponent>().ToList();
        Assert.Equal(2, snapshots.Count);
        Assert.All(snapshots, s => Assert.Contains(s.RuntimeMessages(GH_RuntimeMessageLevel.Remark), m => m.Contains("obsolete")));
        Assert.All(snapshots, s => Assert.True(Gh.Errors(s).Length == 0, Gh.Errors(s)));
        var model = ((ModelGoo)Assert.Single(Gh.Out(snapshots[0], 0))).Value;
        Assert.Equal(["column"], model.Objects.Select(o => o.Attributes.GetUserString(Model.TruthKey)));
        var reopenedDiff = reopened.Objects.OfType<ModelDiffComponent>().Single();
        Assert.True(Gh.Errors(reopenedDiff).Length == 0, Gh.Errors(reopenedDiff));
        Assert.Single(reopenedDiff.Run!.Modified);
    });

    /// <summary>
    /// Filter Model hands the same Model on for the same input and patterns, so Model Diff doesn't match again; Open
    /// Model and a path on Model Diff read one file once, through the shared cache.
    /// </summary>
    [RhinoFact]
    public void FilterModelCachesAndEveryReaderSharesOneRead() => host.Run(() =>
    {
        Gh.Load();
        string folder = Folder("cache");
        string a = Small(folder, "a.3dm"), b = Small(folder, "b.3dm", columnZ: 100);
        using var doc = new GH_Document { Enabled = true, FilePath = Path.Combine(folder, "d.gh") };
        int reads = ModelFiles.Reads;
        var open = Gh.Add<OpenModelComponent>(doc);
        Gh.Set(open.Params.Input[0], new GH_String(a));
        var filter = Gh.Add<FilterModelComponent>(doc);
        Gh.Wire(open.Params.Output[0], filter.Params.Input[0]);
        Gh.Set(filter.Params.Input[1], new GH_String("Structure::*"));
        var diff = Gh.Add<ModelDiffComponent>(doc);
        Gh.Wire(filter.Params.Output[0], diff.Params.Input[0]);
        Gh.Set<IGH_Goo>(diff.Params.Input[1], new GH_String(b));
        var direct = Gh.Add<ModelDiffComponent>(doc);
        Gh.Set<IGH_Goo>(direct.Params.Input[0], new GH_String(a)); // the same file as Open Model's
        Gh.Set<IGH_Goo>(direct.Params.Input[1], new GH_String(b));
        Gh.Solve(doc);
        Assert.Equal(reads + 2, ModelFiles.Reads); // a.3dm and b.3dm, once each, for three readers
        var first = ((ModelGoo)Assert.Single(Gh.Out(filter, 0))).Value;
        int matches = diff.MatchRuns;
        Gh.Solve(doc);
        Assert.Same(first, ((ModelGoo)Assert.Single(Gh.Out(filter, 0))).Value);
        Assert.Equal(1, filter.Filters);
        Assert.Equal(matches, diff.MatchRuns);
        Assert.Equal(reads + 2, ModelFiles.Reads);
        Assert.Equal(["Columns", "Structure"], first.Layers.Select(l => l.Name).Order());
    });

    /// <summary>The body: rows, Write and Open panel hits; a row opens its review and ‹ Files goes back; state saved with the .gh file.</summary>
    [RhinoFact]
    public void TheBodyListsFilesOpensAReviewAndSavesItsState() => host.Run(() =>
    {
        Gh.Load();
        Gh.Register();
        string folder = Folder("body");
        string source = Small(folder, "a.3dm", columnZ: 500);
        string target = Small(folder, "t.3dm");
        using var d = Build(folder, source, target);
        var attributes = (ReviewAttributes)d.Write.Attributes;
        List<ReviewPanel.Hit> Paint()
        {
            attributes.ExpireLayout();
            attributes.PerformLayout();
            using var bitmap = new Bitmap(10, 10);
            using var g = Graphics.FromImage(bitmap);
            float scroll = 0;
            attributes.Panel.Paint(g, attributes.Body, d.Write.View, ref scroll, null, 1);
            return [.. attributes.Panel.Hits];
        }
        var hits = Paint();
        Assert.Contains(hits, h => h.Part == ReviewPanel.Part.File && h.Index == 0);
        Assert.Contains(hits, h => h.Part == ReviewPanel.Part.Write);
        Assert.Contains(hits, h => h.Part == ReviewPanel.Part.Open);
        Assert.Equal("Write", d.Write.View.Files!.Bar.Button);
        Assert.True(d.Write.View.Files.Bar.Enabled);

        d.Write.OpenFile(0);
        Assert.Equal(0, d.Write.Expanded);
        Assert.NotNull(d.Write.Review);
        hits = Paint();
        Assert.Contains(hits, h => h.Part == ReviewPanel.Part.Back);
        Assert.Contains(hits, h => h.Part == ReviewPanel.Part.Row);
        Assert.Contains(hits, h => h.Part == ReviewPanel.Part.Write);
        d.Write.ToggleFilter(RowFilter.Events);

        // Saved with the .gh file: the expanded file, the chips, auto-write (set without a solve, so nothing is written here).
        d.Write.Auto.On = true;
        string gh = Path.Combine(folder, "body.gh");
        var archive = new GH_Archive();
        Assert.True(archive.AppendObject(d.Doc, "Definition"));
        Assert.True(archive.WriteToFile(gh, true, false));
        var opened = new GH_Archive();
        Assert.True(opened.ReadFromFile(gh));
        using var reopened = new GH_Document { Enabled = true, FilePath = gh };
        Assert.True(opened.ExtractObject(reopened, "Definition"));
        var again = reopened.Objects.OfType<WriteModelComponent>().Single();
        Assert.True(again.Auto.On);
        Assert.Equal([RowFilter.Events], again.State.Hidden);
        again.SetAuto(false); // don't write while checking the reopened state
        Gh.Solve(reopened);
        Assert.Equal(0, again.Expanded);

        d.Write.OpenFile(null);
        Assert.Null(d.Write.Expanded);
        Assert.Contains(Paint(), h => h.Part == ReviewPanel.Part.File);
        output.WriteLine(string.Join(" | ", d.Write.View.Files.Rows.Select(r => $"{r.Name}: {r.Summary}")));
    });
}
