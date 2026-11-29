using DittoHopper.Core;
using DittoHopper.Rhino;
using DittoHopper.Rhino.Tests;
using GH_IO.Serialization;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Types;
using Rhino;
using Rhino.DocObjects;
using Rhino.FileIO;
using Rhino.Geometry;
using Xunit;
using Xunit.Abstractions;
using Model = DittoHopper.Rhino.Tests.Model;

namespace DittoHopper.Grasshopper.Tests;

/// <summary>Sol's review of PR #12, the Grasshopper probes: one test each.</summary>
[Collection("Rhino")]
[Trait("Category", "RhinoIntegration")]
public sealed class WriteSafetyGhTests(RhinoHost host, ITestOutputHelper output)
{
    private static string Folder(string name) =>
        Directory.CreateDirectory(Path.Combine(FixturePair.RunDirectory, "gh-safety-" + name + "-" + Guid.NewGuid().ToString("N")[..6])).FullName;

    /// <summary>A small model; with <paramref name="subd"/>, one that is rewritten on every Write (a SubD can't be confirmed unchanged).</summary>
    private static string Small(string folder, string name, bool subd = false, double z = 0)
    {
        string path = Path.Combine(folder, name);
        using var f = new File3dm();
        Model.Setup(f);
        int walls = Model.Layer(f, "Walls");
        var a = Model.Attr(walls, "wall");
        a.ObjectId = Model.NameGuid("wall");
        f.Objects.AddCurve(new LineCurve(new Point3d(0, 0, z), new Point3d(4000, 0, z)), a);
        if (subd)
        {
            var s = Model.Attr(walls, "subd");
            s.ObjectId = Model.NameGuid("subd");
            f.Objects.AddSubD(SubD.CreateFromMesh(Mesh.CreateFromBox(new BoundingBox(new Point3d(0, 0, 0), new Point3d(500, 500, 500)), 1, 1, 1)), s);
        }
        Assert.True(f.Write(path, 8));
        return path;
    }

    private sealed record Def(GH_Document Doc, OpenModelComponent Open, WriteModelComponent Write) : IDisposable
    {
        public void Dispose() => Doc.Dispose();
    }

    private static Def Build(string folder, string source, string target, bool solve = true)
    {
        var doc = new GH_Document { Enabled = true, FilePath = Path.Combine(folder, "definition.gh") };
        var open = Gh.Add<OpenModelComponent>(doc);
        Gh.Set(open.Params.Input[0], new GH_String(source));
        var write = Gh.Add<WriteModelComponent>(doc);
        Gh.Wire(open.Params.Output[0], write.Params.Input[0]);
        Gh.Set(write.Params.Input[1], new GH_String(target));
        if (solve) Gh.Solve(doc);
        return new Def(doc, open, write);
    }

    private static void Unrelated(GH_Document doc)
    {
        doc.NewSolution(false, GH_SolutionMode.Silent);
        Gh.Idle();
    }

    /// <summary>A component that solves another definition from its own SolveInstance, as a parent of a nested definition does.</summary>
    private sealed class Outer : GH_Component
    {
        public GH_Document? Inner;
        public string? Target;
        public bool WrittenDuringOuterSolution;
        public Outer() : base("Outer", "Outer", "Test only.", "Test", "Test") { }
        public override Guid ComponentGuid => new("7a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d");
        protected override void RegisterInputParams(GH_InputParamManager p) { }
        protected override void RegisterOutputParams(GH_OutputParamManager p) { }

        protected override void SolveInstance(IGH_DataAccess da)
        {
            Inner!.NewSolution(false, GH_SolutionMode.Silent);
            WrittenDuringOuterSolution |= File.Exists(Target);
        }
    }

    /// <summary>
    /// Sol's probe 4: a nested definition's solution ends while the outer one still runs. Its write (Run pressed in it)
    /// waits until every solution has unwound, and is checked against the plan it was pressed on.
    /// </summary>
    [RhinoFact]
    public void AWriteNeverHappensInsideAnOuterSolution() => host.Run(() =>
    {
        Gh.Load();
        string folder = Folder("nested");
        string target = Path.Combine(folder, "b.3dm");
        using var inner = Build(folder, Small(folder, "a.3dm"), target);
        Gh.Set(inner.Write.Params.Input[5], new GH_Boolean(true)); // Run pressed (False → True)
        using var outerDoc = new GH_Document { Enabled = true };
        var outer = new Outer { Inner = inner.Doc, Target = target };
        outer.CreateAttributes();
        outerDoc.AddObject(outer, false);
        outerDoc.NewSolution(true, GH_SolutionMode.Silent);
        Assert.False(outer.WrittenDuringOuterSolution);
        Assert.False(File.Exists(target));
        Assert.True(UiQueue.Pending > 0);
        Gh.Idle(); // every solution has unwound
        Assert.True(File.Exists(target));
        Assert.Equal(1, inner.Write.FilesWritten);

        // A posted write whose plan changes before it runs is dropped.
        Gh.Set(inner.Write.Params.Input[5], new GH_Boolean(false));
        Gh.Solve(inner.Doc);
        string other = Path.Combine(folder, "c.3dm");
        Gh.Set(inner.Write.Params.Input[5], new GH_Boolean(true));
        outerDoc.NewSolution(true, GH_SolutionMode.Silent); // Run pressed again in the nested solution
        Gh.Set(inner.Write.Params.Input[1], new GH_String(other));
        inner.Doc.NewSolution(false, GH_SolutionMode.Silent); // the plan changes before the queue runs
        Gh.Idle();
        Assert.False(File.Exists(other));
        Assert.Contains("The write was dropped: the definition changed", inner.Write.Status);
    });

    /// <summary>
    /// Sol's probe 5: Run held True writes once per press. A plan that wants to write after every write (here another
    /// program saves the file again each time) used to loop: each write's refresh found Run still True and wrote again.
    /// </summary>
    [RhinoFact]
    public void HoldingRunTrueWritesOncePerPress() => host.Run(() =>
    {
        Gh.Load();
        string folder = Folder("run-held");
        long now = 0;
        SnapshotSource.Clock = () => now;
        int saves = 0;
        void SavedElsewhere() => Small(folder, "b.3dm", z: 1000 + ++saves); // another program's save: the plan wants to write again
        try
        {
            using var d = Build(folder, Small(folder, "a.3dm", subd: true), "b.3dm");
            Gh.Set(d.Write.Params.Input[5], new GH_Boolean(true));
            Gh.Solve(d.Doc);
            Assert.Equal(1, d.Write.FilesWritten);
            for (int i = 0; i < 6; i++)
            {
                SavedElsewhere();
                now += 10_000; // past every debounce: the write's own refresh and the file watch run
                Unrelated(d.Doc);
                Gh.Solve(d.Doc);
            }
            Assert.True(d.Write.Files[0].Plan.WillWrite, d.Write.Files[0].Plan.Summary); // it would write again
            Assert.Equal(1, d.Write.FilesWritten);
            Assert.DoesNotContain("round-trip loss", Gh.Errors(d.Write));

            // Each new press writes once more, up to five within a minute; then Run is refused until the minute is over.
            for (int press = 2; press <= 7; press++)
            {
                SavedElsewhere();
                now += 1_000;
                Gh.Set(d.Write.Params.Input[5], new GH_Boolean(false));
                Gh.Solve(d.Doc);
                Gh.Set(d.Write.Params.Input[5], new GH_Boolean(true));
                Gh.Solve(d.Doc);
            }
            // The first press was more than a minute ago: five more within this minute, and the sixth refused.
            Assert.Equal(1 + AutoWritePolicy.Limit, d.Write.FilesWritten);
            Assert.Contains("5 times within a minute", d.Write.Status);
        }
        finally { SnapshotSource.Clock = () => System.Environment.TickCount64; }
    });

    /// <summary>
    /// Sol's probe 9: a live document's setting that the writer writes (relative tolerance, notes) changes without an event
    /// a headless document raises: the write re-reads the document and doesn't write the out-of-date Model.
    /// </summary>
    [RhinoFact]
    public void ALiveModelWhoseCarriedSettingsChangedIsNotWritten() => host.Run(() =>
    {
        Gh.Load();
        string folder = Folder("live-settings");
        var rhino = RhinoDoc.OpenHeadless(Small(folder, "a.3dm"));
        var previous = RhinoDoc.ActiveDoc;
        RhinoDoc.ActiveDoc = rhino;
        try
        {
            using var d = Build(folder, "", "b.3dm");
            Assert.True(d.Write.Summary.CanWrite, d.Write.Summary.Blocked);
            foreach (Action change in new Action[] { () => rhino.ModelRelativeTolerance = 0.5, () => rhino.Notes = "changed after the review" })
            {
                change();
                Assert.False(d.Write.Files[0].Model.OutOfDate); // no event counted it
                d.Write.ClickWrite();
                Gh.Idle();
                Assert.False(File.Exists(Path.Combine(folder, "b.3dm")));
                Assert.Contains("Model changed since this review", d.Write.Status);
                Gh.Solve(d.Doc); // a new review of the document as it is
            }
            d.Write.ClickWrite();
            Gh.Idle();
            Assert.True(File.Exists(Path.Combine(folder, "b.3dm")), d.Write.Status);
            using var back = File3dm.Read(Path.Combine(folder, "b.3dm"));
            Assert.Equal(0.5, back.Settings.ModelRelativeTolerance);
            Assert.Equal("changed after the review", back.Notes.Notes);
        }
        finally
        {
            RhinoDoc.ActiveDoc = previous;
            rhino.Dispose();
        }
    });

    /// <summary>
    /// Sol's item 10: the obsolete Snapshot keeps v2's projection: with a Layers filter, every block definition is kept, so
    /// an unused block's rename is still a table event, as it was in v2 (Filter Model drops unused blocks).
    /// </summary>
    [RhinoFact]
    public void TheObsoleteSnapshotKeepsV2sProjection() => host.Run(() =>
    {
        Gh.Load();
        string folder = Folder("v2-projection");
        string a = Path.Combine(folder, "a.3dm"), b = Path.Combine(folder, "b.3dm");
        foreach (var (path, block) in new[] { (a, "Unused"), (b, "Unused (renamed)") })
        {
            using var f = new File3dm();
            Model.Setup(f);
            int walls = Model.Layer(f, "Walls");
            Model.Add(f, new LineCurve(new Point3d(0, 0, 0), new Point3d(1000, 0, 0)), walls, "wall");
            int i = Model.Block(f, block, [new LineCurve(new Point3d(0, 0, 0), new Point3d(1, 0, 0))], [new ObjectAttributes { LayerIndex = walls }]);
            Assert.True(i >= 0);
            Assert.True(f.Write(path, 8));
        }
        // Give both definitions one id, as a rename in place keeps it.
        using (var fa = File3dm.Read(a))
        using (var fb = File3dm.Read(b))
        {
            fb.AllInstanceDefinitions.FindName("Unused (renamed)")!.Id = fa.AllInstanceDefinitions.FindName("Unused")!.Id;
            Assert.True(fb.Write(b, 8));
        }
        using var doc = new GH_Document { Enabled = true };
        var sa = Gh.Add<SnapshotComponent>(doc);
        var sb = Gh.Add<SnapshotComponent>(doc);
        Gh.Set(sa.Params.Input[0], new GH_String(a));
        Gh.Set(sb.Params.Input[0], new GH_String(b));
        foreach (var s in new[] { sa, sb }) Gh.Set(s.Params.Input[1], new GH_String("Walls"));
        var diff = Gh.Add<ModelDiffComponent>(doc);
        Gh.Wire(sa.Params.Output[0], diff.Params.Input[0]);
        Gh.Wire(sb.Params.Output[0], diff.Params.Input[1]);
        Gh.Solve(doc);
        var events = diff.Run!.Result.TableEvents;
        output.WriteLine(string.Join(" | ", events.Select(e => $"{e.Table} {e.Kind}")));
        Assert.Contains(events, e => e.Table == TableKind.Block && e.Kind == TableEventKind.Renamed);
        // Filter Model, by its own rules, keeps only the blocks the kept objects use.
        var fa2 = Gh.Add<FilterModelComponent>(doc);
        var open = Gh.Add<OpenModelComponent>(doc);
        Gh.Set(open.Params.Input[0], new GH_String(a));
        Gh.Wire(open.Params.Output[0], fa2.Params.Input[0]);
        Gh.Set(fa2.Params.Input[1], new GH_String("Walls"));
        Gh.Solve(doc);
        Assert.Empty(((ModelGoo)Assert.Single(Gh.Out(fa2, 0))).Value.BlockNames);
        Assert.Equal(["Unused"], ((ModelGoo)Assert.Single(Gh.Out(sa, 0))).Value.BlockNames);
    });

    /// <summary>
    /// Sol's item 11: what the file on disk has that the incoming Model lacks and the write would remove (an embedded
    /// file here) is listed on its row before Write, and the views and layouts that can't be checked are said to be so.
    /// </summary>
    [RhinoFact]
    public void WhatAWriteWouldRemoveFromTheFileOnDiskIsListed() => host.Run(() =>
    {
        Gh.Load();
        string folder = Folder("disk-losses");
        string source = Small(folder, "a.3dm", z: 100);
        string target = Path.Combine(folder, "b.3dm");
        string texture = Path.Combine(folder, "texture.png");
        using (var bmp = new System.Drawing.Bitmap(4, 4)) bmp.Save(texture, System.Drawing.Imaging.ImageFormat.Png);
        using (var f = File3dm.Read(Small(folder, "b.3dm")))
        {
            f.EmbeddedFiles.Add(texture);
            Assert.True(f.Write(target, 8));
        }
        using var d = Build(folder, source, target);
        Assert.Equal(FileStatus.Changed, d.Write.Files[0].Plan.Status);
        var notes = d.Write.Files[0].Notes;
        output.WriteLine(string.Join(" | ", notes));
        Assert.Contains(notes, n => n.Contains("the file on disk") && n.Contains("embedded file") && n.Contains("this write removes it"));
        Assert.DoesNotContain(notes, n => n.Contains("setting"));
    });

    /// <summary>
    /// Round 2, blocker 3 (Sol's repro): a local path and the same file through a share of its disk (\\localhost\C$\…)
    /// are one file, for the upstream-provenance guard and for Rhino's open documents. An extended path (\\?\) is an
    /// error, not interpreted.
    /// </summary>
    [RhinoFact]
    public void AnAliasOfAFileIsTheSameFile() => host.Run(() =>
    {
        Gh.Load();
        string folder = Folder("alias");
        string a = Small(folder, "a.3dm");
        string unc = @"\\localhost\" + a[0] + "$" + a[2..];
        Assert.True(File.Exists(unc), "the administrative share of this disk isn't reachable here");
        using var d = Build(folder, a, unc);
        Assert.True(d.Write.Files[0].ReadUpstream);
        d.Write.SetAuto(true);
        Gh.Solve(d.Doc);
        Assert.Contains(d.Write.RuntimeMessages(GH_RuntimeMessageLevel.Remark), m => m.Contains("read upstream"));
        Assert.Equal(0, d.Write.FilesWritten);
        var rhino = RhinoDoc.OpenHeadless(a);
        try
        {
            d.Write.SetAuto(false);
            Gh.Set(d.Write.Params.Input[1], new GH_String(Path.Combine(Path.GetDirectoryName(unc)!, ".", "A.3DM")));
            Gh.Solve(d.Doc);
            Assert.Equal(FileStatus.Error, d.Write.Files[0].Plan.Status);
            Assert.Contains("open in Rhino", d.Write.Files[0].Plan.Summary);
        }
        finally { rhino.Dispose(); }
        Gh.Set(d.Write.Params.Input[1], new GH_String(@"\\?\" + a));
        Gh.Solve(d.Doc);
        Assert.Contains(d.Write.RuntimeMessages(GH_RuntimeMessageLevel.Error), m => m.Contains("extended or device path"));
    });

    // ---- A deferred write is bound to the request that authorised it ----

    /// <summary>A write clicked, but not yet run: what Rhino's idle would do comes later in each test.</summary>
    private static Def Clicked(string name, out string target)
    {
        string folder = Folder(name);
        target = Path.Combine(folder, "b.3dm");
        var d = Build(folder, Small(folder, "a.3dm"), target);
        Assert.True(d.Write.Summary.CanWrite, d.Write.Summary.Blocked);
        d.Write.ClickWrite();
        Assert.True(UiQueue.Pending > 0);
        return d;
    }

    /// <summary>
    /// Round 2, blocker 4: a write posted to the UI queue is dropped, not run, once what authorised it is gone: an input
    /// changed (even with the solver off), the component edited, or removed from its definition.
    /// </summary>
    [RhinoFact]
    public void AQueuedWriteIsDroppedWhenItsRequestNoLongerStands() => host.Run(() =>
    {
        Gh.Load();
        // An input changed with the solver off (Grasshopper's Disable Solver): no solution runs, but the write asked for
        // before is dropped.
        using (var d = Clicked("queued-input", out string target))
        {
            GH_Document.EnableSolutions = false;
            try
            {
                Gh.Set(d.Write.Params.Input[6], new GH_Boolean(true)); // Backup
                Gh.Idle();
            }
            finally { GH_Document.EnableSolutions = true; }
            Assert.False(File.Exists(target));
            Assert.Contains("The write was dropped: the definition changed", d.Write.Status);
        }
        // A component edit: Write on every change turned off after its write was asked for, before it runs.
        {
            string folder = Folder("queued-edit");
            string target = Path.Combine(folder, "b.3dm");
            using var d = Build(folder, Small(folder, "a.3dm"), target, solve: false);
            d.Write.SetAuto(true);
            d.Doc.NewSolution(true, GH_SolutionMode.Silent); // the auto-write is posted, not yet run
            Assert.True(UiQueue.Pending > 0);
            d.Write.SetAuto(false);
            Gh.Idle();
            Assert.False(File.Exists(target));
            Assert.Equal(0, d.Write.WriteRuns);
        }
        // The component removed from its definition.
        using (var d = Clicked("queued-removed", out string target))
        {
            d.Doc.RemoveObject(d.Write, false);
            Gh.Idle();
            Assert.False(File.Exists(target));
        }
        // And one that still stands is written.
        using (var d = Clicked("queued-stands", out string target))
        {
            Gh.Idle();
            Assert.True(File.Exists(target), d.Write.Status);
        }
    });

    /// <summary>
    /// Round 2, blocker 4: a write reviewed against the open document (a blank-path Open Model) is dropped when another
    /// document becomes the active one before it runs.
    /// </summary>
    [RhinoFact]
    public void AQueuedWriteOfTheOpenDocumentIsDroppedWhenTheActiveDocumentChanges() => host.Run(() =>
    {
        Gh.Load();
        string folder = Folder("queued-switch");
        var rhino = RhinoDoc.OpenHeadless(Small(folder, "a.3dm"));
        var other = RhinoDoc.CreateHeadless(null);
        var previous = RhinoDoc.ActiveDoc;
        RhinoDoc.ActiveDoc = rhino;
        try
        {
            using var d = Build(folder, "", "b.3dm");
            Assert.True(d.Write.Summary.CanWrite, d.Write.Summary.Blocked);
            d.Write.ClickWrite();
            RhinoDoc.ActiveDoc = other;
            // Headless, setting the active document raises nothing: raise ActiveDocumentChanged as Rhino's native callback does.
            typeof(RhinoDoc).GetMethod("OnSetActiveDocument", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
                .Invoke(null, [other.RuntimeSerialNumber]);
            Gh.Idle();
            Assert.False(File.Exists(Path.Combine(folder, "b.3dm")));
            Assert.Contains("isn't the active one", d.Write.Status);
        }
        finally
        {
            RhinoDoc.ActiveDoc = previous;
            other.Dispose();
            rhino.Dispose();
        }
    });

    /// <summary>
    /// Round 2, blocker 4: a write that can't run within 10 s of being asked for (Rhino kept busy) is dropped with a remark,
    /// never run late.
    /// </summary>
    [RhinoFact]
    public void AQueuedWriteThatWaitsTooLongIsDroppedNotRunLate() => host.Run(() =>
    {
        Gh.Load();
        long now = 1_000_000;
        var real = UiQueue.Clock;
        UiQueue.Clock = () => now;
        try
        {
            using var d = Clicked("queued-late", out string target);
            now += UiQueue.TimeoutMs + 1;
            Gh.Idle();
            Assert.False(File.Exists(target));
            Assert.Equal(0, UiQueue.Pending);
            Assert.Contains("waited more than 10 s", d.Write.Status);
            Assert.Contains(d.Write.RuntimeMessages(GH_RuntimeMessageLevel.Remark), m => m.Contains("A write was dropped"));
            // Within the bound, it runs.
            d.Write.ClickWrite();
            now += UiQueue.TimeoutMs - 1;
            Gh.Idle();
            Assert.True(File.Exists(target), d.Write.Status);
        }
        finally { UiQueue.Clock = real; }
    });

    /// <summary>
    /// Round 5: the review of a file an interrupted write left side files beside says so on its row, the row offers Clean
    /// up, the write waits until it is resolved, and Clean up puts the original back.
    /// </summary>
    [RhinoFact]
    public void AnInterruptedWriteShowsOnItsFileWithCleanUp() => host.Run(() =>
    {
        Gh.Load();
        string folder = Folder("interrupted");
        string target = Small(folder, "b.3dm", z: 100);
        byte[] before = File.ReadAllBytes(target);
        using var d = Build(folder, Small(folder, "a.3dm"), target);
        Assert.True(d.Write.Summary.CanWrite, d.Write.Summary.Blocked);
        ModelWrite.AfterAside = _ => throw new Interruption("Rhino stopped (injected)");
        try
        {
            d.Write.ClickWrite();
            Assert.Throws<Interruption>(() => Gh.Idle());
        }
        finally { ModelWrite.AfterAside = null; }
        Assert.False(File.Exists(target)); // the original is aside, as a crash would leave it
        Gh.Set(d.Write.Params.Input[6], new GH_Boolean(true));
        Gh.Solve(d.Doc);
        var file = d.Write.Files[0];
        Assert.Equal(FileStatus.Error, file.Plan.Status);
        Assert.Contains("a previous write was interrupted; your original is at", file.Plan.Summary);
        Assert.True(file.Leftover?.CanCleanUp);
        Assert.False(d.Write.Summary.CanWrite);
        d.Write.CleanUp(0);
        Assert.Contains("put your original back", d.Write.Status);
        Assert.Equal(before, File.ReadAllBytes(target));
        Gh.Solve(d.Doc);
        Assert.Null(d.Write.Files[0].Leftover);
        Assert.True(d.Write.Summary.CanWrite, d.Write.Summary.Blocked);
    });

    /// <summary>
    /// Round 2, blocker 5 (Sol's repro): a file is skipped only when, read as it is, it already holds exactly what the write
    /// would put there. Here the writer drops point user text (as it did before this fix): the file's point says "A", the
    /// Model's "B". Reviewed through the writer both would lose it and look unchanged; read as it is, the file differs, so
    /// it is written, and the loss is listed.
    /// </summary>
    [RhinoFact]
    public void AFileIsSkippedOnlyIfItHoldsExactlyWhatTheWriteWould() => host.Run(() =>
    {
        Gh.Load();
        string folder = Folder("skip-exact");
        string source = Path.Combine(folder, "a.3dm"), target = Path.Combine(folder, "b.3dm");
        // Both written by DittoHopper from one Model, so the tag is all that differs between them.
        string basis = Path.Combine(folder, "base.3dm");
        using (var f = new File3dm())
        {
            Model.Setup(f);
            f.Objects.AddPoint(new Point3d(1, 2, 3));
            Assert.True(f.Write(basis, 8));
        }
        var m = ModelReader.FromFile(basis);
        foreach (var (path, tag) in new[] { (target, "A"), (source, "B") })
        {
            var b = m.Edit();
            int i = b.Objects.FindIndex(o => o.Shared is global::Rhino.Geometry.Point);
            var g = b.Objects[i].Geometry;
            g.SetUserString("Tag", tag);
            b.Objects[i] = new ObjectEntry(b.Objects[i].Id, g, b.Objects[i].Attributes);
            ModelWriter.Write(b.Build(), path, 8);
        }
        Assert.Equal("A", ModelReader.FromFile(target).Objects.Single(o => o.Shared is global::Rhino.Geometry.Point).Shared.GetUserString("Tag"));
        ModelWriter.CarryUserText = false;
        try
        {
            using var d = Build(folder, source, target);
            var plan = d.Write.Files[0].Plan;
            output.WriteLine($"{plan.Status}: {plan.Summary}; sections {string.Join(",", plan.Facts.DifferingSections ?? [])}; disk {plan.Facts.DiskFingerprint} model {plan.Facts.ModelFingerprint}");
            Assert.NotEqual(FileStatus.NoChange, plan.Status);
            Assert.True(plan.WillWrite);
            Assert.Contains(d.Write.Files[0].Notes, n => n.Contains("Point object can't be written exactly"));
        }
        finally { ModelWriter.CarryUserText = true; }
    });

    // ---- Round 3 ----

    /// <summary>Round 3, item 4: each queued write's deadline is checked just before it runs, not once per drain.</summary>
    [RhinoFact]
    public void EachQueuedWriteChecksItsOwnDeadline() => host.Run(() =>
    {
        long now = 1_000_000;
        var real = UiQueue.Clock;
        UiQueue.Clock = () => now;
        try
        {
            bool secondRan = false;
            string? secondDropped = null;
            UiQueue.Post(() => now += UiQueue.TimeoutMs + 1, _ => { }); // the first takes longer than the bound
            UiQueue.Post(() => secondRan = true, why => secondDropped = why);
            Gh.Idle();
            Assert.False(secondRan);
            Assert.Contains("waited more than 10 s", secondDropped);
            Assert.Equal(0, UiQueue.Pending);
        }
        finally { UiQueue.Clock = real; }
    });

    /// <summary>The Model's own file, written by DittoHopper, then read by File3dm and written again with <paramref name="add"/>.</summary>
    private static (string Source, string Target) WithExtra(string folder, string name, Action<File3dm>? add)
    {
        string source = Path.Combine(folder, "a.3dm"), target = Path.Combine(folder, name);
        if (!File.Exists(source)) ModelWriter.Write(ModelReader.FromFile(Small(folder, "base.3dm")), source, 8);
        using var f = File3dm.Read(source);
        add?.Invoke(f);
        Assert.True(f.Write(target, 8));
        return (source, target);
    }

    /// <summary>
    /// Round 3, item 5 (Sol's repros): a file on disk that holds an embedded file (a PNG) or a named view the Model doesn't
    /// is never skipped as unchanged, and what the write would remove is listed. The same file without them is skipped.
    /// </summary>
    [RhinoFact]
    public void AnEmbeddedFileOrNamedViewOnDiskIsNeverSkipped() => host.Run(() =>
    {
        Gh.Load();
        string folder = Folder("disk-tables");
        string png = Path.Combine(folder, "logo.png");
        using (var bmp = new System.Drawing.Bitmap(4, 4)) bmp.Save(png, System.Drawing.Imaging.ImageFormat.Png);
        // The control: written again without anything added, it is the same file.
        var (source, plain) = WithExtra(folder, "plain.3dm", null);
        using (var d = Build(folder, source, plain)) Assert.Equal(FileStatus.NoChange, d.Write.Files[0].Plan.Status);

        var (_, embedded) = WithExtra(folder, "embedded.3dm", f => Assert.True(f.EmbeddedFiles.Add(png)));
        using (var d = Build(folder, source, embedded))
        {
            var file = d.Write.Files[0];
            output.WriteLine($"{file.Plan.Status}: {file.Plan.Summary} | {string.Join(" | ", file.Notes)}");
            Assert.True(file.Plan.WillWrite);
            Assert.Contains(file.Notes, n => n.Contains("embedded file") && n.Contains("this write removes it"));
        }
        var (_, viewed) = WithExtra(folder, "viewed.3dm", f => f.AllNamedViews.Add(new ViewInfo { Name = "Front door" }));
        using (var d = Build(folder, source, viewed))
        {
            var file = d.Write.Files[0];
            output.WriteLine($"{file.Plan.Status}: {file.Plan.Summary} | {string.Join(" | ", file.Notes)}");
            Assert.True(file.Plan.WillWrite);
            Assert.Contains(file.Notes, n => n.Contains("1 named view (Front door)") && n.Contains("this write removes it"));
        }
    });

    /// <summary>
    /// Round 3, item 6 (Sol's repro): a model in custom units (SurveyLink, 0.201168 m) is never written, since RhinoCommon's
    /// file writer can't write their name and scale: the file would be rescaled. The row says so.
    /// </summary>
    [RhinoFact]
    public void CustomUnitsAreNeverWrittenSilently() => host.Run(() =>
    {
        Gh.Load();
        string folder = Folder("custom-units");
        string source = Path.Combine(folder, "survey.3dm");
        var doc = RhinoDoc.CreateHeadless(null);
        try
        {
            doc.Objects.AddLine(new Point3d(0, 0, 0), new Point3d(100, 0, 0));
            Assert.True(doc.SetCustomUnitSystem(true, "SurveyLink", 0.201168, false));
            Assert.True(doc.WriteFile(source, new FileWriteOptions()));
        }
        finally { doc.Dispose(); }
        string target = Path.Combine(folder, "out.3dm");
        using var d = Build(folder, source, target);
        var file = d.Write.Files[0];
        Assert.Equal(FileStatus.Error, file.Plan.Status);
        Assert.Contains("custom units", file.Plan.Summary);
        Assert.Contains(file.Model.Losses, l => l.Contains("custom units"));
        d.Write.ClickWrite();
        Gh.Idle();
        Assert.False(File.Exists(target));
    });

    /// <summary>
    /// Round 3, item 10: on a drive that can't confirm file identity, the row says so, paths are compared as text, and
    /// auto-write never writes (the upstream guard can't be confirmed).
    /// </summary>
    [RhinoFact]
    public void ADriveThatCantConfirmIdentityIsNotedAndNeverAutoWritten() => host.Run(() =>
    {
        Gh.Load();
        string folder = Folder("unconfirmed");
        string target = Path.Combine(folder, "b.3dm");
        PathIdentity.Unconfirmable = _ => true;
        try
        {
            Assert.False(PathIdentity.Confirmed(target));
            using var d = Build(folder, Small(folder, "a.3dm"), target, solve: false);
            d.Write.SetAuto(true);
            Gh.Solve(d.Doc);
            var file = d.Write.Files[0];
            Assert.Contains(file.Notes, n => n.Contains("this drive can't confirm file identity; aliases may not be detected"));
            Assert.True(file.Plan.WillWrite);
            Assert.Equal(0, d.Write.FilesWritten);
            Assert.False(File.Exists(target));
            Assert.Contains(d.Write.RuntimeMessages(GH_RuntimeMessageLevel.Remark), m => m.Contains("can't confirm file identity"));
            // Pressing Write still writes.
            d.Write.SetAuto(false);
            Gh.Solve(d.Doc);
            d.Write.ClickWrite();
            Gh.Idle();
            Assert.True(File.Exists(target), d.Write.Status);
        }
        finally { PathIdentity.Unconfirmable = null; }
    });

    // ---- Round 4 ----

    /// <summary>
    /// Round 4, item 1 (Sol's repro): custom page (layout) units are written no more than custom model units: the row is
    /// an error, and nothing is written.
    /// </summary>
    [RhinoFact]
    public void CustomPageUnitsAreNeverWrittenSilently() => host.Run(() =>
    {
        Gh.Load();
        string folder = Folder("custom-page-units");
        string source = Path.Combine(folder, "sheets.3dm");
        var doc = RhinoDoc.CreateHeadless(null);
        try
        {
            doc.Objects.AddLine(new Point3d(0, 0, 0), new Point3d(100, 0, 0));
            Assert.True(doc.SetCustomUnitSystem(false, "Chain", 20.1168, false));
            Assert.True(doc.WriteFile(source, new FileWriteOptions()));
        }
        finally { doc.Dispose(); }
        string target = Path.Combine(folder, "out.3dm");
        using var d = Build(folder, source, target);
        var file = d.Write.Files[0];
        Assert.Equal(FileStatus.Error, file.Plan.Status);
        Assert.Contains("custom page", file.Plan.Summary);
        Assert.Contains(file.Model.Losses, l => l.Contains("custom page units"));
        d.Write.ClickWrite();
        Gh.Idle();
        Assert.False(File.Exists(target));
    });

    /// <summary>
    /// Round 4, item 3 (Sol's repro): a named view changed in the open document after the review, which no change event
    /// counts (here deleted: a headless document can't add one), makes the write wait: the commit compares everything the
    /// fingerprint compares, recomputed from the document.
    /// </summary>
    [RhinoFact]
    public void ALiveModelWhoseNamedViewsChangedIsNotWritten() => host.Run(() =>
    {
        Gh.Load();
        string folder = Folder("live-views");
        string source = Path.Combine(folder, "a.3dm");
        using (var f = File3dm.Read(Small(folder, "base.3dm")))
        {
            f.AllNamedViews.Add(new ViewInfo { Name = "Front door" });
            Assert.True(f.Write(source, 8));
        }
        var rhino = RhinoDoc.OpenHeadless(source);
        var previous = RhinoDoc.ActiveDoc;
        RhinoDoc.ActiveDoc = rhino;
        try
        {
            Assert.Equal(1, rhino.NamedViews.Count);
            using var d = Build(folder, "", "b.3dm");
            Assert.True(d.Write.Summary.CanWrite, d.Write.Summary.Blocked);
            Assert.True(rhino.NamedViews.Delete(0));
            Assert.False(d.Write.Files[0].Model.OutOfDate); // no event counted it
            d.Write.ClickWrite();
            Gh.Idle();
            Assert.False(File.Exists(Path.Combine(folder, "b.3dm")));
            Assert.Contains("Model changed since this review", d.Write.Status);
            Gh.Solve(d.Doc); // a new review of the document as it is
            d.Write.ClickWrite();
            Gh.Idle();
            Assert.True(File.Exists(Path.Combine(folder, "b.3dm")), d.Write.Status);
            using var back = File3dm.Read(Path.Combine(folder, "b.3dm"));
            Assert.Null(back.AllNamedViews.FindName("Front door"));
        }
        finally
        {
            RhinoDoc.ActiveDoc = previous;
            rhino.Dispose();
        }
    });

    // ---- Round 5 ----

    /// <summary>Opens <paramref name="source"/> as the active headless document and runs <paramref name="body"/> with it.</summary>
    private static void Live(string source, Action<RhinoDoc> body)
    {
        var rhino = RhinoDoc.OpenHeadless(source);
        var previous = RhinoDoc.ActiveDoc;
        RhinoDoc.ActiveDoc = rhino;
        try { body(rhino); }
        finally
        {
            RhinoDoc.ActiveDoc = previous;
            rhino.Dispose();
        }
    }

    /// <summary>
    /// Round 5, blocker 1 (Sol's repro): the commit-time live check compares the live source with the source as it was
    /// captured, not the filtered Model with the whole document. Unchanged, a filtered live Model is written; with the
    /// source changed outside the filter (a named view deleted: no event counts it), it isn't.
    /// </summary>
    [RhinoFact]
    public void AFilteredLiveModelIsWrittenUnlessItsSourceChanged() => host.Run(() =>
    {
        Gh.Load();
        string folder = Folder("live-filtered");
        string source = Path.Combine(folder, "a.3dm");
        using (var f = File3dm.Read(Small(folder, "base.3dm")))
        {
            int other = Model.Layer(f, "Other");
            f.Objects.AddPoint(new Point3d(5, 5, 5), new ObjectAttributes { LayerIndex = other });
            f.AllNamedViews.Add(new ViewInfo { Name = "Front door" });
            Assert.True(f.Write(source, 8));
        }
        Live(source, rhino =>
        {
            using var doc = new GH_Document { Enabled = true, FilePath = Path.Combine(folder, "definition.gh") };
            var open = Gh.Add<OpenModelComponent>(doc);
            var filter = Gh.Add<FilterModelComponent>(doc);
            Gh.Wire(open.Params.Output[0], filter.Params.Input[0]);
            Gh.Set(filter.Params.Input[1], new GH_String("Walls"));
            var write = Gh.Add<WriteModelComponent>(doc);
            Gh.Wire(filter.Params.Output[0], write.Params.Input[0]);
            Gh.Set(write.Params.Input[1], new GH_String("walls.3dm"));
            Gh.Solve(doc);
            Assert.True(write.Summary.CanWrite, write.Summary.Blocked);
            write.ClickWrite();
            Gh.Idle();
            Assert.True(File.Exists(Path.Combine(folder, "walls.3dm")), write.Status);

            Gh.Set(write.Params.Input[1], new GH_String("walls2.3dm"));
            Gh.Solve(doc);
            Assert.True(rhino.NamedViews.Delete(0)); // outside the filter, and no event counts it
            write.ClickWrite();
            Gh.Idle();
            Assert.False(File.Exists(Path.Combine(folder, "walls2.3dm")));
            Assert.Contains("Model changed since this review", write.Status);
        });
    });

    /// <summary>Round 5, blocker 1 (Sol's repro): a live document with a SubD inside a block definition, unchanged, is written.</summary>
    [RhinoFact]
    public void ALiveDocumentWithASubDInABlockIsWritten() => host.Run(() =>
    {
        Gh.Load();
        string folder = Folder("live-subd-block");
        string source = Path.Combine(folder, "a.3dm");
        using (var f = new File3dm())
        {
            Model.Setup(f);
            var box = SubD.CreateFromMesh(Mesh.CreateFromBox(new BoundingBox(new Point3d(0, 0, 0), new Point3d(500, 500, 500)), 1, 1, 1));
            f.AllInstanceDefinitions.Add("Pod", "", Point3d.Origin, [box], [new ObjectAttributes()]);
            f.Objects.AddInstanceObject(new InstanceReferenceGeometry(f.AllInstanceDefinitions.FindName("Pod")!.Id, Transform.Identity), new ObjectAttributes());
            Assert.True(f.Write(source, 8));
        }
        Live(source, _ =>
        {
            using var d = Build(folder, "", "b.3dm");
            Assert.True(d.Write.Summary.CanWrite, d.Write.Summary.Blocked);
            d.Write.ClickWrite();
            Gh.Idle();
            Assert.True(File.Exists(Path.Combine(folder, "b.3dm")), d.Write.Status);
        });
    });

    // ---- Round 6 ----

    /// <summary>A saved definition opened again, as Grasshopper opens a file: from <paramref name="path"/>, which it then has as its own.</summary>
    private static GH_Document Reopen(string path)
    {
        var archive = new GH_Archive();
        Assert.True(archive.ReadFromFile(path));
        var doc = new GH_Document { Enabled = true };
        Assert.True(archive.ExtractObject(doc, "Definition"));
        doc.FilePath = path;
        return doc;
    }

    private static void Save(GH_Document doc, string path)
    {
        var archive = new GH_Archive();
        Assert.True(archive.AppendObject(doc, "Definition"));
        Assert.True(archive.WriteToFile(path, true, false));
    }

    /// <summary>
    /// With Backup off, switches Write on every change on, and interrupts its automatic write of <paramref name="target"/> right
    /// after the original moved aside (as a crash would); then reviews: the row is in an interrupted state.
    /// </summary>
    private static void Interrupt(GH_Document doc, WriteModelComponent write, string target)
    {
        Gh.Set(write.Params.Input[6], new GH_Boolean(false)); // Backup off
        Gh.Solve(doc);
        ModelWrite.AfterAside = path => { if (PathIdentity.Comparer.Equals(path, target)) throw new Interruption("Rhino stopped (injected)"); };
        try
        {
            Assert.Throws<Interruption>(() =>
            {
                write.SetAuto(true); // its first automatic write is the one interrupted
                Gh.Solve(doc);
                Gh.Idle();
            });
        }
        finally { ModelWrite.AfterAside = null; }
        doc.IsModified = false;
        Gh.Solve(doc);
    }

    /// <summary>The user keeps editing <paramref name="source"/>: each edit a new plan, each solution later than the last.</summary>
    private static void KeepEditing(GH_Document doc, string folder, string source, ref long now, int edits = 3)
    {
        for (int i = 0; i < edits; i++)
        {
            Small(folder, source, z: 10 * (i + 1) + now / 1000);
            now += 10_000;
            Gh.Solve(doc);
            Gh.Idle();
        }
    }

    /// <summary>
    /// Round 9 (coordinator decision), with Sol's round-6 sequence: an interrupted write switches the component's own
    /// Write on every change off (undoable, the definition marked modified, a remark saying so), and Clean up keeps it
    /// off. The original is back and nothing is written automatically, however the Model changes; a press of Write
    /// writes as ever.
    /// </summary>
    [RhinoFact]
    public void AnInterruptedWriteSwitchesAutoWriteOff() => host.Run(() =>
    {
        Gh.Load();
        string folder = Folder("auto-off");
        string target = Small(folder, "b.3dm", z: 100);
        byte[] original = File.ReadAllBytes(target);
        long now = 0;
        SnapshotSource.Clock = () => now;
        try
        {
            using var d = Build(folder, Small(folder, "a.3dm"), target);
            Interrupt(d.Doc, d.Write, target);
            Assert.NotNull(d.Write.Files[0].Leftover);
            Assert.False(d.Write.Auto.On);
            Assert.True(d.Doc.IsModified);
            Assert.Equal("Write on every change", d.Doc.UndoServer.FirstUndoName); // round 10: the switch-off itself can't be undone
            Assert.NotNull(ModelWrite.AutoWriteLocked(target)); // and the lock is on disk
            Assert.Contains(WriteModelComponent.AutoOffNote, d.Write.RuntimeMessages(GH_RuntimeMessageLevel.Remark));

            d.Write.CleanUp(0);
            Gh.Idle();
            Assert.Equal(original, File.ReadAllBytes(target)); // the original is back
            Assert.False(d.Write.Auto.On);
            KeepEditing(d.Doc, folder, "a.3dm", ref now);
            Assert.True(d.Write.Files[0].Plan.WillWrite);
            Assert.Equal(0, d.Write.FilesWritten);
            Assert.Equal(original, File.ReadAllBytes(target)); // never written over automatically
            Assert.Contains(WriteModelComponent.AutoOffNote, d.Write.RuntimeMessages(GH_RuntimeMessageLevel.Remark));

            d.Write.ClickWrite(); // an explicit press writes as ever
            Gh.Idle();
            Assert.Equal(1, d.Write.FilesWritten);
            Assert.False(d.Write.Auto.On); // and doesn't switch auto-write back on
        }
        finally { SnapshotSource.Clock = () => System.Environment.TickCount64; }
    });

    /// <summary>
    /// Round 9, Sol's round-9 repro: a definition writes <c>project\out\model.3dm</c> and <c>shared\out\model.3dm</c>; the
    /// first is recovered (interrupted, then Clean up), the definition saved, and only the .gh moved to <c>shared</c>.
    /// Reopened, Write on every change is off: nothing is written automatically to either file as the user keeps editing.
    /// </summary>
    [RhinoFact]
    public void MovingOnlyTheDefinitionWritesNothingAutomatically() => host.Run(() =>
    {
        Gh.Load();
        Gh.Register();
        string root = Folder("move-gh-only");
        string project = Directory.CreateDirectory(Path.Combine(root, "project")).FullName, shared = Directory.CreateDirectory(Path.Combine(root, "shared")).FullName;
        string source = Small(project, "a.3dm"), other = Small(project, "c.3dm", z: 5);
        string ours = Small(Directory.CreateDirectory(Path.Combine(project, "out")).FullName, "model.3dm", z: 100);
        string theirs = Small(Directory.CreateDirectory(Path.Combine(shared, "out")).FullName, "model.3dm", z: 200);
        byte[] oursBefore = File.ReadAllBytes(ours), theirsBefore = File.ReadAllBytes(theirs);
        string gh = Path.Combine(project, "definition.gh");
        long now = 0;
        SnapshotSource.Clock = () => now;
        try
        {
            using (var doc = new GH_Document { Enabled = true, FilePath = gh })
            {
                var first = Gh.Add<OpenModelComponent>(doc);
                Gh.Set(first.Params.Input[0], new GH_String(source));
                var second = Gh.Add<OpenModelComponent>(doc);
                Gh.Set(second.Params.Input[0], new GH_String(other));
                var write = Gh.Add<WriteModelComponent>(doc);
                Gh.Wire(first.Params.Output[0], write.Params.Input[0]);
                Gh.Wire(second.Params.Output[0], write.Params.Input[0]);
                Gh.Set(write.Params.Input[1], new GH_String(ours), new GH_String(theirs));
                Gh.Solve(doc);
                Assert.Equal([ours, theirs], write.Files.Select(f => f.Path));
                Interrupt(doc, write, ours);
                Assert.False(write.Auto.On);
                foreach (int row in Enumerable.Range(0, write.Files.Count).Where(i => write.Files[i].Leftover is { CanCleanUp: true }).ToList())
                {
                    write.CleanUp(row);
                    Gh.Idle();
                }
                Assert.Equal(oursBefore, File.ReadAllBytes(ours));
                Save(doc, gh);
            }
            string moved = Path.Combine(shared, "definition.gh");
            File.Move(gh, moved); // only the .gh moves

            using var reopened = Reopen(moved);
            var again = reopened.Objects.OfType<WriteModelComponent>().Single();
            Gh.Solve(reopened);
            Assert.False(again.Auto.On);
            Small(project, "c.3dm", z: 55);
            KeepEditing(reopened, project, "a.3dm", ref now);
            Assert.All(again.Files, f => Assert.True(f.Plan.WillWrite));
            Assert.Equal(0, again.FilesWritten);
            Assert.Equal(oursBefore, File.ReadAllBytes(ours));
            Assert.Equal(theirsBefore, File.ReadAllBytes(theirs));
        }
        finally { SnapshotSource.Clock = () => System.Environment.TickCount64; }
    });

    /// <summary>
    /// Round 9: Clean up, save, move the whole project folder, reopen. Write on every change is off (the component's own
    /// saved setting: no path to match), so nothing is written as the user keeps editing; a press of Write still writes.
    /// </summary>
    [RhinoFact]
    public void CleanUpThenMovingTheProjectKeepsAutoWriteOff() => host.Run(() =>
    {
        Gh.Load();
        Gh.Register();
        string project = Folder("project-move");
        Small(project, "a.3dm");
        string target = Small(Directory.CreateDirectory(Path.Combine(project, "out")).FullName, "model.3dm", z: 100);
        byte[] original = File.ReadAllBytes(target);
        long now = 0;
        SnapshotSource.Clock = () => now;
        try
        {
            using (var d = Build(project, "a.3dm", "out/model.3dm"))
            {
                Interrupt(d.Doc, d.Write, target);
                d.Write.CleanUp(0);
                Gh.Idle();
                Assert.Equal(original, File.ReadAllBytes(target));
                Save(d.Doc, Path.Combine(project, "definition.gh"));
            }
            string moved = project + "-moved";
            Directory.Move(project, moved);
            using var doc = Reopen(Path.Combine(moved, "definition.gh"));
            var write = doc.Objects.OfType<WriteModelComponent>().Single();
            Gh.Solve(doc);
            Assert.False(write.Auto.On);
            KeepEditing(doc, moved, "a.3dm", ref now);
            Assert.True(write.Files[0].Plan.WillWrite);
            Assert.Equal(0, write.FilesWritten);
            Assert.Equal(original, File.ReadAllBytes(Path.Combine(moved, "out", "model.3dm")));
            write.ClickWrite();
            Gh.Idle();
            Assert.Equal(1, write.FilesWritten);
        }
        finally { SnapshotSource.Clock = () => System.Environment.TickCount64; }
    });

    /// <summary>
    /// Round 10, item 1 (Sol's repro): interrupt, Clean up, Undo, keep editing with Backup off. Undo can't switch auto-write
    /// back on (the switch-off has no undo record), and even a definition state with it on (as such an undo would restore)
    /// writes nothing automatically: the lock is on disk, and the row names it.
    /// </summary>
    [RhinoFact]
    public void UndoAfterCleanUpWritesNothingAutomatically() => host.Run(() =>
    {
        Gh.Load();
        string folder = Folder("undo-lock");
        string target = Small(folder, "b.3dm", z: 100);
        long now = 0;
        SnapshotSource.Clock = () => now;
        try
        {
            using var d = Build(folder, Small(folder, "a.3dm"), target);
            Gh.Set(d.Write.Params.Input[6], new GH_Boolean(false)); // Backup off
            Gh.Solve(d.Doc);
            ModelWrite.AfterAside = _ => throw new Interruption("Rhino stopped (injected)");
            try
            {
                Assert.Throws<Interruption>(() =>
                {
                    d.Write.SetAuto(true);
                    Gh.Solve(d.Doc);
                    Gh.Idle();
                });
            }
            finally { ModelWrite.AfterAside = null; }
            Gh.Solve(d.Doc);
            d.Write.CleanUp(0);
            Gh.Idle();
            byte[] original = File.ReadAllBytes(target);
            Assert.NotEqual("Write on every change switched off after an interrupted write", d.Doc.UndoServer.FirstUndoName);
            d.Doc.UndoServer.PerformUndo();
            d.Write.Auto.On = true; // as an undo of the switch-off would bring the setting back (or an older definition state)
            Gh.Solve(d.Doc);
            KeepEditing(d.Doc, folder, "a.3dm", ref now);
            Assert.True(d.Write.Files[0].Plan.WillWrite);
            Assert.Equal(0, d.Write.FilesWritten);
            Assert.Equal(original, File.ReadAllBytes(target));
            Assert.Contains(d.Write.RuntimeMessages(GH_RuntimeMessageLevel.Remark), m => m.Contains(@".dittohopper-recovered\b.3dm.dittohopper-autowrite-off"));
            d.Write.ClickWrite(); // a press still writes, and leaves the lock
            Gh.Idle();
            Assert.Equal(1, d.Write.FilesWritten);
            Assert.NotNull(ModelWrite.AutoWriteLocked(target));
        }
        finally { SnapshotSource.Clock = () => System.Environment.TickCount64; }
    });

    /// <summary>
    /// Round 10, item 2 (Sol's repro): the definition is saved with auto-write on; a later write is interrupted and cleaned
    /// up, and the definition is closed without saving. Reopened (auto-write on, as saved), it writes nothing automatically
    /// as the user keeps editing, and names the lock.
    /// </summary>
    [RhinoFact]
    public void AnOlderSavedDefinitionWritesNothingAutomaticallyAfterCleanUp() => host.Run(() =>
    {
        Gh.Load();
        Gh.Register();
        string folder = Folder("older-gh");
        string target = Small(folder, "b.3dm", z: 100);
        string gh = Path.Combine(folder, "definition.gh");
        long now = 0;
        SnapshotSource.Clock = () => now;
        byte[] original;
        try
        {
            using (var d = Build(folder, Small(folder, "a.3dm"), target))
            {
                Gh.Set(d.Write.Params.Input[6], new GH_Boolean(false)); // Backup off
                d.Write.SetAuto(true);
                Gh.Solve(d.Doc); // writes the first plan automatically
                now += 10_000;
                Save(d.Doc, gh); // saved with auto-write on
                ModelWrite.AfterAside = _ => throw new Interruption("Rhino stopped (injected)");
                try
                {
                    Assert.Throws<Interruption>(() =>
                    {
                        for (int i = 0; i < 2; i++) // (the first change can be taken in by the last write's own refresh)
                        {
                            Small(folder, "a.3dm", z: 7 + i);
                            now += 10_000;
                            Gh.Solve(d.Doc);
                        }
                    });
                }
                finally { ModelWrite.AfterAside = null; }
                Gh.Solve(d.Doc);
                d.Write.CleanUp(0);
                Gh.Idle();
                original = File.ReadAllBytes(target);
            } // closed without saving
            using var doc = Reopen(gh);
            var write = doc.Objects.OfType<WriteModelComponent>().Single();
            Gh.Solve(doc);
            Assert.True(write.Auto.On); // the older definition says on
            KeepEditing(doc, folder, "a.3dm", ref now);
            Assert.True(write.Files[0].Plan.WillWrite);
            Assert.Equal(0, write.FilesWritten);
            Assert.Equal(original, File.ReadAllBytes(target));
            Assert.Contains(write.RuntimeMessages(GH_RuntimeMessageLevel.Remark), m => m.Contains(@"b.3dm isn't written automatically") && m.Contains(@".dittohopper-recovered\b.3dm.dittohopper-autowrite-off"));
        }
        finally { SnapshotSource.Clock = () => System.Environment.TickCount64; }
    });

    /// <summary>Round 10: an automatic write queued before its target was locked checks the lock again as it runs, and leaves the target alone.</summary>
    [RhinoFact]
    public void AnAutomaticWriteQueuedBeforeALockIsRefusedAtCommit() => host.Run(() =>
    {
        Gh.Load();
        string folder = Folder("lock-at-commit");
        string target = Small(folder, "b.3dm", z: 100);
        byte[] before = File.ReadAllBytes(target);
        using var d = Build(folder, Small(folder, "a.3dm"), target);
        int posted = d.Write.PostedWrites;
        d.Write.SetAuto(true); // its solution queues the automatic write
        Assert.True(d.Write.PostedWrites > posted, "no automatic write was queued");
        Assert.Null(ModelWrite.LockAutoWrite(target)); // locked after it was queued
        Gh.Idle();
        Assert.Equal(0, d.Write.FilesWritten);
        Assert.Equal(before, File.ReadAllBytes(target));
        Assert.Contains("not written automatically", d.Write.Status);
    });

    /// <summary>
    /// Round 10, item 3: a definition saved by fe0f3b5 holds per-target exclusions ("ManualOnly"); read now, any at all means
    /// auto-write reads as off, without resolving their paths. A chunk without them keeps auto-write as saved.
    /// </summary>
    [RhinoFact]
    public void ALegacyManualOnlyEntryReadsAsAutoWriteOff() => host.Run(() =>
    {
        Gh.Load();
        var write = new WriteModelComponent();
        write.CreateAttributes();
        write.Auto.On = true;
        var chunk = new GH_IO.Serialization.GH_LooseChunk("component");
        write.Write(chunk);
        var plain = new WriteModelComponent();
        plain.CreateAttributes();
        plain.Read(chunk);
        Assert.True(plain.Auto.On);
        ((GH_IO.Serialization.GH_IWriter)chunk.FindChunk("DittoWrite")).SetString("ManualOnly", @"out\model.3dm"); // as fe0f3b5 saved it, by hand
        var legacy = new WriteModelComponent();
        legacy.CreateAttributes();
        legacy.Read(chunk);
        Assert.False(legacy.Auto.On);
    });

    /// <summary>
    /// Round 10, item 5: a lock that can't be removed when the user switches auto-write back on (another program holds
    /// it open) stays, says why, and keeps automatic writes off for that target.
    /// </summary>
    [RhinoFact]
    public void ALockThatCantBeRemovedKeepsItsTargetManual() => host.Run(() =>
    {
        Gh.Load();
        string folder = Folder("lock-kept");
        string target = Small(folder, "b.3dm", z: 100);
        long now = 0;
        SnapshotSource.Clock = () => now;
        try
        {
            using var d = Build(folder, Small(folder, "a.3dm"), target);
            Interrupt(d.Doc, d.Write, target);
            d.Write.CleanUp(0);
            Gh.Idle();
            byte[] original = File.ReadAllBytes(target);
            string marker = ModelWrite.AutoLockPath(target);
            using (new FileStream(marker, FileMode.Open, FileAccess.Read, FileShare.Read)) // another program has it open
            {
                d.Write.SetAuto(true);
                Gh.Solve(d.Doc);
            }
            Assert.True(d.Write.Auto.On);
            Assert.Contains("can't be opened", d.Write.Status);
            Assert.True(File.Exists(marker));
            KeepEditing(d.Doc, folder, "a.3dm", ref now);
            Assert.Equal(0, d.Write.FilesWritten);
            Assert.Equal(original, File.ReadAllBytes(target));
            Assert.Contains(d.Write.RuntimeMessages(GH_RuntimeMessageLevel.Remark), m => m.Contains("b.3dm isn't written automatically"));
        }
        finally { SnapshotSource.Clock = () => System.Environment.TickCount64; }
    });

    /// <summary>
    /// Round 9: only the user switches Write on every change back on, and when they do, it works: the remark goes, and the
    /// next change is written automatically.
    /// </summary>
    [RhinoFact]
    public void SwitchingAutoWriteBackOnWorks() => host.Run(() =>
    {
        Gh.Load();
        string folder = Folder("auto-back-on");
        string target = Small(folder, "b.3dm", z: 100);
        long now = 0;
        SnapshotSource.Clock = () => now;
        try
        {
            using var d = Build(folder, Small(folder, "a.3dm"), target);
            Interrupt(d.Doc, d.Write, target);
            d.Write.CleanUp(0);
            Gh.Idle();
            Assert.False(d.Write.Auto.On);
            Assert.NotNull(ModelWrite.AutoWriteLocked(target));
            d.Write.SetAuto(true); // the user, when ready: the lock goes
            Gh.Solve(d.Doc);
            Assert.True(d.Write.Auto.On);
            Assert.Null(ModelWrite.AutoWriteLocked(target));
            Assert.DoesNotContain(WriteModelComponent.AutoOffNote, d.Write.RuntimeMessages(GH_RuntimeMessageLevel.Remark));
            KeepEditing(d.Doc, folder, "a.3dm", ref now);
            Assert.True(d.Write.FilesWritten >= 1, "nothing was written automatically after switching it back on");
        }
        finally { SnapshotSource.Clock = () => System.Environment.TickCount64; }
    });

    /// <summary>Round 6, item 6: one commit captures and fingerprints a live document once, however many rows come from it.</summary>
    [RhinoFact]
    public void OneCommitRecapturesALiveDocumentOnce() => host.Run(() =>
    {
        Gh.Load();
        string folder = Folder("live-once");
        string source = Path.Combine(folder, "a.3dm");
        using (var f = File3dm.Read(Small(folder, "base.3dm")))
        {
            int other = Model.Layer(f, "Other");
            f.Objects.AddPoint(new Point3d(5, 5, 5), new ObjectAttributes { LayerIndex = other });
            Assert.True(f.Write(source, 8));
        }
        Live(source, _ =>
        {
            using var doc = new GH_Document { Enabled = true, FilePath = Path.Combine(folder, "definition.gh") };
            var open = Gh.Add<OpenModelComponent>(doc);
            var walls = Gh.Add<FilterModelComponent>(doc);
            Gh.Wire(open.Params.Output[0], walls.Params.Input[0]);
            Gh.Set(walls.Params.Input[1], new GH_String("Walls"));
            var others = Gh.Add<FilterModelComponent>(doc);
            Gh.Wire(open.Params.Output[0], others.Params.Input[0]);
            Gh.Set(others.Params.Input[1], new GH_String("Other"));
            var write = Gh.Add<WriteModelComponent>(doc);
            Gh.Wire(walls.Params.Output[0], write.Params.Input[0]);
            Gh.Wire(others.Params.Output[0], write.Params.Input[0]);
            Gh.Set(write.Params.Input[1], new GH_String("part-{Index}.3dm"));
            Gh.Solve(doc);
            Assert.True(write.Summary.CanWrite, write.Summary.Blocked);
            int before = ModelReader.Recaptures;
            write.ClickWrite();
            Gh.Idle();
            Assert.Equal(2, write.FilesWritten);
            Assert.Equal(1, ModelReader.Recaptures - before);
        });
    });
}
