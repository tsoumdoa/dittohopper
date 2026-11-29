using DittoHopper.Core;
using Rhino.DocObjects;
using Rhino.FileIO;
using Rhino.Geometry;
using Xunit;
using Xunit.Abstractions;
using RhinoDoc = Rhino.RhinoDoc;
using DModel = DittoHopper.Rhino.Model;

namespace DittoHopper.Rhino.Tests;

/// <summary>
/// The v3 Model: reading every table, copy-on-write with per-entry caching, the exact fingerprint, and writes that round
/// trip (versions 8 and 7) through a temp file and a swap, with faults injected between temp and swap. Fixtures are
/// generated into temp folders at run time; no .3dm is committed.
/// </summary>
[Collection("Rhino")]
[Trait("Category", "RhinoIntegration")]
public sealed class ModelTests(RhinoHost host, ITestOutputHelper output)
{
    private static string Folder(string name) => Directory.CreateDirectory(Path.Combine(FixturePair.RunDirectory, "model-" + name)).FullName;

    private static string Rich(string name)
    {
        string path = Path.Combine(Folder(name), "rich.3dm");
        using var f = new File3dm();
        RichModel.Build(f);
        Assert.True(f.WriteWithLog(path, new File3dmWriteOptions(), out var log), log);
        return path;
    }

    private static int Changes(DiffResult r) => r.ChangeSets.Count + r.TableEvents.Count;

    private void Explain(DModel a, DModel b)
    {
        foreach (var section in new[] { "settings", "layer", "material", "linetype", "dimstyle", "group", "hatch-pattern", "block", "object", "text", "carried" })
            foreach (var key in Fingerprint.Differing(a.Fingerprint, b.Fingerprint, section))
            {
                string what = section == "object" && Guid.TryParse(key, out var id)
                    ? (a.Objects.FirstOrDefault(o => o.Id == id) ?? b.Objects.FirstOrDefault(o => o.Id == id))?.Geometry.GetType().Name ?? "?" : "";
                output.WriteLine($"differs: {section} {key} {what}");
                if (section == "object" && Guid.TryParse(key, out var oid) && a.Objects.FirstOrDefault(o => o.Id == oid) is { } x && b.Objects.FirstOrDefault(o => o.Id == oid) is { } y)
                {
                    string jx = x.Geometry.ToJSON(new SerializationOptions { WriteUserData = true }), jy = y.Geometry.ToJSON(new SerializationOptions { WriteUserData = true });
                    int at = Enumerable.Range(0, Math.Min(jx.Length, jy.Length)).FirstOrDefault(i => jx[i] != jy[i], -1);
                    output.WriteLine($"   geometry equal {x.GeometryPrint == y.GeometryPrint}; json {jx.Length} vs {jy.Length}, first diff at {at}: {(at >= 0 ? jx.Substring(Math.Max(0, at - 20), 60) + " / " + jy.Substring(Math.Max(0, at - 20), 60) : "")}");
                }
                if (section == "dimstyle")
                    output.WriteLine($"   a: {string.Join(", ", a.DimStyles.Select(d => d.Name + ":" + d.Id))}; b: {string.Join(", ", b.DimStyles.Select(d => d.Name + ":" + d.Id))}");
            }
        output.WriteLine($"carried a: {string.Join(", ", a.Carried.Prints.Select(p => p.Key))}; b: {string.Join(", ", b.Carried.Prints.Select(p => p.Key))}");
    }

    [RhinoFact]
    public void AModelReadFromAFileCarriesEveryTable() => host.Run(() =>
    {
        var m = ModelReader.FromFile(Rich("tables"));
        Assert.Equal("rich", m.Name);
        Assert.Equal("rich.3dm", m.Label);
        Assert.Equal(global::Rhino.UnitSystem.Millimeters, m.Settings.Units);
        Assert.Equal(0.01, m.Settings.AbsoluteTolerance);
        Assert.Equal(0.02, m.Settings.RelativeTolerance);
        Assert.Contains(m.Layers, l => l.Name == "Columns");
        Assert.Contains(m.Materials, x => x.Name == "Steel");
        Assert.Contains(m.Linetypes, x => x.Name == "Dash");
        Assert.Contains(m.Groups, x => x.Name == "Pair");
        Assert.NotEmpty(m.DimStyles);
        Assert.NotEmpty(m.HatchPatterns);
        Assert.Equal(["Bay", "Panel"], m.Blocks.Select(b => b.Name).Order());
        Assert.Equal(Samples.All.Count + 5, m.Objects.Count);
        Assert.Contains(m.DocumentText, kv => kv.Key == "Project" && kv.Value == "Tower");
        Assert.Contains(m.Carried.Prints, p => p.Key == "cplane:Level 3");
        Assert.Contains(m.Carried.Prints, p => p.Key == "notes");
        Assert.Contains(m.Carried.Prints, p => p.Key == "earth");
        var origin = Assert.Single(m.Sources);
        Assert.NotNull(origin.Version);
        Assert.Null(origin.Document);
        output.WriteLine("Losses: " + string.Join(" | ", m.Losses));
        Assert.Contains(m.Losses, l => l.Contains("plain text"));
        // The snapshot is derived once and is the diff core's model.
        Assert.Same(m.Snapshot, m.Snapshot);
        Assert.Equal(m.Objects.Count, m.Snapshot.Model.Objects.Count);
    });

    /// <summary>write-roundtrip: Open → Write to a new path → Open again gives 0 changes and the same fingerprint, in version 8 and 7.</summary>
    [RhinoFact]
    public void AWriteRoundTripsWithTheSameFingerprintAndNoChanges() => host.Run(() =>
    {
        string source = Rich("roundtrip");
        var a = ModelReader.FromFile(source);
        foreach (int version in ModelWriter.Versions)
        {
            string target = Path.Combine(Path.GetDirectoryName(source)!, $"written-v{version}.3dm");
            ModelWriter.Write(a, target, version);
            Assert.Equal(version * 10, File3dm.ReadArchiveVersion(target));
            var b = ModelReader.FromFile(target);
            Explain(a, b);
            Assert.Equal(a.Fingerprint.Value, b.Fingerprint.Value);
            var diff = RhinoDiff.Diff(a.Snapshot, b.Snapshot);
            output.WriteLine($"v{version}: {Describe.Summary(diff)}");
            Assert.Equal(0, Changes(diff));
            Assert.Equal(a.Objects.Count, b.Objects.Count);
            Assert.Equal(a.Blocks.Select(x => (x.Id, x.Name)).Order(), b.Blocks.Select(x => (x.Id, x.Name)).Order());
            Assert.Equal(a.Layers.Select(x => x.Id).Order(), b.Layers.Select(x => x.Id).Order());
            Assert.Equal(a.Settings, b.Settings);
            // And a second write of what was read back is the same again.
            string again = Path.Combine(Path.GetDirectoryName(source)!, $"again-v{version}.3dm");
            ModelWriter.Write(b, again, version);
            var c = ModelReader.FromFile(again);
            Explain(b, c);
            Assert.Equal(b.Fingerprint.Value, c.Fingerprint.Value);
        }
    });

    /// <summary>A filtered Model renumbers its tables when written; every reference follows.</summary>
    [RhinoFact]
    public void AFilteredModelWritesWithItsReferencesRenumbered() => host.Run(() =>
    {
        string source = Rich("filtered");
        var all = ModelReader.FromFile(source);
        var facade = ModelFilter.Layers(all, new LayerPatterns(["Facade"]));
        Assert.Equal(["Facade"], facade.Layers.Select(l => l.Name).Order());
        Assert.Equal(["Bay", "Panel"], facade.Blocks.Select(b => b.Name).Order());
        Assert.Contains(facade.Materials, x => x.Name == "Steel");
        Assert.Empty(facade.Groups);
        var columns = ModelFilter.Layers(all, new LayerPatterns(["Structure::*"]));
        Assert.Equal(["Columns", "Structure"], columns.Layers.Select(l => l.Name).Order());
        Assert.Contains(columns.Groups, x => x.Name == "Pair");

        foreach (var m in new[] { facade, columns })
        {
            string target = Path.Combine(Path.GetDirectoryName(source)!, $"filtered-{m.Objects.Count}.3dm");
            ModelWriter.Write(m, target, 8);
            var back = ModelReader.FromFile(target);
            Explain(m, back);
            Assert.Equal(m.Fingerprint.Value, back.Fingerprint.Value);
            Assert.Equal(0, Changes(RhinoDiff.Diff(m.Snapshot, back.Snapshot)));
        }
        // The facade layer still points at the steel material, by id, in the file written without the other tables' entries.
        var written = ModelReader.FromFile(Path.Combine(Path.GetDirectoryName(source)!, $"filtered-{facade.Objects.Count}.3dm"));
        var layer = written.Layers.Single(l => l.Name == "Facade");
        Assert.Equal("Steel", written.Materials.Single(x => x.Index == layer.RenderMaterialIndex).Name);
    });

    [RhinoFact]
    public void ALiveDocumentModelWritesAndReadsBackTheSame() => host.Run(() =>
    {
        string source = Rich("live");
        var doc = RhinoDoc.OpenHeadless(source);
        try
        {
            var live = ModelReader.FromDocument(doc);
            var origin = Assert.Single(live.Sources);
            Assert.Equal(doc.RuntimeSerialNumber, origin.Document);
            Assert.False(live.OutOfDate);
            Assert.Equal(doc.RuntimeSerialNumber, live.Snapshot.DocumentSerialNumber);
            string target = Path.Combine(Path.GetDirectoryName(source)!, "from-live.3dm");
            ModelWriter.Write(live, target, 8);
            var back = ModelReader.FromFile(target);
            Explain(live, back);
            Assert.Equal(live.Fingerprint.Value, back.Fingerprint.Value);
            Assert.Equal(0, Changes(RhinoDiff.Diff(live.Snapshot, back.Snapshot)));
            DocumentChanges.Note(doc);
            Assert.True(live.OutOfDate);
        }
        finally { doc.Dispose(); }
    });

    [RhinoFact]
    public void CopyOnWriteSharesEntriesAndHashesOnlyWhatChanged() => host.Run(() =>
    {
        var m = ModelReader.FromFile(Rich("cow"));
        _ = m.Snapshot;
        Assert.All(m.Objects, o => Assert.Equal(1, o.SnapshotRuns));
        var filtered = ModelFilter.Layers(m, new LayerPatterns(["Samples"]));
        Assert.All(filtered.Objects, o => Assert.Contains(o, m.Objects));
        _ = filtered.Snapshot;
        Assert.All(m.Objects, o => Assert.Equal(1, o.SnapshotRuns));

        var edit = m.Edit();
        var first = edit.Objects[0];
        var moved = first.Geometry.Duplicate();
        moved.Translate(0, 0, 100);
        edit.Objects[0] = new ObjectEntry(first.Id, moved, first.Attributes);
        var changed = edit.Build();
        var diff = RhinoDiff.Diff(m.Snapshot, changed.Snapshot);
        Assert.Single(diff.ChangeSets);
        Assert.Equal(1, changed.Objects[0].SnapshotRuns);
        Assert.All(m.Objects, o => Assert.Equal(1, o.SnapshotRuns));
        // The input is untouched.
        Assert.Same(first, m.Objects[0]);
        Assert.NotEqual(m.Fingerprint.Value, changed.Fingerprint.Value);
        Assert.Equal([first.Id.ToString()], Fingerprint.Differing(m.Fingerprint, changed.Fingerprint, ModelFingerprint.Objects));
    });

    private static (DModel Model, string[] Paths) Three(string name)
    {
        string source = Rich(name);
        var m = ModelReader.FromFile(source);
        string folder = Path.GetDirectoryName(source)!;
        string[] paths = [Path.Combine(folder, "one.3dm"), Path.Combine(folder, "two.3dm"), Path.Combine(folder, "sub", "three.3dm")];
        // one and two exist with other content; three is new, in a folder that doesn't exist yet.
        foreach (var p in paths.Take(2)) File.WriteAllBytes(p, File.ReadAllBytes(source)[..100]);
        return (m, paths);
    }

    private static Dictionary<string, (byte[] Bytes, DateTime Time)?> Disk(IEnumerable<string> paths) =>
        paths.ToDictionary(p => p, p => File.Exists(p) ? (File.ReadAllBytes(p), File.GetLastWriteTimeUtc(p)) : ((byte[], DateTime)?)null);

    private static List<WriteJob> Jobs(DModel m, string[] paths) => [.. paths.Select(p => new WriteJob(m, p, FileVersion.Of(p)))];

    private static void Untouched(Dictionary<string, (byte[] Bytes, DateTime Time)?> before)
    {
        foreach (var (path, was) in before)
        {
            if (was is null) Assert.False(File.Exists(path), $"{path} was created");
            else
            {
                Assert.Equal(was.Value.Bytes, File.ReadAllBytes(path));
                Assert.Equal(was.Value.Time, File.GetLastWriteTimeUtc(path));
            }
        }
    }

    private static void NoTemps(string folder) =>
        Assert.Empty(Directory.EnumerateFiles(folder, "*.tmp", SearchOption.AllDirectories));

    /// <summary>A failure while writing a temp file leaves every target untouched, and no temp file behind.</summary>
    [RhinoFact]
    public void AFailedTempFileLeavesEveryTargetUntouched() => host.Run(() =>
    {
        var (m, paths) = Three("temp-fault");
        var before = Disk(paths);
        ModelWrite.AfterTemp = p => { if (p == paths[1]) throw new IOException("disk full (injected)"); };
        try
        {
            var outcomes = ModelWrite.WriteAll(Jobs(m, paths), backup: true, 8, allOrNothing: false);
            Assert.All(outcomes, o => Assert.False(o.Written));
            Assert.All(outcomes, o => Assert.Contains("no file was changed", o.Message));
        }
        finally { ModelWrite.AfterTemp = null; }
        Untouched(before);
        NoTemps(Path.GetDirectoryName(paths[0])!);
        Assert.False(File.Exists(ModelWrite.BackupPath(paths[0])));
    });

    /// <summary>A fault between temp and swap: the files already swapped stay written, and the rest are reported per file.</summary>
    [RhinoFact]
    public void AFaultBetweenTempAndSwapIsReportedPerFile() => host.Run(() =>
    {
        var (m, paths) = Three("swap-fault");
        var before = Disk(paths);
        ModelWrite.BeforeSwap = p => { if (p == paths[1]) throw new IOException("swap failed (injected)"); };
        IReadOnlyList<WriteOutcome> outcomes;
        try
        {
            outcomes = ModelWrite.WriteAll(Jobs(m, paths), backup: true, 8, allOrNothing: false);
        }
        finally { ModelWrite.BeforeSwap = null; }
        Assert.Equal([true, false, true], outcomes.Select(o => o.Written));
        Assert.Contains("swap failed", outcomes[1].Message);
        Untouched(new() { [paths[1]] = before[paths[1]] });
        Assert.Equal(m.Fingerprint.Value, ModelReader.FromFile(paths[0]).Fingerprint.Value);
        Assert.Equal(m.Fingerprint.Value, ModelReader.FromFile(paths[2]).Fingerprint.Value);
        // Backup keeps the replaced file, one generation; a new file has none.
        Assert.Equal(before[paths[0]]!.Value.Bytes, File.ReadAllBytes(ModelWrite.BackupPath(paths[0])));
        Assert.False(File.Exists(ModelWrite.BackupPath(paths[2])));
        Assert.Equal(FileVersion.Of(paths[0]), outcomes[0].Version);
        NoTemps(Path.GetDirectoryName(paths[0])!);
    });

    /// <summary>A file another program holds (a sharing violation), changed on disk since the review, or locked by Rhino is not written.</summary>
    [RhinoFact]
    public void HeldChangedAndLockedTargetsAreNotWritten() => host.Run(() =>
    {
        var (m, paths) = Three("held");
        var jobs = Jobs(m, paths);
        var before = Disk(paths);
        using (new FileStream(paths[0], FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Contains("another program holds it", ModelWrite.Refusal(paths[0]));
            // With a Gate the write is all or nothing: nothing is written.
            var all = ModelWrite.WriteAll(jobs, backup: false, 8, allOrNothing: true);
            Assert.All(all, o => Assert.False(o.Written));
            Untouched(new() { [paths[1]] = before[paths[1]], [paths[2]] = before[paths[2]] });
            var some = ModelWrite.WriteAll(jobs, backup: false, 8, allOrNothing: false);
            Assert.Equal([false, true, true], some.Select(o => o.Written));
            Assert.Contains("another program holds it", some[0].Message);
        }
        // two.3dm changed on disk after its review (its job still has the old version): not written.
        File.AppendAllText(paths[1], "x");
        var raced = ModelWrite.WriteAll([new WriteJob(m, paths[1], jobs[1].Reviewed)], backup: false, 8, allOrNothing: false);
        Assert.Contains("changed on disk since this review", Assert.Single(raced).Message);
        // A Rhino lock file beside the target.
        string lockFile = ModelWrite.LockFiles(paths[0]).First();
        File.WriteAllText(lockFile, "");
        try
        {
            Assert.Contains("another Rhino has it open", ModelWrite.Refusal(paths[0]));
        }
        finally { File.Delete(lockFile); }
        Assert.Null(ModelWrite.Refusal(paths[0]));
        NoTemps(Path.GetDirectoryName(paths[0])!);
    });

    [RhinoFact]
    public void ATargetOpenInRhinoIsRefused() => host.Run(() =>
    {
        string source = Rich("open");
        var doc = RhinoDoc.OpenHeadless(source);
        try
        {
            Assert.Contains("open in Rhino", ModelWrite.Refusal(Path.GetFullPath(source)));
        }
        finally { doc.Dispose(); }
    });

    /// <summary>The shared file cache reads each file version once for every reader, and drops what nobody uses.</summary>
    [RhinoFact]
    public void TheFileCacheReadsEachVersionOnceForEveryReader() => host.Run(() =>
    {
        string path = Rich("cache");
        var version = FileVersion.Of(path)!.Value;
        object r1 = new(), r2 = new();
        int reads = ModelFiles.Reads;
        var m1 = ModelFiles.Get(path, version, null, out string k1);
        var m2 = ModelFiles.Get(path, version, null, out string k2);
        Assert.Same(m1, m2);
        Assert.Equal(reads + 1, ModelFiles.Reads);
        ModelFiles.Retain(r1, [k1]);
        ModelFiles.Retain(r2, [k2]);
        ModelFiles.Release(r1);
        Assert.Same(m1, ModelFiles.Get(path, version, null, out _));
        ModelFiles.Release(r2);
        Assert.NotSame(m1, ModelFiles.Get(path, version, null, out _));
        Assert.Equal(reads + 2, ModelFiles.Reads);
    });
}
