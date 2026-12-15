using DittoHopper.Core;
using DittoHopper.Rhino;
using DittoHopper.Rhino.Tests;
using GH_IO.Serialization;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Data;
using Grasshopper.Kernel.Types;
using Rhino.DocObjects;
using Rhino.FileIO;
using Rhino.Geometry;
using Xunit;
using Xunit.Abstractions;
using Model = DittoHopper.Rhino.Tests.Model;

namespace DittoHopper.Grasshopper.Tests;

/// <summary>
/// v3b in real definitions: Merge Models and Split Model (its rule menu, saved), the leftover error reaching Write Model
/// as nothing to write, Model Diff's tally (TALLY PASS and FAIL, its rows, Pass, focus, Changes), Diff Filter's and Diff
/// Preview's tally kinds, and rerunning a split or merge so a second write skips every file. Fixtures are generated into
/// temp folders; no .3dm is committed.
/// </summary>
[Collection("Rhino")]
[Trait("Category", "RhinoIntegration")]
public sealed class AuthoringGhTests(RhinoHost host, ITestOutputHelper output)
{
    private static string Folder(string name) =>
        Directory.CreateDirectory(Path.Combine(FixturePair.RunDirectory, "v3b-gh-" + name + "-" + Guid.NewGuid().ToString("N")[..6])).FullName;

    /// <summary>Structure (3 columns on Structure::Columns), Facade (2 panels on Facade::Panels) and 17 points on Default.</summary>
    internal static string Consultant(string folder, string name = "consultant-full.3dm", int loose = 17)
    {
        string path = Path.Combine(folder, name);
        using var f = new File3dm();
        Model.Setup(f);
        int structure = Model.Layer(f, "Structure"), columns = Model.Layer(f, "Columns", parent: structure);
        int facade = Model.Layer(f, "Facade"), panels = Model.Layer(f, "Panels", parent: facade);
        int mep = Model.Layer(f, "MEP"), ducts = Model.Layer(f, "Ducts", parent: mep);
        int @default = Model.Layer(f, "Default");
        for (int i = 0; i < 3; i++) Model.Add(f, Brep.CreateFromBox(new BoundingBox(new Point3d(i * 6000, 0, 0), new Point3d(i * 6000 + 400, 400, 3000))), columns, $"column-{i}");
        for (int i = 0; i < 2; i++) Model.Add(f, new LineCurve(new Point3d(i * 1000, -300, 0), new Point3d(i * 1000, -300, 3000)), panels, $"panel-{i}");
        Model.Add(f, new LineCurve(new Point3d(0, 2000, 2800), new Point3d(12000, 2000, 2800)), ducts, "duct");
        for (int i = 0; i < loose; i++) f.Objects.AddPoint(new Point3d(i * 100, 5000, 0), Model.Attr(@default, $"loose-{i}"));
        Assert.True(f.WriteWithLog(path, new File3dmWriteOptions(), out var log), log);
        return path;
    }

    private sealed record SplitDef(GH_Document Doc, OpenModelComponent Open, SplitModelComponent Split, WriteModelComponent Write, ModelDiffComponent Tally) : IDisposable
    {
        public void Dispose() => Doc.Dispose();
    }

    private static void Tree(IGH_Param param, params string[][] branches)
    {
        var p = (GH_PersistentParam<GH_String>)param;
        var tree = new GH_Structure<GH_String>();
        for (int i = 0; i < branches.Length; i++)
            foreach (string s in branches[i]) tree.Append(new GH_String(s), new GH_Path(i));
        p.SetPersistentData(tree);
        p.ExpireSolution(false);
    }

    /// <summary>Open Model → Split Model (patterns) → Write Model (out/{Name}.3dm), and Model Diff: A the whole, B the parts.</summary>
    private static SplitDef BuildSplit(string folder, string source, bool catchAll)
    {
        var doc = new GH_Document { Enabled = true, FilePath = Path.Combine(folder, "definition.gh") };
        var open = Gh.Add<OpenModelComponent>(doc);
        Gh.Set(open.Params.Input[0], new GH_String(source));
        var split = Gh.Add<SplitModelComponent>(doc);
        Gh.Wire(open.Params.Output[0], split.Params.Input[0]);
        string[] names = catchAll ? ["structure", "facade", "mep", "rest"] : ["structure", "facade", "mep"];
        Gh.Set(split.Params.Input[1], [.. names.Select(n => new GH_String(n))]);
        string[][] patterns = [["Structure", "Structure::*"], ["Facade", "Facade::*"], ["MEP", "MEP::*"]];
        Tree(split.Params.Input[2], catchAll ? [.. patterns, ["*"]] : patterns);
        var write = Gh.Add<WriteModelComponent>(doc);
        Gh.Wire(split.Params.Output[0], write.Params.Input[0]);
        Gh.Set(write.Params.Input[1], new GH_String("out/{Name}.3dm"));
        var tally = Gh.Add<ModelDiffComponent>(doc);
        Gh.Wire(open.Params.Output[0], tally.Params.Input[0]);
        Gh.Wire(split.Params.Output[0], tally.Params.Input[1]);
        Gh.Solve(doc);
        return new SplitDef(doc, open, split, write, tally);
    }

    /// <summary>
    /// Acceptance (and the test plan's split-patterns): a leftover is an error that lists every unmatched layer with its count
    /// and suggests rest ← *; no Models and no Names go out, so Write Model has nothing to write, even when clicked.
    /// </summary>
    [RhinoFact]
    public void LeftoversAreAnErrorAndWriteModelWritesNothing() => host.Run(() =>
    {
        Gh.Load();
        string folder = Folder("leftovers");
        using var d = BuildSplit(folder, Consultant(folder), catchAll: false);
        string error = string.Join("\n", d.Split.RuntimeMessages(GH_RuntimeMessageLevel.Error));
        output.WriteLine(error);
        Assert.Contains("17 objects match no part, so nothing was split:", error);
        Assert.Contains("  Default  17", error);
        Assert.Contains("e.g. Names \"rest\", Patterns \"*\"", error);
        Assert.Empty(Gh.Out(d.Split, 0));
        Assert.Empty(Gh.Out(d.Split, 1));
        Assert.Equal(["Default (17)"], Gh.Texts(d.Split, 2));
        Assert.Empty(d.Write.Files);
        Assert.False(d.Write.Summary.CanWrite);
        d.Write.ClickWrite();
        Gh.Idle();
        Assert.Equal(0, d.Write.FilesWritten);
        Assert.False(Directory.Exists(Path.Combine(folder, "out")));
    });

    /// <summary>
    /// The test plan's split-catch-all, then acceptance: with rest ← * there are 4 parts and the tally passes; Write writes 4
    /// files; rerunning the split gives the same Models, so the next review skips every file.
    /// </summary>
    [RhinoFact]
    public void ACatchAllSplitsWritesAndTalliesAndASecondWriteSkipsEveryFile() => host.Run(() =>
    {
        Gh.Load();
        string folder = Folder("catch-all");
        using var d = BuildSplit(folder, Consultant(folder), catchAll: true);
        Assert.Empty(d.Split.RuntimeMessages(GH_RuntimeMessageLevel.Error));
        Assert.Equal(["structure", "facade", "mep", "rest"], Gh.Texts(d.Split, 1));
        Assert.Equal(4, Gh.Out(d.Split, 0).Count);
        Assert.Empty(Gh.Out(d.Split, 2));
        // The tally: A the whole, B the four parts.
        Assert.NotNull(d.Tally.Tally);
        Assert.Equal("TALLY PASS", d.Tally.Verdict.Badge);
        Assert.True(((GH_Boolean)Gh.Out(d.Tally, 3).Single()).Value);
        Assert.Equal(23, d.Tally.Tally!.Result.Accounted);
        Assert.IsType<TallyGoo>(Gh.Out(d.Tally, 0).Single());
        Assert.Equal("consultant-full.3dm → 4 parts", d.Tally.View.Source);
        // Write: four new files, one click.
        Assert.Equal(4, d.Write.Files.Count);
        Assert.All(d.Write.Files, f => Assert.Equal(FileStatus.New, f.Plan.Status));
        d.Write.ClickWrite();
        Gh.Idle();
        Assert.Equal(4, d.Write.FilesWritten);
        Gh.Solve(d.Doc); // the follow-up after a write
        Assert.All(d.Write.Files, f => Assert.Equal(FileStatus.NoChange, f.Plan.Status));
        // Rerun the split (a new solution of everything upstream): the same ids, so still nothing to write.
        int splits = d.Split.Splits;
        d.Open.ExpireSolution(false);
        ModelFiles.Retain(this, []);
        d.Split.ExpireSolution(true);
        Gh.Solve(d.Doc);
        Assert.All(d.Write.Files, f => Assert.Equal(FileStatus.NoChange, f.Plan.Status));
        Assert.False(d.Write.Summary.CanWrite); // nothing to write
        // The written parts, opened again, tally against the whole too.
        var tally = Gh.Add<ModelDiffComponent>(d.Doc);
        Gh.Wire(d.Open.Params.Output[0], tally.Params.Input[0]);
        Gh.Set<IGH_Goo>(tally.Params.Input[1], [.. new[] { "structure", "facade", "mep", "rest" }.Select(n => (IGH_Goo)new GH_String(Path.Combine(folder, "out", n + ".3dm")))]);
        Gh.Solve(d.Doc);
        Assert.Equal("TALLY PASS", tally.Verdict.Badge);
        tally.State.SetLayerFilter("Structure");
        Gh.Set(tally.Params.Input[5], new GH_String("Structure"));
        Gh.Solve(d.Doc);
        Assert.Null(tally.State.LayerFilter);
        Assert.Contains(tally.RuntimeMessages(GH_RuntimeMessageLevel.Remark), m => m.Contains("Layers is ignored", StringComparison.Ordinal));
        _ = splits;
    });

    /// <summary>
    /// The test plan's tally-fail: one object removed from a part (a part filtered narrower) and another in two parts: Missing
    /// and In two parts, TALLY FAIL, Pass False; the rows, focus, Changes and Diff Filter's and Diff Preview's tally kinds.
    /// </summary>
    [RhinoFact]
    public void ATallyThatFailsSaysWhyAndItsRowsReachFilterAndPreview() => host.Run(() =>
    {
        Gh.Load();
        string folder = Folder("tally-fail");
        string source = Consultant(folder, loose: 2);
        using var doc = new GH_Document { Enabled = true, FilePath = Path.Combine(folder, "definition.gh") };
        var open = Gh.Add<OpenModelComponent>(doc);
        Gh.Set(open.Params.Input[0], new GH_String(source));
        FilterModelComponent Part(params string[] layers)
        {
            var f = Gh.Add<FilterModelComponent>(doc);
            Gh.Wire(open.Params.Output[0], f.Params.Input[0]);
            Gh.Set(f.Params.Input[1], [.. layers.Select(l => new GH_String(l))]);
            return f;
        }
        // Structure and Facade, then Facade again with MEP: Facade's two panels are in two parts; Default's points in none.
        var one = Part("Structure::*", "Facade::*");
        var two = Part("Facade::*", "MEP::*");
        var tally = Gh.Add<ModelDiffComponent>(doc);
        Gh.Wire(open.Params.Output[0], tally.Params.Input[0]);
        Gh.Wire(one.Params.Output[0], tally.Params.Input[1]);
        Gh.Wire(two.Params.Output[0], tally.Params.Input[1]);
        Gh.Solve(doc);
        Assert.Equal("TALLY FAIL", tally.Verdict.Badge);
        Assert.Equal("2 objects of the whole are in no part", tally.Verdict.Text);
        Assert.False(((GH_Boolean)Gh.Out(tally, 3).Single()).Value);
        Assert.Equal("Tally fail", tally.Message);
        var t = tally.Tally!.Result;
        Assert.Equal(2, t.Missing.Count);
        Assert.Equal(2, t.Doubled.Count);
        Assert.Empty(t.Extra);
        Assert.Empty(t.Changed);
        Assert.Equal(2, tally.State.Count(RowFilter.Doubled) + tally.State.Count(RowFilter.Missing));
        // Focus the doubled row: the two panels, from the whole, in amber.
        var doubled = tally.State.Review!.Rows.Single(r => r.Filter == RowFilter.Doubled);
        // Both parts are named after the whole (Filter Model keeps its name): the second is told apart.
        Assert.Equal("In consultant-full and consultant-full #2", doubled.Description);
        tally.Focus(doubled);
        Gh.Solve(doc);
        Assert.Equal(2, Gh.Out(tally, 2).Count);
        Assert.All(tally.FocusItems, i => Assert.Equal(DiffScene.Status.Modified, i.Status));
        // Changes: with the Missing chip off, only the doubled objects pass on.
        tally.ToggleFilter(RowFilter.Missing);
        Gh.Solve(doc);
        var changes = (TallyGoo)Gh.Out(tally, 1).Single();
        Assert.Empty(changes.Value.Result.Missing);
        Assert.Equal(2, changes.Value.Result.Doubled.Count);
        // Diff Filter's tally kinds, and Diff Preview's colours.
        var filter = Gh.Add<DiffFilterComponent>(doc);
        Gh.Wire(tally.Params.Output[0], filter.Params.Input[0]);
        Gh.Set(filter.Params.Input[1], new GH_String("missing"));
        var preview = Gh.Add<DiffPreviewComponent>(doc);
        Gh.Wire(tally.Params.Output[0], preview.Params.Input[0]);
        Gh.Solve(doc);
        Assert.Equal(2, Gh.Out(filter, 0).Count);
        Assert.All(Gh.Texts(filter, 1), line => Assert.Contains("missing: in no part · Default", line));
        Gh.Set(filter.Params.Input[1], new GH_String("in two parts"));
        Gh.Solve(doc);
        Assert.All(Gh.Texts(filter, 1), line => Assert.Contains("· in ", line));
        Assert.Equal(2, Gh.Texts(filter, 1).Count);
        Assert.Equal(2, preview.Items.Count(i => i.Status == DiffScene.Status.Removed));
        Assert.Equal(2, preview.Items.Count(i => i.Status == DiffScene.Status.Modified));
        Assert.Equal(4, preview.Items.Count(i => i.Status == DiffScene.Status.Unchanged));
        // Cached: a new solution with nothing changed doesn't tally again.
        int runs = tally.TallyRuns;
        Gh.Solve(doc);
        Assert.Equal(runs, tally.TallyRuns);
        // One item on B is a diff again, not a tally.
        two.Params.Output[0].Recipients.Clear();
        tally.Params.Input[1].RemoveSource(two.Params.Output[0]);
        tally.ExpireSolution(false);
        Gh.Solve(doc);
        Assert.Null(tally.Tally);
        Assert.NotNull(tally.Run);
    });

    /// <summary>
    /// Sol's review round 2, item 1: a Model merged from two open documents is out of date when either changes. The two
    /// documents are merged, the merge is split, and both are held back; then the second document changes. Before the fix
    /// a Model's snapshot named only its first live document, so the tally watched and checked that one and kept Pass True.
    /// </summary>
    [RhinoFact]
    public void ATallyOfAMergeOfTwoOpenDocumentsGoesStaleWhenTheSecondChanges() => host.Run(() =>
    {
        Gh.Load();
        string folder = Folder("tally-two-live");
        var first = global::Rhino.RhinoDoc.OpenHeadless(Consultant(folder, "first.3dm", loose: 2));
        var second = global::Rhino.RhinoDoc.OpenHeadless(Consultant(folder, "second.3dm", loose: 3));
        try
        {
            DocumentChanges.Start();
            var merged = ModelMerge.Merge([ModelReader.FromDocument(first), ModelReader.FromDocument(second)], []).Model;
            Assert.Equal(2, merged.Sources.Count(s => s.Document is not null));
            var split = ModelSplit.Split(merged, SplitRules.ByTopLevel());
            Assert.Null(split.Error);
            Assert.True(split.Models.Count >= 2);

            using var doc = new GH_Document { Enabled = true, FilePath = Path.Combine(folder, "definition.gh") };
            var heldA = new global::Grasshopper.Kernel.Parameters.Param_GenericObject();
            heldA.CreateAttributes();
            doc.AddObject(heldA, false);
            heldA.PersistentData.Append(new ModelGoo(merged));
            var heldB = new global::Grasshopper.Kernel.Parameters.Param_GenericObject();
            heldB.CreateAttributes();
            doc.AddObject(heldB, false);
            foreach (var part in split.Models) heldB.PersistentData.Append(new ModelGoo(part));
            var tally = Gh.Add<ModelDiffComponent>(doc);
            Gh.Wire(heldA, tally.Params.Input[0]);
            Gh.Wire(heldB, tally.Params.Input[1]);
            Gh.Solve(doc);
            Assert.Equal("TALLY PASS", tally.Verdict.Badge);
            Assert.True(((GH_Boolean)Gh.Out(tally, 3).Single()).Value);

            // The second document changes; a solution that expires nothing upstream follows.
            var moved = second.Objects.First(o => o.Attributes.GetUserString(Model.TruthKey) == "loose-1");
            second.Objects.Transform(moved, Transform.Translation(0, 0, 50), true);
            DocumentChanges.Note(second);
            Assert.True(tally.Stale);
            doc.NewSolution(false, GH_SolutionMode.Silent);
            Assert.False(((GH_Boolean)Gh.Out(tally, 3).Single()).Value);
            Assert.Equal(VerdictTone.Stale, tally.Verdict.Tone);
        }
        finally
        {
            first.Dispose();
            second.Dispose();
        }
    });

    /// <summary>
    /// Sol's review, item 5: a stale tally never keeps a True Pass. The whole is the open document (Open Model, live), the
    /// parts are Split Model's; both are held back (as a Data Dam would), then the document changes. A solution that
    /// expires nothing upstream (another component's, say) must still turn Pass False: Model Diff watches every live source
    /// of a tally and checks it at the solution's start, as it does for a live B.
    /// </summary>
    [RhinoFact]
    public void AStaleTallyNeverKeepsATruePass() => host.Run(() =>
    {
        Gh.Load();
        string folder = Folder("tally-stale");
        var rhino = global::Rhino.RhinoDoc.OpenHeadless(Consultant(folder, loose: 2));
        var previous = global::Rhino.RhinoDoc.ActiveDoc;
        global::Rhino.RhinoDoc.ActiveDoc = rhino;
        try
        {
            using var doc = new GH_Document { Enabled = true, FilePath = Path.Combine(folder, "definition.gh") };
            var open = Gh.Add<OpenModelComponent>(doc); // Source empty: the open document, live
            var split = Gh.Add<SplitModelComponent>(doc);
            Gh.Wire(open.Params.Output[0], split.Params.Input[0]);
            split.SetRule(SplitRule.TopLevel);
            Gh.Solve(doc);
            Assert.Empty(split.RuntimeMessages(GH_RuntimeMessageLevel.Error));
            Assert.True(Gh.Out(split, 0).Count >= 2);
            // Held: the whole and the parts as they are now, so nothing upstream refreshes them.
            var heldA = new global::Grasshopper.Kernel.Parameters.Param_GenericObject();
            heldA.CreateAttributes();
            doc.AddObject(heldA, false);
            heldA.PersistentData.Append(Gh.Out(open, 0).Single());
            var heldB = new global::Grasshopper.Kernel.Parameters.Param_GenericObject();
            heldB.CreateAttributes();
            doc.AddObject(heldB, false);
            foreach (var part in Gh.Out(split, 0)) heldB.PersistentData.Append(part);
            var tally = Gh.Add<ModelDiffComponent>(doc);
            Gh.Wire(heldA, tally.Params.Input[0]);
            Gh.Wire(heldB, tally.Params.Input[1]);
            Gh.Solve(doc);
            Assert.Equal("TALLY PASS", tally.Verdict.Badge);
            Assert.True(((GH_Boolean)Gh.Out(tally, 3).Single()).Value);
            Assert.True(tally.Watching);

            // The document changes; a solution that expires nothing upstream follows.
            foreach (var o in rhino.Objects)
                if (o.Attributes.GetUserString(Model.TruthKey) == "column-0")
                {
                    rhino.Objects.Transform(o, Transform.Translation(100, 0, 0), true);
                    DocumentChanges.Note(rhino);
                    break;
                }
            Assert.True(tally.Stale);
            doc.NewSolution(false, GH_SolutionMode.Silent);
            Assert.False(((GH_Boolean)Gh.Out(tally, 3).Single()).Value);
            Assert.Equal(VerdictTone.Stale, tally.Verdict.Tone);
        }
        finally
        {
            global::Rhino.RhinoDoc.ActiveDoc = previous;
            rhino.Dispose();
        }
    });

    /// <summary>Merge Models: the Report as remarks and warnings, the Model out, a cached rerun, and a bad Prefix count as an error.</summary>
    [RhinoFact]
    public void MergeModelsReportsAndCaches() => host.Run(() =>
    {
        Gh.Load();
        string folder = Folder("merge");
        string a = Consultant(folder, "structure.3dm", loose: 1), b = Consultant(folder, "facade.3dm", loose: 2);
        using var doc = new GH_Document { Enabled = true, FilePath = Path.Combine(folder, "definition.gh") };
        var openA = Gh.Add<OpenModelComponent>(doc);
        Gh.Set(openA.Params.Input[0], new GH_String(a));
        var openB = Gh.Add<OpenModelComponent>(doc);
        Gh.Set(openB.Params.Input[0], new GH_String(b));
        var merge = Gh.Add<MergeModelsComponent>(doc);
        Gh.Wire(openA.Params.Output[0], merge.Params.Input[0]);
        Gh.Wire(openB.Params.Output[0], merge.Params.Input[0]);
        Gh.Set(merge.Params.Input[1], new GH_String("{File}::"));
        Gh.Solve(doc);
        Assert.Empty(merge.RuntimeMessages(GH_RuntimeMessageLevel.Error));
        var merged = ((ModelGoo)Gh.Out(merge, 0).Single()).Value;
        Assert.Contains("structure::Structure::Columns", merged.LayerPaths);
        Assert.Contains("facade::Structure::Columns", merged.LayerPaths);
        var report = Gh.Texts(merge, 1);
        foreach (var line in report) output.WriteLine(line);
        Assert.Contains(report, l => l == "Layer 'facade' made by the prefix.");
        // Both files come from one generator, so their layer ids collide: under the prefix the later's are layers of their own,
        // as expected (0.3.0-beta.4): one Report line, no warning.
        Assert.DoesNotContain(merge.RuntimeMessages(GH_RuntimeMessageLevel.Warning), w => w.Contains("layer", StringComparison.Ordinal));
        Assert.Single(report, l => l.Contains("under the prefix have the same path and id as an earlier model's layer", StringComparison.Ordinal));
        Assert.Equal(merged.Objects.Count, merged.Objects.Select(o => o.Id).Distinct().Count());
        Assert.Equal(1, merge.Merges);
        merge.ExpireSolution(false);
        Gh.Solve(doc);
        Assert.Equal(1, merge.Merges); // the same inputs: cached
        Assert.Same(merged, ((ModelGoo)Gh.Out(merge, 0).Single()).Value);
        // The merged model tallies against its parts.
        var tally = Gh.Add<ModelDiffComponent>(doc);
        Gh.Wire(merge.Params.Output[0], tally.Params.Input[0]);
        Gh.Wire(openA.Params.Output[0], tally.Params.Input[1]);
        Gh.Wire(openB.Params.Output[0], tally.Params.Input[1]);
        Gh.Solve(doc);
        Assert.Equal("TALLY PASS", tally.Verdict.Badge);
        Assert.NotEmpty(tally.Tally!.Result.Events); // the prefix's reparents: table events
        // Write Model shows what the merge said.
        var write = Gh.Add<WriteModelComponent>(doc);
        Gh.Wire(merge.Params.Output[0], write.Params.Input[0]);
        Gh.Set(write.Params.Input[1], new GH_String("issue/combined.3dm"));
        Gh.Solve(doc);
        Assert.Contains(write.Files.Single().Notes, n => n.StartsWith("made: ", StringComparison.Ordinal));
        // Three prefixes for two models: an error, and no Model.
        Gh.Set(merge.Params.Input[1], new GH_String("a"), new GH_String("b"), new GH_String("c"));
        Gh.Solve(doc);
        Assert.Contains("Prefix has 3 items for 2 models", string.Join("; ", merge.RuntimeMessages(GH_RuntimeMessageLevel.Error)));
        Assert.Empty(Gh.Out(merge, 0));
    });

    /// <summary>Acceptance: rerunning a merge gives the same ids, so after one Write the next review skips the file.</summary>
    [RhinoFact]
    public void ARerunMergeSkipsTheFileItWrote() => host.Run(() =>
    {
        Gh.Load();
        string folder = Folder("merge-rerun");
        string a = Consultant(folder, "structure.3dm", loose: 1), b = Consultant(folder, "facade.3dm", loose: 2);
        using var doc = new GH_Document { Enabled = true, FilePath = Path.Combine(folder, "definition.gh") };
        var openA = Gh.Add<OpenModelComponent>(doc);
        Gh.Set(openA.Params.Input[0], new GH_String(a));
        var openB = Gh.Add<OpenModelComponent>(doc);
        Gh.Set(openB.Params.Input[0], new GH_String(b));
        var merge = Gh.Add<MergeModelsComponent>(doc);
        Gh.Wire(openA.Params.Output[0], merge.Params.Input[0]);
        Gh.Wire(openB.Params.Output[0], merge.Params.Input[0]);
        var write = Gh.Add<WriteModelComponent>(doc);
        Gh.Wire(merge.Params.Output[0], write.Params.Input[0]);
        Gh.Set(write.Params.Input[1], new GH_String("combined.3dm"));
        Gh.Solve(doc);
        write.ClickWrite();
        Gh.Idle();
        Assert.Equal(1, write.FilesWritten);
        byte[] bytes = File.ReadAllBytes(Path.Combine(folder, "combined.3dm"));
        // A new merge of the same files (the cache cleared): the same Model, so no change.
        var again = Gh.Add<MergeModelsComponent>(doc);
        Gh.Wire(openA.Params.Output[0], again.Params.Input[0]);
        Gh.Wire(openB.Params.Output[0], again.Params.Input[0]);
        write.Params.Input[0].RemoveAllSources();
        Gh.Wire(again.Params.Output[0], write.Params.Input[0]);
        write.ExpireSolution(false);
        Gh.Solve(doc);
        Assert.Equal(FileStatus.NoChange, write.Files.Single().Plan.Status);
        Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(folder, "combined.3dm")));
    });

    /// <summary>
    /// Fix pack (0.3.0-beta.4), item 1, the sample kit's merge: structure, facade and a site with an open terrain mesh,
    /// merged, written by Write Model (solved before the tally, which takes the merged Model's snapshot). After one Write
    /// the review says no change, and a second press writes nothing: the file's bytes and modified time stay as they were.
    /// </summary>
    [RhinoFact]
    public void AMergeWithATerrainSettlesAfterOneWrite() => host.Run(() =>
    {
        Gh.Load();
        string folder = Folder("terrain");
        string structure = Consultant(folder, "structure.3dm", loose: 1), facade = Consultant(folder, "facade.3dm", loose: 2);
        string site = Path.Combine(folder, "site.3dm");
        using (var f = new File3dm())
        {
            Model.Setup(f);
            var terrain = Mesh.CreateFromPlane(Plane.WorldXY, new Interval(0, 60000), new Interval(0, 40000), 30, 20);
            for (int i = 0; i < terrain.Vertices.Count; i++)
            {
                var p = terrain.Vertices.Point3dAt(i);
                terrain.Vertices.SetVertex(i, p.X, p.Y, 300 * Math.Sin(p.X / 9000) * Math.Cos(p.Y / 7000));
            }
            Model.Add(f, terrain, Model.Layer(f, "Site"), "terrain", "Terrain");
            Assert.True(f.WriteWithLog(site, new File3dmWriteOptions(), out var log), log);
        }
        using var doc = new GH_Document { Enabled = true, FilePath = Path.Combine(folder, "definition.gh") };
        var merge = Gh.Add<MergeModelsComponent>(doc);
        foreach (string path in new[] { structure, facade, site })
        {
            var open = Gh.Add<OpenModelComponent>(doc);
            Gh.Set(open.Params.Input[0], new GH_String(path));
            Gh.Wire(open.Params.Output[0], merge.Params.Input[0]);
        }
        var write = Gh.Add<WriteModelComponent>(doc);
        Gh.Wire(merge.Params.Output[0], write.Params.Input[0]);
        Gh.Set(write.Params.Input[1], new GH_String("issue/combined.3dm"));
        var tally = Gh.Add<ModelDiffComponent>(doc); // after Write Model: its snapshot comes after the fingerprint
        Gh.Wire(merge.Params.Output[0], tally.Params.Input[0]);
        foreach (var open in doc.Objects.OfType<OpenModelComponent>()) Gh.Wire(open.Params.Output[0], tally.Params.Input[1]);
        Gh.Solve(doc);
        Assert.Equal("TALLY PASS", tally.Verdict.Badge);
        Assert.Equal(FileStatus.New, write.Files.Single().Plan.Status);
        write.ClickWrite();
        Gh.Idle();
        Assert.Equal(1, write.FilesWritten);
        Gh.Solve(doc); // the follow-up after a write
        string combined = Path.Combine(folder, "issue", "combined.3dm");
        Assert.True(FileStatus.NoChange == write.Files.Single().Plan.Status, write.Files.Single().Plan.Summary);
        Assert.False(write.Summary.CanWrite);
        byte[] bytes = File.ReadAllBytes(combined);
        var modified = File.GetLastWriteTimeUtc(combined);
        write.ClickWrite();
        Gh.Idle();
        Gh.Solve(doc);
        Assert.Equal(1, write.FilesWritten);
        Assert.Equal(bytes, File.ReadAllBytes(combined));
        Assert.Equal(modified, File.GetLastWriteTimeUtc(combined));
        Assert.Equal(FileStatus.NoChange, write.Files.Single().Plan.Status);
    });

    /// <summary>
    /// Sol's review of PR #16, item 3: a .3dm path on a tally's B shares the snapshot the file cache read for an Open Model
    /// that fed the merge, but only a wired Model may carry the merge's provenance. Two files from one template (the same
    /// object id, other geometry), merged under <c>{File}::</c>; B is the first file's Model wired and the second file as a
    /// path. The path is matched as a fresh read of the file is: ambiguous, so the tally fails, and its events read whole →
    /// part. Wiring the second file's Model instead (the cache keyed by the input kind) passes, its events part → whole.
    /// </summary>
    [RhinoFact]
    public void APathOnATallyNeverInheritsAMergesProvenance() => host.Run(() =>
    {
        Gh.Load();
        string folder = Folder("path-provenance");
        string File(string name, double x)
        {
            string path = Path.Combine(folder, name + ".3dm");
            using var f = new File3dm();
            Model.Setup(f);
            var a = Model.Attr(Model.Layer(f, "Walls"), name + "-wall");
            a.ObjectId = Model.NameGuid("template-wall"); // the template's object, in both
            f.Objects.AddCurve(new LineCurve(new Point3d(x, 0, 0), new Point3d(x + 4000, 0, 0)), a);
            Assert.True(f.WriteWithLog(path, new File3dmWriteOptions(), out var log), log);
            return path;
        }
        string first = File("first", 0), second = File("second", 10000);
        using var doc = new GH_Document { Enabled = true, FilePath = Path.Combine(folder, "definition.gh") };
        var openA = Gh.Add<OpenModelComponent>(doc);
        Gh.Set(openA.Params.Input[0], new GH_String(first));
        var openB = Gh.Add<OpenModelComponent>(doc);
        Gh.Set(openB.Params.Input[0], new GH_String(second));
        var merge = Gh.Add<MergeModelsComponent>(doc);
        Gh.Wire(openA.Params.Output[0], merge.Params.Input[0]);
        Gh.Wire(openB.Params.Output[0], merge.Params.Input[0]);
        Gh.Set(merge.Params.Input[1], new GH_String("{File}::"));
        var path = new global::Grasshopper.Kernel.Parameters.Param_String();
        path.CreateAttributes();
        doc.AddObject(path, false);
        path.PersistentData.Append(new GH_String(second));
        var tally = Gh.Add<ModelDiffComponent>(doc);
        Gh.Wire(merge.Params.Output[0], tally.Params.Input[0]);
        Gh.Wire(openA.Params.Output[0], tally.Params.Input[1]);
        Gh.Wire(path, tally.Params.Input[1]);
        Gh.Solve(doc);
        var merged = ((ModelGoo)Gh.Out(merge, 0).Single()).Value;
        // The same file read afresh, never through the cache: what the path must match.
        var fresh = TallyRun.Run(merged.Snapshot, [("first", ((ModelGoo)Gh.Out(openA, 0).Single()).Value.Snapshot, ((ModelGoo)Gh.Out(openA, 0).Single()).Value),
            ("second", ModelReader.FromFile(second).Snapshot, (DittoHopper.Rhino.Model?)null)], merged).Result;
        Assert.False(fresh.Pass);
        Assert.NotEmpty(fresh.Ambiguous);
        var run = tally.Tally!.Result;
        foreach (var e in run.Events) output.WriteLine($"path: part {e.Part}: {Describe.Event(e.Event, count: false)}");
        Assert.Equal("TALLY FAIL", tally.Verdict.Badge);
        Assert.Equal(fresh.Ambiguous.Count, run.Ambiguous.Count);
        Assert.False(run.Parts[1].ByProvenance);
        Assert.Contains(run.Events, e => e.Part == 1 && Describe.Event(e.Event, count: false) == "Layer first::Walls moved from first to top level"); // paired by id: whole → part
        // The second file's Model wired instead: its provenance decides, and the cached run isn't reused.
        tally.Params.Input[1].RemoveSource(path);
        Gh.Wire(openB.Params.Output[0], tally.Params.Input[1]);
        tally.ExpireSolution(false);
        Gh.Solve(doc);
        run = tally.Tally!.Result;
        foreach (var e in run.Events) output.WriteLine($"wired: part {e.Part}: {Describe.Event(e.Event, count: false)}");
        Assert.Equal("TALLY PASS", tally.Verdict.Badge);
        Assert.True(run.Parts[1].ByProvenance);
        Assert.Contains(run.Events, e => e.Part == 1 && Describe.Event(e.Event, count: false) == "Layer second::Walls moved from top level to second");
        // The path listed before the wired Model of the same file: occurrences count wired Models only, so the Model is still
        // the merge's first input of it (the tally fails: the wall is in two parts).
        tally.Params.Input[1].RemoveAllSources();
        Gh.Wire(path, tally.Params.Input[1]);
        Gh.Wire(openA.Params.Output[0], tally.Params.Input[1]);
        Gh.Wire(openB.Params.Output[0], tally.Params.Input[1]);
        tally.ExpireSolution(false);
        Gh.Solve(doc);
        run = tally.Tally!.Result;
        Assert.Equal([false, true, true], run.Parts.Select(p => p.ByProvenance));
    });

    /// <summary>Split Model's rule menu swaps the inputs, is undoable, and is saved with the .gh file, its inputs' values with it.</summary>
    [RhinoFact]
    public void TheSplitRuleSwapsInputsAndIsSaved() => host.Run(() =>
    {
        Gh.Load();
        Gh.Register();
        string folder = Folder("rule");
        string source = Consultant(folder, loose: 0);
        using var d = BuildSplit(folder, source, catchAll: true);
        Assert.Equal(["Model", "Names", "Patterns"], d.Split.Params.Input.Select(p => p.Name));
        d.Split.SetRule(SplitRule.TopLevel);
        Gh.Solve(d.Doc);
        Assert.Equal(["Model"], d.Split.Params.Input.Select(p => p.Name));
        Assert.Equal(["Structure", "Facade", "MEP"], Gh.Texts(d.Split, 1));
        d.Split.SetRule(SplitRule.Depth);
        Gh.Set(d.Split.Params.Input[1], new GH_Integer(1));
        Gh.Solve(d.Doc);
        Assert.Equal(["Model", "Depth"], d.Split.Params.Input.Select(p => p.Name));
        Assert.Equal(["Structure", "Facade", "MEP"], Gh.Texts(d.Split, 1));
        d.Split.SetRule(SplitRule.UserText);
        Gh.Set(d.Split.Params.Input[1], new GH_String(Model.TruthKey));
        Gh.Solve(d.Doc);
        Assert.Equal(["Model", "Key"], d.Split.Params.Input.Select(p => p.Name));
        Assert.Equal(6, Gh.Texts(d.Split, 1).Count); // one part per object: each has its own truth label
        // Undo goes back to depth.
        d.Doc.UndoServer.PerformUndo();
        Assert.Equal(SplitRule.Depth, d.Doc.Objects.OfType<SplitModelComponent>().Single().Rule);
        // Saved and read back: the rule and its input.
        var split = d.Doc.Objects.OfType<SplitModelComponent>().Single();
        var archive = new GH_Archive();
        Assert.True(archive.AppendObject(d.Doc, "Definition"));
        using var reopened = new GH_Document { Enabled = true, FilePath = d.Doc.FilePath };
        Assert.True(archive.ExtractObject(reopened, "Definition"));
        var back = reopened.Objects.OfType<SplitModelComponent>().Single();
        Assert.Equal(SplitRule.Depth, back.Rule);
        Assert.Equal(["Model", "Depth"], back.Params.Input.Select(p => p.Name));
        Assert.Equal(1, ((GH_Integer)((GH_PersistentParam<GH_Integer>)back.Params.Input[1]).PersistentData.AllData(true).Single()).Value);
        Assert.Single(back.Params.Input[0].Sources);
        _ = split;
    });
}
