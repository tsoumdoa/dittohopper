using System.Drawing;
using DittoHopper.Core;
using DittoHopper.Rhino;
using DittoHopper.Rhino.Tests;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Parameters;
using Grasshopper.Kernel.Types;
using Rhino;
using Rhino.DocObjects;
using Rhino.FileIO;
using Rhino.Geometry;
using Xunit;
using Xunit.Abstractions;
using Model = DittoHopper.Rhino.Tests.Model;
using ModelObject = Grasshopper.Rhinoceros.Model.ModelObject;

namespace DittoHopper.Grasshopper.Tests;

/// <summary>
/// 0.3.0-beta.5 in real definitions: objects picked in the open document (Rhino 8's Model Objects) → Filter Model's
/// Objects → Nest Layers → Write Model; the rerun settling; two more picks reviewed as two added; and Filter Model's
/// and Nest Layers' messages and caches. Fixtures are generated into temp folders; no .3dm is committed.
/// </summary>
[Collection("Rhino")]
[Trait("Category", "RhinoIntegration")]
public sealed class NestLayersGhTests(RhinoHost host, ITestOutputHelper output)
{
    private static string Folder(string name) =>
        Directory.CreateDirectory(Path.Combine(FixturePair.RunDirectory, "nest-gh-" + name + "-" + Guid.NewGuid().ToString("N")[..6])).FullName;

    /// <summary>Facade::Panels (4) and Facade::Mullions (4), Structure::Columns (2), and a dimension style of its own.</summary>
    private static string Tower(string folder)
    {
        string path = Path.Combine(folder, "tower.3dm");
        using var f = new File3dm();
        Model.Setup(f);
        f.AllDimStyles.Add(new DimensionStyle { Name = "Tower", Id = Model.NameGuid("dimstyle:Tower") });
        int facade = Model.Layer(f, "Facade", Color.SteelBlue);
        int panels = Model.Layer(f, "Panels", parent: facade), mullions = Model.Layer(f, "Mullions", parent: facade);
        int structure = Model.Layer(f, "Structure"), columns = Model.Layer(f, "Columns", parent: structure);
        for (int i = 0; i < 4; i++) Model.Add(f, new LineCurve(new Point3d(i * 1500, 0, 0), new Point3d(i * 1500 + 1400, 0, 0)), panels, $"panel-{i}");
        for (int i = 0; i < 4; i++) Model.Add(f, new LineCurve(new Point3d(i * 1500, 0, 0), new Point3d(i * 1500, 0, 3000)), mullions, $"mullion-{i}");
        for (int i = 0; i < 2; i++) Model.Add(f, new LineCurve(new Point3d(i * 6000, 3000, 0), new Point3d(i * 6000, 3000, 3000)), columns, $"column-{i}");
        Assert.True(f.WriteWithLog(path, new File3dmWriteOptions(), out var log), log);
        return path;
    }

    private static RhinoObject Find(RhinoDoc doc, string truth)
    {
        foreach (var o in doc.Objects)
            if (o.Attributes.GetUserString(Model.TruthKey) == truth) return o;
        throw new InvalidOperationException($"No object labelled '{truth}'.");
    }

    private sealed record Def(GH_Document Doc, OpenModelComponent Open, Param_GenericObject Picks, FilterModelComponent Filter, NestLayersComponent Nest, WriteModelComponent Write) : IDisposable
    {
        public void Dispose() => Doc.Dispose();
    }

    /// <summary>Open Model (the open document, live) → Filter Model (Objects: the picks) → Nest Layers (Issue-A) → Write Model.</summary>
    private static Def Build(string folder, RhinoDoc rhino, IEnumerable<string> picked)
    {
        var doc = new GH_Document { Enabled = true, FilePath = Path.Combine(folder, "definition.gh") };
        var open = Gh.Add<OpenModelComponent>(doc);
        var picks = new Param_GenericObject();
        picks.CreateAttributes();
        doc.AddObject(picks, false);
        Pick(picks, rhino, picked);
        var filter = Gh.Add<FilterModelComponent>(doc);
        Gh.Wire(open.Params.Output[0], filter.Params.Input[0]);
        Gh.Wire(picks, filter.Params.Input[2]);
        var nest = Gh.Add<NestLayersComponent>(doc);
        Gh.Wire(filter.Params.Output[0], nest.Params.Input[0]);
        Gh.Set(nest.Params.Input[1], new GH_String("Issue-A"));
        var write = Gh.Add<WriteModelComponent>(doc);
        Gh.Wire(nest.Params.Output[0], write.Params.Input[0]);
        Gh.Set(write.Params.Input[1], new GH_String("out/issue-a.3dm"));
        Gh.Solve(doc);
        return new Def(doc, open, picks, filter, nest, write);
    }

    /// <summary>
    /// What picking in the viewport gives a Model Object parameter: a Model Object referencing a Rhino object. A headless
    /// document can't be picked from, and a Model Object made from a Rhino object is an unreferenced copy (its Id is
    /// null), so the reference the picker records (its attributes' runtime id: the document and the object's id, which Id
    /// reports) is set here.
    /// </summary>
    internal static ModelObject Picked(RhinoObject o)
    {
        const System.Reflection.BindingFlags any = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        var picked = new ModelObject(o);
        var attribs = typeof(global::Grasshopper.Rhinoceros.ModelData).GetField("_Attribs", any)!;
        object value = attribs.GetValue(picked)!;
        var runtimeId = value.GetType().GetProperties(any).First(p => p.Name == "RuntimeId" && p.CanWrite);
        var contentId = Nullable.GetUnderlyingType(runtimeId.PropertyType)!; // internal to Grasshopper
        runtimeId.SetValue(value, Activator.CreateInstance(contentId, any, null, [o.Document, o.Id], null));
        attribs.SetValue(picked, value);
        Assert.Equal(o.Id, picked.Id);
        return picked;
    }

    private static void Pick(Param_GenericObject picks, RhinoDoc rhino, IEnumerable<string> picked)
    {
        picks.PersistentData.Clear();
        foreach (string truth in picked) picks.PersistentData.Append(Picked(Find(rhino, truth)));
        picks.ExpireSolution(false);
    }

    /// <summary>
    /// Acceptance, end to end: the picks nested under Issue-A and written; the rerun (cached, and a fresh definition with
    /// its own live copy of the document) writes nothing; two more picks review as two objects added, nothing else.
    /// </summary>
    [RhinoFact]
    public void PickFilterNestWriteSettlesAndTwoMorePicksAreTwoAdded() => host.Run(() =>
    {
        Gh.Load();
        string folder = Folder("e2e");
        var rhino = RhinoDoc.OpenHeadless(Tower(folder));
        var previous = RhinoDoc.ActiveDoc;
        RhinoDoc.ActiveDoc = rhino;
        try
        {
            string[] first = ["panel-0", "panel-1", "mullion-0", "mullion-1"];
            using (var d = Build(folder, rhino, first))
            {
                Assert.Empty(d.Filter.RuntimeMessages(GH_RuntimeMessageLevel.Warning).Concat(d.Filter.RuntimeMessages(GH_RuntimeMessageLevel.Error)));
                Assert.Empty(d.Nest.RuntimeMessages(GH_RuntimeMessageLevel.Error));
                var nested = ((ModelGoo)Gh.Out(d.Nest, 0).Single()).Value;
                Assert.Equal(new[] { "Issue-A", "Issue-A::Facade", "Issue-A::Facade::Panels", "Issue-A::Facade::Mullions" }.Order(), nested.LayerPaths.Order());
                Assert.Equal(first.Select(t => Find(rhino, t).Id).Order(), nested.Objects.Select(o => o.Id).Order());
                var report = Gh.Texts(d.Nest, 1);
                foreach (string line in report) output.WriteLine(line);
                Assert.Equal("1 layer nested under Issue-A: Facade → Issue-A::Facade.", report[0]);
                Assert.Contains("made: 1 layer nested under Issue-A: Facade → Issue-A::Facade.", d.Write.Files.Single().Notes);
                Assert.Equal(FileStatus.New, d.Write.Files.Single().Plan.Status);
                d.Write.ClickWrite();
                Gh.Idle();
                Assert.Equal(1, d.Write.FilesWritten);
                Gh.Solve(d.Doc); // the follow-up after a write
                Assert.Equal(FileStatus.NoChange, d.Write.Files.Single().Plan.Status);

                // Rerun unchanged: the same Models (cached), nothing to write, nothing filtered or nested again.
                d.Open.ExpireSolution(false);
                Gh.Solve(d.Doc);
                Assert.Equal(FileStatus.NoChange, d.Write.Files.Single().Plan.Status);
                Assert.Equal(1, d.Filter.Filters);
                Assert.Equal(1, d.Nest.Nests);
                d.Picks.ExpireSolution(false); // the same picks again: Filter's cache key holds
                Gh.Solve(d.Doc);
                Assert.Equal(1, d.Filter.Filters);
            }
            // A fresh definition (a reopened .gh): its own live copy, filter and nest, and still nothing to write.
            using (var d = Build(folder, rhino, first))
            {
                Assert.Equal(FileStatus.NoChange, d.Write.Files.Single().Plan.Status);
                Assert.False(d.Write.Summary.CanWrite);

                // Two more picks: the review shows them added, and nothing else.
                Pick(d.Picks, rhino, [.. first, "panel-2", "mullion-2"]);
                Gh.Solve(d.Doc);
                var file = d.Write.Files.Single();
                Assert.Equal(FileStatus.Changed, file.Plan.Status);
                Assert.NotNull(file.Run);
                Assert.Equal(2, file.Run!.Added.Count);
                Assert.Empty(file.Run.Removed);
                Assert.Empty(file.Run.Modified);
                Assert.Empty(file.Run.Result.TableEvents);
                Assert.Equal(new[] { Find(rhino, "panel-2").Id, Find(rhino, "mullion-2").Id }.Order(), file.Run.Added.Order());
                output.WriteLine(file.Plan.Summary);
            }
        }
        finally
        {
            RhinoDoc.ActiveDoc = previous;
            rhino.Dispose();
        }
    });

    /// <summary>
    /// Filter Model's Objects: Model Objects, referenced geometry, ids and id text are read; anything else is warned and
    /// ignored; ids not in the Model are warned with the count and the first few; connected but empty is an error with
    /// nothing out; Layers and Objects intersect.
    /// </summary>
    [RhinoFact]
    public void FilterModelReadsPicksAndWarns() => host.Run(() =>
    {
        Gh.Load();
        string folder = Folder("filter");
        var rhino = RhinoDoc.OpenHeadless(Tower(folder));
        try
        {
            Guid Id(string truth) => Find(rhino, truth).Id;
            Assert.Equal(Id("panel-0"), FilterModelComponent.ObjectId(Picked(Find(rhino, "panel-0"))));
            Assert.Null(FilterModelComponent.ObjectId(new ModelObject(Find(rhino, "panel-0")))); // a copy, not a pick: no id
            Assert.Equal(Id("panel-1"), FilterModelComponent.ObjectId(new GH_Guid(Id("panel-1"))));
            Assert.Equal(Id("panel-2"), FilterModelComponent.ObjectId(new GH_String(" " + Id("panel-2") + " ")));
            Assert.Equal(Id("panel-3"), FilterModelComponent.ObjectId(new GH_Curve(new LineCurve(Point3d.Origin, new Point3d(1, 0, 0))) { ReferenceID = Id("panel-3") }));
            Assert.Null(FilterModelComponent.ObjectId(new GH_Curve(new LineCurve(Point3d.Origin, new Point3d(1, 0, 0)))));
            Assert.Null(FilterModelComponent.ObjectId(new GH_Integer(3)));
            Assert.Null(FilterModelComponent.ObjectId(new GH_String("panel-0")));
            Assert.Null(FilterModelComponent.ObjectId(new GH_Guid(Guid.Empty))); // no object's id
            Assert.Null(FilterModelComponent.ObjectId(new GH_String(Guid.Empty.ToString())));

            using var doc = new GH_Document { Enabled = true, FilePath = Path.Combine(folder, "definition.gh") };
            var open = Gh.Add<OpenModelComponent>(doc);
            Gh.Set(open.Params.Input[0], new GH_String(Path.Combine(folder, "tower.3dm")));
            var picks = new Param_GenericObject();
            picks.CreateAttributes();
            doc.AddObject(picks, false);
            var unknown = Guid.NewGuid();
            picks.PersistentData.Append(new GH_Guid(Id("panel-0")));
            picks.PersistentData.Append(new GH_String(Id("column-0").ToString()));
            picks.PersistentData.Append(new GH_Guid(unknown));
            picks.PersistentData.Append(new GH_Integer(7));
            var filter = Gh.Add<FilterModelComponent>(doc);
            Gh.Wire(open.Params.Output[0], filter.Params.Input[0]);
            Gh.Wire(picks, filter.Params.Input[2]);
            Gh.Solve(doc);
            string warnings = string.Join("\n", filter.RuntimeMessages(GH_RuntimeMessageLevel.Warning));
            output.WriteLine(warnings);
            Assert.Contains($"1 object in Objects isn't in the Model (deleted, or from another document): {unknown}.", warnings);
            Assert.Contains("1 Objects item isn't a Rhino object or an id (Integer): ignored.", warnings);
            var kept = ((ModelGoo)Gh.Out(filter, 0).Single()).Value;
            Assert.Equal(new[] { Id("panel-0"), Id("column-0") }.Order(), kept.Objects.Select(o => o.Id).Order());
            Assert.Equal(new[] { "Facade", "Facade::Panels", "Structure", "Structure::Columns" }.Order(), kept.LayerPaths.Order());

            // Layers too: both must match.
            Gh.Set(filter.Params.Input[1], new GH_String("Facade::*"));
            Gh.Solve(doc);
            Assert.Equal([Id("panel-0")], ((ModelGoo)Gh.Out(filter, 0).Single()).Value.Objects.Select(o => o.Id));

            // Review of 5c826c4, item 1: stale picks never make an empty export writable. Export the picks first.
            var write = Gh.Add<WriteModelComponent>(doc);
            Gh.Wire(filter.Params.Output[0], write.Params.Input[0]);
            Gh.Set(write.Params.Input[1], new GH_String("out/picks.3dm"));
            Gh.Solve(doc);
            write.ClickWrite();
            Gh.Idle();
            Assert.Equal(1, write.FilesWritten);
            Gh.Solve(doc);
            Assert.Equal(FileStatus.NoChange, write.Files.Single().Plan.Status);
            void Stale(string error)
            {
                Gh.Solve(doc);
                Assert.Contains(error, string.Join("\n", filter.RuntimeMessages(GH_RuntimeMessageLevel.Error)));
                Assert.Empty(Gh.Out(filter, 0));
                Assert.Empty(write.Files);
                Assert.False(write.Summary.CanWrite);
            }
            // Objects and Layers together keep nothing.
            Gh.Set(filter.Params.Input[1], new GH_String("MEP"));
            // Review of 4a632c7, item 2: the picks are there, so the error names Layers, not the picks.
            Stale("None of the Objects is on layers matching Layers (MEP): change Layers, or pick objects on those layers. Nothing goes out.");
            Assert.DoesNotContain("deleted", string.Join(" ", filter.RuntimeMessages(GH_RuntimeMessageLevel.Error)));
            Gh.Set<GH_String>(filter.Params.Input[1]); // Layers empty: any layer
            // Every pick deleted (an id the Model doesn't hold).
            picks.PersistentData.Clear();
            picks.PersistentData.Append(new GH_Guid(unknown));
            picks.ExpireSolution(false);
            Stale("None of the Objects is in the Model (deleted, or from another document): pick them again. Nothing goes out.");
            // The empty id: not an object at all.
            picks.PersistentData.Clear();
            picks.PersistentData.Append(new GH_Guid(Guid.Empty));
            picks.ExpireSolution(false);
            Stale("Objects is connected but holds no object");
            // A partial match still goes out, with the warning.
            picks.PersistentData.Append(new GH_Guid(Id("panel-0")));
            picks.PersistentData.Append(new GH_Guid(unknown));
            picks.ExpireSolution(false);
            Gh.Solve(doc);
            Assert.Contains($"1 object in Objects isn't in the Model (deleted, or from another document): {unknown}.", string.Join("\n", filter.RuntimeMessages(GH_RuntimeMessageLevel.Warning)));
            Assert.Equal([Id("panel-0")], ((ModelGoo)Gh.Out(filter, 0).Single()).Value.Objects.Select(o => o.Id));
            Assert.Equal(FileStatus.NoChange, write.Files.Single().Plan.Status); // the export (written with Layers Facade::*) is panel-0
            write.Params.Input[0].RemoveAllSources();

            // Connected but empty: an error, and nothing goes out (so Write Model writes nothing).
            picks.PersistentData.Clear();
            picks.ExpireSolution(false);
            Gh.Set(filter.Params.Input[1], new GH_String("*"));
            Gh.Solve(doc);
            Assert.Contains("Objects is connected but holds no object", string.Join("\n", filter.RuntimeMessages(GH_RuntimeMessageLevel.Error)));
            Assert.Empty(Gh.Out(filter, 0));

            // Not connected: every object, as before.
            picks.ExpireSolution(false);
            doc.RemoveObject(picks, false);
            filter.Params.Input[1].RemoveAllSources();
            Gh.Set(filter.Params.Input[1], new GH_String("Facade::*"));
            Gh.Solve(doc);
            Assert.Equal(8, ((ModelGoo)Gh.Out(filter, 0).Single()).Value.Objects.Count);
        }
        finally
        {
            rhino.Dispose();
        }
    });

    /// <summary>Nest Layers: the Report and the parent as messages, the cache, one {Index} per iteration, and errors with no Model.</summary>
    [RhinoFact]
    public void NestLayersReportsCachesAndIterates() => host.Run(() =>
    {
        Gh.Load();
        string folder = Folder("nest");
        string tower = Tower(folder);
        using var doc = new GH_Document { Enabled = true, FilePath = Path.Combine(folder, "definition.gh") };
        var open = Gh.Add<OpenModelComponent>(doc);
        Gh.Set(open.Params.Input[0], new GH_String(tower));
        var nest = Gh.Add<NestLayersComponent>(doc);
        Gh.Wire(open.Params.Output[0], nest.Params.Input[0]);
        Gh.Set(nest.Params.Input[1], new GH_String("Issue-{Index}"));
        Gh.Set(nest.Params.Input[2], new GH_String("Structure"));
        Gh.Solve(doc);
        Assert.Empty(nest.RuntimeMessages(GH_RuntimeMessageLevel.Error));
        var nested = ((ModelGoo)Gh.Out(nest, 0).Single()).Value;
        Assert.Contains("Issue-0::Structure::Columns", nested.LayerPaths);
        Assert.Contains("Facade::Panels", nested.LayerPaths);
        Assert.Contains("Layer 'Issue-0' made as the parent.", nest.RuntimeMessages(GH_RuntimeMessageLevel.Remark));
        Assert.Equal("Issue-{Index}", nest.Message);
        Assert.Equal(1, nest.Nests);
        nest.ExpireSolution(false);
        Gh.Solve(doc);
        Assert.Equal(1, nest.Nests);
        Assert.Same(nested, ((ModelGoo)Gh.Out(nest, 0).Single()).Value);

        // Two models: {Index} is each one's place in the list.
        var second = Gh.Add<OpenModelComponent>(doc);
        Gh.Set(second.Params.Input[0], new GH_String(tower));
        Gh.Wire(second.Params.Output[0], nest.Params.Input[0]);
        Gh.Solve(doc);
        var both = Gh.Out(nest, 0).Select(g => ((ModelGoo)g).Value).ToList();
        Assert.Equal(2, both.Count);
        Assert.Contains("Issue-0::Structure", both[0].LayerPaths);
        Assert.Contains("Issue-1::Structure", both[1].LayerPaths);

        // A bad token: an error, and no Model.
        Gh.Set(nest.Params.Input[1], new GH_String("{Nope}"));
        Gh.Solve(doc);
        Assert.Contains("Unknown token {Nope}", string.Join("\n", nest.RuntimeMessages(GH_RuntimeMessageLevel.Error)));
        Assert.Empty(Gh.Out(nest, 0));
    });
}
