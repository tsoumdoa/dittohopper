using System.Diagnostics;
using System.Drawing;
using Rhino.DocObjects;
using Rhino.FileIO;
using Rhino.Geometry;
using Xunit;
using Xunit.Abstractions;
using RhinoDoc = Rhino.RhinoDoc;

namespace DittoHopper.Rhino.Tests;

/// <summary>Skipped unless DITTOHOPPER_RHINO_TESTS=1 and DITTOHOPPER_NOISE_REPORT=1, so the hook never runs it.</summary>
public sealed class NoiseFactAttribute : FactAttribute
{
    public NoiseFactAttribute()
    {
        if (!RhinoHost.Enabled || System.Environment.GetEnvironmentVariable("DITTOHOPPER_NOISE_REPORT") != "1")
            Skip = "Noise report: set DITTOHOPPER_RHINO_TESTS=1 and DITTOHOPPER_NOISE_REPORT=1 (see README.md).";
    }
}

/// <summary>
/// Realistic noise on generated building models (a few thousand objects, nested layers and blocks, groups,
/// user text): reported rows against true changes, wrong pairings, and timings, printed for each pair. It
/// reports rather than gates; nothing is written to the repository.
/// </summary>
[Collection("Rhino")]
[Trait("Category", "NoiseReport")]
public sealed class NoiseReportTests(RhinoHost host, ITestOutputHelper output)
{
    private const double Storey = BuildingModel.Storey;

    [NoiseFact]
    public void Report() => host.Run(() =>
    {
        output.WriteLine("| pair | objects A / B | true changes | rows | noise | wrong pairings | snapshot A | snapshot B | diff |");
        output.WriteLine("| --- | --- | --- | --- | --- | --- | --- | --- | --- |");

        Measure("(a) consultant revision", FixturePair.Create("noise-consultant", Building, ConsultantRevision), trueChanges: 6);
        Measure("(b) GH re-bake of every Facade::Panels layer", FixturePair.Create("noise-rebake", Building, b => Rebake(b, "Panels", jitter: 0)), 0);
        Measure("(b') same, geometry jittered 1e-6 mm", FixturePair.Create("noise-rebake-jitter", Building, b => Rebake(b, "Panels", jitter: 1e-6)), 0);
        Measure("(b'') same, geometry jittered 1e-4 mm", FixturePair.Create("noise-rebake-jitter4", Building, b => Rebake(b, "Panels", jitter: 1e-4)), 0);
        Measure("(d) L03 columns converted to Breps in place, GUIDs kept", FixturePair.Create("noise-convert", Building, ConvertInPlace), 0);

        var roundTrip = FixturePair.Create("noise-roundtrip", Building, _ => { });
        using var doc = RhinoDoc.OpenHeadless(roundTrip.A) ?? throw new InvalidOperationException("Could not open A.");
        string saved = Path.Combine(Path.GetDirectoryName(roundTrip.A)!, "B-saved.3dm");
        Assert.True(doc.Write3dmFile(saved, new FileWriteOptions()));
        Measure("(c) open in Rhino, save, no edits", roundTrip with { B = saved }, 0);
        MeasureDoc("(c') open in Rhino vs its file", roundTrip.A, doc);
    });

    private void Measure(string name, FixturePair pair, int trueChanges)
    {
        var clock = Stopwatch.StartNew();
        using var a = RhinoSnapshot.FromFile(pair.A);
        var snapA = clock.Elapsed;
        clock.Restart();
        using var b = RhinoSnapshot.FromFile(pair.B);
        Print(name, a, b, snapA, clock.Elapsed, trueChanges);
    }

    private void MeasureDoc(string name, string file, RhinoDoc doc)
    {
        var clock = Stopwatch.StartNew();
        using var a = RhinoSnapshot.FromFile(file);
        var snapA = clock.Elapsed;
        clock.Restart();
        using var b = RhinoSnapshot.FromDocument(doc);
        Print(name, a, b, snapA, clock.Elapsed, 0);
    }

    private void Print(string name, RhinoSnapshot a, RhinoSnapshot b, TimeSpan snapA, TimeSpan snapB, int trueChanges)
    {
        var run = Fixture.Diff(a, b, snapA + snapB);
        output.WriteLine($"| {name} | {a.Model.Objects.Count} / {b.Model.Objects.Count} | {trueChanges} | {run.Rows} | {run.Noise(trueChanges)} | " +
            $"{run.WrongPairings} | {snapA.TotalMilliseconds:F0} ms | {snapB.TotalMilliseconds:F0} ms | {run.DiffTime.TotalMilliseconds:F0} ms |");
        foreach (var e in run.Result.TableEvents)
            output.WriteLine($"    event: {e.Table} {e.Kind} {e.Label} {e.Property} {e.From} → {e.To}");
        foreach (var s in run.Result.ChangeSets)
            output.WriteLine($"    set: {s.Kind} {s.Layer} {s.Change?.Property} {s.Change?.Key} {s.Change?.From} → {s.Change?.To} ×{s.Objects.Count}");
        foreach (var g in run.Result.Geometry.GroupBy(g => (g.Level, g.Detail)))
            output.WriteLine($"    geometry: {g.Key.Level} {g.Key.Detail} ×{g.Count()}");
        output.WriteLine("    matched by: " + string.Join(", ", run.Result.Matches.GroupBy(m => m.By).Select(g => $"{g.Key} {g.Count()}")));
    }

    private static void Building(File3dm f) => BuildingModel.Build(f);

    /// <summary>
    /// Six intended edits, plus a partial rebuild that loses GUIDs: L04's panels and mullions re-created as
    /// they were, and L04's columns re-created as Breps (exported through another tool).
    /// </summary>
    private static void ConsultantRevision(File3dm b)
    {
        foreach (int n in new[] { 10, 11, 12 }) Model.Transform(b, $"column-5-{n}", Transform.Translation(50, 0, 0));
        LayerAt(b, "L02::Walls").Color = Color.Red;
        LayerAt(b, "L09::Furniture").Name = "FF&E";
        b.Objects.Delete(Enumerable.Range(0, 5).Select(w => Model.Find(b, $"window-7-{w}").Id).ToList());
        int walls = LayerAt(b, "L08::Walls").Index;
        for (int w = 0; w < 4; w++)
            Model.Add(b, Brep.CreateFromBox(new BoundingBox(new Point3d(w * 5000 + 40000, 70000, 32000), new Point3d(w * 5000 + 44000, 70200, 35500))), walls, $"new-wall-{w}");
        foreach (int n in new[] { 3, 4 }) Model.Find(b, $"column-1-{n}").Attributes.SetUserString("fire", "R90");

        Recreate(b, o => LayerOf(b, o) is "L04::Facade::Panels" or "L04::Facade::Mullions", g => g);
        Recreate(b, o => LayerOf(b, o) == "L04::Structure::Columns" && o.Geometry is Extrusion, g => ((Extrusion)g).ToBrep(true));
    }

    /// <summary>ConvertExtrusion: the same objects, now Breps, keeping their GUIDs.</summary>
    private static void ConvertInPlace(File3dm b)
    {
        foreach (var o in Model.All(b).Where(o => LayerOf(b, o) == "L03::Structure::Columns" && o.Geometry is Extrusion))
            Model.Replace(b, o.Attributes.GetUserString(Model.TruthKey), ((Extrusion)o.Geometry).ToBrep(true));
    }

    /// <summary>A Grasshopper re-bake: every object on the named leaf layers deleted and baked again, in reverse order.</summary>
    private static void Rebake(File3dm b, string leaf, double jitter) =>
        Recreate(b, o => LayerOf(b, o).EndsWith("::" + leaf, StringComparison.Ordinal), g =>
        {
            if (jitter != 0) g.Translate(jitter, -jitter, jitter);
            return g;
        });

    /// <summary>Deletes matching objects and adds them again with new GUIDs (same attributes otherwise), last first.</summary>
    private static void Recreate(File3dm b, Func<File3dmObject, bool> which, Func<GeometryBase, GeometryBase> rebuild)
    {
        var chosen = Model.All(b).Where(which).Select(o => (Geometry: o.Geometry.Duplicate(), Attributes: o.Attributes.Duplicate(), o.Id)).ToList();
        b.Objects.Delete(chosen.Select(c => c.Id).ToList());
        foreach (var (geometry, attributes, _) in Enumerable.Reverse(chosen))
        {
            attributes.ObjectId = Guid.Empty;
            Model.Add(b, rebuild(geometry), attributes);
        }
    }

    private static string LayerOf(File3dm f, File3dmObject o) => f.AllLayers.FindIndex(o.Attributes.LayerIndex).FullPath;

    private static Layer LayerAt(File3dm f, string path)
    {
        foreach (var l in f.AllLayers) if (l.FullPath == path) return l;
        throw new InvalidOperationException($"No layer '{path}'.");
    }

    private static Guid IdefId(File3dm f, int index)
    {
        foreach (var d in f.AllInstanceDefinitions) if (d.Index == index) return d.Id;
        throw new InvalidOperationException($"No block {index}.");
    }

    private static PolylineCurve Rectangle(double x, double y, double z, double w, double h) =>
        new([new Point3d(x, y, z), new Point3d(x + w, y, z), new Point3d(x + w, y + h, z), new Point3d(x, y + h, z), new Point3d(x, y, z)]);
}
