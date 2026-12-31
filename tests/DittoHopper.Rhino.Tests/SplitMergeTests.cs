using System.Diagnostics;
using DittoHopper.Core;
using Rhino.DocObjects;
using Rhino.FileIO;
using Rhino.Geometry;
using Xunit;
using Xunit.Abstractions;
using DittoHopper.TestUserData;
using Rhino.DocObjects.Custom;
using DModel = DittoHopper.Rhino.Model;
using Point = Rhino.Geometry.Point;

namespace DittoHopper.Rhino.Tests;

/// <summary>
/// v3b on generated models: Split Model under rules A to D with the tally passing, the parts merged back with no object
/// changes, the leftover error, every clash kind, colliding ids, a part in metres, and rerunning both for the same ids
/// (so a second write skips every file). Fixtures are generated into temp folders at run time; no .3dm is committed.
/// </summary>
[Collection("Rhino")]
[Trait("Category", "RhinoIntegration")]
public sealed class SplitMergeTests(RhinoHost host, ITestOutputHelper output)
{
    private static string Folder(string name) =>
        Directory.CreateDirectory(Path.Combine(FixturePair.RunDirectory, "v3b-" + name + "-" + Guid.NewGuid().ToString("N")[..6])).FullName;

    private static DModel Read(string folder, string name, Action<File3dm> build)
    {
        string path = Path.Combine(folder, name);
        using (var f = new File3dm())
        {
            build(f);
            Assert.True(f.WriteWithLog(path, new File3dmWriteOptions(), out var log), log);
        }
        return ModelReader.FromFile(path);
    }

    private static DModel Building(string folder, int levels = 10, string? zone = null) =>
        Read(folder, "building.3dm", f => BuildingModel.Build(f, levels, zone));

    private static SplitRules Rule(string rule) => rule switch
    {
        "C" => SplitRules.ByPatterns(["structure", "facade", "rest"],
            [["L*::Structure", "L*::Structure::*"], ["L*::Facade", "L*::Facade::*"], ["*"]]),
        "A" => SplitRules.ByTopLevel(),
        "B" => SplitRules.ByDepth(2),
        _ => SplitRules.ByUserText("Zone"),
    };

    /// <summary>A tally of Models, with their provenance (Split's whole, Merge's inputs) where they have it.</summary>
    private static TallyRun Tally(DModel whole, IReadOnlyList<DModel> parts, IReadOnlyList<string>? gate = null) =>
        TallyRun.Run(whole.Snapshot, [.. parts.Select(p => (p.Name, p.Snapshot, (DModel?)p))], whole, gate: gate);

    /// <summary>The same tally matched without provenance (as for files read back): the fallback.</summary>
    private static TallyRun Matched(DModel whole, IReadOnlyList<DModel> parts, IReadOnlyList<string>? gate = null) =>
        TallyRun.Run(whole.Snapshot, [.. parts.Select(p => (p.Name, p.Snapshot))], gate: gate);

    private static int ObjectChanges(DiffResult r) => r.ChangeSets.Count(s => !Describe.IsPairing(s));

    /// <summary>Acceptance: split → tally passes on the noise report's building model under each rule.</summary>
    [RhinoTheory]
    [InlineData("C")]
    [InlineData("A")]
    [InlineData("B")]
    [InlineData("D")]
    public void ASplitTalliesUnderEachRule(string rule) => host.Run(() =>
    {
        var whole = Building(Folder("split-" + rule), zone: rule == "D" ? "Zone" : null);
        var clock = Stopwatch.StartNew();
        var split = ModelSplit.Split(whole, Rule(rule));
        Assert.Null(split.Error);
        Assert.Equal(split.Names.Count, split.Models.Count);
        Assert.Equal(whole.Objects.Count, split.Models.Sum(m => m.Objects.Count));
        Assert.Equal(split.Names, split.Models.Select(m => m.Name));
        var tally = Tally(whole, split.Models);
        output.WriteLine($"rule {rule}: {split.Models.Count} parts ({string.Join(", ", split.Names.Take(6))}…), {whole.Objects.Count} objects, split + tally {clock.ElapsedMilliseconds} ms");
        Assert.True(tally.Result.Pass, string.Join("; ", tally.Result.Why));
        Assert.Equal(whole.Objects.Count, tally.Result.Accounted);
        // Parts keep the whole's ids and share its entries.
        var byId = whole.Objects.ToDictionary(o => o.Id);
        Assert.All(split.Models, m => Assert.All(m.Objects, o => Assert.Same(byId[o.Id], o)));
        // Every part's layers hold their parents: the tree keeps its shape, and no layer is there for nothing.
        foreach (var part in split.Models)
        {
            var ids = part.Layers.Select(l => l.Id).ToHashSet();
            Assert.All(part.Layers, l => Assert.True(l.ParentLayerId == Guid.Empty || ids.Contains(l.ParentLayerId), $"{part.Name}: {l.Name}'s parent is missing"));
        }
        switch (rule)
        {
            case "C":
                Assert.Equal(["structure", "facade", "rest"], split.Names);
                // The facade part uses Window, which nests Mullion: both are in it; the structure part uses neither.
                Assert.Contains("Window", split.Models[1].BlockNames);
                Assert.Contains("Mullion", split.Models[1].BlockNames);
                Assert.Empty(split.Models[0].BlockNames);
                Assert.Contains("Workstation", split.Models[2].BlockNames);
                Assert.Contains("Desk", split.Models[2].BlockNames);
                Assert.DoesNotContain(split.Models[0].LayerPaths, p => p.EndsWith("::Facade", StringComparison.Ordinal)); // no empty siblings
                break;
            case "A":
                Assert.Equal(["Site", "Grid", "L00"], split.Names.Take(3));
                Assert.Equal(12, split.Names.Count); // Site, Grid and ten levels ("Blocks" holds only block members)
                break;
            case "B":
                Assert.Contains("L03::Facade", split.Names);
                Assert.Contains("L03::Walls", split.Names);
                Assert.Contains("Site", split.Names);
                break;
            default:
                Assert.Equal(["L00", "L01", "L02", "L03", "L04", "L05", "L06", "L07", "L08", "L09", "site"], split.Names);
                break;
        }
    });

    /// <summary>
    /// Acceptance: merging the parts back gives a model whose diff against the original is 0 object changes; with a prefix,
    /// table events only. And the merged model tallies against the parts.
    /// </summary>
    [RhinoFact]
    public void MergingThePartsBackChangesNoObject() => host.Run(() =>
    {
        var whole = Building(Folder("merge-back"));
        var parts = ModelSplit.Split(whole, Rule("C")).Models;
        var merged = ModelMerge.Merge(parts, []);
        Assert.Equal(whole.Objects.Count, merged.Model.Objects.Count);
        var diff = RhinoDiff.Diff(whole.Snapshot, merged.Model.Snapshot);
        foreach (var c in diff.ChangeSets) output.WriteLine($"set: {c.Kind} {c.Layer} {c.Change?.Property} {c.Change?.Key} {c.Change?.From} -> {c.Change?.To} x{c.Objects.Count}");
        foreach (var l in merged.Report) output.WriteLine("report: " + l);
        Assert.Equal(0, ObjectChanges(diff));
        foreach (var e in diff.TableEvents) output.WriteLine($"no prefix: {e.Table} {e.Kind} {e.Label}");
        Assert.True(Tally(merged.Model, parts).Result.Pass);
        Assert.Equal(whole.Objects.Select(o => o.Id).Order(), merged.Model.Objects.Select(o => o.Id).Order());

        var prefixed = ModelMerge.Merge(parts, ["{Name}::"]);
        var diff2 = RhinoDiff.Diff(whole.Snapshot, prefixed.Model.Snapshot);
        foreach (var c in diff2.ChangeSets) output.WriteLine($"set2: {c.Kind} {c.Layer} {c.Change?.Property} {c.Change?.Key} {c.Change?.From} -> {c.Change?.To} x{c.Objects.Count} flags {string.Join(",", c.Flags)}");
        foreach (var e in diff2.TableEvents.Take(8)) output.WriteLine($"event2: {e.Table} {e.Kind} {e.Label} {e.From} {e.To}");
        // With a prefix, a layer two parts share (Blocks: each part carries the layer its definitions' members sit on)
        // becomes one layer per part, so the definitions whose members are on the later copy differ in content from the
        // original: the only object changes, and the merge's Report says why (one line: expected under a prefix, so no
        // warning since 0.3.0-beta.4). Without a prefix there are none (above).
        Assert.All(diff2.ChangeSets, c => Assert.Equal(PropertyKind.BlockContent, c.Change?.Property));
        Assert.Equal(["Chair", "Desk"], diff2.ChangeSets.Select(c => c.Change!.Key).Order());
        Assert.DoesNotContain(prefixed.Warnings, w => w.Contains("the id of an earlier model's layer", StringComparison.Ordinal));
        Assert.Single(prefixed.Report, l => l.Contains("under the prefix have the same path and id as an earlier model's layer", StringComparison.Ordinal));
        Assert.NotEmpty(diff2.TableEvents);
        Assert.All(diff2.TableEvents, e => Assert.True(e.Table == TableKind.Layer || e is { Table: TableKind.Block, Kind: TableEventKind.PropertyChanged }, $"{e.Table} {e.Kind} {e.Label}"));
        Assert.Contains(prefixed.Model.LayerPaths, p => p.StartsWith("facade::L03::Facade", StringComparison.Ordinal));
        var tally = Tally(prefixed.Model, parts);
        foreach (var c in tally.Result.Changed.Take(5)) output.WriteLine($"PROBE changed {c.Layer} {c.Change?.Change?.Property} {c.Change?.Change?.Key} {c.Change?.Change?.From} -> {c.Change?.Change?.To}");
        Assert.True(tally.Result.Pass, string.Join("; ", tally.Result.Why));
        Assert.NotEmpty(tally.Result.Events); // the prefix's reparents: table events, never a failure
    });

    /// <summary>Acceptance: a leftover lists every unmatched layer with the right counts, and nothing goes out.</summary>
    [RhinoFact]
    public void LeftoversListEveryUnmatchedLayerAndNothingGoesOut() => host.Run(() =>
    {
        var whole = Building(Folder("leftovers"), levels: 3);
        var rules = SplitRules.ByPatterns(["structure", "facade"], [["L*::Structure::*"], ["L*::Facade::*"]]);
        var split = ModelSplit.Split(whole, rules);
        Assert.Empty(split.Models);
        Assert.Empty(split.Names);
        var paths = ModelFilter.Paths(whole);
        var expected = whole.Objects.Select(o => paths[o.SharedAttributes.LayerIndex])
            .Where(p => !rules.PartOf(p).HasValue())
            .GroupBy(p => p).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => $"{g.Key} ({g.Count()})").ToList();
        Assert.Equal(expected, split.Leftovers);
        Assert.Contains("Grid (14)", split.Leftovers);
        Assert.Contains("Site (1)", split.Leftovers);
        Assert.Contains("L00::Walls (20)", split.Leftovers);
        output.WriteLine(split.Error);
        Assert.StartsWith($"{whole.Objects.Count - whole.Objects.Count(o => rules.PartOf(paths[o.SharedAttributes.LayerIndex]) is not null)} objects match no part, so nothing was split:", split.Error);
        Assert.Contains("Add a catch-all part as the last branch, e.g. Names \"rest\", Patterns \"*\".", split.Error);
    });

    /// <summary>A part that matches nothing is an empty Model with a warning, so Models stays aligned with Names.</summary>
    [RhinoFact]
    public void APartThatMatchesNothingIsEmptyWithAWarning() => host.Run(() =>
    {
        var whole = Building(Folder("empty-part"), levels: 1);
        var split = ModelSplit.Split(whole, SplitRules.ByPatterns(["mep", "rest"], [["MEP::*"], ["*"]]));
        Assert.Null(split.Error);
        Assert.Empty(split.Models[0].Objects);
        Assert.Contains(split.Warnings, w => w.Contains("'mep' matches no object", StringComparison.Ordinal));
    });

    /// <summary>The test plan's split-blocks: nested blocks in two parts; a definition used by no part; a group spanning parts.</summary>
    [RhinoFact]
    public void BlocksAreCopiedIntoEachPartThatUsesThemAndGroupsSpanningPartsAreNamed() => host.Run(() =>
    {
        var whole = Read(Folder("split-blocks"), "blocks.3dm", f =>
        {
            Model.Setup(f);
            int a = Model.Layer(f, "A"), b = Model.Layer(f, "B"), blocks = Model.Layer(f, "Blocks"), unused = Model.Layer(f, "Unused");
            int inner = Model.Block(f, "Inner", [new LineCurve(Point3d.Origin, new Point3d(10, 0, 0))], [new ObjectAttributes { LayerIndex = blocks }]);
            var innerId = f.AllInstanceDefinitions.FindName("Inner")!.Id;
            Model.Block(f, "Outer", [new InstanceReferenceGeometry(innerId, Transform.Identity)], [new ObjectAttributes { LayerIndex = blocks }]);
            Model.Block(f, "Spare", [new global::Rhino.Geometry.Point(Point3d.Origin)], [new ObjectAttributes { LayerIndex = unused }]);
            var outerId = f.AllInstanceDefinitions.FindName("Outer")!.Id;
            int group = f.AllGroups.AddGroup();
            f.AllGroups.FindIndex(group).Name = "Pair";
            var x = Model.Attr(a, "x");
            x.AddToGroup(group);
            Model.Add(f, new InstanceReferenceGeometry(outerId, Transform.Translation(0, 0, 0)), x);
            var y = Model.Attr(b, "y");
            y.AddToGroup(group);
            Model.Add(f, new InstanceReferenceGeometry(outerId, Transform.Translation(100, 0, 0)), y);
            _ = inner;
        });
        var split = ModelSplit.Split(whole, SplitRules.ByTopLevel());
        Assert.Null(split.Error);
        Assert.Equal(["A", "B"], split.Names);
        foreach (var part in split.Models)
        {
            Assert.Equal(["Inner", "Outer"], part.BlockNames.Order());
            Assert.Contains("Blocks", part.LayerPaths); // the layer the definitions' members sit on
            Assert.DoesNotContain("Unused", part.LayerPaths);
            Assert.Single(part.Groups);
        }
        Assert.Contains(split.Warnings, w => w.Contains("Group 'Pair' has members in A, B", StringComparison.Ordinal));
        Assert.Contains(split.Remarks, r => r.Contains("Spare", StringComparison.Ordinal));
        Assert.True(Tally(whole, split.Models).Result.Pass);
    });

    private static void Parts(File3dm f, string name, Color walls, double shine, bool sameBlock, bool locked)
    {
        Model.Setup(f);
        var steel = new Material { Name = "Steel", Shine = shine };
        f.AllMaterials.Add(steel);
        f.AllMaterials.Add(new Material { Name = "Glass", Transparency = 0.6 });
        var dash = new Linetype { Name = "Dash" };
        dash.AppendSegment(5, true);
        dash.AppendSegment(sameBlock ? 2 : 3, false);
        f.AllLinetypes.Add(dash);
        var dot = new Linetype { Name = "Dot" };
        dot.AppendSegment(0, true);
        dot.AppendSegment(2, false);
        f.AllLinetypes.Add(dot);
        int grid = Model.Layer(f, "Grid", Color.Gray, keepId: false);
        var gridLayer = f.AllLayers.FindIndex(grid);
        gridLayer.IsLocked = locked;
        int wallLayer = Model.Layer(f, "Walls", walls, keepId: false);
        int blocks = Model.Layer(f, "Blocks", keepId: false);
        Model.Block(f, "Frame", [new LineCurve(Point3d.Origin, new Point3d(0, 0, 2100))], [new ObjectAttributes { LayerIndex = blocks }]);
        var frame = f.AllInstanceDefinitions.FindName("Frame")!.Id;
        Model.Block(f, "Door-A", [new LineCurve(Point3d.Origin, new Point3d(sameBlock ? 900 : 1000, 0, 0)), new InstanceReferenceGeometry(frame, Transform.Identity)],
            [new ObjectAttributes { LayerIndex = blocks }, new ObjectAttributes { LayerIndex = blocks }]);
        var door = f.AllInstanceDefinitions.FindName("Door-A")!.Id;
        int group = f.AllGroups.AddGroup();
        f.AllGroups.FindIndex(group).Name = "Set";
        var w = Model.Attr(wallLayer, name + "-wall");
        w.AddToGroup(group);
        w.MaterialSource = ObjectMaterialSource.MaterialFromObject;
        w.MaterialIndex = 0;
        w.LinetypeSource = ObjectLinetypeSource.LinetypeFromObject;
        w.LinetypeIndex = 0;
        Model.Add(f, new LineCurve(new Point3d(0, 0, 0), new Point3d(5000, 0, 0)), w);
        Model.Add(f, new LineCurve(new Point3d(0, 100, 0), new Point3d(5000, 100, 0)), grid, name + "-grid");
        Model.Add(f, new InstanceReferenceGeometry(door, Transform.Translation(1000, 0, 0)), Model.Attr(wallLayer, name + "-door"));
        var dim = LinearDimension.Create(AnnotationType.Aligned, new DimensionStyle(), Plane.WorldXY, Vector3d.XAxis, new Point3d(0, 0, 0), new Point3d(5000, 0, 0), new Point3d(2500, -800, 0), 0);
        Model.Add(f, dim!, Model.Attr(wallLayer, name + "-dim"));
        f.Strings.SetString("Project", "Tower");
        f.Strings.SetString("Author", name);
    }

    /// <summary>
    /// Acceptance and the test plan's merge-clash: every clash kind (layer, block definition with a nested one, material,
    /// linetype, dimension style, group, document user text, layer state) is merged when identical, and renamed and reported
    /// when not; what uses a renamed entry follows it.
    /// </summary>
    [RhinoFact]
    public void EveryClashKindMergesWhenIdenticalAndIsRenamedWhenNot() => host.Run(() =>
    {
        string folder = Folder("clash");
        var a = Read(folder, "structure.3dm", f => Parts(f, "structure", Color.Firebrick, 0.4, sameBlock: true, locked: false));
        var same = Read(folder, "copy.3dm", f => Parts(f, "copy", Color.Firebrick, 0.4, sameBlock: true, locked: true));
        var differs = Read(folder, "facade.3dm", f => Parts(f, "facade", Color.SteelBlue, 0.9, sameBlock: false, locked: false));
        // A dimension style of the same name with another text height. (A fresh File3dm keeps only its default style on
        // write, so the clash is made on the Model, in memory.)
        var edit = differs.Edit();
        var restyled = edit.DimStyles[0].Duplicate();
        restyled.TextHeight = 3.5;
        edit.DimStyles[0] = restyled;
        differs = edit.Build();
        string styleName = restyled.Name!;

        var identical = ModelMerge.Merge([a, same], []);
        foreach (var line in identical.Report) output.WriteLine("identical: " + line);
        var m = identical.Model;
        Assert.Equal(a.Layers.Count, m.Layers.Count);
        Assert.Equal(a.Blocks.Count, m.Blocks.Count);
        Assert.Equal(a.Materials.Count, m.Materials.Count);
        Assert.Equal(a.Linetypes.Count, m.Linetypes.Count);
        Assert.Equal(a.DimStyles.Count, m.DimStyles.Count);
        Assert.Equal(["Set", "Set (copy)"], m.Groups.Select(g => g.Name)); // groups are never merged
        Assert.Contains(identical.Report, l => l.Contains("only in visible, locked or expanded (Grid)", StringComparison.Ordinal));
        Assert.Contains(identical.Report, l => l.Contains("Document user text 'Author'", StringComparison.Ordinal));
        Assert.Equal("structure", m.DocumentText.Single(kv => kv.Key == "Author").Value);
        Assert.False(m.Layers.Single(l => l.Name == "Grid").IsLocked); // the base's state wins
        Assert.Equal(8, m.Objects.Count);

        var clash = ModelMerge.Merge([a, differs], []);
        foreach (var line in clash.Report) output.WriteLine("differs: " + line);
        m = clash.Model;
        Assert.Contains("Walls (facade)", m.LayerPaths);
        Assert.Contains("Grid", m.LayerPaths);
        Assert.DoesNotContain("Grid (facade)", m.LayerPaths); // identical: merged
        Assert.Equal(["Door-A", "Door-A (facade)", "Frame"], m.BlockNames.Order());
        Assert.Equal(["Glass", "Steel", "Steel (facade)"], m.Materials.Select(x => x.Name).Order());
        Assert.Equal(["Dash", "Dash (facade)", "Dot"], m.Linetypes.Select(x => x.Name).Order());
        Assert.Equal([styleName, styleName + " (facade)"], m.DimStyles.Select(x => x.Name).Order());
        Assert.Equal(3.5, m.DimStyles.Single(x => x.Name == styleName + " (facade)").TextHeight);
        foreach (string renamed in new[] { "Layer 'Walls'", "Block definition 'Door-A'", "Material 'Steel'", "Linetype 'Dash'", $"Dimension style '{styleName}'", "Group 'Set'" })
            Assert.Contains(clash.Warnings, l => l.StartsWith(renamed, StringComparison.Ordinal));
        // What uses a renamed entry follows it: facade's wall is on Walls (facade) with Steel (facade) and Dash (facade); its door
        // places Door-A (facade); its dimension uses Plan (facade).
        var paths = ModelFilter.Paths(m);
        var wall = m.Objects.Single(o => o.SharedAttributes.GetUserString(Model.TruthKey) == "facade-wall");
        Assert.Equal("Walls (facade)", paths[wall.SharedAttributes.LayerIndex]);
        Assert.Equal("Steel (facade)", m.Materials.Single(x => x.Index == wall.SharedAttributes.MaterialIndex).Name);
        Assert.Equal("Dash (facade)", m.Linetypes.Single(x => x.Index == wall.SharedAttributes.LinetypeIndex).Name);
        Assert.Equal("Set (facade)", m.Groups.Single(x => x.Index == wall.SharedAttributes.GetGroupList()![0]).Name);
        var door = (InstanceReferenceGeometry)m.Objects.Single(o => o.SharedAttributes.GetUserString(Model.TruthKey) == "facade-door").Shared;
        Assert.Equal("Door-A (facade)", m.Blocks.Single(x => x.Id == door.ParentIdefId).Name);
        var dim = (AnnotationBase)m.Objects.Single(o => o.SharedAttributes.GetUserString(Model.TruthKey) == "facade-dim").Shared;
        Assert.Equal(styleName + " (facade)", m.DimStyles.Single(x => x.Id == dim.DimensionStyleId).Name);
        // The renamed Door-A (facade) nests the one Frame both share.
        var nested = (InstanceReferenceGeometry)m.Blocks.Single(x => x.Name == "Door-A (facade)").Members.Single(e => e.Shared is InstanceReferenceGeometry).Shared;
        Assert.Equal("Frame", m.Blocks.Single(x => x.Id == nested.ParentIdefId).Name);
        // Written, it reads back as the Model: a renamed definition is no false loss, and a second write would skip.
        Assert.DoesNotContain(m.Losses, l => l.Contains("block definition", StringComparison.Ordinal));
        string target = Path.Combine(folder, "merged.3dm");
        ModelWriter.Write(m, target, 8);
        Assert.Equal(m.FingerprintFor(8).Value, ModelFingerprint.OfFile(target).Value);
        var back = ModelReader.FromFile(target);
        Assert.Equal(m.BlockNames.Order(), back.BlockNames.Order());
        Assert.Equal(m.LayerPaths.Order(), back.LayerPaths.Order());
    });

    /// <summary>
    /// The test plan's merge-ids: two parts from one template collide on object and layer ids; the later ones get ids derived
    /// from their inputs, a rerun gives the same ids, and the merged model tallies against the two parts.
    /// </summary>
    [RhinoFact]
    public void CollidingIdsAreReassignedDeterministically() => host.Run(() =>
    {
        string folder = Folder("ids");
        void Template(File3dm f, string who, double x)
        {
            Model.Setup(f);
            int walls = Model.Layer(f, "Walls"); // the same id in both: from the layer's path
            int mine = Model.Layer(f, who); // a layer of its own
            var a = Model.Attr(walls, "wall");
            a.ObjectId = Model.NameGuid("template-wall"); // the template's object, in both
            f.Objects.AddCurve(new LineCurve(new Point3d(x, 0, 0), new Point3d(x + 4000, 0, 0)), a);
            var b = Model.Attr(mine, who);
            f.Objects.AddPoint(new Point3d(x, 500, 0), b);
            f.AllLayers.FindIndex(mine).Id = Model.NameGuid("template-layer"); // a layer id taken under another name
        }
        var one = Read(folder, "one.3dm", f => Template(f, "One", 0));
        var two = Read(folder, "two.3dm", f => Template(f, "Two", 10000));
        var first = ModelMerge.Merge([one, two], []);
        foreach (var line in first.Report) output.WriteLine(line);
        var ids = first.Model.Objects.Select(o => o.Id).ToList();
        Assert.Equal(ids.Count, ids.Distinct().Count());
        Assert.Equal(first.Model.Layers.Count, first.Model.Layers.Select(l => l.Id).Distinct().Count());
        Assert.Contains(first.Warnings, w => w.StartsWith("1 object id was in more than one model", StringComparison.Ordinal));
        Assert.Contains(first.Warnings, w => w.StartsWith("two.3dm: 1 layer has the id of an earlier model's layer at another path", StringComparison.Ordinal));
        var again = ModelMerge.Merge([one, two], []);
        foreach (var section in Fingerprint.DifferingSections(first.Model.FingerprintFor(8), again.Model.FingerprintFor(8)))
            foreach (var key in Fingerprint.Differing(first.Model.FingerprintFor(8), again.Model.FingerprintFor(8), section)) output.WriteLine($"PROBE differs {section} {key}");
        Assert.Equal(ids, again.Model.Objects.Select(o => o.Id));
        Assert.Equal(first.Model.Layers.Select(l => l.Id), again.Model.Layers.Select(l => l.Id));
        Assert.Equal(first.Model.FingerprintFor(8).Value, again.Model.FingerprintFor(8).Value);
        var reread = ModelMerge.Merge([ModelReader.FromFile(Path.Combine(folder, "one.3dm")), ModelReader.FromFile(Path.Combine(folder, "two.3dm"))], []);
        Assert.Equal(ids, reread.Model.Objects.Select(o => o.Id));
        var tally = Tally(first.Model, [one, two]);
        foreach (var c in tally.Result.Changed) output.WriteLine($"PROBE changed {c.Layer} {c.Change?.Change?.Property} {c.Change?.Change?.Key} {c.Change?.Change?.From} -> {c.Change?.Change?.To}");
        foreach (var n in tally.Result.Notes) output.WriteLine($"PROBE note {n}");
        Assert.True(tally.Result.Pass, string.Join("; ", tally.Result.Why));
    });

    /// <summary>
    /// Fix pack (0.3.0-beta.4), item 3: under a <c>{File}::</c> prefix, the template's layers (the same path and id in every
    /// file) become layers of their own with new ids, as expected: one Report line for the whole merge, no warning. An id an
    /// earlier model has at another path is still a real conflict, warned and named.
    /// </summary>
    [RhinoFact]
    public void APrefixSaysTemplateLayerIdsOnceAndWarnsRealConflicts() => host.Run(() =>
    {
        string folder = Folder("prefix-ids");
        void Template(File3dm f, string who, bool conflict)
        {
            Model.Setup(f);
            int walls = Model.Layer(f, "Walls"), slabs = Model.Layer(f, "Slabs"); // the template's: the same ids in every file
            int mine = Model.Layer(f, who);
            if (conflict) f.AllLayers.FindIndex(mine).Id = Model.NameGuid("layer:One"); // One's id under another name
            f.Objects.AddPoint(new Point3d(0, 0, 0), Model.Attr(walls, who + "-wall"));
            f.Objects.AddPoint(new Point3d(0, 0, 0), Model.Attr(slabs, who + "-slab"));
            f.Objects.AddPoint(new Point3d(0, 500, 0), Model.Attr(mine, who));
        }
        var one = Read(folder, "one.3dm", f => Template(f, "One", false));
        var two = Read(folder, "two.3dm", f => Template(f, "Two", false));
        var three = Read(folder, "three.3dm", f => Template(f, "Three", true));
        var clean = ModelMerge.Merge([one, two], ["{File}::"]);
        foreach (var line in clean.Report) output.WriteLine("clean: " + line);
        Assert.DoesNotContain(clean.Warnings, w => w.Contains("layer", StringComparison.Ordinal));
        Assert.Equal(["2 layers under the prefix have the same path and id as an earlier model's layer (files from one template): each is a layer of its own, with a new id derived from the old one."],
            clean.Report.Where(l => l.Contains(" id ", StringComparison.Ordinal) || l.Contains(" id,", StringComparison.Ordinal)));
        Assert.Equal(clean.Model.Layers.Count, clean.Model.Layers.Select(l => l.Id).Distinct().Count());
        var mixed = ModelMerge.Merge([one, two, three], ["{File}::"]);
        foreach (var line in mixed.Report) output.WriteLine("mixed: " + line);
        Assert.Equal("three.3dm: 1 layer has the id of an earlier model's layer at another path (one template, with a layer renamed in one of them, say): a layer of its own with a new id ('Three' → 'three::Three'). A diff against the original shows what moved to it; a tally of the merge decides by its provenance.",
            Assert.Single(mixed.Warnings, w => w.Contains("layer", StringComparison.Ordinal)));
        Assert.Contains("4 layers under the prefix have the same path and id as an earlier model's layer (files from one template): each is a layer of its own, with a new id derived from the old one.", mixed.Report);
        var tally = Tally(mixed.Model, [one, two, three]).Result;
        Assert.True(tally.Pass);
        // Item 4: the merge made the whole from its parts, so each event reads part → whole, old → new.
        foreach (var e in tally.Events) output.WriteLine($"event {e.Part}: {Describe.Event(e.Event)}");
        Assert.Contains(tally.Events, e => e.Part == 1 && Describe.Event(e.Event, count: false) == "Layer two::Walls moved from top level to two");

        // Sol's review of PR #16, item 2: one id on Walls, then Slabs, then Walls again. The third file's Walls matches the
        // first's path, but the id was also at another path in between: a real conflict, warned, never a template match.
        var a = Read(folder, "a.3dm", f => { Model.Setup(f); f.Objects.AddPoint(new Point3d(0, 0, 0), Model.Attr(Model.Layer(f, "Walls"), "a")); });
        var b = Read(folder, "b.3dm", f =>
        {
            Model.Setup(f);
            int slabs = Model.Layer(f, "Slabs");
            f.AllLayers.FindIndex(slabs).Id = Model.NameGuid("layer:Walls"); // Walls's id, under another name
            f.Objects.AddPoint(new Point3d(0, 0, 0), Model.Attr(slabs, "b"));
        });
        var c = Read(folder, "c.3dm", f => { Model.Setup(f); f.Objects.AddPoint(new Point3d(0, 0, 0), Model.Attr(Model.Layer(f, "Walls"), "c")); });
        var abc = ModelMerge.Merge([a, b, c], ["{File}::"]);
        foreach (var line in abc.Report) output.WriteLine("abc: " + line);
        var warned = abc.Warnings.Where(w => w.Contains("the id of an earlier model's layer", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, warned.Count);
        Assert.Contains(warned, w => w.StartsWith("b.3dm: 1 layer has the id", StringComparison.Ordinal) && w.Contains("('Slabs' → 'b::Slabs')", StringComparison.Ordinal));
        Assert.Contains(warned, w => w.StartsWith("c.3dm: 1 layer has the id", StringComparison.Ordinal) && w.Contains("('Walls' → 'c::Walls')", StringComparison.Ordinal));
        Assert.DoesNotContain(abc.Report, l => l.Contains("under the prefix have the same path and id", StringComparison.Ordinal) || l.Contains("under the prefix has the same path and id", StringComparison.Ordinal));
    });

    /// <summary>
    /// Sol's review of PR #16, item 4: each layer's path in its own model was rebuilt from the whole layer table per layer, so
    /// a merge was quadratic (two files of 4,000 layers: 5.1 s, against 78 ms before). The paths are built once per model.
    /// </summary>
    [RhinoFact]
    public void AMergeOfManyLayersStaysLinear() => host.Run(() =>
    {
        string folder = Folder("many-layers");
        DModel Many(string name) => Read(folder, name + ".3dm", f =>
        {
            Model.Setup(f);
            for (int g = 0; g < 40; g++)
            {
                var group = Model.NameGuid($"layer:G{g:00}");
                f.AllLayers.Add(new Layer { Name = $"G{g:00}", Id = group });
                for (int k = 0; k < 99; k++) f.AllLayers.Add(new Layer { Name = $"L{k:00}", Id = Model.NameGuid($"layer:G{g:00}::L{k:00}"), ParentLayerId = group });
            }
        });
        var one = Many("one");
        var two = Many("two");
        Assert.Equal(4000, one.Layers.Count);
        ModelMerge.Merge([one, two], ["{File}::"]); // warm up
        var clock = Stopwatch.StartNew();
        var merged = ModelMerge.Merge([one, two], ["{File}::"]).Model;
        clock.Stop();
        output.WriteLine($"merged {merged.Layers.Count} layers in {clock.ElapsedMilliseconds} ms");
        Assert.Equal(8002, merged.Layers.Count);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(1.5), $"a merge of two files of 4,000 layers took {clock.ElapsedMilliseconds} ms");
    });

    /// <summary>
    /// The test plan's merge-units: a part in metres among millimetre parts is scaled ×1000 (geometry, a block definition and
    /// its placement, a hatch pattern, a dimension style and its text height), the Report says so, and the tally passes.
    /// </summary>
    [RhinoFact]
    public void APartInMetresIsScaledIntoMillimetres() => host.Run(() =>
    {
        string folder = Folder("units");
        var mm = Read(folder, "building.3dm", f =>
        {
            Model.Setup(f);
            int walls = Model.Layer(f, "Walls");
            Model.Add(f, new LineCurve(new Point3d(0, 0, 0), new Point3d(4000, 0, 0)), walls, "wall");
        });
        var site = Read(folder, "site.3dm", f =>
        {
            Model.Setup(f);
            f.Settings.ModelUnitSystem = global::Rhino.UnitSystem.Meters;
            f.Settings.ModelAbsoluteTolerance = 0.000001;
            int ground = Model.Layer(f, "Site");
            Model.Add(f, new LineCurve(new Point3d(1, 2, 0), new Point3d(31, 2, 0)), ground, "kerb");
            Model.Block(f, "Tree", [new Circle(Point3d.Origin, 2).ToNurbsCurve()], [new ObjectAttributes { LayerIndex = ground }]);
            Model.Add(f, new InstanceReferenceGeometry(f.AllInstanceDefinitions.FindName("Tree")!.Id, Transform.Translation(10, 10, 0)), ground, "tree");
            Model.Add(f, Hatch.Create(new ArcCurve(new Circle(new Point3d(20, 20, 0), 1)), 0, 0, 0.5, 0.0001)[0], ground, "pond");
            f.Objects.AddText("Site entrance", new Plane(new Point3d(5, 5, 0), Vector3d.ZAxis), 0.5, "Arial", false, false, Model.Attr(ground, "label"));
        });
        var merged = ModelMerge.Merge([mm, site], []);
        foreach (var line in merged.Report) output.WriteLine(line);

        Assert.Contains(merged.Warnings, w => w == "site.3dm: Meters → Millimeters, scaled ×1000 about the origin (geometry, block definitions, hatch patterns, dimension styles, named views and construction planes).");
        Assert.Contains(merged.Warnings, w => w.StartsWith("site.3dm's absolute tolerance (0.001 Millimeters) is tighter", StringComparison.Ordinal));
        var m = merged.Model;
        Assert.Equal(global::Rhino.UnitSystem.Millimeters, m.Settings.Units);
        var kerb = (Curve)m.Objects.Single(o => o.SharedAttributes.GetUserString(Model.TruthKey) == "kerb").Shared;
        Assert.Equal(30000, kerb.GetLength(), 6);
        Assert.Equal(new Point3d(1000, 2000, 0), kerb.PointAtStart);
        var tree = (InstanceReferenceGeometry)m.Objects.Single(o => o.SharedAttributes.GetUserString(Model.TruthKey) == "tree").Shared;
        var at = Point3d.Origin;
        at.Transform(tree.Xform);
        Assert.Equal(new Point3d(10000, 10000, 0), at); // the placement scaled once
        var circle = (Curve)m.Blocks.Single(b => b.Name == "Tree").Members[0].Shared;
        Assert.Equal(2 * Math.PI * 2000, circle.GetLength(), 3); // the definition scaled once
        var hatch = (Hatch)m.Objects.Single(o => o.SharedAttributes.GetUserString(Model.TruthKey) == "pond").Shared;
        Assert.Equal(500, hatch.PatternScale, 6);
        // The text and its style, scaled with the part: text height 0.5 m is 500 mm, the style's lengths ×1000.
        var label = (TextEntity)m.Objects.Single(o => o.SharedAttributes.GetUserString(Model.TruthKey) == "label").Shared;
        Assert.Equal(500, label.TextHeight, 6);
        Assert.Equal(new Point3d(5000, 5000, 0), label.Plane.Origin);
        var siteStyle = site.DimStyles.Single(d => d.Id == ((TextEntity)site.Objects.Single(o => o.Shared is TextEntity).Shared).DimensionStyleId);
        var scaledStyle = m.DimStyles.Single(d => d.Id == label.DimensionStyleId);
        Assert.Equal(siteStyle.TextHeight * 1000, scaledStyle.TextHeight, 6);
        Assert.Equal(siteStyle.ArrowLength * 1000, scaledStyle.ArrowLength, 6);
        // Written and read back, the text keeps its height (v3a wrote text read from a file at its style's height).
        string written = Path.Combine(folder, "merged.3dm");
        ModelWriter.Write(m, written, 8);
        var back = ModelReader.FromFile(written);
        Assert.Equal(500, ((TextEntity)back.Objects.Single(o => o.Shared is TextEntity).Shared).TextHeight, 6);
        // RhinoCommon's AddText gives text the file's first style with its font (here the base's Millimeter Small), and a
        // text's style can't be set in a File3dm: the audit lists it before Write, never silently.
        Assert.Contains(m.Losses, l => l == "1 text object can't be written with its words, height, plane or style as it is");
        // Its only override is the text height, which is scaled: nothing about it is listed (a length override would be).
        Assert.DoesNotContain(m.Losses, l => l.Contains("override", StringComparison.Ordinal));
        var tally = Tally(m, [mm, site]);
        Assert.Contains(tally.Result.Notes, n => n.Contains("Units differ", StringComparison.Ordinal));
        // Everything is accounted for. What the tally can't confirm is the scaled text and hatch: the geometry ladder measures
        // neither, and across units their hashes can't match, so they show as changed (documented in "v3b as built"). The
        // curves, the block and its placement are confirmed unchanged by measuring them.
        Assert.Empty(tally.Result.Missing);
        Assert.Empty(tally.Result.Doubled);
        Assert.Empty(tally.Result.Extra);
        Assert.Equal(["Hatch", "TextEntity"], tally.Result.Changed.Select(c => m.Objects.Single(o => o.Id == c.Whole).Shared.GetType().Name).Order());
        Assert.All(tally.Result.Changed, c => Assert.Equal(PropertyKind.Geometry, c.Change!.Change!.Property));
    });

    /// <summary>The prefix's parent layers have ids from their path; a bad prefix count or token is an error.</summary>
    [RhinoFact]
    public void APrefixMakesParentLayersWithIdsFromTheirPath() => host.Run(() =>
    {
        string folder = Folder("prefix");
        var a = Read(folder, "structure.3dm", f => Parts(f, "structure", Color.Firebrick, 0.4, true, false));
        var b = Read(folder, "facade.3dm", f => Parts(f, "facade", Color.SteelBlue, 0.9, false, false));
        var merged = ModelMerge.Merge([a, b], ["{File}::"]).Model;
        Assert.Contains("structure::Walls", merged.LayerPaths);
        Assert.Contains("facade::Walls", merged.LayerPaths); // under its own parent, no clash
        var parent = merged.Layers.Single(l => l.Name == "facade" && l.ParentLayerId == Guid.Empty);
        Assert.Equal(NameUuid.From("dittohopper-merge", "layer-path", "facade"), parent.Id);
        var renamed = ModelMerge.Merge([a, b], ["{Index}-"]).Model;
        Assert.Contains("0-Walls", renamed.LayerPaths);
        Assert.Contains("1-Walls", renamed.LayerPaths);
        Assert.Throws<MergeException>(() => ModelMerge.Merge([a, b], ["x", "y", "z"]));
        Assert.Throws<TemplateException>(() => ModelMerge.Merge([a, b], ["{Nope}"]));
        Assert.Throws<TemplateException>(() => ModelMerge.Merge([a, b], ["::"]));
    });

    /// <summary>
    /// Acceptance: rerunning a merge or a split gives the same ids (the same fingerprint), so writing again would skip every
    /// file; the Model it reads back from the written file is the one it wrote.
    /// </summary>
    [RhinoFact]
    public void RerunningAMergeOrASplitGivesTheSameModels() => host.Run(() =>
    {
        string folder = Folder("rerun");
        var whole = Building(folder, levels: 3);
        var one = ModelSplit.Split(whole, Rule("C"));
        var two = ModelSplit.Split(ModelReader.FromFile(Path.Combine(folder, "building.3dm")), Rule("C"));
        Assert.Equal(one.Models.Select(m => m.FingerprintFor(8).Value), two.Models.Select(m => m.FingerprintFor(8).Value));
        for (int k = 0; k < one.Models.Count; k++)
        {
            string path = Path.Combine(folder, one.Names[k] + ".3dm");
            ModelWriter.Write(one.Models[k], path, 8);
            Assert.Equal(two.Models[k].FingerprintFor(8).Value, ModelFingerprint.OfFile(path).Value); // a second write skips it
        }
        var reread = one.Names.Select(n => ModelReader.FromFile(Path.Combine(folder, n + ".3dm"))).ToList();
        foreach (var parts in new[] { one.Models, reread })
        {
            var a = ModelMerge.Merge(parts, ["{Name}::"]).Model;
            var b = ModelMerge.Merge(parts, ["{Name}::"]).Model;
            Assert.Equal(a.Objects.Select(o => o.Id), b.Objects.Select(o => o.Id));
            Assert.Equal(a.Layers.Select(l => l.Id), b.Layers.Select(l => l.Id));
            Assert.Equal(a.FingerprintFor(8).Value, b.FingerprintFor(8).Value);
            string merged = Path.Combine(folder, "merged.3dm");
            ModelWriter.Write(a, merged, 8);
            Assert.Equal(b.FingerprintFor(8).Value, ModelFingerprint.OfFile(merged).Value); // a second write skips it
        }
        // The parts read back tally against the whole.
        var back = Tally(whole, reread).Result;
        foreach (var c in back.Changed.Take(5)) output.WriteLine($"changed: {c.Layer} {c.Change?.Change?.Property} {c.Change?.Change?.Key} {c.Change?.Change?.From} -> {c.Change?.Change?.To}");
        Assert.True(back.Pass, string.Join("; ", back.Why));
    });

    /// <summary>
    /// Fix pack (0.3.0-beta.4), item 1: Write never settled on a merge with an open terrain mesh. Write Model took the
    /// merged Model's fingerprint before the tally took its snapshot; the snapshot's topology summary asked the shared
    /// mesh whether it is closed, a derived flag opennurbs caches and serialises, so every later write put that flag on
    /// disk and the file never matched the fingerprint. Every geometry kind, an open mesh included: the fingerprint taken
    /// before the snapshot and a review's queries is the file's after them, so a second write is skipped.
    /// </summary>
    [RhinoFact]
    public void AMergeWrittenAfterItsSnapshotFingerprintsAsBefore() => host.Run(() =>
    {
        string folder = Folder("settles");
        var kinds = Read(folder, "structure.3dm", f =>
        {
            Model.Setup(f);
            Samples.AddAll(f, Model.Layer(f, "Kinds"));
        });
        var site = Read(folder, "site.3dm", f =>
        {
            Model.Setup(f);
            var terrain = Mesh.CreateFromPlane(Plane.WorldXY, new Interval(0, 60000), new Interval(0, 40000), 30, 20);
            for (int i = 0; i < terrain.Vertices.Count; i++)
            {
                var p = terrain.Vertices.Point3dAt(i);
                terrain.Vertices.SetVertex(i, p.X, p.Y, 300 * Math.Sin(p.X / 9000) * Math.Cos(p.Y / 7000));
            }
            Model.Add(f, terrain, Model.Layer(f, "Site"), "terrain", "Terrain");
        });
        foreach (var prefix in new[] { "", "{File}::" })
        {
            var merged = ModelMerge.Merge([kinds, site], prefix.Length == 0 ? [] : [prefix]).Model;
            var before = merged.FingerprintFor(8); // Write Model's review, first
            _ = merged.Snapshot; // then the tally's snapshot
            foreach (var g in merged.Objects.Select(o => o.Shared)) // and what a review asks of each shared shape
            {
                using var copy = g.Duplicate();
                _ = Measure.Summary(g, Model.Tolerance);
                _ = Measure.Points(g, 100);
                _ = Measure.Deviation(g, copy, Model.Tolerance);
            }
            string path = Path.Combine(folder, "combined.3dm");
            ModelWriter.Write(merged, path, 8);
            var after = ModelFingerprint.OfFile(path);
            var differing = Fingerprint.Differing(after, before, ModelFingerprint.Objects).Select(id => merged.Objects.First(o => o.Id.ToString() == id).Shared.GetType().Name);
            Assert.True(before.Value == after.Value, $"prefix '{prefix}': written file differs from the fingerprint in {string.Join(", ", differing)}");
        }
    });

    /// <summary>
    /// The read-only invariant (Sol's second and third reviews of PR #16): nothing DittoHopper does with a Model changes it.
    /// Two Models from one template, covering every geometry kind with user strings and user dictionaries on geometry and
    /// attributes, an open terrain mesh, a block holding SubD, an open mesh, a Brep and a text, and a clean block (no user
    /// data) whose clean and tagged instances Merge points at the first model's identical definition. Then every operation:
    /// fingerprints and losses in both versions, Write Model's review and audit against a file on disk (nothing written),
    /// Merge with and without a prefix, Split, Filter (by layers and by picked objects), Nest Layers, tallies, a Model Diff
    /// review and the preview's drawing, outlines
    /// and rows. Every input Model's objects (geometry and attributes), block definitions (their data, members and
    /// members' attributes) and tables serialise, normalised, as they did before.
    /// </summary>
    [RhinoFact]
    public void NoOperationChangesItsInputModels() => host.Run(() =>
    {
        string folder = Folder("read-only");
        var (a, b) = Templates(folder);
        var options = new SerializationOptions { WriteUserData = true, WriteRenderMeshes = false, WriteAnalysisMeshes = false };
        // Its serialization, and how many pieces of user data it holds (an empty dictionary attached by a getter may not
        // serialise, but it is there).
        string Bytes(global::Rhino.Runtime.CommonObject? o) =>
            o is null ? "-" : o.UserData.Count + ":" + Convert.ToBase64String(ArchiveNormaliser.Normalise(ModelFingerprint.Data(o.ToJSON(options))));
        Dictionary<string, string> Snapshot(DModel m)
        {
            var all = new Dictionary<string, string>();
            foreach (var o in m.Objects)
            {
                string key = o.SharedAttributes.GetUserString(Model.TruthKey) ?? o.Id.ToString();
                all[$"object {key} {o.Id} {o.Shared.GetType().Name}"] = Bytes(o.Shared);
                all[$"object {key} {o.Id} attributes"] = Bytes(o.SharedAttributes);
            }
            foreach (var d in m.Blocks)
            {
                all[$"block {d.Name}"] = Bytes(d.Definition);
                all[$"block {d.Name} user text"] = string.Join("|", d.UserText.Select(kv => kv.Key + "=" + kv.Value));
                for (int k = 0; k < d.Members.Count; k++)
                {
                    all[$"block {d.Name} member {k} {d.Members[k].Shared.GetType().Name}"] = Bytes(d.Members[k].Shared);
                    all[$"block {d.Name} member {k} attributes"] = Bytes(d.Members[k].SharedAttributes);
                }
            }
            foreach (var x in m.Layers) all[$"layer {x.Id}"] = Bytes(x);
            foreach (var x in m.Materials) all[$"material {x.Id}"] = Bytes(x);
            foreach (var x in m.Linetypes) all[$"linetype {x.Id}"] = Bytes(x);
            foreach (var x in m.DimStyles) all[$"dimstyle {x.Id}"] = Bytes(x);
            foreach (var x in m.Groups) all[$"group {x.Id}"] = Bytes(x);
            foreach (var x in m.HatchPatterns) all[$"hatch pattern {x.Name}"] = Bytes(x);
            all["document text"] = string.Join("|", m.DocumentText.Select(kv => kv.Key + "=" + kv.Value));
            all["carried tables"] = Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(m.Carried.Archive.Span)); // named views and the rest
            return all;
        }
        // Every Model an operation is given, inputs and results alike, recorded when it first appears and checked after
        // every operation, so the one that changed it is named.
        var watched = new List<(string Name, DModel Model, Dictionary<string, string> Baseline)>();
        void Watch(string name, DModel m) => watched.Add((name, m, Snapshot(m)));
        void Check(string operation)
        {
            foreach (var (name, m, baseline) in watched)
            {
                var now = Snapshot(m);
                // Both ways: an entry an operation added to a Model is a change too.
                var changed = baseline.Keys.Union(now.Keys).Where(k => !now.TryGetValue(k, out var v) || !baseline.TryGetValue(k, out var w) || v != w).ToList();
                Assert.True(changed.Count == 0, $"{operation} changed {name}: {string.Join(", ", changed)}");
            }
        }
        Watch("a", a);
        Watch("b", b);
        var fixture = Snapshot(a);
        Assert.Contains(fixture.Keys, k => k.StartsWith("block Kit member 0 SubD", StringComparison.Ordinal));
        Assert.Contains(fixture.Keys, k => k.StartsWith("block Bay member 1 Mesh", StringComparison.Ordinal));
        Assert.Equal("fire=R60", fixture["block Bay user text"]);
        Assert.Equal("Project=Tower", fixture["document text"]);
        Assert.Contains(a.Materials, x => x.Name == "Steel");
        Assert.Contains(a.Linetypes, x => x.Name == "Dash");

        void Review(DModel x, DModel y)
        {
            var run = new DiffRun(ModelDiff.Flag(RhinoDiff.Match(x.Snapshot, y.Snapshot)), x.Snapshot, y.Snapshot);
            var review = Core.Review.Build(run, []);
            foreach (var item in DiffScene.Build(run, ghost: true, null)) _ = DiffScene.Outline(item);
            foreach (var row in review.Groups.SelectMany(g => g.Rows))
                foreach (var item in DiffScene.Of(run, row.Objects, DiffScene.Status.Modified, ghost: true, null)) _ = DiffScene.Outline(item);
        }
        void Fingerprints(DModel m)
        {
            _ = m.FingerprintFor(8);
            _ = m.FingerprintFor(7);
            _ = m.LossesFor(8);
            _ = m.LossesFor(7);
        }
        // Write Model: the fingerprints, the losses (the audit) and the review against the file on disk; nothing written.
        Fingerprints(a);
        Fingerprints(b);
        Check("fingerprints and losses");
        string disk = Path.Combine(folder, "b.3dm");
        _ = ModelFingerprint.OfFile(disk);
        var onDisk = ModelReader.FromFile(disk);
        Watch("the file on disk", onDisk);
        Review(onDisk, a);
        Check("Write Model's review");
        // Merge (identical same-named blocks deduplicated), Split and Filter, each result watched before anything reads it.
        var merges = new[] { ModelMerge.Merge([a, b], []), ModelMerge.Merge([a, b], ["{File}::"]) };
        Watch("the merge", merges[0].Model);
        Watch("the prefixed merge", merges[1].Model);
        Check("Merge");
        foreach (var merged in merges)
        {
            // The second file's Bay instances point at the first's identical definition: the clean one loses nothing (Sol's
            // third review, blocker 2: a getter attached an empty dictionary to it, and the check said plug-in data was
            // lost), and the tagged one keeps its dictionary.
            Assert.Contains(merged.Report, l => l.Contains("identical: merged", StringComparison.Ordinal));
            Assert.DoesNotContain(merged.Report.Concat(merged.Model.LossesFor(8)), l => l.Contains("plug-in user data", StringComparison.Ordinal));
            Assert.Contains(merged.Model.Objects, o => o.Shared is InstanceReferenceGeometry i && ModelFingerprint.DictionaryOf(i)?.GetString("zone") == "b");
        }
        Check("the merges' losses");
        var split = ModelSplit.Split(a, SplitRules.ByTopLevel());
        for (int k = 0; k < split.Models.Count; k++) Watch($"split part {split.Names[k]}", split.Models[k]);
        Check("Split");
        var filtered = ModelFilter.Layers(a, new LayerPatterns(["Kinds", "Kinds::*"]));
        Watch("the filter", filtered);
        Check("Filter");
        // 0.3.0-beta.5: Filter Model by picked objects (a block instance among them), and Nest Layers on a whole and on the picks.
        var picks = a.Objects.Where(o => o.Shared is InstanceReferenceGeometry).Take(1).Concat(a.Objects.Where(o => o.Shared is not InstanceReferenceGeometry).Take(4)).Select(o => o.Id).ToList();
        var picked = ModelFilter.Objects(a, picks, new LayerPatterns([]));
        Assert.Equal(5, picked.Objects.Count);
        Assert.NotEmpty(picked.Blocks);
        Watch("the picked filter", picked);
        Check("Filter by objects");
        var nests = new[] { ModelMerge.Nest(a, "Issue-A", new LayerPatterns([])), ModelMerge.Nest(picked, "{File}::Issue", new LayerPatterns(["Kinds"])) };
        Watch("the nest", nests[0].Model);
        Watch("the nested picks", nests[1].Model);
        Check("Nest Layers");
        foreach (var m in nests.Select(r => r.Model).Append(picked)) Fingerprints(m);
        Check("the picked filter's and the nests' fingerprints and losses");
        Assert.True(Tally(nests[0].Model, [a]).Result.Pass);
        Review(a, nests[0].Model);
        Review(picked, nests[1].Model);
        Check("the nests' tally, reviews and drawing");
        foreach (var m in merges.Select(r => r.Model).Concat(split.Models).Append(filtered)) Fingerprints(m);
        Check("the results' fingerprints and losses");
        foreach (var merged in merges)
        {
            var tally = Tally(merged.Model, [a, b]);
            Assert.True(tally.Result.Pass, string.Join("; ", tally.Result.Why));
            Check("a merge's tally");
            Review(a, merged.Model);
            Check("a review of a merge and its drawing");
        }
        Assert.True(Tally(a, split.Models).Result.Pass);
        Check("the split's tally");
        Review(a, b);
        Review(a, filtered);
        Check("the reviews and their drawing");
    });

    /// <summary>
    /// Sol's third review of PR #16, should-fix 3: a block member's private copy is the entry's own, made once, so a split
    /// part, a filter and a merge holding the entry share it with the whole (ten retained snapshots made ten copies).
    /// Should-fix 4: a tally's provenance matches a wired part to the merge's input by reference, so an input nobody wired
    /// never has its snapshot built.
    /// </summary>
    [RhinoFact]
    public void SnapshotsShareEachEntrysCopyAndATallyBuildsOnlyWhatItIsGiven() => host.Run(() =>
    {
        var (a, b) = Templates(Folder("shared-copies"));
        // The tally first, while no snapshot is taken: only the second input is wired.
        var merged = ModelMerge.Merge([a, b], []).Model;
        Assert.False(a.HasSnapshot);
        var tally = TallyRun.Run(merged.Snapshot, [("b", b.Snapshot, (DModel?)b)], merged);
        Assert.True(tally.Result.Parts[0].ByProvenance);
        Assert.False(a.HasSnapshot); // a was merged but not wired: nothing needed its snapshot
        var kit = a.Blocks.Single(d => d.Name == "Kit").Id;
        var part = ModelSplit.Split(a, SplitRules.ByTopLevel()).Models.Single(p => p.Blocks.Any(d => d.Id == kit));
        var filtered = ModelFilter.Layers(a, new LayerPatterns(["Kinds"]));
        var members = a.Snapshot.DefinitionGeometry(kit);
        Assert.Equal(4, members.Count);
        foreach (var other in new[] { part, filtered })
            Assert.All(other.Snapshot.DefinitionGeometry(kit).Zip(members), z => Assert.Same(z.Second, z.First));
    });

    /// <summary>
    /// Sol's fourth review of PR #16, should-fix 1: a whole and a filter of it build their snapshots at once, on two
    /// threads. Each shared entry measures its copy once, under its lock, never twice at the same time (both threads
    /// missed the cache and measured the same native geometry before). Repeated, with fresh Models, to give the race room.
    /// </summary>
    [RhinoFact]
    public void TwoSnapshotsBuiltAtOnceMeasureEachEntryOnce() => host.Run(() =>
    {
        string folder = Folder("concurrent");
        for (int round = 0; round < 5; round++)
        {
            var whole = Building(folder, levels: 3);
            var filtered = ModelFilter.Layers(whole, new LayerPatterns(["L*", "L*::*", "Site", "Grid", "Blocks"]));
            using var start = new Barrier(2);
            var builds = new[] { whole, filtered }.Select(m => Task.Run(() =>
            {
                start.SignalAndWait();
                return m.Snapshot;
            })).ToArray();
            Task.WaitAll(builds);
            var twice = whole.Objects.Where(o => o.SnapshotRuns != 1).ToList();
            Assert.True(twice.Count == 0, $"round {round}: {twice.Count} of {whole.Objects.Count} entries measured {string.Join(", ", twice.Take(3).Select(o => o.SnapshotRuns))} times");
            Assert.True(filtered.Objects.Count > 500, $"{filtered.Objects.Count} objects in the filter");
        }
    });

    /// <summary>
    /// Two Models from one template (a.3dm, and b.3dm 50 mm higher): a material and a linetype a curve uses, a named view,
    /// document user text, every geometry kind, an open terrain mesh, a point
    /// tagged with user strings and dictionaries on its geometry and attributes, a block "Kit" holding SubD, an open mesh, a
    /// Brep and a text, and a clean block "Bay" (no user data) with a clean instance and one tagged with a user dictionary on
    /// its geometry and attributes.
    /// The two files' definitions are identical, so Merge keeps the first and points the second's instances at it.
    /// </summary>
    private static (DModel A, DModel B) Templates(string folder)
    {
        Mesh Terrain(double dz)
        {
            var terrain = Mesh.CreateFromPlane(Plane.WorldXY, new Interval(0, 60000), new Interval(0, 40000), 30, 20);
            for (int i = 0; i < terrain.Vertices.Count; i++)
            {
                var p = terrain.Vertices.Point3dAt(i);
                terrain.Vertices.SetVertex(i, p.X, p.Y, dz + 300 * Math.Sin(p.X / 9000) * Math.Cos(p.Y / 7000));
            }
            return terrain;
        }
        SubD Box() => SubD.CreateFromMesh(Mesh.CreateFromBox(new BoundingBox(new Point3d(0, 0, 0), new Point3d(500, 500, 500)), 1, 1, 1));
        void Template(File3dm f, string who, double dz)
        {
            Model.Setup(f);
            int kinds = Model.Layer(f, "Kinds"), site = Model.Layer(f, "Site"), members = Model.Layer(f, "Blocks");
            Samples.AddAll(f, kinds);
            // Tables and document data: a material and a linetype a curve uses, a named view, document user text.
            f.AllMaterials.Add(new Material { Name = "Steel", Shine = 0.4 });
            var dash = new Linetype { Name = "Dash" };
            dash.AppendSegment(5, true);
            dash.AppendSegment(2, false);
            f.AllLinetypes.Add(dash);
            var styled = Model.Attr(site, "styled");
            styled.MaterialIndex = f.AllMaterials.Count - 1;
            styled.MaterialSource = ObjectMaterialSource.MaterialFromObject;
            styled.LinetypeIndex = f.AllLinetypes.Count - 1;
            styled.LinetypeSource = ObjectLinetypeSource.LinetypeFromObject;
            f.Objects.AddCurve(new LineCurve(new Point3d(0, 0, dz), new Point3d(3000, 0, dz)), styled);
            var view = new ViewInfo { Name = "Entrance" };
            view.Viewport.SetCameraLocation(new Point3d(10000, -5000, 2000 + dz));
            f.AllNamedViews.Add(view);
            f.Strings.SetString("Project", "Tower");
            Model.Add(f, Terrain(dz), site, "terrain", "Terrain");
            var tagged = new Point(new Point3d(0, 0, dz));
            tagged.SetUserString("status", "issued");
            tagged.UserDictionary.Set("weight", 5);
            var attributes = Model.Attr(site, "tagged");
            attributes.UserDictionary.Set("cost", 12.5);
            f.Objects.Add(tagged, attributes);
            var member = new ObjectAttributes { LayerIndex = members };
            int kit = Model.Block(f, "Kit", [Box(), Terrain(0), Brep.CreateFromBox(new BoundingBox(Point3d.Origin, new Point3d(400, 400, 400))),
                TextEntity.Create("Kit", Plane.WorldXY, new DimensionStyle(), false, 0, 0)], [member, member, member, member]);
            int bay = Model.Block(f, "Bay", [Box(), Terrain(0), Brep.CreateFromBox(new BoundingBox(Point3d.Origin, new Point3d(600, 600, 600)))], [member, member, member]);
            f.AllInstanceDefinitions.FindName("Bay")!.SetUserString("fire", "R60"); // the definition's own user text
            f.Objects.AddInstanceObject(kit, Transform.Translation(9000, 0, dz), Model.Attr(kinds, "kit"));
            var clean = new ObjectAttributes { LayerIndex = kinds };
            f.Objects.AddInstanceObject(bay, Transform.Translation(12000, 0, dz), clean);
            var placed = Model.Attr(kinds, "bay");
            placed.UserDictionary.Set("zone", who);
            var id = f.Objects.AddInstanceObject(bay, Transform.Translation(15000, 0, dz), placed);
            f.Objects.FindId(id).Geometry.UserDictionary.Set("zone", who); // on the instance itself too
        }
        return (Read(folder, "a.3dm", f => Template(f, "a", 0)), Read(folder, "b.3dm", f => Template(f, "b", 50)));
    }

    /// <summary>
    /// Sol's review of PR #16, item 5: a mesh caches whether it is manifold and its solid orientation, and serialises both,
    /// as it does whether it is closed. Asking a shared mesh either after its Model's fingerprint was taken must not make
    /// the written file differ from it: open and closed meshes, versions 7 and 8.
    /// </summary>
    [RhinoTheory]
    [InlineData(8)]
    [InlineData(7)]
    public void AMeshAskedWhetherItIsManifoldOrHowItIsOrientedFingerprintsAsBefore(int version) => host.Run(() =>
    {
        string folder = Folder("mesh-caches");
        var meshes = new (string Name, Func<Mesh> Make)[]
        {
            ("open", () => Mesh.CreateFromPlane(Plane.WorldXY, new Interval(0, 6000), new Interval(0, 4000), 6, 4)),
            ("closed", () => Mesh.CreateFromBox(new BoundingBox(new Point3d(0, 0, 0), new Point3d(600, 600, 600)), 2, 2, 2)),
        };
        foreach (var (name, make) in meshes)
            foreach (var (query, ask) in new (string, Action<Mesh>)[] { ("manifold", m => m.IsManifold()), ("topological manifold", m => m.IsManifold(true, out _, out _)), ("orientation", m => m.SolidOrientation()) })
            {
                var model = Read(folder, $"{name}-{query.Replace(' ', '-')}.3dm", f =>
                {
                    Model.Setup(f);
                    Model.Add(f, make(), Model.Layer(f, "Meshes"), name);
                });
                var before = model.FingerprintFor(version);
                ask((Mesh)model.Objects.Single().Shared);
                string path = Path.Combine(folder, $"{name}-{query.Replace(' ', '-')}-out.3dm");
                ModelWriter.Write(model, path, version);
                Assert.True(before.Value == ModelFingerprint.OfFile(path).Value, $"{name} mesh asked its {query} (v{version}): the written file differs from the fingerprint");
            }
    });

    /// <summary>
    /// Fidelity: a merge carries everything the base carries (named views and construction planes merged, renamed when they
    /// differ), and lists as lost what it can't (another model's lights and notes): nothing is dropped silently.
    /// </summary>
    [RhinoFact]
    public void AMergeCarriesTheTablesOrListsTheirLoss() => host.Run(() =>
    {
        string folder = Folder("fidelity");
        var a = Read(folder, "rich.3dm", f => RichModel.Build(f, subd: false));
        var b = Read(folder, "other.3dm", f =>
        {
            RichModel.Build(f, subd: false);
            f.AllNamedConstructionPlanes.Add(new ConstructionPlane { Name = "Level 3", Plane = new Plane(new Point3d(0, 0, 12000), Vector3d.ZAxis) });
            f.Notes = new File3dmNotes { Notes = "Other notes" };
            f.Objects.AddPoint(new Point3d(1, 2, 3)); // nothing else is new, but everything else collides with the base
        });
        var merged = ModelMerge.Merge([a, b], ["{File}::"]);
        foreach (var l in merged.Report) output.WriteLine("report: " + l);
        var m = merged.Model;
        foreach (var l in m.Losses) output.WriteLine("loss: " + l);
        Assert.Contains(merged.Warnings, w => w.StartsWith("Named construction plane 'Level 3' in other.3dm differs", StringComparison.Ordinal));
        Assert.Contains(m.Losses, l => l == "other.3dm's notes aren't carried: the base's are");
        // Every loss is the base's own, or names the other model.
        // (Text is the writer's own loss, counted over the merged model.)
        Assert.All(m.Losses, l => Assert.True(a.Losses.Contains(l) || l.Contains("other.3dm", StringComparison.Ordinal) || l.Contains("text object", StringComparison.Ordinal), l));
        string target = Path.Combine(folder, "merged.3dm");
        ModelWriter.Write(m, target, 8);
        Assert.Equal(m.FingerprintFor(8).Value, ModelFingerprint.OfFile(target).Value);
        using var back = File3dm.Read(target);
        Assert.Equal(["Level 3", "Level 3 (other)"], back.AllNamedConstructionPlanes.Select(c => c.Name).Order());
    });

    // ---- Sol's review of PR #13 (9eff4dc): each test is Sol's repro, revert-checked. ----

    /// <summary>Two parts from one template, as in <see cref="CollidingIdsAreReassignedDeterministically"/>.</summary>
    private static (DModel One, DModel Two) Template(string folder, Action<File3dm, string>? also = null)
    {
        void Make(File3dm f, string who, double x)
        {
            Model.Setup(f);
            int walls = Model.Layer(f, "Walls");
            var a = Model.Attr(walls, "wall");
            a.ObjectId = Model.NameGuid("template-wall");
            f.Objects.AddCurve(new LineCurve(new Point3d(x, 0, 0), new Point3d(x + 4000, 0, 0)), a);
            also?.Invoke(f, who);
        }
        return (Read(folder, "one.3dm", f => Make(f, "one", 0)), Read(folder, "two.3dm", f => Make(f, "two", 10000)));
    }

    /// <summary>
    /// Item 1, with provenance: a Split part whose slabs all moved to another layer the part already has (L00::Structure,
    /// their parent, empty) is changed, not passed: v3b's first head let a membership vote re-map that layer onto Slabs,
    /// since every object on it came from there.
    /// </summary>
    [RhinoFact]
    public void ReviewAMoveToAnExistingLayerFailsTheTally() => host.Run(() =>
    {
        var whole = Building(Folder("review-move"), levels: 2);
        var parts = ModelSplit.Split(whole, Rule("A")).Models.ToList();
        var l00 = parts.Single(p => p.Name == "L00");
        var paths = ModelFilter.Paths(l00);
        int structure = l00.Layers.Single(l => paths[l.Index] == "L00::Structure").Index;
        var slabs = l00.Objects.Where(o => paths[o.SharedAttributes.LayerIndex] == "L00::Structure::Slabs").ToList();
        Assert.Equal(4, slabs.Count);
        var edit = l00.Edit();
        foreach (var slab in slabs)
        {
            var attributes = slab.Attributes;
            attributes.LayerIndex = structure;
            edit.Objects[edit.Objects.IndexOf(slab)] = new ObjectEntry(slab.Id, slab.Geometry, attributes);
        }
        parts[parts.IndexOf(l00)] = edit.Build();
        var tally = Tally(whole, parts).Result;
        Assert.All(tally.Parts, p => Assert.True(p.ByProvenance));
        Assert.False(tally.Pass);
        Assert.Equal(slabs.Select(x => x.Id).Order(), tally.Changed.Select(c => c.Whole!.Value).Order());
        Assert.All(tally.Changed, c => Assert.Equal(PropertyKind.Layer, c.Change!.Change!.Property));
        var matched = Matched(whole, parts).Result; // and without provenance
        Assert.Equal(slabs.Select(x => x.Id).Order(), matched.Changed.Select(c => c.Whole!.Value).Order());
    });

    /// <summary>
    /// Item 2: with Merge's recorded reassignments a template merge tallies against its inputs; the same merge written and
    /// read back has no provenance, and the shared GUID points one way while the geometry points another: ambiguous, a fail.
    /// </summary>
    [RhinoFact]
    public void ReviewAGuidGeometryConflictIsAmbiguousWithoutProvenance() => host.Run(() =>
    {
        string folder = Folder("review-ambiguous");
        var (one, two) = Template(folder);
        var merged = ModelMerge.Merge([one, two], []).Model;
        var proven = Tally(merged, [one, two]).Result;
        Assert.True(proven.Pass, string.Join("; ", proven.Why));
        Assert.All(proven.Parts, p => Assert.True(p.ByProvenance));
        string path = Path.Combine(folder, "merged.3dm");
        ModelWriter.Write(merged, path, 8);
        var reread = ModelReader.FromFile(path);
        var matched = Tally(reread, [ModelReader.FromFile(Path.Combine(folder, "one.3dm")), ModelReader.FromFile(Path.Combine(folder, "two.3dm"))]).Result;
        Assert.All(matched.Parts, p => Assert.False(p.ByProvenance));
        Assert.False(matched.Pass);
        Assert.NotEmpty(matched.Ambiguous);
    });

    /// <summary>
    /// Item 4: a custom hatch pattern replaced at the same index is a change. A pattern read from a file reports Index -1,
    /// so v3b's first head keyed every pattern at -1 and a hatch's hash never saw its pattern.
    /// </summary>
    [RhinoFact]
    public void ReviewAHatchPatternReplacedAtItsIndexIsAChange() => host.Run(() =>
    {
        string folder = Folder("review-hatch");
        DModel Make(string name, HatchPattern custom) => Read(folder, name, f =>
        {
            Model.Setup(f); // Solid, at 0
            custom.Name = "Custom";
            f.AllHatchPatterns.Add(custom); // at 1
            int layer = Model.Layer(f, "Hatches");
            var attributes = Model.Attr(layer, "hatch");
            attributes.ObjectId = Model.NameGuid("hatch"); // one object in both files
            Model.Add(f, Hatch.Create(new ArcCurve(new Circle(Point3d.Origin, 500)), 1, 0, 1, Model.Tolerance)[0], attributes);
        });
        var a = Make("a.3dm", new HatchPattern(HatchPattern.Defaults.Hatch1));
        var b = Make("b.3dm", new HatchPattern(HatchPattern.Defaults.Grid));
        Assert.Equal([0, 1], a.HatchPatternIndices);
        var diff = RhinoDiff.Diff(a.Snapshot, b.Snapshot);
        Assert.NotEmpty(diff.ChangeSets);
        var tally = Matched(a, [b]).Result;
        Assert.False(tally.Pass);
        Assert.Single(tally.Changed);
        // The writer follows the index map: a Model whose pattern index has a gap (a document's, after a delete) writes its
        // hatch pointing at that pattern's place in the new file.
        var edit = a.Edit();
        edit.HatchIndices[1] = 5;
        var hatch = a.Objects.Single(o => o.Shared is Hatch);
        var h = (Hatch)hatch.Geometry;
        h.PatternIndex = 5;
        edit.Objects[edit.Objects.IndexOf(hatch)] = new ObjectEntry(hatch.Id, h, hatch.Attributes);
        var gapped = edit.Build();
        string path = Path.Combine(folder, "gapped.3dm");
        ModelWriter.Write(gapped, path, 8);
        using var back = File3dm.Read(path);
        var written = (Hatch)back.Objects.Single(o => o.Geometry is Hatch).Geometry;
        Assert.Equal("Custom", back.AllHatchPatterns.ElementAt(written.PatternIndex).Name);
        Assert.Empty(RhinoDiff.Diff(a.Snapshot, gapped.Snapshot).ChangeSets);
    });

    /// <summary>
    /// Round 3 (coordinator decision): a definition on another grid or in other units passes only when its members are
    /// byte for byte the same; otherwise the tally fails, as changed or "can't verify block X". Sol's three repros, each a
    /// part saved at another tolerance or in other units: a member moved 0.98 mm; a nested placement scaled ×1000 with the
    /// part in metres; two members' layers swapped inside a nested definition. And the same block, unchanged, passes, on the
    /// same grid and (byte for byte) on another.
    /// </summary>
    [RhinoFact]
    public void ReviewABlockOnAnotherGridOrUnitPassesOnlyByteForByte() => host.Run(() =>
    {
        string folder = Folder("review-block-grid");
        DModel Make(string name, double tolerance, double offset = 0, global::Rhino.UnitSystem units = global::Rhino.UnitSystem.Millimeters,
            double nestedScale = 1, bool swapLayers = false, bool reverseLayers = false) => Read(folder, name, f =>
        {
            Model.Setup(f);
            f.Settings.ModelUnitSystem = units;
            f.Settings.ModelAbsoluteTolerance = tolerance;
            int red, blue;
            if (reverseLayers) (blue, red) = (Model.Layer(f, "Blue"), Model.Layer(f, "Red"));
            else (red, blue) = (Model.Layer(f, "Red"), Model.Layer(f, "Blue"));
            var leaf = Brep.CreateFromBox(new BoundingBox(new Point3d(offset, 0, 0), new Point3d(offset + 400, 50, 2000)));
            var frame = new LineCurve(new Point3d(0, 0, 0), new Point3d(0, 0, 2000));
            f.AllInstanceDefinitions.Add("Handle", "", Point3d.Origin, [leaf, frame],
                [Model.Attr(swapLayers ? blue : red, "leaf"), Model.Attr(swapLayers ? red : blue, "frame")]);
            f.AllInstanceDefinitions.FindName("Handle")!.Id = Model.NameGuid("handle"); // one model's definitions, as a split's or a write's
            var nested = new InstanceReferenceGeometry(Model.NameGuid("handle"), Transform.Scale(Point3d.Origin, nestedScale));
            int door = f.AllInstanceDefinitions.Add("Door", "", Point3d.Origin, [nested], [Model.Attr(red, "nested")]);
            f.AllInstanceDefinitions.FindName("Door")!.Id = Model.NameGuid("door-definition");
            var attributes = Model.Attr(red, "door");
            attributes.ObjectId = Model.NameGuid("door");
            f.Objects.AddInstanceObject(door, Transform.Translation(1000, 0, 0), attributes);
        });
        var whole = Make("whole.3dm", 0.01);
        static bool Fails(TallyResult t) =>
            !t.Pass && (t.Changed.Count > 0 || t.Ambiguous.Any(i => i.Detail!.Contains("can't verify block", StringComparison.Ordinal)));

        // Unchanged: passes on the same grid and units, and on another grid when the members are byte for byte the same.
        var twin = Make("twin.3dm", 0.01);
        Assert.True(Matched(whole, [twin]).Result.Pass);
        var fine = Make("fine.3dm", 0.001);
        Assert.False(RhinoDiff.Diff(whole.Snapshot, fine.Snapshot).Header.HashGridsMatch);
        var unchanged = Matched(whole, [fine]).Result;
        Assert.True(unchanged.Pass, string.Join("; ", unchanged.Why));

        // A member moved 0.98 mm in a part on a finer grid.
        var moved = Matched(whole, [Make("moved.3dm", 0.001, offset: 0.98)]).Result;
        Assert.True(Fails(moved), string.Join("; ", moved.Why));
        // The part in metres, the nested placement scaled ×1000.
        var metres = Matched(whole, [Make("metres.3dm", 0.00001, units: global::Rhino.UnitSystem.Meters, nestedScale: 1000)]).Result;
        Assert.True(Fails(metres), string.Join("; ", metres.Why));
        // Two members' layers swapped inside the nested definition, on a finer grid.
        var swapped = Matched(whole, [Make("swapped.3dm", 0.001, swapLayers: true)]).Result;
        Assert.True(Fails(swapped), string.Join("; ", swapped.Why));
        // Sol's round 4 repro: the swap with the two layers' order reversed in the part's table, so each member's layer index
        // is what it was. Layer references are resolved, never compared as bytes: it fails; the reordering alone passes.
        var hidden = Matched(whole, [Make("hidden.3dm", 0.001, swapLayers: true, reverseLayers: true)]).Result;
        Assert.True(Fails(hidden), string.Join("; ", hidden.Why));
        var reordered = Matched(whole, [Make("reordered.3dm", 0.001, reverseLayers: true)]).Result;
        Assert.True(reordered.Pass, string.Join("; ", reordered.Why));
    });

    /// <summary>
    /// Sol's review round 2, item 4: two same-named definitions with the same members, one with a user dictionary on the
    /// definition itself, merged as one and the dictionary was lost. Definitions are compared whole now: the later one is
    /// renamed and reported; two that agree still merge; and what the writer can't keep of a definition is listed.
    /// </summary>
    [RhinoFact]
    public void ReviewDefinitionsDifferingInTheirOwnUserDataAreRenamed() => host.Run(() =>
    {
        string folder = Folder("review-block-data");
        DModel Make(string name, string? rating) => Read(folder, name, f =>
        {
            Model.Setup(f);
            int layer = Model.Layer(f, "Blocks");
            var leaf = Brep.CreateFromBox(new BoundingBox(new Point3d(0, 0, 0), new Point3d(400, 50, 2000)));
            int def = f.AllInstanceDefinitions.Add("Door", "a door", Point3d.Origin, [leaf], [Model.Attr(layer, "leaf")]);
            if (rating is not null) f.AllInstanceDefinitions.FindName("Door").UserDictionary.Set("fire-rating", rating);
            f.Objects.AddInstanceObject(def, Transform.Translation(1000, 0, 0), Model.Attr(layer, "door"));
        });
        var first = Make("first.3dm", null);
        var second = Make("second.3dm", null);
        var plain = ModelMerge.Merge([first, second], []);
        Assert.Single(plain.Model.Blocks); // the same definition: merged
        Assert.DoesNotContain(plain.Report, l => l.Contains("Door (second)", StringComparison.Ordinal));

        var tagged = Make("tagged.3dm", "FD30");
        Assert.Equal("FD30", tagged.Blocks.Single().Definition!.UserDictionary.GetString("fire-rating"));
        var merged = ModelMerge.Merge([first, tagged], []);
        Assert.Equal(["Door", "Door (tagged)"], merged.Model.Blocks.Select(b => b.Name).Order(StringComparer.Ordinal));
        Assert.Contains(merged.Report, l => l.Contains("Door (tagged)", StringComparison.Ordinal));
        Assert.Equal("FD30", merged.Model.Blocks.Single(b => b.Name == "Door (tagged)").Definition!.UserDictionary.GetString("fire-rating"));
        // The writer carries a definition's user dictionary, so nothing is lost; the audit would list what it couldn't carry.
        foreach (string loss in merged.Model.Losses) output.WriteLine("loss: " + loss);
        Assert.DoesNotContain(merged.Model.Losses, l => l.Contains("'Door (tagged)'", StringComparison.Ordinal));
        string path = Path.Combine(folder, "merged.3dm");
        ModelWriter.Write(merged.Model, path, 8);
        using var back = File3dm.Read(path);
        Assert.Equal("FD30", back.AllInstanceDefinitions.FindName("Door (tagged)").UserDictionary.GetString("fire-rating"));
    });

    /// <summary>
    /// Sol's review round 5, items 1 and 2: across grids, a member hatch's built-in pattern changed from Solid (-1) to
    /// Hatch1 (-2), or a member's system linetype from Continuous (-1) to ByParent (-3), passed: each resolved to one
    /// placeholder. Special indices are identities now, compared as themselves; and an index that resolves to nothing (a
    /// material index past the table) can't be verified. The unedited part still passes.
    /// </summary>
    [RhinoFact]
    public void ReviewSpecialAndUnresolvedMemberReferencesFailAcrossGrids() => host.Run(() =>
    {
        string folder = Folder("review-special-refs");
        DModel Make(string name, double tolerance) => Read(folder, name, f =>
        {
            Model.Setup(f);
            f.Settings.ModelAbsoluteTolerance = tolerance;
            int layer = Model.Layer(f, "Blocks");
            var hatch = Hatch.Create(new PolylineCurve([new Point3d(0, 0, 0), new Point3d(500, 0, 0), new Point3d(500, 500, 0), new Point3d(0, 500, 0), new Point3d(0, 0, 0)]),
                -1, 0, 1, 0.001)[0];
            var edge = new LineCurve(Point3d.Origin, new Point3d(500, 0, 0));
            int plate = f.AllInstanceDefinitions.Add("Plate", "", Point3d.Origin, [hatch, edge], [Model.Attr(layer, "hatch"), Model.Attr(layer, "edge")]);
            f.AllInstanceDefinitions.FindName("Plate")!.Id = Model.NameGuid("plate");
            var attributes = Model.Attr(layer, "plate");
            attributes.ObjectId = Model.NameGuid("plate-instance");
            f.Objects.AddInstanceObject(plate, Transform.Identity, attributes);
        });
        var whole = Make("whole.3dm", 0.01);
        var part = Make("part.3dm", 0.001);
        Assert.False(RhinoDiff.Diff(whole.Snapshot, part.Snapshot).Header.HashGridsMatch);
        Assert.True(Matched(whole, [part]).Result.Pass, "the unedited part passes");
        DModel Edited(Func<ObjectEntry, ObjectEntry> edit)
        {
            var e = part.Edit();
            var plate = e.Blocks.Single();
            e.Blocks[0] = plate with { Members = [.. plate.Members.Select(edit)] };
            return e.Build();
        }
        int wholePattern = ((Hatch)whole.Blocks.Single().Members.Select(m => m.Shared).OfType<Hatch>().Single()).PatternIndex;
        var hatch1 = Edited(m =>
        {
            if (m.Shared is not Hatch h) return m;
            var c = (Hatch)h.Duplicate();
            c.PatternIndex = wholePattern == -2 ? -1 : -2; // another built-in pattern than the whole's
            return new ObjectEntry(m.Id, c, m.Attributes);
        });
        Assert.False(Matched(whole, [hatch1]).Result.Pass, "another built-in hatch pattern");
        ObjectEntry WithAttributes(ObjectEntry m, Action<ObjectAttributes> set)
        {
            if (m.Shared is not LineCurve) return m;
            var a = m.Attributes;
            set(a);
            return new ObjectEntry(m.Id, m.Geometry, a);
        }
        int wholeLinetype = whole.Blocks.Single().Members.Single(m => m.Shared is LineCurve).SharedAttributes.LinetypeIndex;
        var byParent = Edited(m => WithAttributes(m, a => a.LinetypeIndex = wholeLinetype == -3 ? -1 : -3));
        Assert.False(Matched(whole, [byParent]).Result.Pass, "another system linetype");
        var unresolved = Edited(m => WithAttributes(m, a => a.MaterialIndex = 99));
        var t = Matched(whole, [unresolved]).Result;
        Assert.False(t.Pass, "an unresolved material index");
        Assert.Contains(t.Ambiguous, i => i.Detail!.Contains("can't verify block Plate", StringComparison.Ordinal));
    });

    /// <summary>
    /// Sol's review round 6, item 1: a block holds a clipping plane whose participation list stores one layer index, Red's in
    /// the whole and, its layer table reordered, Blue's in the part saved at a finer tolerance. Participation was checked
    /// after the member was normalised into a Brep, which has none, so it passed. It is checked on the member as read now:
    /// such a definition can't be verified across grids, and the tally fails.
    /// </summary>
    [RhinoFact]
    public void ReviewAClippingPlanesParticipationInABlockIsNeverVerifiedAcrossGrids() => host.Run(() =>
    {
        string folder = Folder("review-clip-participation");
        DModel Make(string name, double tolerance, bool reverse) => Read(folder, name, f =>
        {
            Model.Setup(f);
            f.Settings.ModelAbsoluteTolerance = tolerance;
            int red, blue;
            if (reverse) (blue, red) = (Model.Layer(f, "Blue"), Model.Layer(f, "Red"));
            else (red, blue) = (Model.Layer(f, "Red"), Model.Layer(f, "Blue"));
            var clip = new ClippingPlaneSurface(Plane.WorldXY);
            clip.SetClipParticipation([], [Math.Min(red, blue)], false); // the same stored index: Red in the whole, Blue in the part
            clip.ParticipationListsEnabled = true;
            int section = f.AllInstanceDefinitions.Add("Section", "", Point3d.Origin, [clip, new LineCurve(Point3d.Origin, new Point3d(100, 0, 0))],
                [Model.Attr(red, "clip"), Model.Attr(red, "line")]);
            f.AllInstanceDefinitions.FindName("Section")!.Id = Model.NameGuid("section");
            var attributes = Model.Attr(red, "section");
            attributes.ObjectId = Model.NameGuid("section-instance");
            f.Objects.AddInstanceObject(section, Transform.Identity, attributes);
        });
        var whole = Make("whole.3dm", 0.01, reverse: false);
        var part = Make("part.3dm", 0.001, reverse: true);
        var clipped = whole.Blocks.Single().Members.Select(m => m.Shared).OfType<ClippingPlaneSurface>().Single();
        Assert.NotNull(References.Participation(clipped)); // the repro's premise: the participation list survives the file
        var t = Matched(whole, [part]).Result;
        Assert.False(t.Pass);
        Assert.Contains(t.Ambiguous, i => i.Detail!.Contains("can't verify block Section", StringComparison.Ordinal));
    });

    /// <summary>
    /// Sol's review round 6, item 2: a block member text's parent style changes its font from Arial to Courier New, same id
    /// and name, in a part saved at a finer tolerance. The font was read from the annotation alone, without its style, and
    /// it passed. The effective style is resolved now (the parent from the model's own table, the annotation's overrides on
    /// top), its font and its whole content compared: the font fails, and so does any other property the text inherits (a
    /// gap, a height); the unedited part passes.
    /// </summary>
    [RhinoFact]
    public void ReviewAMembersInheritedStyleIsComparedAcrossGrids() => host.Run(() =>
    {
        string folder = Folder("review-inherited-font");
        var whole = Read(folder, "whole.3dm", f =>
        {
            Model.Setup(f);
            int layer = Model.Layer(f, "Notes");
            var text = TextEntity.Create("Gate", Plane.WorldXY, new DimensionStyle(), false, 0, 0);
            int sign = f.AllInstanceDefinitions.Add("Sign", "", Point3d.Origin, [text], [Model.Attr(layer, "text")]);
            var attributes = Model.Attr(layer, "sign");
            attributes.ObjectId = Model.NameGuid("sign-instance");
            f.Objects.AddInstanceObject(sign, Transform.Identity, attributes);
        });
        var member = (TextEntity)whole.Blocks.Single().Members.Single().Shared;
        int k = whole.DimStyles.ToList().FindIndex(d => d.Id == member.DimensionStyleId);
        Assert.True(k >= 0);
        DModel Part(Action<DimensionStyle>? change)
        {
            var edit = whole.Edit();
            edit.Settings = whole.Settings with { AbsoluteTolerance = 0.001 };
            if (change is not null)
            {
                var style = edit.DimStyles[k].Duplicate(); // the same id and name
                change(style);
                edit.DimStyles[k] = style;
            }
            return edit.Build();
        }
        Assert.False(RhinoDiff.Diff(whole.Snapshot, Part(null).Snapshot).Header.HashGridsMatch);
        Assert.True(Matched(whole, [Part(null)]).Result.Pass, "the unedited part passes");
        Assert.NotEqual("Courier New", whole.DimStyles[k].Font.FamilyName);
        var courier = Matched(whole, [Part(s => s.Font = global::Rhino.DocObjects.Font.FromQuartetProperties("Courier New", false, false))]).Result;
        Assert.False(courier.Pass, "the parent style's font");
        Assert.Contains(courier.Ambiguous, i => i.Detail!.Contains("can't verify block Sign", StringComparison.Ordinal));
        Assert.False(Matched(whole, [Part(s => s.TextGap *= 2)]).Result.Pass, "the parent style's text gap");
        Assert.False(Matched(whole, [Part(s => s.TextHeight *= 2)]).Result.Pass, "the parent style's text height");
    });

    /// <summary>
    /// Sol's review round 3, item 1: each definition's user dictionary holds its own GUID. Setting one definition's id aside
    /// by replacing its bytes everywhere made the two dictionaries look alike, and they merged. Only the id field the layout
    /// puts the id in is set aside now: the dictionaries differ, so the later one is renamed. Two definitions with the same
    /// dictionary still merge.
    /// </summary>
    [RhinoFact]
    public void ReviewAnIdInADefinitionsUserDataIsNeverSetAside() => host.Run(() =>
    {
        string folder = Folder("review-block-own-id");
        DModel Make(string name, Action<InstanceDefinitionGeometry> data) => Read(folder, name, f =>
        {
            Model.Setup(f);
            int layer = Model.Layer(f, "Blocks");
            var leaf = Brep.CreateFromBox(new BoundingBox(new Point3d(0, 0, 0), new Point3d(400, 50, 2000)));
            int def = f.AllInstanceDefinitions.Add("Door", "a door", Point3d.Origin, [leaf], [Model.Attr(layer, "leaf")]);
            data(f.AllInstanceDefinitions.FindName("Door")!);
            f.Objects.AddInstanceObject(def, Transform.Translation(1000, 0, 0), Model.Attr(layer, "door"));
        });
        var first = Make("first.3dm", d => d.UserDictionary.Set("self", d.Id));
        var second = Make("second.3dm", d => d.UserDictionary.Set("self", d.Id));
        Assert.NotEqual(first.Blocks.Single().Id, second.Blocks.Single().Id);
        Assert.Equal(first.Blocks.Single().Id, first.Blocks.Single().Definition!.UserDictionary.GetGuid("self")); // the repro's premise
        var merged = ModelMerge.Merge([first, second], []);
        Assert.Equal(["Door", "Door (second)"], merged.Model.Blocks.Select(b => b.Name).Order(StringComparer.Ordinal));
        Assert.Contains(merged.Report, l => l.Contains("Door (second)", StringComparison.Ordinal));

        var rated = ModelMerge.Merge([Make("a.3dm", d => d.UserDictionary.Set("rating", "FD30")), Make("b.3dm", d => d.UserDictionary.Set("rating", "FD30"))], []);
        Assert.Single(rated.Model.Blocks);
    });

    /// <summary>Item 6: same-named layers that differ only in user text are renamed, not merged (no field-picking).</summary>
    [RhinoFact]
    public void ReviewLayersDifferingInUserTextAreRenamed() => host.Run(() =>
    {
        string folder = Folder("review-layer-text");
        var (one, two) = Template(folder);
        var edit = two.Edit();
        var walls = edit.Layers.Single(l => l.Name == "Walls");
        var copy = (Layer)global::Rhino.Runtime.CommonObject.FromJSON(walls.ToJSON(new SerializationOptions()))!;
        copy.Index = walls.Index;
        copy.SetUserString("fire", "R60");
        edit.Layers[edit.Layers.IndexOf(walls)] = copy;
        var merged = ModelMerge.Merge([one, edit.Build()], []);
        Assert.Contains("Walls (two)", merged.Model.LayerPaths);
        Assert.Contains(merged.Warnings, w => w.StartsWith("Layer 'Walls' in two.3dm differs", StringComparison.Ordinal));
        // Working state alone still merges.
        var locked = two.Edit();
        var l = locked.Layers.Single(x => x.Name == "Walls");
        var lockedCopy = (Layer)global::Rhino.Runtime.CommonObject.FromJSON(l.ToJSON(new SerializationOptions()))!;
        lockedCopy.Index = l.Index;
        lockedCopy.IsLocked = true;
        lockedCopy.IsVisible = false;
        locked.Layers[locked.Layers.IndexOf(l)] = lockedCopy;
        var same = ModelMerge.Merge([one, locked.Build()], []);
        Assert.DoesNotContain("Walls (two)", same.Model.LayerPaths);
    });

    /// <summary>
    /// Item 7: a dimension style's arrow block (used by no instance) is carried into every Split part; Merge maps a style's,
    /// a leader's and a centre mark's arrow blocks through the final definition map (the template's arrow block, renamed
    /// with a new id).
    /// </summary>
    [RhinoFact]
    public void ReviewArrowBlocksAreCarriedAndRemapped() => host.Run(() =>
    {
        string folder = Folder("review-arrows");
        DModel WithTick(DModel m, double size)
        {
            var edit = m.Edit();
            var tickId = Model.NameGuid("template-tick");
            var tick = new BlockEntry(tickId, "Tick", "", "", "", null,
                [new ObjectEntry(Guid.NewGuid(), new LineCurve(Point3d.Origin, new Point3d(size, size, 0)), new ObjectAttributes { LayerIndex = edit.Layers[0].Index })]);
            edit.Blocks.Add(tick);
            var style = edit.DimStyles[0].Duplicate();
            style.ArrowType1 = DimensionStyle.ArrowType.UserBlock;
            style.ArrowBlockId1 = tickId;
            edit.DimStyles[0] = style;
            var leader = Leader.Create("note", Plane.WorldXY, style, [new Point3d(0, 0, 0), new Point3d(500, 500, 0)])!;
            leader.LeaderArrowBlockId = tickId;
            edit.Objects.Add(new ObjectEntry(Guid.NewGuid(), leader, new ObjectAttributes { LayerIndex = edit.Layers[0].Index }));
            return edit.Build();
        }
        var (one, two) = Template(folder);
        one = WithTick(one, 10);
        two = WithTick(two, 20); // the template's Tick, with other content
        string file = Path.Combine(folder, "arrows.3dm");
        ModelWriter.Write(two, file, 8);
        // Rhino 8 drops this custom arrow id on serialization. Install it on the open
        // archive and document so every reader sees the same nonempty reference.
        using var archive = File3dm.Read(file);
        using var style = new DimensionStyle
        {
            ArrowType1 = DimensionStyle.ArrowType.UserBlock,
            Name = "Custom arrow",
            ArrowBlockId1 = archive.AllInstanceDefinitions.First(b => b.Name == "Tick").Id,
        };
        archive.AllDimStyles.Add(style);
        var patterns = new LayerPatterns(["NoSuchLayer"]);
        using var cold = RhinoSnapshot.FromFile(archive, "cold", patterns);
        using var raw = RhinoSnapshot.FromFile(archive, "raw");
        using var liveDoc = global::Rhino.RhinoDoc.OpenHeadless(file)!;
        Assert.True(liveDoc.DimStyles.Add(style, false) >= 0);
        using var live = RhinoSnapshot.FromDocument(liveDoc, layers: patterns);
        var version = FileVersion.Of(file)!.Value;
        _ = ModelFiles.Get(file, version, null, out _);
        Assert.Null(ModelFiles.TryGetCachedSnapshot(file, version, null, null, out _));
        var warm = ModelReader.FromFile(archive, ModelOrigin.File(file, version), "warm", "warm");
        foreach (var snap in new[] { cold, raw.Filter(patterns), live, ModelFilter.Layers(warm, patterns).Snapshot })
        {
            Assert.Empty(snap.Model.Objects);
            Assert.Contains(snap.Model.Blocks, b => b.Name == "Tick");
        }
        // Split: every part carries the style's arrow block.
        var split = ModelSplit.Split(two, SplitRules.ByTopLevel());
        Assert.Null(split.Error);
        Assert.All(split.Models, p => Assert.Contains("Tick", p.BlockNames));
        Assert.DoesNotContain(split.Remarks, r => r.Contains("Tick", StringComparison.Ordinal));
        // Merge: Tick (two) has a new id, and two's style and leader point at it.
        var merged = ModelMerge.Merge([one, two], []).Model;
        var renamed = merged.Blocks.Single(x => x.Name == "Tick (two)");
        Assert.NotEqual(Model.NameGuid("template-tick"), renamed.Id);
        var twoStyle = merged.DimStyles.Single(d => d.ArrowBlockId1 == renamed.Id);
        Assert.NotEqual(one.DimStyles[0].Id, twoStyle.Id);
        var leaders = merged.Objects.Select(o => o.Shared).OfType<Leader>().ToList();
        Assert.Equal(2, leaders.Count);
        Assert.Contains(leaders, x => x.LeaderArrowBlockId == renamed.Id && x.DimensionStyleId == twoStyle.Id);
        Assert.Contains(leaders, x => x.LeaderArrowBlockId == Model.NameGuid("template-tick"));
    });

    /// <summary>
    /// Item 8: merging a merge with one of its inputs again (a repeated merge) never reuses an id an earlier merge
    /// already gave: generated ids are retried with a counter until free.
    /// </summary>
    [RhinoFact]
    public void ReviewARepeatedMergeNeverReusesAGeneratedId() => host.Run(() =>
    {
        string folder = Folder("review-repeat");
        var (one, two) = Template(folder);
        var once = ModelMerge.Merge([one, two], []).Model;
        var twice = ModelMerge.Merge([once, two], []).Model;
        Assert.Equal(twice.Objects.Count, twice.Objects.Select(o => o.Id).Distinct().Count());
        Assert.Equal(3, twice.Objects.Count);
        var again = ModelMerge.Merge([once, two], []).Model;
        Assert.Equal(twice.Objects.Select(o => o.Id), again.Objects.Select(o => o.Id)); // still deterministic
        string path = Path.Combine(folder, "twice.3dm");
        ModelWriter.Write(twice, path, 8);
        Assert.Equal(3, ModelReader.FromFile(path).Objects.Count);
    });

    /// <summary>
    /// Item 9: an instance re-pointed at a renamed definition keeps its user dictionary and user text; a scaled one keeps
    /// all its user data (it is the instance itself, re-placed).
    /// </summary>
    [RhinoFact]
    public void ReviewARebuiltInstanceKeepsItsUserData() => host.Run(() =>
    {
        string folder = Folder("review-userdata");
        void Door(File3dm f, string who)
        {
            int blocks = Model.Layer(f, "Blocks");
            Model.Block(f, "Door", [new LineCurve(Point3d.Origin, new Point3d(who == "one" ? 900 : 1000, 0, 0))], [new ObjectAttributes { LayerIndex = blocks }]);
            var def = f.AllInstanceDefinitions.FindName("Door")!;
            def.Id = Model.NameGuid("template-door"); // the template's definition, with other content in two
            var instance = new InstanceReferenceGeometry(def.Id, Transform.Translation(100, 0, 0));
            instance.UserDictionary.Set("panel", who);
            instance.SetUserString("mark", who);
            f.Objects.Add(instance, Model.Attr(blocks, "door-" + who));
        }
        var (one, two) = Template(folder, Door);
        var merged = ModelMerge.Merge([one, two], []);
        var door = (InstanceReferenceGeometry)merged.Model.Objects.Single(o => o.SharedAttributes.GetUserString(Model.TruthKey) == "door-two").Shared;
        Assert.Equal("Door (two)", merged.Model.Blocks.Single(x => x.Id == door.ParentIdefId).Name);
        Assert.Equal("two", door.UserDictionary.GetString("panel"));
        Assert.Equal("two", door.GetUserString("mark"));
        Assert.DoesNotContain(merged.Model.Losses, l => l.Contains("plug-in user data", StringComparison.Ordinal));
        // Scaled: the instance itself, re-placed.
        var metres = Read(folder, "metres.3dm", f =>
        {
            Model.Setup(f);
            f.Settings.ModelUnitSystem = global::Rhino.UnitSystem.Meters;
            Door(f, "three");
        });
        var scaled = ModelMerge.Merge([one, metres], []).Model;
        var three = (InstanceReferenceGeometry)scaled.Objects.Single(o => o.SharedAttributes.GetUserString(Model.TruthKey) == "door-three").Shared;
        Assert.Equal("three", three.UserDictionary.GetString("panel"));
        var at = Point3d.Origin;
        at.Transform(three.Xform);
        Assert.Equal(new Point3d(100000, 0, 0), at);
    });

    /// <summary>
    /// Sol's fifth review of PR #16: user data is "the same" only where every piece is in the bytes on both sides and they
    /// match. Blocker 1: two otherwise identical Kit definitions, the later with another plug-in's stamped dictionary
    /// (which RhinoCommon leaves out of a definition's serialization), were merged into one, nothing listed, and the tally
    /// passed. Now they stay apart (renamed and reported), the tally lists the rename, and the writer's audit lists what it
    /// can't carry. Blocker 2: an instance Merge rebuilds, holding a piece that is never written (whose copy forgot its
    /// stamp), was certified kept; now it is listed, naming the piece's type.
    /// </summary>
    [RhinoFact]
    public void UserDataNotCoveredByBytesIsNeverTheSame() => host.Run(() =>
    {
        var register = typeof(UserData).GetMethod("RegisterType", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        register.Invoke(null, [typeof(StampedDictionary)]);
        register.Invoke(null, [typeof(UnsavedStamp)]);
        string folder = Folder("covered");
        void Kits(File3dm f, string who)
        {
            if (who == "two") Model.Layer(f, "Extra"); // so two's Blocks layer has another index: the merge remaps (copies) its members
            int blocks = Model.Layer(f, "Blocks");
            Model.Block(f, "Kit", [new LineCurve(Point3d.Origin, new Point3d(0, 500, 0))], [new ObjectAttributes { LayerIndex = blocks }]);
            int kit = f.AllInstanceDefinitions.Count - 1;
            f.Objects.AddInstanceObject(kit, Transform.Translation(who == "one" ? 0 : 5000, 0, 0), Model.Attr(blocks, "kit-" + who));
            Model.Block(f, "Bay", [new LineCurve(Point3d.Origin, new Point3d(600, 0, 0))], [new ObjectAttributes { LayerIndex = blocks }]);
            f.Objects.AddInstanceObject(f.AllInstanceDefinitions.Count - 1, Transform.Translation(who == "one" ? 0 : 5000, 2000, 0), Model.Attr(blocks, "bay-" + who));
            Model.Block(f, "Door", [new LineCurve(Point3d.Origin, new Point3d(who == "one" ? 900 : 1000, 0, 0))], [new ObjectAttributes { LayerIndex = blocks }]);
            var door = f.AllInstanceDefinitions.FindName("Door")!;
            door.Id = Model.NameGuid("template-door"); // other content in two: renamed, so its instance is rebuilt
            var placed = new InstanceReferenceGeometry(door.Id, Transform.Translation(100, 0, 0));
            placed.UserDictionary.Set("panel", who); // Rhino's own, which the copy keeps
            f.Objects.Add(placed, Model.Attr(blocks, "door-" + who));
            f.AllMaterials.Add(new Material { Name = "Steel", Shine = 0.4 });
        }
        var (one, two) = Template(folder, Kits);
        var plain = ModelMerge.Merge([one, two], []).Model; // identical: merged
        Assert.Single(plain.Blocks, x => x.Name.StartsWith("Kit", StringComparison.Ordinal));
        Assert.Single(plain.Blocks, x => x.Name.StartsWith("Bay", StringComparison.Ordinal));
        Assert.Single(plain.Materials, x => x.Name!.StartsWith("Steel", StringComparison.Ordinal));
        // Blocker 1: the later Kit carries another plug-in's data its definition's bytes don't hold.
        Assert.True(two.Blocks.Single(x => x.Name == "Kit").Definition!.UserData.Add(new StampedDictionary { Stamp = 42 }));
        // Blocker 2: the later door, rebuilt by the merge, carries a piece that is never written.
        var door = two.Objects.Single(o => o.SharedAttributes.GetUserString(Model.TruthKey) == "door-two").Shared;
        Assert.True(door.UserData.Add(new UnsavedStamp { Stamp = 42 }));
        // The rule holds for table entries too: the later Walls layer, otherwise identical, holds a piece never written.
        Assert.True(two.Layers.Single(l => l.Name == "Walls").UserData.Add(new UnsavedStamp { Stamp = 7 }));
        // Sol's sixth review, blocker 2: the later Bay's member holds an unwritten piece; the merge's remap copies the member,
        // and the copy forgets the stamp and is written, so a check on the copy is fooled. Checked on the member as read.
        Assert.True(two.Blocks.Single(x => x.Name == "Bay").Members.Single().Shared.UserData.Add(new UnsavedStamp { Stamp = 5 }));
        Assert.True(one.Blocks.Single(x => x.Name == "Bay").Members.Single().Shared.UserData.Add(new UnsavedStamp())); // what the copy becomes
        // Blocker 3: the later Steel material likewise (its aligned copy forgets the stamp).
        Assert.True(two.Materials.Single(x => x.Name == "Steel").UserData.Add(new UnsavedStamp { Stamp = 3 }));
        Assert.True(one.Materials.Single(x => x.Name == "Steel").UserData.Add(new UnsavedStamp()));
        var merged = ModelMerge.Merge([one, two], []);
        foreach (var line in merged.Report) output.WriteLine(line);
        Assert.Equal(["Kit", "Kit (two)"], merged.Model.Blocks.Where(x => x.Name.StartsWith("Kit", StringComparison.Ordinal)).Select(x => x.Name).Order(StringComparer.Ordinal));
        Assert.Contains(merged.Report, l => l.Contains("'Kit (two)'", StringComparison.Ordinal));
        var tally = Tally(merged.Model, [one, two]).Result;
        Assert.Contains(tally.Events, e => e.Event.Kind == TableEventKind.Renamed && e.Event.To == "Kit (two)"); // listed, never silent
        Assert.Contains(merged.Model.LossesFor(8), l => l.Contains("block definition 'Kit (two)'", StringComparison.Ordinal));
        Assert.Contains(merged.Report, l => l.Contains("two.3dm: 1 block instance", StringComparison.Ordinal) && l.Contains("(UnsavedStamp)", StringComparison.Ordinal));
        Assert.False(ModelFingerprint.Verified(door, door)); // a piece no bytes cover can't be verified, even against itself
        Assert.Contains("Walls (two)", merged.Model.LayerPaths);
        Assert.Equal(["Bay", "Bay (two)"], merged.Model.Blocks.Where(x => x.Name.StartsWith("Bay", StringComparison.Ordinal)).Select(x => x.Name).Order(StringComparer.Ordinal));
        Assert.Equal(["Steel", "Steel (two)"], merged.Model.Materials.Where(x => x.Name!.StartsWith("Steel", StringComparison.Ordinal)).Select(x => x.Name!).Order(StringComparer.Ordinal));
        // Nit 7: only the kind that failed is named, not Rhino's own dictionary the copy kept.
        Assert.Contains(merged.Report, l => l.Contains("pointed at a merged or renamed definition had plug-in user data that can't be verified as kept (UnsavedStamp)", StringComparison.Ordinal));
    });

    /// <summary>
    /// Sol's sixth review of PR #16, blocker 1: coverage counts each piece by a chunk of its own, not by how many chunks
    /// there are. Bytes an unbalanced writer could make (one piece's chunk twice standing in for another's; a chunk of an id
    /// the object doesn't hold; a chunk claiming a piece that declines to be written) aren't coverage, though the counts
    /// match. The object's own bytes are covered.
    /// </summary>
    [RhinoFact]
    public void CoverageCountsEachPieceByItsOwnChunk() => host.Run(() =>
    {
        typeof(UserData).GetMethod("RegisterType", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.Invoke(null, [typeof(StampedDictionary)]);
        var tagged = new global::Rhino.Geometry.Point(Point3d.Origin);
        var data = new StampedDictionary { Stamp = 42 };
        data.Dictionary.Set("kind", "stamped"); // (an empty dictionary isn't written)
        Assert.True(tagged.UserData.Add(data));
        tagged.UserDictionary.Set("zone", "north");
        var own = ModelFingerprint.Normalised(tagged);
        Assert.NotNull(ModelFingerprint.CoveredUserData(tagged, own));
        var pieces = ArchiveNormaliser.UserDataPieces(own)!;
        Assert.Equal(2, pieces.Count);
        var stamped = pieces.Single(p => p.Id == typeof(StampedDictionary).GUID).Chunk;
        // The class chunk again around other pieces: its class id and data as they are, then the pieces, then its end.
        byte[] With(params byte[][] chunks)
        {
            int content = own.Length - 12, prefix = content - pieces.Sum(p => p.Chunk.Length) - 12;
            byte[] body = [.. own.AsSpan(12, prefix), .. chunks.SelectMany(c => c), .. own.AsSpan(own.Length - 12)];
            return [.. BitConverter.GetBytes(ArchiveNormaliser.ClassChunk), .. BitConverter.GetBytes((long)body.Length), .. body];
        }
        byte[] Patched(byte[] chunk, Guid id)
        {
            var copy = chunk.ToArray();
            id.TryWriteBytes(copy.AsSpan(12 + 1 + 12 + 16, 16)); // chunk header, version byte, header chunk's header, class id
            return copy;
        }
        Assert.NotNull(ModelFingerprint.CoveredUserData(tagged, With([.. pieces.Select(p => p.Chunk)]))); // the same pieces: covered
        Assert.Null(ModelFingerprint.CoveredUserData(tagged, With(stamped, stamped)));                    // one piece twice for two
        Assert.Null(ModelFingerprint.CoveredUserData(tagged, With(stamped, Patched(stamped, Guid.NewGuid())))); // an id it doesn't hold
        // A piece that declines to be written is never covered, whatever the bytes claim.
        var unwritten = new global::Rhino.Geometry.Point(Point3d.Origin);
        var written = new StampedDictionary { Stamp = 42 };
        written.Dictionary.Set("kind", "stamped");
        Assert.True(unwritten.UserData.Add(written));
        Assert.True(unwritten.UserData.Add(new UnsavedStamp { Stamp = 1 }));
        Assert.Null(ModelFingerprint.CoveredUserData(unwritten, With(stamped, Patched(stamped, typeof(UnsavedStamp).GUID))));
    });

    /// <summary>
    /// Sol's sixth review of PR #16, should-fix 5: merging a file with itself renames nothing, a layer with a material
    /// included (both copies of the earlier layer came back without their material, and only the later one's was set).
    /// Should-fix 6: definitions whose user data is the same in another attachment order are the same.
    /// </summary>
    [RhinoFact]
    public void AFileMergedWithItselfRenamesNothing() => host.Run(() =>
    {
        string folder = Folder("self-merge");
        void Make(File3dm f, bool reversed)
        {
            Model.Setup(f);
            f.AllMaterials.Add(new Material { Name = "Steel", Shine = 0.4 });
            int walls = Model.Layer(f, "Walls");
            f.AllLayers.FindIndex(walls).RenderMaterialIndex = f.AllMaterials.Count - 1;
            f.Objects.AddCurve(new LineCurve(Point3d.Origin, new Point3d(4000, 0, 0)), Model.Attr(walls, "wall"));
            Model.Block(f, "Bay", [new LineCurve(Point3d.Origin, new Point3d(600, 0, 0))], [new ObjectAttributes { LayerIndex = walls }]);
            var bay = f.AllInstanceDefinitions.FindName("Bay")!;
            if (reversed) bay.UserDictionary.Set("cost", 12.5);
            bay.SetUserString("fire", "R60");
            if (!reversed) bay.UserDictionary.Set("cost", 12.5);
            f.Objects.AddInstanceObject(f.AllInstanceDefinitions.Count - 1, Transform.Identity, Model.Attr(walls, "bay"));
        }
        var first = Read(folder, "first.3dm", f => Make(f, false));
        Assert.NotEqual(-1, first.Layers.Single(l => l.Name == "Walls").RenderMaterialIndex);
        var self = ModelMerge.Merge([first, ModelReader.FromFile(Path.Combine(folder, "first.3dm"))], []);
        foreach (var line in self.Report) output.WriteLine("self: " + line);
        Assert.DoesNotContain(self.Report, l => l.Contains("renamed", StringComparison.Ordinal));
        Assert.Single(self.Model.Layers, l => l.Name!.StartsWith("Walls", StringComparison.Ordinal));
        // The same definition, its user data attached in the other order.
        var reversed = Read(folder, "reversed.3dm", f => Make(f, true));
        var both = ModelMerge.Merge([first, reversed], []);
        foreach (var line in both.Report) output.WriteLine("reversed: " + line);
        Assert.Single(both.Model.Blocks, x => x.Name.StartsWith("Bay", StringComparison.Ordinal));
    });

    /// <summary>
    /// Sol's fifth review of PR #16, should-fix 3: Rhino's own user text and dictionary on an instance and on its definition
    /// are written exactly (a copy reversed their order, and the audit said "can't be written exactly"): only the order of
    /// the top-level user data is made canonical, the class data compared as it is.
    /// </summary>
    [RhinoFact]
    public void OrdinaryUserTextAndADictionaryAreWrittenWithoutAWarning() => host.Run(() =>
    {
        string folder = Folder("ordinary-user-data");
        var m = Read(folder, "tagged.3dm", f =>
        {
            Model.Setup(f);
            int blocks = Model.Layer(f, "Blocks");
            Model.Block(f, "Bay", [new LineCurve(Point3d.Origin, new Point3d(600, 0, 0))], [new ObjectAttributes { LayerIndex = blocks }]);
            var bay = f.AllInstanceDefinitions.FindName("Bay")!;
            bay.SetUserString("fire", "R60");
            bay.UserDictionary.Set("cost", 12.5);
            var instance = new InstanceReferenceGeometry(bay.Id, Transform.Translation(100, 0, 0));
            instance.SetUserString("mark", "B-1");
            instance.UserDictionary.Set("zone", "north");
            f.Objects.Add(instance, Model.Attr(blocks, "bay"));
        });
        var instanceData = m.Objects.Single().Shared.UserData;
        Assert.Equal(2, instanceData.Count);
        foreach (var loss in m.LossesFor(8)) output.WriteLine("loss: " + loss);
        Assert.DoesNotContain(m.LossesFor(8), l => l.Contains("can't be written exactly", StringComparison.Ordinal));
        Assert.DoesNotContain(m.LossesFor(7), l => l.Contains("can't be written exactly", StringComparison.Ordinal));
    });

    /// <summary>
    /// Background matching and synchronous comparisons serialize access to shared copies.
    /// </summary>
    [RhinoFact]
    public void ConcurrentComparisonsQueueAndCanCancel() => host.Run(() =>
    {
        string folder = Folder("one-at-a-time");
        var whole = Building(folder, levels: 1);
        var part = ModelFilter.Layers(whole, new LayerPatterns(["L*", "L*::*"]));
        _ = whole.Snapshot;
        _ = part.Snapshot;
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var first = Task.Run(() => RhinoDiff.OneAtATime(() =>
        {
            entered.Set();
            release.Wait();
            return 1;
        }));
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
            using var cancel = new CancellationTokenSource();
            var waiting = Task.Run(() => RhinoDiff.Match(whole.Snapshot, part.Snapshot, cancellation: cancel.Token));
            cancel.Cancel();
            Assert.ThrowsAny<OperationCanceledException>(() => { waiting.GetAwaiter().GetResult(); });
            var diff = Task.Run(() => RhinoDiff.Diff(whole.Snapshot, part.Snapshot));
            var match = Task.Run(() => RhinoDiff.Match(part.Snapshot, whole.Snapshot));
            var tally = Task.Run(() => Tally(whole, [part]));
            release.Set();
            Assert.True(Task.WaitAll([diff, match, tally], TimeSpan.FromSeconds(30)));
        }
        finally { release.Set(); }
        Assert.Equal(1, first.GetAwaiter().GetResult()); // the first finished
        Assert.NotNull(Tally(whole, [part]).Result); // free again: it runs
    });

    /// <summary>
    /// Sol's fourth review of PR #16 (blocker): another plug-in's user data on an instance Merge rebuilds (its definition was
    /// renamed) is kept whole, by RhinoCommon's own copy, with its type and payload: a subclass of the user dictionary that
    /// serialises one more field keeps it, beside Rhino's own dictionary, user text and all, and nothing is listed. The check
    /// that decides it (<see cref="ModelFingerprint"/>'s Verified) tells the old copy by hand (the subclass's entries in
    /// Rhino's own dictionary, its stamp gone) from the original, so such a loss is listed, never claimed kept. A definition holding the
    /// subclass, which the writer carries only Rhino's own dictionary of, is listed by the audit. (The plug-in is
    /// "loaded" by registering its types, as Rhino does for a plug-in's assembly: RhinoCommon reads user data only for
    /// types it knows; the types live in DittoHopper.TestUserData because a UserData class must be public, and a public
    /// RhinoCommon subclass in the test assembly stops xUnit's discovery.)
    /// </summary>
    [RhinoFact]
    public void AMergeKeepsAnotherPlugInsUserDataWhole() => host.Run(() =>
    {
        var register = typeof(UserData).GetMethod("RegisterType", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        register.Invoke(null, [typeof(StampedDictionary)]);
        string folder = Folder("plug-in-data");
        void Door(File3dm f, string who)
        {
            int blocks = Model.Layer(f, "Blocks");
            Model.Block(f, "Door", [new LineCurve(Point3d.Origin, new Point3d(who == "one" ? 900 : 1000, 0, 0))], [new ObjectAttributes { LayerIndex = blocks }]);
            var def = f.AllInstanceDefinitions.FindName("Door")!;
            def.Id = Model.NameGuid("template-door"); // the template's definition, with other content in two: renamed
            if (who == "one")
            {
                Model.Block(f, "Kit", [new LineCurve(Point3d.Origin, new Point3d(0, 500, 0))], [new ObjectAttributes { LayerIndex = blocks }]);
                return;
            }
            var stamped = new InstanceReferenceGeometry(def.Id, Transform.Translation(100, 0, 0));
            var data = new StampedDictionary { Stamp = 42 };
            data.Dictionary.Set("kind", "stamped");
            stamped.UserData.Add(data);
            stamped.UserDictionary.Set("panel", who); // Rhino's own dictionary beside it
            stamped.SetUserString("mark", who);
            f.Objects.Add(stamped, Model.Attr(blocks, "stamped"));
        }
        var (one, two) = Template(folder, Door);
        // (A File3dm's definition table hands out copies for managed user data: it goes on the definition as read instead.)
        Assert.True(one.Blocks.Single(x => x.Name == "Kit").Definition!.UserData.Add(new StampedDictionary { Stamp = 7 }));
        // Rhino's own dictionary is the writer's to carry; the subclass isn't it (the writer copies entries only).
        Assert.Null(ModelFingerprint.DictionaryOf(one.Blocks.Single(x => x.Name == "Kit").Definition!));
        var merged = ModelMerge.Merge([one, two], []);
        foreach (var line in merged.Report.Concat(merged.Model.Losses)) output.WriteLine(line);
        GeometryBase Instance(string truth) => merged.Model.Objects.Single(o => o.SharedAttributes.GetUserString(Model.TruthKey) == truth).Shared;
        var rebuilt = (InstanceReferenceGeometry)Instance("stamped");
        var original = (InstanceReferenceGeometry)two.Objects.Single(o => o.SharedAttributes.GetUserString(Model.TruthKey) == "stamped").Shared;
        Assert.NotEqual(original.ParentIdefId, rebuilt.ParentIdefId); // rebuilt: pointed at another definition
        var kept = rebuilt.UserData.OfType<StampedDictionary>().Single(); // (OfType skips the null items native-only user data enumerates as)
        Assert.Equal(42, kept.Stamp);
        Assert.Equal("stamped", kept.Dictionary.GetString("kind"));
        Assert.Equal("two", ModelFingerprint.DictionaryOf(rebuilt)!.GetString("panel")); // Rhino's own, beside it
        Assert.Equal("two", rebuilt.GetUserString("mark"));
        Assert.DoesNotContain(merged.Model.Losses, l => l.Contains("plug-in user data", StringComparison.Ordinal));
        Assert.True(ModelFingerprint.Verified(original, rebuilt));
        // The copy by hand the merge used to make: the subclass's entries in Rhino's own dictionary. Told apart.
        using var byHand = new InstanceReferenceGeometry(rebuilt.ParentIdefId, rebuilt.Xform);
        byHand.SetUserString("mark", "two");
        byHand.UserDictionary.ReplaceContentsWith(kept.Dictionary);
        Assert.False(ModelFingerprint.Verified(original, byHand));
        // The writer carries a definition's Rhino dictionary only: the subclass on Kit is the audit's to list.
        Assert.Contains(merged.Model.LossesFor(8), l => l.Contains("block definition 'Kit'", StringComparison.Ordinal));
    });

    /// <summary>
    /// The whole round trip, read back with RhinoCommon alone (no fingerprint, no diff): a mesh, a SubD and a Brep with user
    /// text, a user dictionary and another plug-in's user data on their geometry and attributes, merged from two files,
    /// written and reopened. Every value and shape is there, and the source files are byte for byte as they were.
    /// </summary>
    [RhinoTheory]
    [InlineData(8)]
    [InlineData(7)]
    public void MergedUserDataIsThereWhenTheWrittenFileIsReopened(int version) => host.Run(() =>
    {
        typeof(UserData).GetMethod("RegisterType", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.Invoke(null, [typeof(StampedDictionary)]);
        string folder = Folder("reopened");
        var box = new BoundingBox(Point3d.Origin, new Point3d(500, 400, 300));
        void Tag(global::Rhino.Runtime.CommonObject o, string who, int stamp)
        {
            var data = new StampedDictionary { Stamp = stamp };
            data.Dictionary.Set("kind", who);
            Assert.True(o.UserData.Add(data));
        }
        void Build(File3dm f, string who, int stamp)
        {
            Model.Setup(f);
            int layer = Model.Layer(f, who);
            foreach (var (kind, shape) in new (string, GeometryBase)[]
            {
                ("mesh", Mesh.CreateFromBox(box, 2, 3, 4)), ("subd", SubD.CreateFromMesh(Mesh.CreateFromBox(box, 1, 1, 1))), ("brep", Brep.CreateFromBox(box)),
            })
            {
                var attributes = Model.Attr(layer, $"{who}-{kind}");
                shape.SetUserString("on geometry", who);
                shape.UserDictionary.Set("weight", stamp + 0.5);
                attributes.SetUserString("on attributes", who);
                attributes.UserDictionary.Set("cost", stamp + 0.25);
                Tag(shape, who, stamp);
                Tag(attributes, who, stamp);
                f.Objects.Add(shape, attributes);
            }
        }
        var one = Read(folder, "one.3dm", f => Build(f, "one", 11));
        var two = Read(folder, "two.3dm", f => Build(f, "two", 22));
        string[] sources = [Path.Combine(folder, "one.3dm"), Path.Combine(folder, "two.3dm")];
        var before = sources.Select(File.ReadAllBytes).ToList();

        var merged = ModelMerge.Merge([one, two], ["{File}::"]).Model;
        string path = Path.Combine(folder, "merged.3dm");
        ModelWriter.Write(merged, path, version);

        using var file = File3dm.Read(path);
        Assert.Equal(6, file.Objects.Count);
        foreach (var (who, stamp) in new[] { ("one", 11), ("two", 22) })
            foreach (string kind in new[] { "mesh", "subd", "brep" })
            {
                var o = file.Objects.Single(x => x.Attributes.GetUserString(Model.TruthKey) == $"{who}-{kind}");
                Assert.Equal(who, o.Geometry.GetUserString("on geometry"));
                Assert.Equal(stamp + 0.5, o.Geometry.UserDictionary.GetDouble("weight"));
                Assert.Equal(who, o.Attributes.GetUserString("on attributes"));
                Assert.Equal(stamp + 0.25, o.Attributes.UserDictionary.GetDouble("cost"));
                foreach (var list in new[] { o.Geometry.UserData, o.Attributes.UserData })
                {
                    var data = list.OfType<StampedDictionary>().Single();
                    Assert.Equal(stamp, data.Stamp);
                    Assert.Equal(who, data.Dictionary.GetString("kind"));
                }
                switch (kind)
                {
                    case "mesh": Assert.Equal(2 * (2 * 3 + 2 * 4 + 3 * 4), Assert.IsType<Mesh>(o.Geometry).Faces.Count); break;
                    case "subd": Assert.Equal(6, Assert.IsType<SubD>(o.Geometry).Faces.Count); break;
                    default: Assert.True(Assert.IsType<Brep>(o.Geometry).IsSolid); break;
                }
            }
        for (int i = 0; i < sources.Length; i++) Assert.Equal(before[i], File.ReadAllBytes(sources[i]));
    });

    /// <summary>
    /// Item 10: what a merge brings from a part in other units is converted: a named construction plane (origin, grid and
    /// snap spacing), a named view (camera, target, frustum), and a block member's annotation; an annotation (a block member
    /// too) that overrides a style length is listed.
    /// </summary>
    [RhinoFact]
    public void ReviewAMergeConvertsCarriedLengthsAndListsWhatItCant() => host.Run(() =>
    {
        string folder = Folder("review-carried");
        var mm = Read(folder, "base.3dm", f => { Model.Setup(f); Model.Add(f, new Point(Point3d.Origin), Model.Layer(f, "A"), "origin"); });
        var site = Read(folder, "site.3dm", f =>
        {
            Model.Setup(f);
            f.Settings.ModelUnitSystem = global::Rhino.UnitSystem.Meters;
            f.Settings.ModelAbsoluteTolerance = 0.001;
            int layer = Model.Layer(f, "Site");
            f.AllNamedConstructionPlanes.Add(new ConstructionPlane { Name = "Deck", Plane = new Plane(new Point3d(1, 2, 3), Vector3d.ZAxis), GridSpacing = 1, SnapSpacing = 0.5 });
            var view = new ViewInfo { Name = "Gate" };
            view.Viewport.SetCameraLocation(new Point3d(10, 0, 5));
            view.Viewport.SetCameraDirection(new Vector3d(-1, 0, 0));
            view.Viewport.TargetPoint = new Point3d(0, 0, 5);
            f.AllNamedViews.Add(view);
            var text = TextEntity.Create("Gate", new Plane(new Point3d(0.001, 0, 0), Vector3d.ZAxis), new DimensionStyle(), false, 0, 0);
            Model.Block(f, "Sign", [new LineCurve(Point3d.Origin, new Point3d(1, 0, 0)), text], [new ObjectAttributes { LayerIndex = layer }, new ObjectAttributes { LayerIndex = layer }]);
            Model.Add(f, new InstanceReferenceGeometry(f.AllInstanceDefinitions.FindName("Sign")!.Id, Transform.Identity), layer, "sign");
        });
        // The block member's text overrides a length of its style (its text gap): made in memory, as a file read back keeps it.
        var edit = site.Edit();
        var sign = edit.Blocks.Single(x => x.Name == "Sign");
        var member = sign.Members.Single(e => e.Shared is TextEntity);
        var overriding = (TextEntity)member.Geometry;
        var gap = site.DimStyles.Single(d => d.Id == overriding.DimensionStyleId).Duplicate();
        gap.TextGap = 0.25;
        Assert.True(overriding.SetOverrideDimStyle(gap));
        Assert.True(overriding.IsPropertyOverridden(DimensionStyle.Field.TextGap)); // the repro's premise
        edit.Blocks[edit.Blocks.IndexOf(sign)] = sign with { Members = [.. sign.Members.Select(e => ReferenceEquals(e, member) ? new ObjectEntry(e.Id, overriding, e.Attributes) : e)] };
        site = edit.Build();
        var merged = ModelMerge.Merge([mm, site], []);
        string path = Path.Combine(folder, "merged.3dm");
        ModelWriter.Write(merged.Model, path, 8);
        using var back = File3dm.Read(path);
        var deck = back.AllNamedConstructionPlanes.Single(c => c.Name == "Deck");
        Assert.Equal(new Point3d(1000, 2000, 3000), deck.Plane.Origin);
        Assert.Equal(1000, deck.GridSpacing, 9);
        Assert.Equal(500, deck.SnapSpacing, 9);
        // A named view can't be rewritten in other units through RhinoCommon: left out, and listed, never carried in metres.
        Assert.DoesNotContain(back.AllNamedViews, v => v.Name == "Gate");
        Assert.Contains(merged.Model.Losses, l => l == "site.3dm: 1 named view can't be converted into the merged units (RhinoCommon can't rewrite a view's camera in a file): left out");
        // The block member's annotation is scaled, and its length override with it (round 2, item 6: kept, not listed).
        var scaledMember = merged.Model.Blocks.Single(x => x.Name == "Sign").Members.Select(e => e.Shared).OfType<TextEntity>().Single();
        Assert.Equal(new Point3d(1, 0, 0), scaledMember.Plane.Origin); // 0.001 m, as 1 mm
        Assert.True(scaledMember.IsPropertyOverridden(DimensionStyle.Field.TextGap));
        Assert.DoesNotContain(merged.Model.Losses, l => l.Contains("annotation", StringComparison.Ordinal));
        Assert.Contains(CarriedTables.ConvertedOnMerge, c => c.StartsWith("named construction plane", StringComparison.Ordinal));
    });

    /// <summary>
    /// Sol's review round 2, item 6: a block member's text overrides its text height and a length of its style, in a model
    /// in metres merged into millimetres. The scaled style is renamed, and pointing the member at it dropped the scaled
    /// height. Overrides are captured first now and set again, scaled, on the merged style: height 0.5 m is 500 mm, the gap
    /// 0.25 m is 250 mm, both still overrides, and nothing is listed.
    /// </summary>
    [RhinoFact]
    public void ReviewAMemberAnnotationsScaledOverridesSurviveItsRestyle() => host.Run(() =>
    {
        string folder = Folder("review-member-overrides");
        var mm = Read(folder, "base.3dm", f => { Model.Setup(f); Model.Add(f, new Point(Point3d.Origin), Model.Layer(f, "A"), "origin"); });
        var site = Read(folder, "site.3dm", f =>
        {
            Model.Setup(f);
            f.Settings.ModelUnitSystem = global::Rhino.UnitSystem.Meters;
            f.Settings.ModelAbsoluteTolerance = 0.001;
            int layer = Model.Layer(f, "Site");
            var text = TextEntity.Create("Gate", new Plane(new Point3d(1, 0, 0), Vector3d.ZAxis), new DimensionStyle(), false, 0, 0);
            Model.Block(f, "Sign", [text], [new ObjectAttributes { LayerIndex = layer }]);
            Model.Add(f, new InstanceReferenceGeometry(f.AllInstanceDefinitions.FindName("Sign")!.Id, Transform.Identity), layer, "sign");
        });
        var edit = site.Edit();
        var sign = edit.Blocks.Single(x => x.Name == "Sign");
        var member = sign.Members.Single();
        var text = (TextEntity)member.Geometry;
        var style = site.DimStyles.Single(d => d.Id == text.DimensionStyleId);
        var own = style.Duplicate();
        own.TextHeight = 0.5;
        own.TextGap = 0.25;
        own.SetFieldOverride(DimensionStyle.Field.TextHeight);
        own.SetFieldOverride(DimensionStyle.Field.TextGap);
        Assert.True(text.SetOverrideDimStyle(own));
        Assert.True(text.IsPropertyOverridden(DimensionStyle.Field.TextHeight));
        edit.Blocks[edit.Blocks.IndexOf(sign)] = sign with { Members = [new ObjectEntry(member.Id, text, member.Attributes)] };
        site = edit.Build();
        // One template: the base's style has the site's id, so the scaled (renamed) style gets a new id and the member is restyled.
        var baseEdit = mm.Edit();
        var baseStyle = baseEdit.DimStyles[0].Duplicate();
        baseStyle.Id = style.Id;
        baseStyle.Name = style.Name;
        baseEdit.DimStyles[0] = baseStyle;
        mm = baseEdit.Build();

        var merged = ModelMerge.Merge([mm, site], []);
        var result = merged.Model.Blocks.Single(x => x.Name == "Sign").Members.Select(e => e.Shared).OfType<TextEntity>().Single();
        var mergedStyle = merged.Model.DimStyles.Single(d => d.Id == result.DimensionStyleId);
        Assert.NotEqual(style.Id, mergedStyle.Id); // restyled: the scaled style is another entry
        Assert.True(result.IsPropertyOverridden(DimensionStyle.Field.TextHeight));
        Assert.True(result.IsPropertyOverridden(DimensionStyle.Field.TextGap));
        using var seen = result.GetDimensionStyle(mergedStyle);
        Assert.Equal(500, seen.TextHeight, 6);
        Assert.Equal(250, seen.TextGap, 6);
        Assert.DoesNotContain(merged.Model.Losses, l => l.Contains("annotation", StringComparison.Ordinal));
    });

    /// <summary>
    /// Sol's review round 3, item 2: a block member dimension overrides its upper tolerance, 0.19 m, in a model merged into
    /// millimetres. The override was scaled by <c>ScaleLengthValues</c>, which doesn't convert it, and written at 0.19 with no
    /// loss. Each length is now set from the original and its units, and read back: 190, or a loss listed before Write.
    /// </summary>
    [RhinoFact]
    public void ReviewAMemberDimensionsToleranceOverrideIsConvertedOrListed() => host.Run(() =>
    {
        string folder = Folder("review-member-tolerance");
        var mm = Read(folder, "base.3dm", f => { Model.Setup(f); Model.Add(f, new Point(Point3d.Origin), Model.Layer(f, "A"), "origin"); });
        var site = Read(folder, "site.3dm", f =>
        {
            Model.Setup(f);
            f.Settings.ModelUnitSystem = global::Rhino.UnitSystem.Meters;
            f.Settings.ModelAbsoluteTolerance = 0.001;
            int layer = Model.Layer(f, "Site");
            Model.Block(f, "Gauge", [new LineCurve(Point3d.Origin, new Point3d(1, 0, 0))], [new ObjectAttributes { LayerIndex = layer }]);
            Model.Add(f, new InstanceReferenceGeometry(f.AllInstanceDefinitions.FindName("Gauge")!.Id, Transform.Identity), layer, "gauge");
        });
        // The member dimension, made in memory with the site's style: 2 m long, its upper tolerance overridden.
        var style = site.DimStyles[0];
        var dimension = LinearDimension.Create(AnnotationType.Aligned, style, Plane.WorldXY, Vector3d.XAxis,
            new Point3d(0, 0, 0), new Point3d(2, 0, 0), new Point3d(1, 0.5, 0), 0);
        Assert.NotNull(dimension);
        var own = style.Duplicate();
        own.ToleranceUpperValue = 0.19;
        own.SetFieldOverride(DimensionStyle.Field.ToleranceUpperValue);
        Assert.True(dimension.SetOverrideDimStyle(own));
        Assert.True(dimension.IsPropertyOverridden(DimensionStyle.Field.ToleranceUpperValue)); // the repro's premise
        var edit = site.Edit();
        var gauge = edit.Blocks.Single(x => x.Name == "Gauge");
        var member = gauge.Members.Single();
        edit.Blocks[edit.Blocks.IndexOf(gauge)] = gauge with { Members = [.. gauge.Members, new ObjectEntry(Model.NameGuid("dimension"), dimension, member.Attributes)] };
        site = edit.Build();
        // One template: the base's style has the site's id, so the scaled style is a new entry and the member is restyled.
        var baseEdit = mm.Edit();
        var baseStyle = baseEdit.DimStyles[0].Duplicate();
        baseStyle.Id = style.Id;
        baseStyle.Name = style.Name;
        baseEdit.DimStyles[0] = baseStyle;
        mm = baseEdit.Build();

        var merged = ModelMerge.Merge([mm, site], []);
        var result = merged.Model.Blocks.Single(x => x.Name == "Gauge").Members.Select(e => e.Shared).OfType<LinearDimension>().Single();
        var mergedStyle = merged.Model.DimStyles.Single(d => d.Id == result.DimensionStyleId);
        using var seen = result.GetDimensionStyle(mergedStyle);
        bool listed = merged.Model.Losses.Any(l => l.Contains("annotation", StringComparison.Ordinal));
        output.WriteLine($"upper tolerance {seen.ToleranceUpperValue}, overridden {result.IsPropertyOverridden(DimensionStyle.Field.ToleranceUpperValue)}, listed {listed}");
        Assert.True(listed || result.IsPropertyOverridden(DimensionStyle.Field.ToleranceUpperValue) && Math.Abs(seen.ToleranceUpperValue - 190) < 1e-6,
            $"upper tolerance {seen.ToleranceUpperValue}, and no loss listed");
    });

    /// <summary>
    /// Sol's review round 2, item 5: a block member leader overrides its arrow block, a definition listed after the leader's
    /// own and given a new id by the merge (another model's definition of that name and id differs). The member was
    /// remapped before the arrow was in the block map, so it kept naming the other model's arrow. It follows now, and still
    /// does when its style is reassigned too.
    /// </summary>
    [RhinoTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReviewABlockMemberLeadersArrowFollowsTheMerge(bool restyled) => host.Run(() =>
    {
        string folder = Folder("review-member-arrow-" + restyled);
        Guid arrowId = Model.NameGuid("arrow");
        var first = Read(folder, "base.3dm", f =>
        {
            Model.Setup(f);
            int layer = Model.Layer(f, "A");
            Model.Block(f, "Arrow", [new LineCurve(Point3d.Origin, new Point3d(1, 1, 0))], [new ObjectAttributes { LayerIndex = layer }]);
            f.AllInstanceDefinitions.FindName("Arrow")!.Id = arrowId;
            Model.Add(f, new Point(Point3d.Origin), layer, "origin");
        });
        var tags = Read(folder, "tags.3dm", f =>
        {
            Model.Setup(f);
            int layer = Model.Layer(f, "A");
            var leader = Leader.Create("Tag", Plane.WorldXY, new DimensionStyle(), [new Point3d(0, 0, 0), new Point3d(100, 100, 0)]);
            Model.Block(f, "Tag", [leader], [new ObjectAttributes { LayerIndex = layer }]); // listed before the arrow
            Model.Block(f, "Arrow", [new LineCurve(Point3d.Origin, new Point3d(2, -1, 0))], [new ObjectAttributes { LayerIndex = layer }]);
            f.AllInstanceDefinitions.FindName("Arrow")!.Id = arrowId;
            Model.Add(f, new InstanceReferenceGeometry(f.AllInstanceDefinitions.FindName("Tag")!.Id, Transform.Identity), layer, "tag");
        });
        // The leader's arrow block override, set in memory (a file written by File3dm doesn't keep it).
        var tagEdit = tags.Edit();
        var tag = tagEdit.Blocks.Single(x => x.Name == "Tag");
        var entry = tag.Members.Single();
        var member = (Leader)entry.Geometry;
        member.LeaderArrowBlockId = arrowId;
        tagEdit.Blocks[tagEdit.Blocks.IndexOf(tag)] = tag with { Members = [new ObjectEntry(entry.Id, member, entry.Attributes)] };
        tags = tagEdit.Build();
        Assert.Equal(arrowId, member.LeaderArrowBlockId); // the repro's premise
        Assert.True(tags.Blocks.ToList().FindIndex(x => x.Name == "Tag") < tags.Blocks.ToList().FindIndex(x => x.Name == "Arrow"));
        if (restyled)
        {
            // Its style differs from the base's of the same name, so the merge renames it and points the leader at the copy.
            var edit = tags.Edit();
            int k = edit.DimStyles.FindIndex(d => d.Id == member.DimensionStyleId);
            var other = edit.DimStyles[k].Duplicate();
            other.TextHeight *= 3;
            edit.DimStyles[k] = other;
            tags = edit.Build();
            // One template: the base's style has the same id, so the differing one gets a new id and the leader is restyled.
            var baseEdit = first.Edit();
            var baseStyle = baseEdit.DimStyles[0].Duplicate();
            baseStyle.Id = other.Id;
            baseStyle.Name = other.Name;
            baseEdit.DimStyles[0] = baseStyle;
            first = baseEdit.Build();
        }
        var merged = ModelMerge.Merge([first, tags], []);
        var renamed = merged.Model.Blocks.Single(x => x.Name == "Arrow (tags)");
        Assert.NotEqual(arrowId, renamed.Id);
        var leaderNow = (Leader)merged.Model.Blocks.Single(x => x.Name == "Tag").Members.Single().Shared;
        Assert.Equal(renamed.Id, leaderNow.LeaderArrowBlockId);
        if (restyled) Assert.NotEqual(member.DimensionStyleId, leaderNow.DimensionStyleId);
        Assert.DoesNotContain(merged.Model.Losses, l => l.Contains("annotation", StringComparison.Ordinal));
    });

    /// <summary>
    /// Sol's review round 2, item 7: a Model merged with itself is two inputs, the second given new ids. Its two
    /// occurrences on the tally shared the first input's map, so the second copy's objects were missing and the first's
    /// doubled. Each occurrence is its own input now, and the tally passes by provenance.
    /// </summary>
    [RhinoFact]
    public void ReviewAModelMergedWithItselfTalliesByEachOccurrence() => host.Run(() =>
    {
        string folder = Folder("review-repeated-input");
        var a = Read(folder, "a.3dm", f =>
        {
            Model.Setup(f);
            int layer = Model.Layer(f, "A");
            for (int k = 0; k < 3; k++) Model.Add(f, new Point(new Point3d(k, 0, 0)), layer, $"p{k}");
        });
        var merged = ModelMerge.Merge([a, a], []).Model;
        Assert.Equal(6, merged.Objects.Count);
        var t = Tally(merged, [a, a]).Result;
        Assert.True(t.Pass, string.Join("; ", t.Why));
        Assert.All(t.Parts, p => Assert.True(p.ByProvenance));
        Assert.Equal(6, t.Accounted);
    });

    /// <summary>
    /// Sol's review round 4, item 2: a file's snapshot copies its definitions' member attributes; disposing it disposed the
    /// geometry and kept those native copies. They are disposed with it now. A Model's snapshot shares the Model's own
    /// attributes, which stay the Model's: never copied, never disposed by the snapshot.
    /// </summary>
    [RhinoFact]
    public void ReviewADisposedSnapshotDisposesTheMemberAttributesItOwns() => host.Run(() =>
    {
        string folder = Folder("review-snapshot-dispose");
        string path = Path.Combine(folder, "blocks.3dm");
        using (var f = new File3dm())
        {
            Model.Setup(f);
            int layer = Model.Layer(f, "Blocks");
            Model.Block(f, "Door", [new LineCurve(Point3d.Origin, new Point3d(0, 0, 2000)), new LineCurve(Point3d.Origin, new Point3d(900, 0, 0))],
                [Model.Attr(layer, "a"), Model.Attr(layer, "b")]);
            Assert.True(f.WriteWithLog(path, new File3dmWriteOptions(), out var log), log);
        }
        var snapshot = RhinoSnapshot.FromFile(path);
        var owned = snapshot.DefinitionAttributes.Values.SelectMany(a => a).ToList();
        Assert.Equal(2, owned.Count);
        Assert.All(owned, a => Assert.False(a.Disposed));
        snapshot.Dispose();
        Assert.All(owned, a => Assert.True(a.Disposed));

        var model = ModelReader.FromFile(path);
        var shared = model.Snapshot.DefinitionAttributes.Values.SelectMany(a => a).ToList();
        Assert.Equal(model.Blocks.Single().Members.Select(e => e.SharedAttributes), shared); // the Model's own, by reference
        model.Snapshot.Dispose(); // a Model's snapshot owns nothing
        Assert.All(shared, a => Assert.False(a.Disposed));
    });

    /// <summary>Item 11: a part in the same units with a tighter tolerance is warned about too.</summary>
    [RhinoFact]
    public void ReviewATighterToleranceInTheSameUnitsIsWarned() => host.Run(() =>
    {
        string folder = Folder("review-tolerance");
        var a = Read(folder, "a.3dm", f => { Model.Setup(f); Model.Add(f, new Point(Point3d.Origin), Model.Layer(f, "A"), "a"); });
        var b = Read(folder, "b.3dm", f => { Model.Setup(f); f.Settings.ModelAbsoluteTolerance = 0.001; Model.Add(f, new Point(new Point3d(1, 0, 0)), Model.Layer(f, "A"), "b"); });
        var merged = ModelMerge.Merge([a, b], []);
        Assert.Contains(merged.Warnings, w => w.StartsWith("b.3dm's absolute tolerance (0.001 Millimeters) is tighter than the base's (0.01 Millimeters)", StringComparison.Ordinal));
        Assert.DoesNotContain(merged.Warnings, w => w.Contains("scaled", StringComparison.Ordinal));
    });
}


internal static class SplitTestExtensions
{
    public static bool HasValue(this string? s) => s is not null;
}
