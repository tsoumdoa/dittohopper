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
        foreach (var section in new[] { "settings", "cplane", "text", "layer", "material", "linetype", "dimstyle", "group", "hatch-pattern", "block", "object" })
            foreach (var key in Fingerprint.Differing(a.Fingerprint, b.Fingerprint, section))
            {
                string what = section == "object" && Guid.TryParse(key, out var id)
                    ? (a.Objects.FirstOrDefault(o => o.Id == id) ?? b.Objects.FirstOrDefault(o => o.Id == id))?.Shared.GetType().Name ?? "?" : "";
                output.WriteLine($"differs: {section} {key} {what}");
            }
    }

    private static readonly string[] Sections = ["settings", "cplane", "text", "layer", "material", "linetype", "dimstyle", "group", "hatch-pattern", "block", "object"];

    /// <summary>Object keys that differ for a reason other than SubD, whose serialization holds a runtime serial (accepted: rewritten).</summary>
    private static List<string> NotSubD(DModel a, DModel b, IEnumerable<string> keys)
    {
        var subd = a.Objects.Concat(b.Objects).Where(o => o.Shared is SubD).Select(o => o.Id.ToString()).ToHashSet();
        return [.. keys.Where(k => !subd.Contains(k))];
    }

    /// <summary>The fingerprints agree in every section, every object but SubD included.</summary>
    private void Same(DModel a, DModel b)
    {
        Explain(a, b);
        foreach (var section in Sections)
        {
            var keys = Fingerprint.Differing(a.Fingerprint, b.Fingerprint, section);
            Assert.Empty(section == ModelFingerprint.Objects ? NotSubD(a, b, keys) : keys);
        }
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
        Assert.Equal(1, m.Fingerprint.Count("cplane"));
        using (var built = ModelWriter.Build(m, []))
        {
            Assert.Equal("Issued for review", built.Notes.Notes);
            Assert.Equal(51.5, built.EarthAnchorPoint.EarthBasepointLatitude);
            Assert.Equal("Level 3", Assert.Single(built.AllNamedConstructionPlanes).Name);
        }
        var origin = Assert.Single(m.Sources);
        Assert.NotNull(origin.Version);
        Assert.Null(origin.Document);
        output.WriteLine("Losses: " + string.Join(" | ", m.Losses));
        Assert.DoesNotContain(m.Losses, l => l.Contains("text object")); // its text is plain: written as it is
        // The snapshot is derived once and is the diff core's model.
        Assert.Same(m.Snapshot, m.Snapshot);
        Assert.Equal(m.Objects.Count, m.Snapshot.Model.Objects.Count);
    });

    /// <summary>
    /// Fix pack (0.3.0-beta.4), item 2: text is written as plain text, so a warning is due only when a text has formatting
    /// the plain text drops. Plain text (made plain, or as rich text with nothing but its font) and a field are written as
    /// they are: no warning. Bold or underlined words, a second font, a mask, a frame, wrapping and rotation are lost: each
    /// counted, once. Sol's review of PR #16: an InView text came back InPlane and a dimension scale of 5 came back 1, with
    /// no warning (a list of fields missed them): what a text shows is compared whole now (<see cref="ModelFingerprint.TextLook"/>).
    /// Item 6: a text's user data and attributes are audited too; user text it keeps isn't a loss.
    /// </summary>
    [RhinoFact]
    public void OnlyTextWithFormattingTheWriterDropsIsWarned() => host.Run(() =>
    {
        string folder = Folder("text-formatting-" + Guid.NewGuid().ToString("N")[..6]);
        DModel Texts(string name, params (string Name, Func<DimensionStyle, TextEntity> Make)[] texts)
        {
            using var doc = RhinoDoc.CreateHeadless(null);
            doc.ModelUnitSystem = global::Rhino.UnitSystem.Millimeters;
            foreach (var (label, make) in texts) doc.Objects.AddText(make(doc.DimStyles.Current), new ObjectAttributes { Name = label });
            string path = Path.Combine(folder, name + ".3dm");
            Assert.True(doc.Write3dmFile(path, new FileWriteOptions()));
            return ModelReader.FromFile(path);
        }
        TextEntity Make(DimensionStyle s, string words, Action<TextEntity>? set = null)
        {
            var t = TextEntity.Create(words, Plane.WorldXY, s, false, 0, 0);
            set?.Invoke(t);
            return t;
        }
        var plain = Texts("plain",
            ("plain", s => Make(s, "Level 03")),
            ("rich but plain", s => TextEntity.CreateWithRichText(@"{\rtf1\deff0{\fonttbl{\f0 Arial;}}\f0\fs20 Level 04\par}", Plane.WorldXY, s, false, 0, 0)),
            ("field", s => Make(s, "%<FileName()>%")),
            ("centred", s => Make(s, "Core", t => t.Justification = TextJustification.MiddleCenter)),
            ("taller", s => Make(s, "Tall", t => t.TextHeight = 7)),
            ("user text", s => Make(s, "Tagged", t => t.SetUserString("status", "issued"))));
        output.WriteLine("plain: " + string.Join(" | ", plain.Losses));
        Assert.DoesNotContain(plain.Losses, l => l.Contains("text object") || l.Contains("TextEntity") || l.Contains("attributes"));
        var formatted = Texts("formatted",
            ("plain", s => Make(s, "Level 03")),
            ("bold word", s => TextEntity.CreateWithRichText(@"{\rtf1\deff0{\fonttbl{\f0 Arial;}}\f0 Level {\b 03}}", Plane.WorldXY, s, false, 0, 0)),
            ("second font", s => TextEntity.CreateWithRichText(@"{\rtf1\deff0{\fonttbl{\f0 Arial;}{\f1 Courier New;}}\f0 Level {\f1 03}}", Plane.WorldXY, s, false, 0, 0)),
            ("underlined", s => Make(s, "Note", t => t.SetUnderline(true))),
            ("masked", s => Make(s, "Masked", t => t.MaskEnabled = true)),
            ("framed", s => Make(s, "Framed", t => { t.MaskEnabled = true; t.MaskFrame = DimensionStyle.MaskFrame.RectFrame; })),
            ("wrapped", s => TextEntity.Create("A long note that wraps", Plane.WorldXY, s, true, 300, 0)),
            ("rotated", s => TextEntity.Create("Rotated", Plane.WorldXY, s, false, 0, 0.3)),
            ("in view", s => Make(s, "Faces the view", t => t.TextOrientation = TextOrientation.InView)),
            ("scaled", s => Make(s, "Scaled", t => t.DimensionScale = 5)),
            ("user data", s => Make(s, "Data", t => t.UserDictionary.Set("weight", 5))),
            // A font the Model has no style for: the writer's AddText makes one, the clean-up drops it, and Arial comes back.
            ("times", s => Make(s, "Serif", t => t.Font = global::Rhino.DocObjects.Font.FromQuartetProperties("Times New Roman", false, false))));
        output.WriteLine("formatted: " + string.Join(" | ", formatted.Losses));
        Assert.Equal("10 text objects lose their formatting (bold or underlined words, a mask or frame, orientation, scale, wrapping or rotation, say): RhinoCommon's file writer writes text as plain text",
            Assert.Single(formatted.Losses, l => l.Contains("text object")));
        Assert.Equal("1 TextEntity object can't be written exactly: RhinoCommon's file writer drops some of its data (user data, say)",
            Assert.Single(formatted.Losses, l => l.Contains("TextEntity")));
    });

    /// <summary>
    /// Sol's second review of PR #16, item 1: a text's fonts were compared by their type alone, so Arial and Times New Roman
    /// looked alike. They are compared by every field now (face, family, weight, bold, italic…); the same font still alike.
    /// (A text's Font reports a font set on the text itself; a style's font is in its effective style, compared whole.)
    /// </summary>
    [RhinoFact]
    public void ATextsFontIsComparedByItsFields() => host.Run(() =>
    {
        string folder = Folder("text-fonts-" + Guid.NewGuid().ToString("N")[..6]);
        // As the audit sees text: read from a file, the font set on the text (a style's font is in the effective style, compared whole).
        IReadOnlyDictionary<string, UInt128> Look(string font)
        {
            using var doc = RhinoDoc.CreateHeadless(null);
            var t = TextEntity.Create("Level 03", Plane.WorldXY, doc.DimStyles.Current, false, 0, 0);
            t.Font = global::Rhino.DocObjects.Font.FromQuartetProperties(font, false, false);
            doc.Objects.AddText(t);
            string path = Path.Combine(folder, font + ".3dm");
            Assert.True(doc.Write3dmFile(path, new FileWriteOptions()));
            var m = ModelReader.FromFile(path);
            var text = (TextEntity)m.Objects.Single().Shared;
            return ModelFingerprint.TextLook(text, m.DimStyles.First(d => d.Id == text.DimensionStyleId));
        }
        var arial = Look("Arial");
        var times = Look("Times New Roman");
        Assert.NotEqual(arial["Font"], times["Font"]);
        Assert.Equal(arial, Look("Arial"));
        // The first character's font, as a text made in memory reports it.
        using var style = new DimensionStyle();
        IReadOnlyDictionary<string, UInt128> First(string font)
        {
            using var t = TextEntity.Create("Level 03", Plane.WorldXY, style, false, 0, 0);
            t.Font = global::Rhino.DocObjects.Font.FromQuartetProperties(font, false, false);
            return ModelFingerprint.TextLook(t, style);
        }
        Assert.NotEqual(First("Arial")["FirstCharFont"], First("Times New Roman")["FirstCharFont"]);
        Assert.Equal(First("Arial")["FirstCharFont"], First("Arial")["FirstCharFont"]);
        // What can't be compared exactly (a type it doesn't know, a getter that throws) is unverifiable, never "alike".
        Assert.Null(ModelFingerprint.Exact(new List<int> { 1 }));
        Assert.Null(ModelFingerprint.Exact(new Throws()));
        Assert.NotNull(ModelFingerprint.Exact(Plane.WorldXY));
        Assert.NotEqual(ModelFingerprint.Exact(Plane.WorldXY), ModelFingerprint.Exact(Plane.WorldYZ));
        // Sol's third review, item 6: a struct that keeps its values in fields (two different Vector2 hashed alike by their
        // properties) can't be compared: unverifiable.
        Assert.Null(ModelFingerprint.Exact(new System.Numerics.Vector2(1, 2)));
        Assert.Null(ModelFingerprint.Exact(new System.Numerics.Vector2(3, 4)));
        Assert.NotEqual(ModelFingerprint.Exact(global::Rhino.DocObjects.Font.FromQuartetProperties("Arial", false, false)),
            ModelFingerprint.Exact(global::Rhino.DocObjects.Font.FromQuartetProperties("Arial", true, false)));
    });

    private readonly struct Throws
    {
        public int Value => throw new InvalidOperationException("can't be read");
    }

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
            Same(a, b);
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
            Same(b, c);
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
            Same(m, back);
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
            Same(live, back);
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
        Assert.Equal([first.Id.ToString()], NotSubD(m, changed, Fingerprint.Differing(m.Fingerprint, changed.Fingerprint, ModelFingerprint.Objects)));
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
        Assert.Empty(Directory.EnumerateFiles(folder, "*.dittohopper-*", SearchOption.AllDirectories));

    /// <summary>A failure while writing a temp file leaves every target untouched, and no temp file behind.</summary>
    [RhinoFact]
    public void AFailedTempFileLeavesEveryTargetUntouched() => host.Run(() =>
    {
        var (m, paths) = Three("temp-fault");
        var before = Disk(paths);
        ModelWrite.AfterTemp = p => { if (p == paths[1]) throw new IOException("disk full (injected)"); };
        try
        {
            var outcomes = ModelWrite.WriteAll(Jobs(m, paths), backup: true, 8);
            Assert.All(outcomes, o => Assert.False(o.Written));
            Assert.All(outcomes, o => Assert.Contains("no file was changed", o.Message));
        }
        finally { ModelWrite.AfterTemp = null; }
        Untouched(before);
        NoTemps(Path.GetDirectoryName(paths[0])!);
        Assert.False(File.Exists(ModelWrite.BackupPath(paths[0])));
        Assert.False(Directory.Exists(Path.GetDirectoryName(paths[2])), "the folder the write made for three.3dm is gone");
    });

    /// <summary>
    /// Sol's review, item 2: a failure once the first file is replaced stops the write there. The file written stays
    /// written, the one that failed is put back, the rest are untouched, and each outcome says which.
    /// </summary>
    [RhinoFact]
    public void AFailureAfterTheFirstReplacementSaysWhatWasWritten() => host.Run(() =>
    {
        var (m, paths) = Three("swap-fault");
        var before = Disk(paths);
        ModelWrite.BeforePublish = p => { if (p == paths[1]) throw new IOException("swap failed (injected)"); };
        IReadOnlyList<WriteOutcome> outcomes;
        try
        {
            outcomes = ModelWrite.WriteAll(Jobs(m, paths), backup: true, 8);
        }
        finally { ModelWrite.BeforePublish = null; }
        Assert.Equal([true, false, false], outcomes.Select(o => o.Written));
        Assert.Contains("swap failed", outcomes[1].Message);
        Assert.Contains("the original file was put back", outcomes[1].Message);
        Assert.Contains("the write stopped at two.3dm", outcomes[2].Message);
        Assert.Contains("untouched", outcomes[2].Message);
        Assert.Equal(before[paths[1]]!.Value.Bytes, File.ReadAllBytes(paths[1]));
        Assert.False(File.Exists(paths[2]));
        Same(m, ModelReader.FromFile(paths[0]));
        // Backup keeps the replaced file.
        Assert.Equal(before[paths[0]]!.Value.Bytes, File.ReadAllBytes(ModelWrite.BackupPath(paths[0])));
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
            // A write is all or nothing until its first file is replaced: nothing is written.
            var all = ModelWrite.WriteAll(jobs, backup: false, 8);
            Assert.All(all, o => Assert.False(o.Written));
            Assert.Contains("another program holds it", all[0].Message);
            Assert.Contains("one.3dm can't be written", all[1].Message);
            Untouched(new() { [paths[1]] = before[paths[1]], [paths[2]] = before[paths[2]] });
        }
        // two.3dm changed on disk after its review (its job still has the old version): not written.
        File.AppendAllText(paths[1], "x");
        var raced = ModelWrite.WriteAll([new WriteJob(m, paths[1], jobs[1].Reviewed)], backup: false, 8);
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
