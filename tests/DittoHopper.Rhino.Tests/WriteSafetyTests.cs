using System.Drawing;
using System.Reflection;
using System.Text;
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
/// Sol's review of PR #12, one test per probe: the fingerprint (every property family changes it; only proven-volatile
/// fields are normalised), the write (saves during staging, backups, ReplaceFile failures), lights and render settings,
/// a Model that can't be changed after it is hashed, and written files with no author and no local path.
/// </summary>
[Collection("Rhino")]
[Trait("Category", "RhinoIntegration")]
public sealed class WriteSafetyTests(RhinoHost host, ITestOutputHelper output)
{
    private static string Folder(string name) => Directory.CreateDirectory(Path.Combine(FixturePair.RunDirectory, "safety-" + name + "-" + Guid.NewGuid().ToString("N")[..6])).FullName;

    // ---- The fingerprint: every property family counts ----

    /// <summary>A small model with no SubD (whose serialization can't be confirmed unchanged), with one of each family.</summary>
    private static void Base(File3dm f)
    {
        Model.Setup(f);
        f.AllHatchPatterns.Add(HatchPattern.Defaults.Hatch1);
        var steel = new Material { Name = "Steel", DiffuseColor = Color.SteelBlue, Shine = 0.4 };
        f.AllMaterials.Add(steel);
        var pbr = new Material { Name = "Glass" };
        pbr.ToPhysicallyBased();
        pbr.PhysicallyBased.Roughness = 0.2;
        f.AllMaterials.Add(pbr);
        int walls = Model.Layer(f, "Walls", Color.Red);
        var wall = Model.Attr(walls, "wall");
        wall.SetUserString("Mark", "W-01");
        f.Objects.AddCurve(new LineCurve(new Point3d(0, 0, 0), new Point3d(4000, 0, 0)), wall);
        Model.Add(f, Hatch.Create(new ArcCurve(new Circle(new Point3d(3000, 0, 0), 250)), 0, 0, 1, Model.Tolerance)[0], walls, "hatch");
        var text = Model.Attr(walls, "label");
        f.Objects.AddText("Level 03", Plane.WorldXY, 250, "Arial", false, false, TextJustification.BottomLeft, text);
        f.Notes = new File3dmNotes { Notes = "Issued", IsVisible = false };
    }

    /// <summary>The base model, and the same written again with one edit made through File3dm.</summary>
    private static (DModel Base, DModel Edited) Variant(string name, Action<File3dm> edit)
    {
        string folder = Folder(name);
        string a = Path.Combine(folder, "a.3dm"), b = Path.Combine(folder, "b.3dm");
        using (var f = new File3dm())
        {
            Base(f);
            Assert.True(f.Write(a, 8));
        }
        using (var f = File3dm.Read(a))
        {
            edit(f);
            Assert.True(f.Write(b, 8));
        }
        return (ModelReader.FromFile(a), ModelReader.FromFile(b));
    }

    private static File3dmObject Find(File3dm f, string truth) => Model.Find(f, truth);

    /// <summary>The families by name: the theory's data is plain text, so a run without Rhino can list it (and skip it).</summary>
    public static IEnumerable<object[]> Families => Edits.Keys.Select(k => new object[] { k });

    private static readonly Dictionary<string, Action<File3dm>> Edits = new()
    {
        ["object user string"] = f => Find(f, "wall").Attributes.SetUserString("Mark", "W-02"),
        ["layer colour"] = f => { foreach (var l in f.AllLayers) if (l.Name == "Walls") l.Color = Color.Blue; },
        ["layer locked"] = f => { foreach (var l in f.AllLayers) if (l.Name == "Walls") l.IsLocked = true; },
        ["material shine"] = f => { foreach (var m in f.AllMaterials) if (m.Name == "Steel") m.Shine = 0.9; },
        ["PBR roughness"] = f => { foreach (var m in f.AllMaterials) if (m.Name == "Glass") m.PhysicallyBased.Roughness = 0.7; },
        ["dimension style SuppressExtension1"] = f => { foreach (var d in f.AllDimStyles) d.SuppressExtension1 = !d.SuppressExtension1; },
        ["notes visibility"] = f => f.Notes = new File3dmNotes { Notes = "Issued", IsVisible = true },
        ["text bold"] = f => Retext(f, bold: true, italic: false),
        ["text italic"] = f => Retext(f, bold: false, italic: true),
        ["hatch pattern"] = f =>
        {
            var o = Find(f, "hatch");
            var h = (Hatch)o.Geometry.Duplicate();
            h.PatternIndex = 1;
            var a = o.Attributes.Duplicate();
            a.ObjectId = o.Id;
            f.Objects.Delete(o.Id);
            f.Objects.AddHatch(h, a);
        },
    };

    /// <summary>The label written again as text in another style (the one way File3dm writes text).</summary>
    private static void Retext(File3dm f, bool bold, bool italic)
    {
        var o = Find(f, "label");
        var a = o.Attributes.Duplicate();
        a.ObjectId = o.Id;
        f.Objects.Delete(o.Id);
        f.Objects.AddText("Level 03", Plane.WorldXY, 250, "Arial", bold, italic, TextJustification.BottomLeft, a);
    }

    /// <summary>Sol's probe 6: editing only one property of a family changes the fingerprint, so the file is never skipped.</summary>
    [RhinoTheory]
    [MemberData(nameof(Families))]
    public void EditingOnePropertyChangesTheFingerprint(string family) => host.Run(() =>
    {
        var (before, after) = Variant(family.Replace(' ', '-'), Edits[family]);
        Assert.NotEqual(before.Fingerprint.Value, after.Fingerprint.Value);
        // And the base, written and read back unedited, fingerprints the same: the difference is the edit.
        string again = Path.Combine(FixturePair.RunDirectory, $"again-{Guid.NewGuid():N}.3dm");
        ModelWriter.Write(before, again, 8);
        Assert.Equal(before.Fingerprint.Value, ModelReader.FromFile(again).Fingerprint.Value);
        output.WriteLine($"{family}: differs");
    });

    /// <summary>A SubD's geometry user string and edge sharpness change its serialised form (compared entry by entry: a SubD's
    /// file round trip is always rewritten, so the model-level fingerprint can't show it).</summary>
    [RhinoFact]
    public void SubDUserStringAndSharpnessChangeItsPrint() => host.Run(() =>
    {
        SubD Box() => SubD.CreateFromMesh(Mesh.CreateFromBox(new BoundingBox(new Point3d(0, 0, 0), new Point3d(500, 500, 500)), 1, 1, 1));
        // Each new SubD gets its own runtime serial, so compare copies of one: a copy keeps it, and serialises alike.
        var plain = Box();
        var tagged = (SubD)plain.Duplicate();
        tagged.SetUserString("Panel", "P-1");
        Assert.False(ModelFingerprint.Normalised(plain, []).AsSpan().SequenceEqual(ModelFingerprint.Normalised(tagged, [])));
        Assert.True(ModelFingerprint.Normalised(plain, []).AsSpan().SequenceEqual(ModelFingerprint.Normalised(plain.Duplicate(), [])));

        // Edge sharpness has no API in the RhinoCommon 8.20 this builds against; the Rhino 8 it runs in has SubDEdge.Sharpness.
        var sharp = (SubD)plain.Duplicate();
        var property = typeof(SubDEdge).GetProperty("Sharpness");
        Assert.True(property is { CanWrite: true }, "SubDEdge.Sharpness isn't settable in this Rhino.");
        var type = property!.PropertyType;
        object value = type.GetMethod("FromConstant", [typeof(double)])?.Invoke(null, [2.0])
            ?? type.GetConstructor([typeof(double), typeof(double)])?.Invoke([2.0, 2.0])
            ?? throw new InvalidOperationException("No way to make a SubDEdgeSharpness.");
        property.SetValue(sharp.Edges.First(), value);
        Assert.False(ModelFingerprint.Normalised(plain, []).AsSpan().SequenceEqual(ModelFingerprint.Normalised(sharp, [])));
        output.WriteLine("sharpness set: " + property.GetValue(sharp.Edges.First()));
    });

    /// <summary>
    /// The user data copy count (normalised) is not content: an object read through two writes has a different raw
    /// serialization but the same normalised one, while a change to its user text still shows.
    /// </summary>
    [RhinoFact]
    public void TheUserDataCopyCountIsNotContent() => host.Run(() =>
    {
        var (before, edited) = Variant("copycount", f => Find(f, "wall").Attributes.SetUserString("Mark", "W-02"));
        string twice = Path.Combine(FixturePair.RunDirectory, $"twice-{Guid.NewGuid():N}.3dm");
        ModelWriter.Write(before, twice, 8);
        var again = ModelReader.FromFile(twice);
        var a0 = before.Objects.Single(o => o.Shared is LineCurve).SharedAttributes;
        var a1 = again.Objects.Single(o => o.Shared is LineCurve).SharedAttributes;
        var a2 = edited.Objects.Single(o => o.Shared is LineCurve).SharedAttributes;
        Assert.NotEqual(a0.ToJSON(new SerializationOptions()), a1.ToJSON(new SerializationOptions())); // the counter moved
        Assert.True(ModelFingerprint.Normalised(a0, []).AsSpan().SequenceEqual(ModelFingerprint.Normalised(a1, [])));
        Assert.False(ModelFingerprint.Normalised(a0, []).AsSpan().SequenceEqual(ModelFingerprint.Normalised(a2, [])));
        // The counter changes nothing anyone can read: the user text is the same.
        Assert.Equal(a0.GetUserString("Mark"), a1.GetUserString("Mark"));
    });

    /// <summary>Settling derived caches (a Brep's solid flag, bounding boxes) changes its raw serialization but nothing the geometry means.</summary>
    [RhinoFact]
    public void SettlingDerivedCachesIsNotContent() => host.Run(() =>
    {
        var trimmed = Brep.CreatePlanarBreps([new PolylineCurve([new Point3d(0, 0, 0), new Point3d(2000, 0, 0), new Point3d(2000, 1000, 0), new Point3d(0, 0, 0)])], Model.Tolerance)[0];
        var asked = trimmed.DuplicateBrep();
        string raw = trimmed.ToJSON(new SerializationOptions());
        _ = asked.IsSolid;
        Assert.NotEqual(raw, asked.ToJSON(new SerializationOptions())); // asking cached a value, and the serialization shows it
        ModelFingerprint.Settle(trimmed);
        ModelFingerprint.Settle(asked);
        Assert.Equal(trimmed.ToJSON(new SerializationOptions()), asked.ToJSON(new SerializationOptions()));
        Assert.Equal(trimmed.Faces.Count, asked.Faces.Count);
        Assert.Equal(trimmed.GetArea(), asked.GetArea());
    });

    // ---- The write: staging, re-checks, backups, ReplaceFile failures ----

    private static (DModel Model, string Target) Target(string name, bool exists = true)
    {
        string folder = Folder(name);
        string source = Path.Combine(folder, "source.3dm");
        using (var f = new File3dm())
        {
            Base(f);
            Assert.True(f.Write(source, 8));
        }
        string target = Path.Combine(folder, "target.3dm");
        if (exists) File.WriteAllText(target, "the file on disk before the write");
        return (ModelReader.FromFile(source), target);
    }

    private static void Hook(ref Action<string>? hook, Action<string> action, Action body)
    {
        hook = action;
        try { body(); }
        finally { hook = null; }
    }

    /// <summary>Sol's probe 1: a save to the target while the write stages its files is never overwritten.</summary>
    [RhinoFact]
    public void ASaveDuringStagingIsNotOverwritten() => host.Run(() =>
    {
        var (m, target) = Target("staging-save");
        var job = new WriteJob(m, target, FileVersion.Of(target));
        IReadOnlyList<WriteOutcome> outcomes = [];
        Hook(ref ModelWrite.AfterStaging, _ => File.WriteAllText(target, "saved by someone else during staging"),
            () => outcomes = ModelWrite.WriteAll([job], backup: false, 8, allOrNothing: false));
        Assert.False(Assert.Single(outcomes).Written);
        Assert.Contains("changed on disk since this review", outcomes[0].Message);
        Assert.Equal("saved by someone else during staging", File.ReadAllText(target));
        Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(target)!, "*.tmp"));
    });

    /// <summary>Sol's probe 1: a file that appears where the review saw none is never overwritten (the move refuses).</summary>
    [RhinoFact]
    public void AFileCreatedDuringStagingIsNotOverwritten() => host.Run(() =>
    {
        var (m, target) = Target("staging-create", exists: false);
        var job = new WriteJob(m, target, null);
        IReadOnlyList<WriteOutcome> outcomes = [];
        Hook(ref ModelWrite.AfterStaging, _ => File.WriteAllText(target, "created by someone else"),
            () => outcomes = ModelWrite.WriteAll([job], backup: false, 8, allOrNothing: false));
        Assert.False(Assert.Single(outcomes).Written);
        Assert.Contains("appeared", outcomes[0].Message);
        Assert.Equal("created by someone else", File.ReadAllText(target));
        // And just before the move: the same.
        File.Delete(target);
        Hook(ref ModelWrite.BeforeSwap, _ => File.WriteAllText(target, "created just before the move"),
            () => outcomes = ModelWrite.WriteAll([job], backup: false, 8, allOrNothing: false));
        Assert.False(Assert.Single(outcomes).Written);
        Assert.Equal("created just before the move", File.ReadAllText(target));
    });

    /// <summary>Sol's probe 1: a save just before the swap is never overwritten.</summary>
    [RhinoFact]
    public void ASaveJustBeforeTheSwapIsNotOverwritten() => host.Run(() =>
    {
        var (m, target) = Target("swap-save");
        var job = new WriteJob(m, target, FileVersion.Of(target));
        IReadOnlyList<WriteOutcome> outcomes = [];
        Hook(ref ModelWrite.BeforeSwap, _ => File.WriteAllText(target, "saved just before the swap, a little longer"),
            () => outcomes = ModelWrite.WriteAll([job], backup: true, 8, allOrNothing: false));
        Assert.False(Assert.Single(outcomes).Written);
        Assert.Equal("saved just before the swap, a little longer", File.ReadAllText(target));
        Assert.False(File.Exists(ModelWrite.BackupPath(target)));
    });

    /// <summary>Sol's probe 2: a backup never overwrites an existing file; a unique name is chosen and reported.</summary>
    [RhinoFact]
    public void ABackupNeverOverwritesAnExistingFile() => host.Run(() =>
    {
        var (m, target) = Target("backup-exists");
        string bak = ModelWrite.BackupPath(target);
        File.WriteAllText(bak, "an older backup someone kept");
        var outcome = Assert.Single(ModelWrite.WriteAll([new WriteJob(m, target, FileVersion.Of(target))], backup: true, 8, allOrNothing: false));
        Assert.True(outcome.Written, outcome.Message);
        Assert.Equal("an older backup someone kept", File.ReadAllText(bak));
        Assert.Equal(Path.Combine(Path.GetDirectoryName(target)!, "target.bak-2.3dm"), outcome.Backup);
        Assert.Equal("the file on disk before the write", File.ReadAllText(outcome.Backup!));
        Assert.Contains("target.bak-2.3dm", outcome.Message);
    });

    /// <summary>Sol's probe 2: a backup never takes a path of the plan, even one that doesn't exist yet or is unchanged.</summary>
    [RhinoFact]
    public void ABackupNeverTakesAPlannedPath() => host.Run(() =>
    {
        var (m, target) = Target("backup-planned");
        string bak = ModelWrite.BackupPath(target);
        var jobs = new[] { new WriteJob(m, target, FileVersion.Of(target)), new WriteJob(m, bak, null) };
        var outcomes = ModelWrite.WriteAll(jobs, backup: true, 8, allOrNothing: false, planned: jobs.Select(j => j.Path));
        Assert.All(outcomes, o => Assert.True(o.Written, o.Message));
        Assert.NotEqual(bak, outcomes[0].Backup);
        Assert.Equal("the file on disk before the write", File.ReadAllText(outcomes[0].Backup!));
        Assert.Equal(m.Fingerprint.Value, ModelReader.FromFile(bak).Fingerprint.Value); // the planned file, not the backup
    });

    /// <summary>Sol's probe 2: staging files are created exclusively; a file with a staging-like name is left alone.</summary>
    [RhinoFact]
    public void StagingNeverOverwritesAFile() => host.Run(() =>
    {
        var (m, target) = Target("staging-exclusive");
        string folder = Path.GetDirectoryName(target)!;
        string lookalike = Path.Combine(folder, "~target.dittohopper-0.tmp");
        File.WriteAllText(lookalike, "not DittoHopper's");
        var before = Directory.GetFiles(folder).ToHashSet();
        string? staged = null;
        IReadOnlyList<WriteOutcome> outcomes = [];
        Hook(ref ModelWrite.AfterTemp, _ => staged = Directory.GetFiles(folder).Except(before).Single(),
            () => outcomes = ModelWrite.WriteAll([new WriteJob(m, target, FileVersion.Of(target))], backup: false, 8, allOrNothing: false));
        Assert.True(Assert.Single(outcomes).Written);
        Assert.NotNull(staged);
        Assert.False(File.Exists(staged));
        Assert.Equal("not DittoHopper's", File.ReadAllText(lookalike));
        Assert.Equal([lookalike, target], Directory.GetFiles(folder).Where(p => !p.EndsWith("source.3dm")).Order());
    });

    /// <summary>
    /// Sol's probe 2: ReplaceFile's documented failure 1177 leaves the old file at the backup name and the target missing:
    /// the original is put back and the outcome says where every file is.
    /// </summary>
    [RhinoFact]
    public void AFailedReplaceRestoresTheOriginalAndSaysWhere() => host.Run(() =>
    {
        var (m, target) = Target("replace-1177");
        var real = ModelWrite.ReplaceFile;
        ModelWrite.ReplaceFile = (source, dest, backup) =>
        {
            File.Move(dest, backup);
            throw new IOException("Unable to move the replacement file to the file to be replaced (injected)", unchecked((int)0x80070000) | 1177);
        };
        WriteOutcome outcome;
        try { outcome = Assert.Single(ModelWrite.WriteAll([new WriteJob(m, target, FileVersion.Of(target))], backup: false, 8, allOrNothing: false)); }
        finally { ModelWrite.ReplaceFile = real; }
        Assert.False(outcome.Written);
        Assert.Contains("ReplaceFile error 1177", outcome.Message);
        Assert.Contains("the original file was put back", outcome.Message);
        Assert.Contains("the new file was discarded", outcome.Message);
        Assert.Equal("the file on disk before the write", File.ReadAllText(target));
        Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(target)!, "*.tmp"));

        // 1176: both files keep their names; the target is untouched.
        ModelWrite.ReplaceFile = (_, _, _) => throw new IOException("Unable to move the replacement file (injected)", unchecked((int)0x80070000) | 1176);
        try { outcome = Assert.Single(ModelWrite.WriteAll([new WriteJob(m, target, FileVersion.Of(target))], backup: true, 8, allOrNothing: false)); }
        finally { ModelWrite.ReplaceFile = real; }
        Assert.Contains("the file on disk is untouched", outcome.Message);
        Assert.Equal("the file on disk before the write", File.ReadAllText(target));
    });

    // ---- Lights and render settings ----

    private static string WithLight(string folder)
    {
        string path = Path.Combine(folder, "lit.3dm");
        var doc = RhinoDoc.CreateHeadless(null);
        try
        {
            doc.Lights.Add(new Light { LightStyle = LightStyle.WorldPoint, Location = new Point3d(1, 2, 3000), Intensity = 0.4 });
            doc.Objects.AddPoint(new Point3d(0, 0, 0));
            doc.RenderSettings.ImageSize = new Size(1234, 567);
            Assert.True(doc.WriteFile(path, new FileWriteOptions()));
        }
        finally { doc.Dispose(); }
        return path;
    }

    /// <summary>Sol's probe 7: a point light and a custom render image size survive a write.</summary>
    [RhinoFact]
    public void LightsAndRenderSettingsSurviveAWrite() => host.Run(() =>
    {
        string folder = Folder("lights");
        var m = ModelReader.FromFile(WithLight(folder));
        var light = Assert.Single(m.Objects, o => o.Shared is Light);
        Assert.DoesNotContain(m.Losses, l => l.Contains("light", StringComparison.OrdinalIgnoreCase));
        string target = Path.Combine(folder, "written.3dm");
        ModelWriter.Write(m, target, 8);
        using var back = File3dm.Read(target);
        Assert.Contains(back.Objects, o => o.Geometry is Light && o.Id == light.Id);
        Assert.Equal(new Size(1234, 567), back.Settings.RenderSettings!.ImageSize);
        Assert.Equal(m.Fingerprint.Value, ModelReader.FromFile(target).Fingerprint.Value);
        // A changed image size changes the fingerprint.
        using (var f = File3dm.Read(target))
        {
            f.Settings.RenderSettings!.ImageSize = new Size(800, 600);
            Assert.True(f.Write(Path.Combine(folder, "resized.3dm"), 8));
        }
        Assert.NotEqual(m.Fingerprint.Value, ModelReader.FromFile(Path.Combine(folder, "resized.3dm")).Fingerprint.Value);
    });

    /// <summary>Sol's probe 7: what can't be carried (an open document's lights) is a loss listed before Write.</summary>
    [RhinoFact]
    public void ALiveDocumentsLightsAreListedAsALoss() => host.Run(() =>
    {
        var doc = RhinoDoc.OpenHeadless(WithLight(Folder("live-light")));
        try
        {
            var m = ModelReader.FromDocument(doc);
            Assert.Contains(m.Losses, l => l.Contains("1 light from the open document"));
            output.WriteLine(string.Join(" | ", m.Losses));
        }
        finally { doc.Dispose(); }
    });

    // ---- A Model can't be changed after it is hashed ----

    /// <summary>Sol's probe 8: every public way to a Model's Rhino objects hands out a copy.</summary>
    [RhinoFact]
    public void NoCallerCanChangeAModelAfterItIsHashed() => host.Run(() =>
    {
        var (m, _) = Target("immutable");
        string print = m.Fingerprint.Value;
        var entry = m.Objects.Single(o => o.Shared is LineCurve);
        var g = entry.Geometry;
        g.Translate(100, 0, 0);
        var a = entry.Attributes;
        a.SetUserString("Mark", "changed");
        Assert.NotSame(g, entry.Geometry);
        Assert.Equal("W-01", entry.SharedAttributes.GetUserString("Mark"));
        Assert.Equal(0, entry.Shared.GetBoundingBox(true).Min.X);
        // The snapshot's geometry too.
        var shot = m.Snapshot.GeometryOf(entry.Id)!;
        shot.Translate(0, 100, 0);
        Assert.Equal(0, m.Snapshot.SharedGeometryOf(entry.Id)!.GetBoundingBox(true).Min.Y);
        // A Model made from the same entries hashes the same.
        var copy = m.Edit().Build();
        Assert.Equal(print, copy.Fingerprint.Value);
        // A new entry takes copies of what it is given.
        var mine = new LineCurve(new Point3d(0, 0, 0), new Point3d(1, 0, 0));
        var fresh = new ObjectEntry(Guid.NewGuid(), mine, new ObjectAttributes());
        mine.Translate(5, 0, 0);
        Assert.Equal(0, fresh.Shared.GetBoundingBox(true).Min.X);
        // And no public member of the Model, its entries or its snapshot exposes a Rhino table entry or a shared geometry.
        foreach (var t in new[] { typeof(DModel), typeof(ObjectEntry), typeof(RhinoSnapshot), typeof(DiffScene.Item) })
            foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                var type = p.PropertyType.IsGenericType ? p.PropertyType.GetGenericArguments()[0] : p.PropertyType;
                bool returnsCopy = t == typeof(ObjectEntry) && p.Name is "Geometry" or "Attributes";
                Assert.True(returnsCopy || !typeof(global::Rhino.Runtime.CommonObject).IsAssignableFrom(type), $"{t.Name}.{p.Name} exposes a {type.Name}");
            }
    });

    // ---- Privacy: no author, no local path ----

    [RhinoFact]
    public void WrittenFilesCarryNoAuthorAndNoLocalPath() => host.Run(() =>
    {
        foreach (int version in ModelWriter.Versions)
        {
            var (m, target) = Target($"privacy-{version}", exists: false);
            var outcome = Assert.Single(ModelWrite.WriteAll([new WriteJob(m, target, null)], backup: false, version, allOrNothing: false));
            Assert.True(outcome.Written, outcome.Message);
            using (var back = File3dm.Read(target))
            {
                Assert.True(string.IsNullOrEmpty(back.CreatedBy), back.CreatedBy);
                Assert.True(string.IsNullOrEmpty(back.LastEditedBy), back.LastEditedBy);
            }
            byte[] bytes = File.ReadAllBytes(target);
            string folder = Path.GetDirectoryName(target)!;
            string profile = System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile);
            foreach (string path in new[] { folder, profile, Path.GetTempPath().TrimEnd('\\') })
                foreach (var encoding in new Encoding[] { Encoding.UTF8, Encoding.Unicode })
                    Assert.True(bytes.AsSpan().IndexOf(encoding.GetBytes(path)) < 0, $"v{version}: the file holds {path}");
        }
    });
}
