using System.Drawing;
using DittoHopper.Core;
using Rhino.DocObjects;
using Rhino.FileIO;
using Rhino.Geometry;
using Xunit;
using Xunit.Abstractions;
using DModel = DittoHopper.Rhino.Model;

namespace DittoHopper.Rhino.Tests;

/// <summary>
/// 0.3.0-beta.5: Filter Model by picked objects (<see cref="ModelFilter.Objects"/>) and Nest Layers
/// (<see cref="ModelMerge.Nest"/>), on a generated tower: the owner's example, picked Facade::Panels and Facade::Mullions
/// objects exported under Issue-A. Fixtures are generated into temp folders at run time; no .3dm is committed.
/// </summary>
[Collection("Rhino")]
[Trait("Category", "RhinoIntegration")]
public sealed class NestLayersTests(RhinoHost host, ITestOutputHelper output)
{
    private static readonly LayerPatterns All = new([]);

    private static string Folder(string name) =>
        Directory.CreateDirectory(Path.Combine(FixturePair.RunDirectory, "nest-" + name + "-" + Guid.NewGuid().ToString("N")[..6])).FullName;

    /// <summary>
    /// The tower: Facade (steel blue, Glass, 0.35 print width) with Panels (3 panels and a Bracket instance) and Mullions
    /// (2), Structure::Columns (2), and Fixings, which only the Bracket definition's member uses. <paramref name="extra"/>
    /// adds layers before the objects, given the Facade layer's index.
    /// </summary>
    internal static string Tower(string folder, string name = "tower.3dm", Action<File3dm>? extra = null)
    {
        string path = Path.Combine(folder, name);
        using var f = new File3dm();
        Model.Setup(f);
        // A dimension style of its own: a file with none reads with a default whose id is new on every read.
        f.AllDimStyles.Add(new DimensionStyle { Name = "Tower", Id = Model.NameGuid("dimstyle:Tower") });
        f.AllMaterials.Add(new Material { Name = "Glass", Transparency = 0.6 });
        int facade = Model.Layer(f, "Facade", Color.SteelBlue);
        var facadeLayer = f.AllLayers.FindIndex(facade);
        facadeLayer.RenderMaterialIndex = 0;
        facadeLayer.PlotWeight = 0.35;
        int panels = Model.Layer(f, "Panels", Color.LightBlue, parent: facade);
        int mullions = Model.Layer(f, "Mullions", Color.DimGray, parent: facade);
        int structure = Model.Layer(f, "Structure"), columns = Model.Layer(f, "Columns", parent: structure);
        int fixings = Model.Layer(f, "Fixings", Color.Orange);
        extra?.Invoke(f);
        int bracket = Model.Block(f, "Bracket", [new LineCurve(Point3d.Origin, new Point3d(0, 80, 0))], [new ObjectAttributes { LayerIndex = fixings }]);
        for (int i = 0; i < 3; i++) Model.Add(f, new LineCurve(new Point3d(i * 1500, 0, 0), new Point3d(i * 1500 + 1400, 0, 0)), panels, $"panel-{i}");
        for (int i = 0; i < 2; i++) Model.Add(f, new LineCurve(new Point3d(i * 1500, 0, 0), new Point3d(i * 1500, 0, 3000)), mullions, $"mullion-{i}");
        for (int i = 0; i < 2; i++) Model.Add(f, new LineCurve(new Point3d(i * 6000, 3000, 0), new Point3d(i * 6000, 3000, 3000)), columns, $"column-{i}");
        f.Objects.AddInstanceObject(bracket, Transform.Translation(100, 0, 0), Model.Attr(panels, "bracket"));
        Assert.True(f.WriteWithLog(path, new File3dmWriteOptions(), out var log), log);
        return path;
    }

    /// <summary>A parent level's id: from its path as Rhino compares it, without case.</summary>
    private static Guid ParentId(string path) => NameUuid.From("dittohopper-merge", "layer-path", path.ToUpperInvariant());

    private static Guid Id(DModel m, string truth) => m.Objects.Single(o => o.SharedAttributes.GetUserString(Model.TruthKey) == truth).Id;

    /// <summary>The owner's picks: the panels, the mullions and the Bracket instance on Panels.</summary>
    private static List<Guid> Picks(DModel m) =>
        [.. new[] { "panel-0", "panel-1", "panel-2", "mullion-0", "mullion-1", "bracket" }.Select(t => Id(m, t))];

    private static Layer LayerAt(DModel m, string path)
    {
        var paths = ModelFilter.Paths(m);
        return m.Layers.Single(l => string.Equals(paths[l.Index], path, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Filter by Objects: exactly the picks, the Model's own entries (ids and attributes as they are), the layers they and
    /// the Bracket's member use with their parents and nothing else, the definition and the material; Layers and Objects
    /// intersect; ids the Model doesn't hold are listed.
    /// </summary>
    [RhinoFact]
    public void FilterByObjectsKeepsExactlyThePicksAndTheTablesTheyNeed() => host.Run(() =>
    {
        var model = ModelReader.FromFile(Tower(Folder("filter")));
        var picks = Picks(model);
        var filtered = ModelFilter.Objects(model, picks, All);
        Assert.Equal(picks.Order(), filtered.Objects.Select(o => o.Id).Order());
        foreach (var o in filtered.Objects) Assert.Same(model.Objects.Single(x => x.Id == o.Id), o);
        Assert.Equal(["Facade", "Facade::Panels", "Facade::Mullions", "Fixings"], filtered.LayerPaths);
        Assert.Equal(["Bracket"], filtered.BlockNames);
        Assert.Contains(filtered.Materials, x => x.Name == "Glass");
        foreach (var l in filtered.Layers) Assert.Same(model.Layers.Single(x => x.Id == l.Id), l);

        // Layers too: an object must match both (the bracket sits on Panels).
        var both = ModelFilter.Objects(model, picks, new LayerPatterns(["Facade::Panels"]));
        Assert.Equal(["bracket", "panel-0", "panel-1", "panel-2"], both.Objects.Select(o => o.SharedAttributes.GetUserString(Model.TruthKey)).Order());
        Assert.Equal(["Facade", "Facade::Panels", "Fixings"], both.LayerPaths);

        // A column only: no Facade, no definition.
        var column = ModelFilter.Objects(model, [Id(model, "column-0")], All);
        Assert.Equal(["Structure", "Structure::Columns"], column.LayerPaths);
        Assert.Empty(column.BlockNames);

        var unknown = new Guid("0f5c6a3e-1d2b-4c5d-8e9f-a0b1c2d3e4f5");
        Assert.Equal([unknown], ModelFilter.MissingIds(model, [.. picks, unknown, unknown]));
        Assert.Equal(picks.Order(), ModelFilter.Objects(model, [.. picks, unknown], All).Objects.Select(o => o.Id).Order());
        Assert.Empty(ModelFilter.MissingIds(model, picks));
    });

    /// <summary>
    /// The owner's example: the picks nested under Issue-A give Issue-A ▸ Facade ▸ Panels, Mullions (and Fixings, the
    /// Bracket member's layer). The parent's id comes from its path (equal across runs); every moved layer keeps its id,
    /// colour, material and print width; every object entry is shared; a diff against the un-nested Model reads the moves
    /// as moves (no layer deleted, no object added or removed); and the result written reads back as itself.
    /// </summary>
    [RhinoFact]
    public void NestingThePicksUnderIssueAGivesTheTreeWithStableIds() => host.Run(() =>
    {
        string folder = Folder("facade");
        string path = Tower(folder);
        var filtered = ModelFilter.Objects(ModelReader.FromFile(path), Picks(ModelReader.FromFile(path)), All);
        var result = ModelMerge.Nest(filtered, "Issue-A", All);
        var nested = result.Model;
        foreach (string line in result.Report) output.WriteLine(line);
        Assert.Equal(new[] { "Issue-A", "Issue-A::Facade", "Issue-A::Facade::Panels", "Issue-A::Facade::Mullions", "Issue-A::Fixings" }.Order(),
            nested.LayerPaths.Order());
        var parent = LayerAt(nested, "Issue-A");
        Assert.Equal(ParentId("Issue-A"), parent.Id);
        Assert.Equal(Guid.Empty, parent.ParentLayerId);
        foreach (var l in filtered.Layers) Assert.Contains(nested.Layers, x => x.Id == l.Id);
        var facade = LayerAt(nested, "Issue-A::Facade");
        Assert.Equal(LayerAt(filtered, "Facade").Id, facade.Id);
        Assert.Equal(parent.Id, facade.ParentLayerId);
        Assert.Equal(Color.SteelBlue.ToArgb(), facade.Color.ToArgb());
        Assert.Equal(0.35, facade.PlotWeight, 6);
        Assert.Equal("Glass", nested.Materials.Single(x => x.Index == facade.RenderMaterialIndex).Name);
        Assert.Equal(facade.Id, LayerAt(nested, "Issue-A::Facade::Panels").ParentLayerId);
        Assert.All(nested.Objects, o => Assert.Same(filtered.Objects.Single(x => x.Id == o.Id), o));
        Assert.Equal(filtered.Objects.Count, nested.Objects.Count);
        Assert.Contains("Layer 'Issue-A' made as the parent.", result.Report);
        Assert.Contains("2 layers nested under Issue-A: Facade → Issue-A::Facade, Fixings → Issue-A::Fixings.", result.Report);
        Assert.Empty(result.Warnings);
        Assert.Contains(result.Report, nested.Report.Contains);

        // Rerun from a fresh read: the same ids, the same fingerprint.
        var again = ModelMerge.Nest(ModelFilter.Objects(ModelReader.FromFile(path), Picks(ModelReader.FromFile(path)), All), "Issue-A", All).Model;
        Assert.Equal(nested.Layers.Select(l => l.Id), again.Layers.Select(l => l.Id));
        Assert.Equal(nested.FingerprintFor(8).Value, again.FingerprintFor(8).Value);

        // A diff against last week's un-nested export: moves, one layer added, nothing deleted, no object added or removed.
        var diff = RhinoDiff.Diff(filtered.Snapshot, nested.Snapshot);
        foreach (var e in diff.TableEvents) output.WriteLine($"{e.Table} {e.Kind} {e.Label}: {Describe.Event(e)}");
        Assert.DoesNotContain(diff.TableEvents, e => e.Kind == TableEventKind.Removed);
        Assert.Single(diff.TableEvents, e => e is { Table: TableKind.Layer, Kind: TableEventKind.Added, Label: "Issue-A" });
        Assert.Contains(diff.TableEvents, e => e is { Table: TableKind.Layer, Kind: TableEventKind.Reparented, Label: "Facade" });
        Assert.Contains("Layer Facade moved from top level to Issue-A", diff.TableEvents.Select(e => Describe.Event(e, count: false)));
        Assert.DoesNotContain(diff.ChangeSets, s => s.Kind is ChangeKind.Added or ChangeKind.Removed);

        // Written and read back: itself, so a second write skips the file.
        string written = Path.Combine(folder, "issue-a.3dm");
        ModelWriter.Write(nested, written, 8);
        Assert.Equal(nested.FingerprintFor(8).Value, ModelFingerprint.OfFile(written).Value);
        Assert.Equal(nested.LayerPaths.Order(), ModelReader.FromFile(written).LayerPaths.Order());

        // A tally of the nested Model against its input passes by provenance.
        var tally = TallyRun.Run(nested.Snapshot, [("picked", filtered.Snapshot, (DModel?)filtered)], nested);
        Assert.True(tally.Result.Pass, string.Join("; ", tally.Result.Why));
    });

    /// <summary>A parent already in the model is used (its id, colour and children kept), never nested under itself.</summary>
    [RhinoFact]
    public void AnExistingParentIsUsed() => host.Run(() =>
    {
        string folder = Folder("existing");
        var existingId = Guid.Empty;
        var model = ModelReader.FromFile(Tower(folder, extra: f =>
        {
            int issue = Model.Layer(f, "Issue-A", Color.Red);
            Model.Layer(f, "Old", parent: issue);
        }));
        existingId = LayerAt(model, "Issue-A").Id;
        var result = ModelMerge.Nest(model, "Issue-A", All);
        foreach (string line in result.Report) output.WriteLine(line);
        var nested = result.Model;
        var parent = LayerAt(nested, "Issue-A");
        Assert.Equal(existingId, parent.Id);
        Assert.Equal(Color.Red.ToArgb(), parent.Color.ToArgb());
        Assert.Single(nested.Layers, l => l.Name == "Issue-A");
        Assert.Contains("Issue-A::Old", nested.LayerPaths);
        Assert.Contains("Issue-A::Facade::Panels", nested.LayerPaths);
        Assert.Contains("Issue-A::Structure::Columns", nested.LayerPaths);
        Assert.DoesNotContain(nested.LayerPaths, p => p.StartsWith("Issue-A::Issue-A", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("Layer 'Issue-A' is already in the model: used as the parent.", result.Report);
        Assert.DoesNotContain(result.Report, l => l.Contains("made as the parent", StringComparison.Ordinal));
        Assert.Equal(model.Layers.Count, nested.Layers.Count);
        Assert.All(model.Layers, l => Assert.Contains(nested.Layers, x => x.Id == l.Id));

        // A deeper parent under it: the existing top level used, the new level made with an id from its path.
        var deeper = ModelMerge.Nest(model, "Issue-A::Consultant", All).Model;
        Assert.Equal(existingId, LayerAt(deeper, "Issue-A").Id);
        Assert.Equal(ParentId("Issue-A::Consultant"), LayerAt(deeper, "Issue-A::Consultant").Id);
        Assert.Contains("Issue-A::Consultant::Facade::Mullions", deeper.LayerPaths);
        Assert.Contains("Issue-A::Old", deeper.LayerPaths);
    });

    /// <summary>
    /// Clashes follow Merge's rule: a moved layer that differs from the layer at its new path is renamed 'Name (file)' and
    /// reported, its objects following it; one that is identical merges into it, objects and all.
    /// </summary>
    [RhinoFact]
    public void AClashIsRenamedAndReportedOrMergedWhenIdentical() => host.Run(() =>
    {
        string folder = Folder("clash");
        var differs = ModelReader.FromFile(Tower(folder, "differs.3dm", f =>
        {
            int issue = Model.Layer(f, "Issue-A");
            Model.Layer(f, "Facade", Color.Red, parent: issue);
        }));
        var result = ModelMerge.Nest(differs, "Issue-A", All);
        foreach (string line in result.Report) output.WriteLine(line);
        var nested = result.Model;
        Assert.Contains("Issue-A::Facade", nested.LayerPaths);
        Assert.Contains("Issue-A::Facade (differs)::Panels", nested.LayerPaths);
        var renamed = LayerAt(nested, "Issue-A::Facade (differs)");
        Assert.Equal(LayerAt(differs, "Facade").Id, renamed.Id);
        Assert.Equal(Color.SteelBlue.ToArgb(), renamed.Color.ToArgb());
        Assert.Contains("Layer 'Facade' can't move to 'Issue-A::Facade': another layer is there and differs (its settings or user text). Renamed 'Issue-A::Facade (differs)', and its objects follow it.", result.Warnings);
        Assert.Contains(result.Report, l => l.Contains("Facade → Issue-A::Facade (differs)", StringComparison.Ordinal));
        var panelsLayer = LayerAt(nested, "Issue-A::Facade (differs)::Panels");
        Assert.All(nested.Objects.Where(o => o.SharedAttributes.GetUserString(Model.TruthKey)?.StartsWith("panel-", StringComparison.Ordinal) == true),
            o => Assert.Equal(panelsLayer.Index, o.SharedAttributes.LayerIndex));

        // Identical (the same colour, material and print width): merged, and the objects on it move to the layer there.
        var same = ModelReader.FromFile(Tower(folder, "same.3dm", f =>
        {
            int issue = Model.Layer(f, "Issue-A");
            int there = Model.Layer(f, "Fixings", Color.Orange, parent: issue);
            _ = there;
        }));
        var merged = ModelMerge.Nest(same, "Issue-A", All);
        foreach (string line in merged.Report) output.WriteLine(line);
        var thereLayer = LayerAt(merged.Model, "Issue-A::Fixings");
        Assert.Equal(LayerAt(same, "Issue-A::Fixings").Id, thereLayer.Id);
        Assert.DoesNotContain(merged.Model.Layers, l => l.Id == LayerAt(same, "Fixings").Id);
        Assert.Contains(merged.Report, l => l.StartsWith("1 moved layer is identical to the layer already at its new path: merged into it, objects and all (Fixings)", StringComparison.Ordinal));
        Assert.Empty(merged.Warnings);
        var member = merged.Model.Blocks.Single(b => b.Name == "Bracket").Members.Single();
        Assert.Equal(thereLayer.Index, member.SharedAttributes.LayerIndex);
    });

    /// <summary>Parent takes Merge's tokens; a bad token, an empty Parent or an empty level is an error.</summary>
    [RhinoFact]
    public void TheParentsTokensResolve() => host.Run(() =>
    {
        var model = ModelReader.FromFile(Tower(Folder("tokens")));
        Assert.Contains("tower::Facade::Panels", ModelMerge.Nest(model, "{File}", All).Model.LayerPaths);
        Assert.Contains("Issue-tower-3::Facade", ModelMerge.Nest(model, "Issue-{Name}-{Index}", All, index: 3).Model.LayerPaths);
        Assert.Throws<TemplateException>(() => ModelMerge.Nest(model, "{{{File}}}", All)); // {tower}: not a layer name Rhino takes
        Assert.Throws<TemplateException>(() => ModelMerge.Nest(model, "{Nope}", All));
        Assert.Throws<TemplateException>(() => ModelMerge.Nest(model, "Issue-A::", All));
        Assert.Throws<TemplateException>(() => ModelMerge.Nest(model, "A::::B", All));
        Assert.Throws<MergeException>(() => ModelMerge.Nest(model, "  ", All));
        Assert.Throws<MergeException>(() => ModelMerge.Nest(model, null, All));
    });

    /// <summary>Layers picks the top-level layers that move; a pattern that matches none is warned; none at all moves nothing.</summary>
    [RhinoFact]
    public void TheLayersSubsetMovesOnlyTheMatchingTopLevelLayers() => host.Run(() =>
    {
        var model = ModelReader.FromFile(Tower(Folder("subset")));
        var result = ModelMerge.Nest(model, "Issue-A", new LayerPatterns(["facade", "Struct*::*"]));
        foreach (string line in result.Report) output.WriteLine(line);
        var paths = result.Model.LayerPaths;
        Assert.Contains("Issue-A::Facade::Mullions", paths);
        Assert.Contains("Structure::Columns", paths);
        Assert.Contains("Fixings", paths);
        Assert.Contains("1 layer nested under Issue-A: Facade → Issue-A::Facade.", result.Report);
        Assert.Contains("Layers Struct*::* matches no top-level layer: Nest Layers moves top-level layers only.", result.Warnings);

        var none = ModelMerge.Nest(model, "Issue-A", new LayerPatterns(["Nope"]));
        Assert.Equal(["Nothing nested: no top-level layer matches Layers (Nope)."], none.Warnings);
        Assert.DoesNotContain("Issue-A", none.Model.LayerPaths);
        Assert.Equal(model.LayerPaths, none.Model.LayerPaths);
    });

    /// <summary>A nested path Parent (A::B) makes both levels, each with an id from its path.</summary>
    [RhinoFact]
    public void ANestedPathParentWorks() => host.Run(() =>
    {
        var model = ModelReader.FromFile(Tower(Folder("path")));
        var result = ModelMerge.Nest(model, "A::B", All);
        foreach (string line in result.Report) output.WriteLine(line);
        var nested = result.Model;
        Assert.Equal(ParentId("A"), LayerAt(nested, "A").Id);
        var b = LayerAt(nested, "A::B");
        Assert.Equal(ParentId("A::B"), b.Id);
        Assert.Equal(b.Id, LayerAt(nested, "A::B::Facade").ParentLayerId);
        Assert.Contains("A::B::Structure::Columns", nested.LayerPaths);
        Assert.Equal(["A", "A::B"], nested.LayerPaths.Where(p => !p.StartsWith("A::B::", StringComparison.Ordinal)).Order());
        Assert.Contains("Layer 'A' made as the parent.", result.Report);
        Assert.Contains("Layer 'A::B' made as the parent.", result.Report);
        Assert.Contains("3 layers nested under A::B: Facade → A::B::Facade, Structure → A::B::Structure, Fixings → A::B::Fixings.", result.Report);
    });

    /// <summary>
    /// Review of 5c826c4, item 2: Parent retyped in another case names the same layers, so the levels it makes keep their
    /// ids (Rhino compares layer paths without case); the names are as typed. Merge Models' prefix ids are unchanged.
    /// </summary>
    [RhinoFact]
    public void TheParentsIdsIgnoreCase() => host.Run(() =>
    {
        var model = ModelReader.FromFile(Tower(Folder("case")));
        var upper = ModelMerge.Nest(model, "Issue-A::Consultant", All).Model;
        var lower = ModelMerge.Nest(model, "issue-a::consultant", All).Model;
        Assert.Equal(LayerAt(upper, "Issue-A").Id, LayerAt(lower, "issue-a").Id);
        Assert.Equal(LayerAt(upper, "Issue-A::Consultant").Id, LayerAt(lower, "issue-a::consultant").Id);
        Assert.Contains("issue-a::consultant::Facade", lower.LayerPaths);
        Assert.Contains("Issue-A::Consultant::Facade", upper.LayerPaths);
        var merged = ModelMerge.Merge([model], ["Issue-A::"]).Model;
        Assert.Equal(NameUuid.From("dittohopper-merge", "layer-path", "Issue-A"), LayerAt(merged, "Issue-A").Id);
    });

    /// <summary>
    /// Review of 5c826c4, item 3: the current layer follows a moved layer merged into an identical one already at its new
    /// path, and stays on a moved layer that keeps its id.
    /// </summary>
    [RhinoFact]
    public void TheCurrentLayerFollowsAnIdenticalClash() => host.Run(() =>
    {
        var read = ModelReader.FromFile(Tower(Folder("current"), extra: f => Model.Layer(f, "Fixings", Color.Orange, parent: Model.Layer(f, "Issue-A"))));
        DModel WithCurrent(string path)
        {
            var b = read.Edit();
            b.Settings = b.Settings with { CurrentLayer = LayerAt(read, path).Id };
            return b.Build();
        }
        var merged = ModelMerge.Nest(WithCurrent("Fixings"), "Issue-A", All).Model;
        Assert.DoesNotContain(merged.Layers, l => l.Id == LayerAt(read, "Fixings").Id); // merged into Issue-A::Fixings
        Assert.Equal(LayerAt(read, "Issue-A::Fixings").Id, merged.Settings.CurrentLayer);
        var moved = ModelMerge.Nest(WithCurrent("Facade::Panels"), "Issue-A", All).Model;
        Assert.Equal(LayerAt(read, "Facade::Panels").Id, moved.Settings.CurrentLayer);
    });

    /// <summary>
    /// Review of 5c826c4, item 4: an earlier generated parent, renamed, nested under a new parent of that path keeps its
    /// id; the new parent takes another, the same on every run.
    /// </summary>
    [RhinoFact]
    public void ANewParentNeverTakesAMovedLayersId() => host.Run(() =>
    {
        var earlier = ParentId("Issue-A");
        var model = ModelReader.FromFile(Tower(Folder("reserved"), extra: f => f.AllLayers.Add(new Layer { Name = "Issue-A (old)", Id = earlier })));
        // Requested as ISSUE-A: the path the earlier id came from, so code without the reservation claims it whatever its casing rule.
        var one = ModelMerge.Nest(model, "ISSUE-A", All).Model;
        var two = ModelMerge.Nest(model, "ISSUE-A", All).Model;
        Assert.Equal(earlier, LayerAt(one, "ISSUE-A::Issue-A (old)").Id);
        Assert.NotEqual(earlier, LayerAt(one, "Issue-A").Id);
        Assert.Equal(LayerAt(one, "Issue-A").Id, LayerAt(two, "Issue-A").Id);
        Assert.All(model.Layers, l => Assert.Contains(one.Layers, x => x.Id == l.Id));
        Assert.Equal(one.Layers.Count, one.Layers.Select(l => l.Id).Distinct().Count());
    });

    /// <summary>
    /// Review of 9cff806: a Parent level starting or ending with ':' (which Rhino allows) reads two ways in a layer path
    /// (Issue: ▸ Walls and Issue ▸ :Walls are both Issue:::Walls), so it is an error that says why, never a rename.
    /// </summary>
    [RhinoFact]
    public void AParentLevelEdgedWithAColonIsAnError() => host.Run(() =>
    {
        var model = ModelReader.FromFile(Tower(Folder("colon")));
        Assert.True(ModelComponent.IsValidComponentName("Issue:"));
        var error = Assert.Throws<TemplateException>(() => ModelMerge.Nest(model, "Issue:", All));
        Assert.Equal("Parent 'Issue:' gives the layer name 'Issue:', which starts or ends with ':' and would read ambiguously in a layer path such as Issue:::Walls: rename it.", error.Message);
        Assert.Throws<TemplateException>(() => ModelMerge.Nest(model, "A:::B", All)); // levels A and :B
        Assert.Throws<TemplateException>(() => ModelMerge.Nest(model, ":Issue", All));
        Assert.Throws<TemplateException>(() => ModelMerge.Nest(model, "Issue:\0x", All)); // Rhino would store Issue:
        Assert.Throws<TemplateException>(() => ModelMerge.Nest(model, "Issue\tA", All));
        Assert.Contains("Issue-A::Facade", ModelMerge.Nest(model, "Issue-A", All).Model.LayerPaths); // a ':' inside a name never reaches here
    });

    /// <summary>
    /// Review of 4a632c7, item 3: the operation's own Report comes before what its input's makers said, so Write Model
    /// (which shows the first few lines) shows the nest summary after a merge with a three-level prefix.
    /// </summary>
    [RhinoFact]
    public void TheNestSummaryLeadsTheInheritedReport() => host.Run(() =>
    {
        var model = ModelReader.FromFile(Tower(Folder("report")));
        var merged = ModelMerge.Merge([model], ["A::B::C::"]).Model;
        Assert.Equal(3, merged.Report.Count(l => l.EndsWith("made by the prefix.", StringComparison.Ordinal)));
        var nested = ModelMerge.Nest(merged, "Issue-A", All).Model;
        foreach (string line in nested.Report) output.WriteLine(line);
        Assert.Equal("1 layer nested under Issue-A: A → Issue-A::A.", nested.Report[0]);
        Assert.Equal("Layer 'Issue-A' made as the parent.", nested.Report[1]);
        Assert.Equal(merged.Report, nested.Report.Skip(2));
    });
}
