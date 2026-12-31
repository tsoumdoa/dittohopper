using DittoHopper.Core;
using DittoHopper.Rhino;
using DittoHopper.Rhino.Tests;
using GH_IO.Serialization;
using Grasshopper.GUI.Canvas;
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
        public Action? During; // what happens while this (outer) solution runs, after the inner one: a click on Write
        public Outer() : base("Outer", "Outer", "Test only.", "Test", "Test") { }
        public override Guid ComponentGuid => new("7a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d");
        protected override void RegisterInputParams(GH_InputParamManager p) { }
        protected override void RegisterOutputParams(GH_OutputParamManager p) { }

        protected override void SolveInstance(IGH_DataAccess da)
        {
            Inner!.NewSolution(false, GH_SolutionMode.Silent);
            During?.Invoke();
            WrittenDuringOuterSolution |= File.Exists(Target);
        }
    }

    /// <summary>
    /// Sol's probe 4: a nested definition's solution ends while the outer one still runs. A write asked for then (a click
    /// on Write; round 13: Run is gone) waits until every solution has unwound, and is checked against the plan it saw.
    /// </summary>
    [RhinoFact]
    public void AWriteNeverHappensInsideAnOuterSolution() => host.Run(() =>
    {
        Gh.Load();
        string folder = Folder("nested");
        string target = Path.Combine(folder, "b.3dm");
        using var inner = Build(folder, Small(folder, "a.3dm"), target);
        using var outerDoc = new GH_Document { Enabled = true };
        var outer = new Outer { Inner = inner.Doc, Target = target, During = () => inner.Write.ClickWrite() };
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
        string other = Path.Combine(folder, "c.3dm");
        Small(folder, "b.3dm", z: 5); // (so the plan wants to write again)
        Gh.Solve(inner.Doc);
        outerDoc.NewSolution(true, GH_SolutionMode.Silent); // clicked again in the nested solution
        Gh.Set(inner.Write.Params.Input[1], new GH_String(other));
        inner.Doc.NewSolution(false, GH_SolutionMode.Silent); // the plan changes before the queue runs
        Gh.Idle();
        Assert.False(File.Exists(other));
        Assert.Contains("The write was dropped: the definition changed", inner.Write.Status);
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
        var rhino = RhinoDoc.OpenHeadless(a);
        try
        {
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
                Gh.Set(d.Write.Params.Input[5], new GH_Boolean(true)); // Backup
                Gh.Idle();
            }
            finally { GH_Document.EnableSolutions = true; }
            Assert.False(File.Exists(target));
            Assert.Contains("The write was dropped: the definition changed", d.Write.Status);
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
        Gh.Set(d.Write.Params.Input[5], new GH_Boolean(true));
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

    // ---- Beside HopperCode, which activates, saves and closes definitions and Rhino documents from its own callbacks ----

    /// <summary>
    /// A write queued in one definition, then the canvas shows another and comes back before Rhino is idle (as HopperCode's
    /// activate does): it is dropped, and a click after that writes only its own target.
    /// </summary>
    [RhinoFact]
    public void AQueuedWriteIsDroppedWhenTheCanvasShowsAnotherDefinitionMeanwhile() => host.Run(() =>
    {
        Gh.Load();
        string folder = Folder("queued-tab");
        string target = Path.Combine(folder, "b.3dm"), otherTarget = Path.Combine(folder, "c.3dm");
        using var d = Build(folder, Small(folder, "a.3dm"), target);
        using var other = Build(folder, Small(folder, "a2.3dm", z: 5), otherTarget);
        using var canvas = new GH_Canvas { Document = d.Doc };
        d.Write.ClickWrite();
        canvas.Document = other.Doc;
        canvas.Document = d.Doc;
        Assert.Equal(1, Gh.Idle());
        Assert.False(File.Exists(target));
        Assert.False(File.Exists(otherTarget));
        Assert.Contains("The write was dropped", d.Write.Status);
        d.Write.ClickWrite();
        Gh.Idle();
        Assert.True(File.Exists(target), d.Write.Status);
        Assert.False(File.Exists(otherTarget));
        canvas.Document = null;
    });

    /// <summary>
    /// A click made while its definition is solving is bound to that moment, as one made outside a solution is: the canvas
    /// showing another definition and coming back before the solution ends drops it.
    /// </summary>
    [RhinoFact]
    public void AClickDuringASolutionIsDroppedWhenItsDefinitionIsUnloadedBeforeItEnds() => host.Run(() =>
    {
        Gh.Load();
        string folder = Folder("pending-tab");
        string target = Path.Combine(folder, "b.3dm");
        using var d = Build(folder, Small(folder, "a.3dm"), target);
        using var other = new GH_Document();
        using var canvas = new GH_Canvas { Document = d.Doc };
        using var nested = new GH_Document { Enabled = true };
        var busy = new Outer { Inner = nested, Target = target };
        busy.CreateAttributes();
        d.Doc.AddObject(busy, false);

        // Control: a click during the solution, and nothing else, writes once it has ended.
        busy.During = d.Write.ClickWrite;
        d.Doc.NewSolution(false, GH_SolutionMode.Silent);
        Gh.Idle();
        Assert.True(File.Exists(target), d.Write.Status);
        File.Delete(target);
        busy.During = null;
        Gh.Solve(d.Doc);
        Assert.True(d.Write.Summary.CanWrite, d.Write.Summary.Blocked);

        busy.During = () =>
        {
            d.Write.ClickWrite();
            Assert.True(d.Write.ClickPending);
            canvas.Document = other;
            canvas.Document = d.Doc;
        };
        busy.ExpireSolution(false);
        d.Doc.NewSolution(false, GH_SolutionMode.Silent);
        Gh.Idle();
        Assert.False(File.Exists(target));
        Assert.Contains("The write was dropped", d.Write.Status);
        canvas.Document = null;
    });

    /// <summary>
    /// The same for the open Rhino document: a click during a solution, on a Model of the open document, is dropped when
    /// another document becomes the open one and the first comes back before the solution ends.
    /// </summary>
    [RhinoFact]
    public void AClickDuringASolutionIsDroppedWhenTheOpenDocumentSwitchesBeforeItEnds() => host.Run(() =>
    {
        Gh.Load();
        string folder = Folder("pending-switch");
        string target = Path.Combine(folder, "b.3dm");
        var rhino = RhinoDoc.OpenHeadless(Small(folder, "a.3dm"));
        var elsewhere = RhinoDoc.CreateHeadless(null);
        var previous = RhinoDoc.ActiveDoc;
        // Headless, setting the active document raises nothing: raise ActiveDocumentChanged as Rhino's native callback does.
        var raise = typeof(RhinoDoc).GetMethod("OnSetActiveDocument", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        void Activate(RhinoDoc doc)
        {
            RhinoDoc.ActiveDoc = doc;
            raise.Invoke(null, [doc.RuntimeSerialNumber]);
        }
        RhinoDoc.ActiveDoc = rhino;
        try
        {
            using var d = Build(folder, "", "b.3dm");
            Assert.True(d.Write.Summary.CanWrite, d.Write.Summary.Blocked);
            using var nested = new GH_Document { Enabled = true };
            var busy = new Outer { Inner = nested, Target = target };
            busy.During = () =>
            {
                d.Write.ClickWrite();
                Assert.True(d.Write.ClickPending);
                Activate(elsewhere);
                Activate(rhino);
            };
            busy.CreateAttributes();
            d.Doc.AddObject(busy, false);
            d.Doc.NewSolution(false, GH_SolutionMode.Silent);
            Gh.Idle();
            Assert.False(File.Exists(target));
            Assert.Contains("isn't the active one", d.Write.Status);
        }
        finally
        {
            RhinoDoc.ActiveDoc = previous;
            elsewhere.Dispose();
            rhino.Dispose();
        }
    });

    /// <summary>A queued write that pumps messages, so that Rhino's idle comes again inside it, still ends before the next.</summary>
    [RhinoFact]
    public void QueuedWritesRunOneAtATime() => host.Run(() =>
    {
        var order = new List<string>();
        UiQueue.Post(() =>
        {
            order.Add("first starts");
            Assert.Equal(0, Gh.Idle());
            order.Add("first ends");
        }, _ => { });
        UiQueue.Post(() => order.Add("second"), _ => { });
        Assert.Equal(2, Gh.Idle());
        Assert.Equal(["first starts", "first ends", "second"], order);
    });

    /// <summary>Two definitions' writes queued together: one that throws doesn't lose the other.</summary>
    [RhinoFact]
    public void AQueuedWriteThatThrowsDoesNotLoseTheNext() => host.Run(() =>
    {
        bool ran = false;
        UiQueue.Post(() => throw new InvalidOperationException("the first"), _ => { });
        UiQueue.Post(() => ran = true, _ => { });
        Assert.Equal("the first", Assert.Throws<InvalidOperationException>(() => Gh.Idle()).Message);
        Assert.Equal(1, UiQueue.Pending);
        Gh.Idle();
        Assert.True(ran);
        Assert.Equal(0, UiQueue.Pending);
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
    /// Round 3, item 10: on a drive that can't confirm file identity, the row says so and paths are compared as text; a
    /// press of Write writes.
    /// </summary>
    [RhinoFact]
    public void ADriveThatCantConfirmIdentityIsNoted() => host.Run(() =>
    {
        Gh.Load();
        string folder = Folder("unconfirmed");
        string target = Path.Combine(folder, "b.3dm");
        PathIdentity.Unconfirmable = _ => true;
        try
        {
            Assert.False(PathIdentity.Confirmed(target));
            using var d = Build(folder, Small(folder, "a.3dm"), target);
            var file = d.Write.Files[0];
            Assert.Contains(file.Notes, n => n.Contains("this drive can't confirm file identity; aliases may not be detected"));
            Assert.True(file.Plan.WillWrite);
            Assert.False(File.Exists(target));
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
    /// Round 13 (coordinator decision): no code path writes except a click on Write. A definition whose plan wants to
    /// write is put through many solutions with changing inputs (the source edited, Backup, Version, the path changed and
    /// back, a toggle wired to Backup set and undone and redone), saved and reopened, and pasted into another definition
    /// (twice: a paste of a paste): nothing is posted and nothing is written, by any Write Model. Then one click on Write
    /// writes exactly once.
    /// </summary>
    [RhinoFact]
    public void NothingButAClickOnWriteWrites() => host.Run(() =>
    {
        Gh.Load();
        Gh.Register();
        string folder = Folder("only-click");
        string source = Small(folder, "a.3dm"), target = Small(folder, "b.3dm", z: 100);
        byte[] before = File.ReadAllBytes(target);
        string gh = Path.Combine(folder, "definition.gh");
        long now = 0;
        SnapshotSource.Clock = () => now;
        var writers = new List<WriteModelComponent>();
        void Nothing(string when)
        {
            Gh.Idle();
            foreach (var w in writers)
            {
                Assert.True(w.PostedWrites == 0, $"{when}: a write was posted");
                Assert.True(w.FilesWritten == 0, $"{when}: a file was written");
            }
            Assert.Equal(0, UiQueue.Pending);
            Assert.Equal(before, File.ReadAllBytes(target));
        }
        try
        {
            using var d = Build(folder, source, target);
            writers.Add(d.Write);
            Assert.True(d.Write.Summary.CanWrite);
            var toggle = new global::Grasshopper.Kernel.Special.GH_BooleanToggle();
            toggle.CreateAttributes();
            d.Doc.AddObject(toggle, false);
            d.Write.Params.Input[5].AddSource(toggle); // Backup, from a toggle
            for (int i = 0; i < 6; i++)
            {
                Small(folder, "a.3dm", z: 10 * (i + 1)); // the source edited
                now += 10_000;
                Gh.Set(d.Write.Params.Input[6], new GH_Integer(i % 2 == 0 ? 7 : 8));
                Gh.Set(d.Write.Params.Input[1], new GH_String(i % 3 == 0 ? Path.Combine(folder, "elsewhere.3dm") : target));
                toggle.RecordUndoEvent("Toggle");
                toggle.Value = !toggle.Value;
                toggle.ExpireSolution(true);
                Gh.Solve(d.Doc);
                Nothing($"solution {i}");
            }
            Gh.Set(d.Write.Params.Input[1], new GH_String(target));
            Gh.Solve(d.Doc);
            for (int i = 0; i < 3; i++) { d.Doc.UndoServer.PerformUndo(); Gh.Solve(d.Doc); Nothing($"undo {i}"); }
            for (int i = 0; i < 3; i++) { d.Doc.UndoServer.PerformRedo(); Gh.Solve(d.Doc); Nothing($"redo {i}"); }
            Assert.True(d.Write.Summary.CanWrite, d.Write.Summary.Blocked); // it still wants to write
            Save(d.Doc, gh);

            using var reopened = Reopen(gh); // reload
            var again = reopened.Objects.OfType<WriteModelComponent>().Single();
            writers.Add(again);
            for (int i = 0; i < 3; i++) { now += 10_000; Gh.Solve(reopened); }
            Nothing("reopened");

            using var pasted = new GH_Document { Enabled = true, FilePath = gh }; // paste: built in a temporary definition, then moved
            var clipboard = new GH_Archive();
            Assert.True(clipboard.AppendObject(reopened, "Definition"));
            for (int paste = 0; paste < 2; paste++)
            {
                using var temporary = new GH_Document();
                Assert.True(clipboard.ExtractObject(temporary, "Definition"));
                pasted.MergeDocument(temporary);
                Gh.Solve(pasted);
            }
            writers.AddRange(pasted.Objects.OfType<WriteModelComponent>());
            Assert.Equal(4, writers.Count);
            for (int i = 0; i < 3; i++) { now += 10_000; Gh.Solve(pasted); }
            Nothing("pasted");

            Assert.True(again.Summary.CanWrite, again.Summary.Blocked);
            again.ClickWrite(); // the one click
            Gh.Idle();
            Assert.Equal(1, writers.Sum(w => w.FilesWritten));
            Assert.NotEqual(before, File.ReadAllBytes(target));
        }
        finally { SnapshotSource.Clock = () => System.Environment.TickCount64; }
    });

    /// <summary>
    /// A definition as an earlier v3a head saved it: Write Model's inputs after Gate in <paramref name="layout"/>'s order,
    /// "Run" being the removed Run input wired to a Boolean Toggle set True, and any other name the current definition's
    /// own chunk for that input. Inputs left out of the layout weren't saved (an earlier head without them).
    /// </summary>
    private static string WithLayout(string xml, Guid toggle, IReadOnlyList<string> layout)
    {
        var x = System.Xml.Linq.XDocument.Parse(xml);
        var write = x.Descendants("chunk").Single(c => (string?)c.Attribute("name") == "Container"
            && c.Element("items")!.Elements("item").Any(i => (string?)i.Attribute("name") == "Name" && i.Value == "Write Model"));
        var chunks = write.Element("chunks")!;
        var inputs = chunks.Elements("chunk").Where(c => (string?)c.Attribute("name") == "param_input").ToList();
        static string NameOf(System.Xml.Linq.XElement c) =>
            c.Element("items")!.Elements("item").Single(i => (string?)i.Attribute("name") == "Name").Value;
        var tail = inputs.Where(c => (int)c.Attribute("index")! >= 5).ToDictionary(NameOf);
        foreach (var c in tail.Values) c.Remove();
        var after = inputs.Single(c => (int)c.Attribute("index")! == 4);
        for (int k = layout.Count - 1; k >= 0; k--)
        {
            var chunk = layout[k] == "Run" ? System.Xml.Linq.XElement.Parse($"""
                <chunk name="param_input" index="5">
                  <items count="7">
                    <item name="Description" type_name="gh_string" type_code="10">True (a Button) writes the plan of that solution once it ends, if Write Model had no error in it.</item>
                    <item name="InstanceGuid" type_name="gh_guid" type_code="9">{Guid.NewGuid()}</item>
                    <item name="Name" type_name="gh_string" type_code="10">Run</item>
                    <item name="NickName" type_name="gh_string" type_code="10">Run</item>
                    <item name="Optional" type_name="gh_bool" type_code="1">false</item>
                    <item name="Source" index="0" type_name="gh_guid" type_code="9">{toggle}</item>
                    <item name="SourceCount" type_name="gh_int32" type_code="3">1</item>
                  </items>
                  <chunks count="1">
                    <chunk name="Attributes">
                      <items count="1">
                        <item name="Bounds" type_name="gh_drawing_rectanglef" type_code="35"><X>0</X><Y>0</Y><W>150</W><H>20</H></item>
                      </items>
                    </chunk>
                  </chunks>
                </chunk>
                """) : new System.Xml.Linq.XElement(tail[layout[k]]);
            chunk.SetAttributeValue("index", 5 + k);
            after.AddAfterSelf(chunk);
        }
        chunks.SetAttributeValue("count", chunks.Elements("chunk").Count());
        return x.ToString();
    }

    /// <summary>
    /// Round 13 (coordinator decision): the Run input is removed. v3b follow-up: a definition saved by an earlier head in
    /// any input layout (Run, Backup, Version; Run, Version with no Backup; Run alone; or another order) loads without
    /// error, its input chunks normalised by name before Grasshopper reads them by index: the Run input and its wire to a
    /// True toggle are dropped, nothing is written, a remark says so, each input keeps its own saved value (Backup True,
    /// Version 7) or gets its default when it wasn't saved (Backup False, Version 8), no input is wired to Run's toggle, and
    /// the Write button still writes, once.
    /// </summary>
    [RhinoTheory]
    [InlineData("Run", "Backup", "Version")]
    [InlineData("Run", "Version")]
    [InlineData("Run")]
    [InlineData("Version", "Run", "Backup")]
    [InlineData("Backup", "Version")]
    public void ADefinitionSavedInAnotherInputLayoutLoadsAndWritesNothing(params string[] layout) => host.Run(() =>
    {
        Gh.Load();
        Gh.Register();
        string folder = Folder("legacy-" + string.Join("-", layout).ToLowerInvariant());
        string source = Small(folder, "a.3dm"), target = Small(folder, "b.3dm", z: 100);
        byte[] before = File.ReadAllBytes(target);
        string gh = Path.Combine(folder, "definition.gh");
        string xml;
        Guid toggleId;
        using (var d = Build(folder, source, target))
        {
            var toggle = new global::Grasshopper.Kernel.Special.GH_BooleanToggle { Value = true };
            toggle.CreateAttributes();
            d.Doc.AddObject(toggle, false);
            toggleId = toggle.InstanceGuid;
            Gh.Set(d.Write.Params.Input[5], new GH_Boolean(true)); // Backup on, where it was saved
            Gh.Set(d.Write.Params.Input[6], new GH_Integer(7)); // Version
            var archive = new GH_Archive();
            Assert.True(archive.AppendObject(d.Doc, "Definition"));
            xml = archive.Serialize_Xml();
        }
        var legacy = new GH_Archive();
        Assert.True(legacy.Deserialize_Xml(WithLayout(xml, toggleId, layout)));
        using var doc = new GH_Document { Enabled = true, FilePath = gh };
        Assert.True(legacy.ExtractObject(doc, "Definition"));
        var write = doc.Objects.OfType<WriteModelComponent>().Single();
        Assert.Equal(["Model", "Path", "Settings", "Scope", "Gate", "Backup", "Version"], write.Params.Input.Select(p => p.Name));
        doc.NewSolution(true, GH_SolutionMode.Silent); // (the queue isn't drained: what is posted stays visible)
        Assert.Empty(write.RuntimeMessages(GH_RuntimeMessageLevel.Error));
        Assert.Equal(layout.Contains("Run"), write.RuntimeMessages(GH_RuntimeMessageLevel.Remark).Contains(WriteModelComponent.LegacyAutoNote));
        Assert.True(write.Summary.CanWrite, write.Summary.Blocked);
        Assert.Equal(0, UiQueue.Pending);
        Assert.Equal(0, write.PostedWrites);
        Gh.Idle();
        Assert.Equal(before, File.ReadAllBytes(target));
        // Each input has its own saved value, or its default; none is wired to Run's toggle.
        Assert.All(write.Params.Input, p => Assert.DoesNotContain(p.Sources, s => s.InstanceGuid == toggleId));
        Assert.Single(write.Params.Input[0].Sources); // the Model wire is still there
        bool backup = layout.Contains("Backup");
        Assert.Equal(backup, ((GH_Boolean)write.Params.Input[5].VolatileData.AllData(true).Single()).Value);
        Assert.Contains(backup ? "keeps name.bak.3dm" : "no backup", write.View.Files!.Bar.Note);
        Assert.Equal(layout.Contains("Version") ? 7 : 8, ((GH_Integer)write.Params.Input[6].VolatileData.AllData(true).Single()).Value);
        write.ClickWrite(); // the button still works
        Gh.Idle();
        Assert.Equal(1, write.FilesWritten);
        Assert.Equal(backup, File.Exists(Path.Combine(folder, "b.bak.3dm")));
    });

    /// <summary>
    /// v3b follow-up: a Write click still queued is dropped when an Undo or Redo happens in the definition, even when the
    /// plan is unchanged (here the undo only moves a component on the canvas). The bar says why; a click after it writes.
    /// </summary>
    [RhinoFact]
    public void AnUndoOrRedoDropsAQueuedWriteEvenWithThePlanUnchanged() => host.Run(() =>
    {
        Gh.Load();
        string folder = Folder("undo-drop");
        string source = Small(folder, "a.3dm"), target = Small(folder, "b.3dm", z: 100);
        byte[] before = File.ReadAllBytes(target);
        using var d = Build(folder, source, target);
        Assert.True(d.Write.Summary.CanWrite, d.Write.Summary.Blocked);
        string plan = d.Write.PlanKey;
        // Something on the canvas wired to nothing, so undoing its edit expires nothing Write Model depends on.
        var note = new global::Grasshopper.Kernel.Special.GH_Scribble { Text = "issue" };
        note.CreateAttributes();
        d.Doc.AddObject(note, false);
        foreach (bool redo in new[] { false, true })
        {
            long expiries = d.Write.Expiries;
            // A display-only edit, recorded for undo as a drag is: it moves the note, and changes no plan.
            d.Doc.UndoUtil.RecordGenericObjectEvent("Move", note);
            note.Attributes.Pivot = new System.Drawing.PointF(note.Attributes.Pivot.X + 40, note.Attributes.Pivot.Y);
            if (redo) d.Doc.UndoServer.PerformUndo(); // so there is something to redo
            d.Write.ClickWrite(); // queued: posted to the UI thread, not yet run
            Assert.Equal(1, UiQueue.Pending);
            if (redo) d.Doc.UndoServer.PerformRedo(); else d.Doc.UndoServer.PerformUndo();
            Gh.Solve(d.Doc); // whatever solution the undo started, then the queue
            Assert.Equal(plan, d.Write.PlanKey); // the plan didn't change
            Assert.Equal(0, d.Write.FilesWritten);
            Assert.Equal(before, File.ReadAllBytes(target));
            Assert.Contains("Undo or Redo", d.Write.Status);
            Assert.Equal(expiries, d.Write.Expiries); // nothing expired Write Model: only the Undo or Redo dropped the write
        }
        d.Write.ClickWrite();
        Gh.Idle();
        Assert.Equal(1, d.Write.FilesWritten);
    });

    /// <summary>
    /// Round 11: Write on every change was removed. A definition saved by an earlier head with it on ("Auto" True), or
    /// with round 7/8's per-target exclusions ("ManualOnly"), reads without error: both are ignored (nothing is written
    /// automatically, no path is resolved) and a one-line remark says so. Hand-built chunks, each against a control.
    /// </summary>
    [RhinoFact]
    public void LegacyAutoWriteStateIsIgnoredWithARemark() => host.Run(() =>
    {
        Gh.Load();
        string folder = Folder("legacy-auto");
        string target = Small(folder, "b.3dm", z: 100);
        byte[] before = File.ReadAllBytes(target);
        string source = Small(folder, "a.3dm");
        using var d = Build(folder, source, target);
        string Read(Action<GH_IO.Serialization.GH_IWriter>? legacy)
        {
            var chunk = new GH_IO.Serialization.GH_LooseChunk("component");
            Assert.True(d.Write.Write(chunk));
            if (legacy is not null) legacy((GH_IO.Serialization.GH_IWriter)chunk.FindChunk("DittoWrite"));
            var copy = new WriteModelComponent();
            copy.CreateAttributes();
            Assert.True(copy.Read(chunk));
            using var doc = new GH_Document { Enabled = true, FilePath = d.Doc.FilePath };
            doc.AddObject(copy, false);
            // Round 12 (Sol's gap): the copy reconnected to a source, so it has something to write, and nothing asks it to.
            var open = Gh.Add<OpenModelComponent>(doc);
            Gh.Set(open.Params.Input[0], new GH_String(source));
            Gh.Wire(open.Params.Output[0], copy.Params.Input[0]);
            doc.NewSolution(true, GH_SolutionMode.Silent); // (the queue isn't drained: what is posted stays visible)
            Assert.Empty(copy.RuntimeMessages(GH_RuntimeMessageLevel.Error));
            Assert.True(copy.Summary.CanWrite, copy.Summary.Blocked);
            Assert.Equal(target, Assert.Single(copy.Files).Path);
            Assert.Equal(0, UiQueue.Pending);
            Assert.Equal(0, copy.PostedWrites);
            Gh.Idle();
            Assert.Equal(before, File.ReadAllBytes(target));
            return string.Join("\n", copy.RuntimeMessages(GH_RuntimeMessageLevel.Remark));
        }
        Assert.DoesNotContain(WriteModelComponent.LegacyAutoNote, Read(null));
        Assert.DoesNotContain(WriteModelComponent.LegacyAutoNote, Read(w => w.SetBoolean("Auto", false)));
        Assert.Contains(WriteModelComponent.LegacyAutoNote, Read(w => w.SetBoolean("Auto", true)));
        Assert.Contains(WriteModelComponent.LegacyAutoNote, Read(w => w.SetString("ManualOnly", @"out\model.3dm")));
        Gh.Idle();
        Assert.Equal(before, File.ReadAllBytes(target)); // nothing was written
        Assert.Equal(0, d.Write.FilesWritten);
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
