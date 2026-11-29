using System.Drawing;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Principal;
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

    // ---- The write: staging, locks, side files, backups ----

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

    /// <summary>Side files a write left in a folder (staging files, originals moved aside).</summary>
    private static IEnumerable<string> Leftovers(string folder) =>
        Directory.EnumerateFiles(folder).Where(f => Path.GetFileName(f).Contains(".dittohopper-"));

    /// <summary>Round 1, probe 1: a save to the target while the write stages its files is never overwritten.</summary>
    [RhinoFact]
    public void ASaveDuringStagingIsNotOverwritten() => host.Run(() =>
    {
        var (m, target) = Target("staging-save");
        var job = new WriteJob(m, target, FileVersion.Of(target));
        IReadOnlyList<WriteOutcome> outcomes = [];
        Hook(ref ModelWrite.AfterStaging, _ => File.WriteAllText(target, "saved by someone else during staging"),
            () => outcomes = ModelWrite.WriteAll([job], backup: false, 8));
        Assert.False(Assert.Single(outcomes).Written);
        Assert.Contains("changed on disk since this review", outcomes[0].Message);
        Assert.Equal("saved by someone else during staging", File.ReadAllText(target));
        Assert.Empty(Leftovers(Path.GetDirectoryName(target)!));
    });

    /// <summary>Round 1, probe 1: a file that appears where the review saw none is never overwritten (the move refuses).</summary>
    [RhinoFact]
    public void AFileCreatedDuringStagingIsNotOverwritten() => host.Run(() =>
    {
        var (m, target) = Target("staging-create", exists: false);
        var job = new WriteJob(m, target, null);
        IReadOnlyList<WriteOutcome> outcomes = [];
        Hook(ref ModelWrite.AfterStaging, _ => File.WriteAllText(target, "created by someone else"),
            () => outcomes = ModelWrite.WriteAll([job], backup: false, 8));
        Assert.False(Assert.Single(outcomes).Written);
        Assert.Contains("appeared", outcomes[0].Message);
        Assert.Equal("created by someone else", File.ReadAllText(target));
        // In the moment just before the move, the name is reserved (round 4): the other program's save fails instead.
        File.Delete(target);
        string? other = null;
        Hook(ref ModelWrite.BeforePublish, _ =>
        {
            try { File.WriteAllText(target, "created just before the move"); other = "saved"; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { other = ex.GetType().Name; }
        }, () => outcomes = ModelWrite.WriteAll([job], backup: false, 8));
        Assert.NotEqual("saved", other);
        Assert.True(Assert.Single(outcomes).Written, outcomes[0].Message);
        Assert.Equal(m.Fingerprint.Value, ModelReader.FromFile(target).Fingerprint.Value);
        Assert.Empty(Leftovers(Path.GetDirectoryName(target)!));
    });

    /// <summary>
    /// Round 2, blocker 1 (Sol's repro): a save in the moment after the target's last check by path, just before the
    /// replace, is never overwritten: the file is opened exclusively and its version read through that handle, so the
    /// file replaced is the one verified.
    /// </summary>
    [RhinoFact]
    public void ASaveAfterTheLastCheckIsNotOverwritten() => host.Run(() =>
    {
        var (m, target) = Target("swap-save");
        var job = new WriteJob(m, target, FileVersion.Of(target));
        IReadOnlyList<WriteOutcome> outcomes = [];
        Hook(ref ModelWrite.BeforeLock, _ => File.WriteAllText(target, "saved after the last check, a little longer"),
            () => outcomes = ModelWrite.WriteAll([job], backup: true, 8));
        Assert.False(Assert.Single(outcomes).Written, outcomes[0].Message);
        Assert.Contains("changed on disk since this review", outcomes[0].Message);
        Assert.Equal("saved after the last check, a little longer", File.ReadAllText(target));
        Assert.False(File.Exists(ModelWrite.BackupPath(target)));
        Assert.Empty(Leftovers(Path.GetDirectoryName(target)!));
    });

    /// <summary>
    /// Round 2, blocker 1 (Sol's repro): the backup name chosen is taken by another file in the moment before the old file
    /// moves there. That file is never overwritten: the new file is written, and the old one is kept under its recovery
    /// name, reported exactly.
    /// </summary>
    [RhinoFact]
    public void ABackupNameTakenDuringTheWriteIsNeverOverwritten() => host.Run(() =>
    {
        var (m, target) = Target("backup-race");
        string bak = ModelWrite.BackupPath(target);
        var outcomes = (IReadOnlyList<WriteOutcome>)[];
        Hook(ref ModelWrite.BeforeBackup, _ => File.WriteAllText(bak, "someone else's file"),
            () => outcomes = ModelWrite.WriteAll([new WriteJob(m, target, FileVersion.Of(target))], backup: true, 8));
        var outcome = Assert.Single(outcomes);
        Assert.True(outcome.Written, outcome.Message);
        Assert.Equal("someone else's file", File.ReadAllText(bak));
        Assert.NotNull(outcome.Recovery);
        Assert.Contains(outcome.Recovery!, outcome.Message);
        Assert.Contains("target.bak.3dm appeared", outcome.Message);
        Assert.Equal("the file on disk before the write", File.ReadAllText(outcome.Recovery!));
        Assert.Equal(m.Fingerprint.Value, ModelReader.FromFile(target).Fingerprint.Value);
        // The original stays at its side name, so the next review says where it is (and it is the user's to keep or delete).
        Assert.Equal(ModelWrite.OriginalPath(target), outcome.Recovery);
        Assert.Contains(Path.GetFileName(outcome.Recovery!), ModelWrite.Interrupted(target)!.Message);
    });

    /// <summary>Round 1, probe 2: a backup never overwrites an existing file; a unique name is chosen and reported.</summary>
    [RhinoFact]
    public void ABackupNeverOverwritesAnExistingFile() => host.Run(() =>
    {
        var (m, target) = Target("backup-exists");
        string bak = ModelWrite.BackupPath(target);
        File.WriteAllText(bak, "an older backup someone kept");
        var outcome = Assert.Single(ModelWrite.WriteAll([new WriteJob(m, target, FileVersion.Of(target))], backup: true, 8));
        Assert.True(outcome.Written, outcome.Message);
        Assert.Equal("an older backup someone kept", File.ReadAllText(bak));
        Assert.Equal(Path.Combine(Path.GetDirectoryName(target)!, "target.bak-2.3dm"), outcome.Backup, ignoreCase: true);
        Assert.Equal("the file on disk before the write", File.ReadAllText(outcome.Backup!));
        Assert.Contains("target.bak-2.3dm", outcome.Message);
        Assert.Empty(Leftovers(Path.GetDirectoryName(target)!));
    });

    /// <summary>Round 1, probe 2: a backup never takes a path of the plan, even one that doesn't exist yet or is unchanged.</summary>
    [RhinoFact]
    public void ABackupNeverTakesAPlannedPath() => host.Run(() =>
    {
        var (m, target) = Target("backup-planned");
        string bak = ModelWrite.BackupPath(target);
        var jobs = new[] { new WriteJob(m, target, FileVersion.Of(target)), new WriteJob(m, bak, null) };
        var outcomes = ModelWrite.WriteAll(jobs, backup: true, 8, planned: jobs.Select(j => j.Path));
        Assert.All(outcomes, o => Assert.True(o.Written, o.Message));
        Assert.NotEqual(bak, outcomes[0].Backup, StringComparer.OrdinalIgnoreCase);
        Assert.Equal("the file on disk before the write", File.ReadAllText(outcomes[0].Backup!));
        Assert.Equal(m.Fingerprint.Value, ModelReader.FromFile(bak).Fingerprint.Value); // the planned file, not the backup
    });

    /// <summary>
    /// Round 1, probe 2: staging files are created exclusively. A file already at the staging name is an earlier write's:
    /// the write refuses (until Clean up resolves it) and leaves it alone.
    /// </summary>
    [RhinoFact]
    public void StagingNeverOverwritesAFile() => host.Run(() =>
    {
        var (m, target) = Target("staging-exclusive");
        string folder = Path.GetDirectoryName(target)!;
        string staging = ModelWrite.StagingPath(target);
        File.WriteAllText(staging, "already there");
        var outcome = Assert.Single(ModelWrite.WriteAll([new WriteJob(m, target, FileVersion.Of(target))], backup: false, 8));
        Assert.False(outcome.Written);
        Assert.Contains("an earlier write left files here", outcome.Message);
        Assert.Equal("already there", File.ReadAllText(staging));
        Assert.Equal("the file on disk before the write", File.ReadAllText(target));
        // Without it, the staging file is made, held, and gone once published.
        File.Delete(staging);
        string? seen = null;
        IReadOnlyList<WriteOutcome> outcomes = [];
        Hook(ref ModelWrite.AfterTemp, _ => seen = File.Exists(staging) ? staging : null,
            () => outcomes = ModelWrite.WriteAll([new WriteJob(m, target, FileVersion.Of(target))], backup: false, 8));
        Assert.True(Assert.Single(outcomes).Written);
        Assert.Equal(staging, seen);
        Assert.Empty(Leftovers(folder));
    });

    /// <summary>
    /// Round 2, item 9: a staging file that fails after it was created is not retried under another name (only a name
    /// collision is), and everything the attempt made (the file, the folders) is removed.
    /// </summary>
    [RhinoFact]
    public void AFailedStagingWriteLeavesNothingBehind() => host.Run(() =>
    {
        var (m, target) = Target("staging-fails", exists: false);
        string folder = Path.GetDirectoryName(target)!;
        string deep = Path.Combine(folder, "new", "deeper", "target.3dm");
        int created = 0;
        IReadOnlyList<WriteOutcome> outcomes = [];
        Hook(ref ModelWrite.StagingCreated, _ => { created++; throw new IOException("disk full (injected)"); },
            () => outcomes = ModelWrite.WriteAll([new WriteJob(m, deep, null)], backup: false, 8));
        Assert.False(Assert.Single(outcomes).Written);
        Assert.Contains("disk full", outcomes[0].Message);
        Assert.Equal(1, created);
        Assert.False(Directory.Exists(Path.Combine(folder, "new")), "the folders the write made are gone");
        Assert.Empty(Leftovers(folder));
    });

    /// <summary>
    /// Round 2, blocker 2 (Sol's repro): one target fails its last check after another passed its own. Nothing is written:
    /// a write is all or nothing until its first file is replaced, with or without a Gate.
    /// </summary>
    [RhinoFact]
    public void ALastCheckFailureWritesNothing() => host.Run(() =>
    {
        var (m, first) = Target("all-or-nothing");
        string second = Path.Combine(Path.GetDirectoryName(first)!, "second.3dm");
        File.WriteAllText(second, "the second file before the write");
        var jobs = new[] { new WriteJob(m, first, FileVersion.Of(first)), new WriteJob(m, second, FileVersion.Of(second)) };
        IReadOnlyList<WriteOutcome> outcomes = [];
        Hook(ref ModelWrite.BeforeLock, p => { if (p == second) File.WriteAllText(second, "saved meanwhile"); },
            () => outcomes = ModelWrite.WriteAll(jobs, backup: false, 8));
        Assert.All(outcomes, o => Assert.False(o.Written, o.Message));
        Assert.Contains("changed on disk", outcomes[1].Message);
        Assert.Contains("second.3dm can't be written", outcomes[0].Message);
        Assert.Contains("no file was changed", outcomes[0].Message);
        Assert.Equal("the file on disk before the write", File.ReadAllText(first));
        Assert.Equal("saved meanwhile", File.ReadAllText(second));
        Assert.Empty(Leftovers(Path.GetDirectoryName(first)!));
    });

    /// <summary>A failure to move the new file in, with the target's name free: the original is put back and the outcome says so.</summary>
    [RhinoFact]
    public void AFailedSwapPutsTheOriginalBack() => host.Run(() =>
    {
        var (m, target) = Target("swap-fails");
        IReadOnlyList<WriteOutcome> outcomes = [];
        Hook(ref ModelWrite.BeforePublish, _ => throw new IOException("the move failed (injected)"),
            () => outcomes = ModelWrite.WriteAll([new WriteJob(m, target, FileVersion.Of(target))], backup: true, 8));
        var outcome = Assert.Single(outcomes);
        Assert.False(outcome.Written);
        Assert.Contains("the original file was put back", outcome.Message);
        Assert.Contains("the new file was discarded", outcome.Message);
        Assert.Null(outcome.Recovery);
        Assert.Equal("the file on disk before the write", File.ReadAllText(target));
        Assert.Empty(Leftovers(Path.GetDirectoryName(target)!));
    });

    /// <summary>
    /// A file that appears at the target in the moment its old file is aside is never overwritten: the old file stays at
    /// its side name, and the outcome (and the next review) says exactly where.
    /// </summary>
    [RhinoFact]
    public void AFileAppearingDuringTheSwapKeepsTheOldFileAside() => host.Run(() =>
    {
        var (m, target) = Target("swap-appears");
        IReadOnlyList<WriteOutcome> outcomes = [];
        Hook(ref ModelWrite.BeforePublish, _ => File.WriteAllText(target, "appeared in the moment"),
            () => outcomes = ModelWrite.WriteAll([new WriteJob(m, target, FileVersion.Of(target))], backup: false, 8));
        var outcome = Assert.Single(outcomes);
        Assert.False(outcome.Written);
        Assert.Equal("appeared in the moment", File.ReadAllText(target));
        Assert.NotNull(outcome.Recovery);
        Assert.Contains(outcome.Recovery!, outcome.Message);
        Assert.Equal("the file on disk before the write", File.ReadAllText(outcome.Recovery!));
        Assert.Contains(Path.GetFileName(outcome.Recovery!), ModelWrite.Interrupted(target)!.Message);
    });

    // ---- What the writer carries, and what it can't ----

    /// <summary>
    /// Round 2, blocker 5: a point's and a text's geometry user text survive a write (RhinoCommon's adds drop it), and so
    /// do a dimension's and a block member's.
    /// </summary>
    [RhinoFact]
    public void PointAndTextUserTextSurviveAWrite() => host.Run(() =>
    {
        string folder = Folder("user-text");
        string source = Path.Combine(folder, "source.3dm");
        Guid point, text;
        using (var f = new File3dm())
        {
            Model.Setup(f);
            point = f.Objects.AddPoint(new Point3d(1, 2, 3));
            f.Objects.FindId(point)!.Geometry.SetUserString("Tag", "point");
            text = f.Objects.AddText("Level 03", Plane.WorldXY, 250, "Arial", false, false, TextJustification.BottomLeft, new ObjectAttributes());
            f.Objects.FindId(text)!.Geometry.SetUserString("Tag", "text");
            var pt = new global::Rhino.Geometry.Point(new Point3d(5, 5, 0));
            f.AllInstanceDefinitions.Add("Marker", "", Point3d.Origin, [pt], [new ObjectAttributes()]);
            var member = f.AllInstanceDefinitions.FindName("Marker")!.GetObjectIds()[0];
            f.Objects.FindId(member)!.Geometry.SetUserString("Tag", "member");
            Assert.True(f.Write(source, 8));
        }
        var m = ModelReader.FromFile(source);
        Assert.Equal("point", m.Objects.Single(o => o.Id == point).Shared.GetUserString("Tag"));
        string target = Path.Combine(folder, "written.3dm");
        ModelWriter.Write(m, target, 8);
        using var back = File3dm.Read(target);
        Assert.Equal("point", back.Objects.FindId(point)!.Geometry.GetUserString("Tag"));
        Assert.Equal("text", back.Objects.FindId(text)!.Geometry.GetUserString("Tag"));
        var written = back.AllInstanceDefinitions.FindName("Marker")!.GetObjectIds()[0];
        Assert.Equal("member", back.Objects.FindId(written)!.Geometry.GetUserString("Tag"));
        Assert.DoesNotContain(m.Losses, l => l.Contains("Point object"));
        output.WriteLine(string.Join(" | ", m.Losses));
    });

    /// <summary>
    /// Round 2, blocker 5 and 6: what the writer can't carry is a listed loss, found by reading the built file back and
    /// comparing it with the Model. Here the writer is told not to carry geometry user text, as before this fix.
    /// </summary>
    [RhinoFact]
    public void WhatTheWriterDropsIsListedBeforeWrite() => host.Run(() =>
    {
        string folder = Folder("audit");
        string source = Path.Combine(folder, "source.3dm");
        using (var f = new File3dm())
        {
            Model.Setup(f);
            f.Objects.FindId(f.Objects.AddPoint(new Point3d(1, 2, 3)))!.Geometry.SetUserString("Tag", "point");
            Assert.True(f.Write(source, 8));
        }
        ModelWriter.CarryUserText = false;
        try
        {
            var m = ModelReader.FromFile(source);
            Assert.Contains(m.Losses, l => l.Contains("1 Point object can't be written exactly"));
            Assert.Contains(m.LossesFor(7), l => l.Contains("1 Point object can't be written exactly"));
        }
        finally { ModelWriter.CarryUserText = true; }
        Assert.DoesNotContain(ModelReader.FromFile(source).Losses, l => l.Contains("Point object"));
    });

    /// <summary>
    /// Round 2, blocker 6: block definitions keep their own user text at every nesting level, and their members keep
    /// theirs; nothing about them is listed as lost.
    /// </summary>
    [RhinoFact]
    public void NestedBlockUserTextSurvivesAWrite() => host.Run(() =>
    {
        string folder = Folder("nested-blocks");
        string source = Path.Combine(folder, "source.3dm");
        using (var f = new File3dm())
        {
            Model.Setup(f);
            var mark = new LineCurve(new Point3d(0, 0, 0), new Point3d(10, 0, 0));
            mark.SetUserString("Part", "inner member");
            f.AllInstanceDefinitions.Add("Inner", "", Point3d.Origin, [mark], [new ObjectAttributes()]);
            var inner = f.AllInstanceDefinitions.FindName("Inner")!;
            inner.SetUserString("Level", "inner");
            var place = new InstanceReferenceGeometry(inner.Id, Transform.Translation(100, 0, 0));
            f.AllInstanceDefinitions.Add("Outer", "", Point3d.Origin, [place], [new ObjectAttributes()]);
            var outer = f.AllInstanceDefinitions.FindName("Outer")!;
            outer.SetUserString("Level", "outer");
            f.Objects.AddInstanceObject(new InstanceReferenceGeometry(outer.Id, Transform.Identity), new ObjectAttributes());
            Assert.True(f.Write(source, 8));
        }
        var m = ModelReader.FromFile(source);
        string target = Path.Combine(folder, "written.3dm");
        ModelWriter.Write(m, target, 8);
        using (var back = File3dm.Read(target))
        {
            Assert.Equal("inner", back.AllInstanceDefinitions.FindName("Inner")!.GetUserString("Level"));
            Assert.Equal("outer", back.AllInstanceDefinitions.FindName("Outer")!.GetUserString("Level"));
            var member = back.AllInstanceDefinitions.FindName("Inner")!.GetObjectIds()[0];
            Assert.Equal("inner member", back.Objects.FindId(member)!.Geometry.GetUserString("Part"));
        }
        Assert.DoesNotContain(m.Losses, l => l.Contains("block definition"));
        Assert.Equal(m.Fingerprint.Value, ModelReader.FromFile(target).Fingerprint.Value);
        output.WriteLine(string.Join(" | ", m.Losses));
    });

    /// <summary>
    /// Round 2, blocker 6: a light keeps its layer through a write that renumbers the layers (a filtered Model), instead of
    /// being left out.
    /// </summary>
    [RhinoFact]
    public void ALightKeepsItsLayerThroughARenumberingWrite() => host.Run(() =>
    {
        string folder = Folder("light-layer");
        string path = Path.Combine(folder, "lit.3dm");
        var doc = RhinoDoc.CreateHeadless(null);
        Guid lightId;
        try
        {
            int dropped = doc.Layers.Add("Dropped", Color.Gray);
            int keep = doc.Layers.Add("Keep", Color.Green);
            int lights = doc.Layers.Add("Lights", Color.Yellow);
            doc.Objects.AddPoint(new Point3d(0, 0, 0), new ObjectAttributes { LayerIndex = dropped });
            doc.Objects.AddPoint(new Point3d(1, 0, 0), new ObjectAttributes { LayerIndex = keep });
            int added = doc.Lights.Add(new Light { LightStyle = LightStyle.WorldPoint, Location = new Point3d(1, 2, 3000) }, new ObjectAttributes { LayerIndex = lights });
            lightId = doc.Lights[added].Id;
            Assert.True(doc.WriteFile(path, new FileWriteOptions()));
        }
        finally { doc.Dispose(); }
        // Dropping a layer before the two kept ones renumbers them in the file written.
        var m = ModelFilter.Layers(ModelReader.FromFile(path), new LayerPatterns(["Keep", "Lights"]));
        Assert.Contains(m.Objects, o => o.Id == lightId);
        Assert.DoesNotContain(m.Losses, l => l.Contains("light"));
        string target = Path.Combine(folder, "written.3dm");
        ModelWriter.Write(m, target, 8);
        using var back = File3dm.Read(target);
        var light = back.Objects.FirstOrDefault(o => o.Id == lightId); // FindId doesn't see lights
        Assert.NotNull(light);
        output.WriteLine($"layers {string.Join(", ", back.AllLayers.Select(l => $"{l.Index}:{l.Name}"))}; light on {light!.Attributes.LayerIndex}");
        Assert.Equal("Lights", back.AllLayers.FindIndex(light.Attributes.LayerIndex)?.Name);
    });

    // ---- Round 3 ----

    private static string StagingFile(string folder, string name) =>
        ModelWrite.StagingPath(Path.Combine(folder, name + ".3dm"));

    /// <summary>
    /// Round 3, item 1 (Sol's repro): the staging file is swapped for another file by its path between staging and
    /// publishing. It can't be: the write holds it from creation and publishes it through that handle, so the target gets
    /// the Model and nothing else.
    /// </summary>
    [RhinoFact]
    public void AStagingFileCantBeSwappedBeforeItIsPublished() => host.Run(() =>
    {
        var (m, target) = Target("staging-swap", exists: false);
        string folder = Path.GetDirectoryName(target)!;
        string? swapped = null;
        IReadOnlyList<WriteOutcome> outcomes = [];
        Hook(ref ModelWrite.AfterStaging, _ =>
        {
            string staged = StagingFile(folder, "target");
            try
            {
                File.Delete(staged);
                File.WriteAllText(staged, "a substitute");
                swapped = "swapped";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                swapped = ex.GetType().Name;
            }
        }, () => outcomes = ModelWrite.WriteAll([new WriteJob(m, target, null)], backup: false, 8));
        output.WriteLine($"swap attempt: {swapped}");
        Assert.True(Assert.Single(outcomes).Written, outcomes[0].Message);
        Assert.Equal(m.Fingerprint.Value, ModelReader.FromFile(target).Fingerprint.Value);
        Assert.Empty(Leftovers(folder));
    });

    private static readonly SecurityIdentifier Guests = new(WellKnownSidType.BuiltinGuestsSid, null);

    /// <summary>
    /// Round 3, item 2: a replaced file keeps the original's access rules (an explicit deny rule) and its alternate data
    /// streams (a named one, and the mark of the web, which is kept as the original had it).
    /// </summary>
    [RhinoFact]
    public void AReplacementKeepsTheOriginalsAccessRulesAndStreams() => host.Run(() =>
    {
        var (m, target) = Target("acl-streams");
        var info = new FileInfo(target);
        var security = info.GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(Guests, FileSystemRights.Write, AccessControlType.Deny));
        info.SetAccessControl(security);
        File.WriteAllText(target + ":note", "a stream to keep");
        File.WriteAllText(target + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n");
        var outcome = Assert.Single(ModelWrite.WriteAll([new WriteJob(m, target, FileVersion.Of(target))], backup: true, 8));
        Assert.True(outcome.Written, outcome.Message);
        Assert.Equal(m.Fingerprint.Value, ModelReader.FromFile(target).Fingerprint.Value);
        var rules = new FileInfo(target).GetAccessControl().GetAccessRules(true, false, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>();
        Assert.Contains(rules, r => r.IdentityReference.Equals(Guests) && r.AccessControlType == AccessControlType.Deny && r.FileSystemRights.HasFlag(FileSystemRights.WriteData));
        Assert.Equal("a stream to keep", File.ReadAllText(target + ":note"));
        Assert.Contains("ZoneId=3", File.ReadAllText(target + ":Zone.Identifier"));
        // The backup is the original file itself: its own rules and streams.
        Assert.Equal("a stream to keep", File.ReadAllText(outcome.Backup! + ":note"));
    });

    /// <summary>Round 3, item 2: when the original's access rules can't be copied, the file isn't replaced, and nothing is written.</summary>
    [RhinoFact]
    public void AccessRulesThatCantBeCopiedRefuseTheReplacement() => host.Run(() =>
    {
        var (m, target) = Target("acl-refused");
        IReadOnlyList<WriteOutcome> outcomes = [];
        Hook(ref ModelWrite.BeforeSecurity, _ => throw new UnauthorizedAccessException("no right to set the access rules (injected)"),
            () => outcomes = ModelWrite.WriteAll([new WriteJob(m, target, FileVersion.Of(target))], backup: false, 8));
        var outcome = Assert.Single(outcomes);
        Assert.False(outcome.Written);
        Assert.Contains("access rules can't be copied", outcome.Message);
        Assert.Contains("isn't replaced", outcome.Message);
        Assert.Equal("the file on disk before the write", File.ReadAllText(target));
        Assert.Empty(Leftovers(Path.GetDirectoryName(target)!));
    });

    /// <summary>
    /// Round 3, item 3 (Sol's repro, three jobs): a file appears at the absent target while a later target is being
    /// checked. Before the first replacement every absent target is checked again, so nothing is written.
    /// </summary>
    [RhinoFact]
    public void AFileAppearingAtAnAbsentTargetDuringTheChecksWritesNothing() => host.Run(() =>
    {
        var (m, first) = Target("three-jobs");
        string folder = Path.GetDirectoryName(first)!;
        string absent = Path.Combine(folder, "absent.3dm"), third = Path.Combine(folder, "third.3dm");
        File.WriteAllText(third, "the third file before the write");
        var jobs = new[] { new WriteJob(m, first, FileVersion.Of(first)), new WriteJob(m, absent, null), new WriteJob(m, third, FileVersion.Of(third)) };
        IReadOnlyList<WriteOutcome> outcomes = [];
        Hook(ref ModelWrite.BeforeLock, p => { if (p == third) File.WriteAllText(absent, "appeared while third.3dm was checked"); },
            () => outcomes = ModelWrite.WriteAll(jobs, backup: false, 8));
        Assert.All(outcomes, o => Assert.False(o.Written, o.Message));
        Assert.Contains("appeared", outcomes[1].Message);
        Assert.Contains("no file was changed", outcomes[0].Message);
        Assert.Equal("the file on disk before the write", File.ReadAllText(first));
        Assert.Equal("the third file before the write", File.ReadAllText(third));
        Assert.Equal("appeared while third.3dm was checked", File.ReadAllText(absent));
        Assert.Empty(Leftovers(folder));
    });

    /// <summary>Round 3, item 5: named views are read, carried and written (RhinoCommon's file reader lists them).</summary>
    [RhinoFact]
    public void NamedViewsSurviveAWrite() => host.Run(() =>
    {
        string folder = Folder("named-views");
        string source = Path.Combine(folder, "source.3dm");
        using (var f = new File3dm())
        {
            Base(f);
            var view = new ViewInfo { Name = "Front door" };
            view.Viewport.SetCameraLocation(new Point3d(10, 10, 10));
            f.AllNamedViews.Add(view);
            Assert.True(f.Write(source, 8));
        }
        var m = ModelReader.FromFile(source);
        string target = Path.Combine(folder, "written.3dm");
        ModelWriter.Write(m, target, 8);
        using var back = File3dm.Read(target);
        Assert.NotNull(back.AllNamedViews.FindName("Front door"));
        Assert.Equal(m.Fingerprint.Value, ModelReader.FromFile(target).Fingerprint.Value);
    });

    /// <summary>
    /// Round 3, item 6: every file setting is carried (display precision, linetype scale, the current colour…), and
    /// written as the source has it; none is listed as lost.
    /// </summary>
    [RhinoFact]
    public void FileSettingsSurviveAWrite() => host.Run(() =>
    {
        string folder = Folder("settings");
        string source = Path.Combine(folder, "source.3dm");
        void Set(File3dmSettings s, string name, object value) => typeof(File3dmSettings).GetProperty(name)!.SetValue(s, value);
        object? Get(File3dmSettings s, string name) => typeof(File3dmSettings).GetProperty(name)!.GetValue(s);
        var wanted = new Dictionary<string, object> { ["ModelDistanceDisplayPrecision"] = 5, ["LinetypeDisplayScale"] = 2.5, ["PageDistanceDisplayPrecision"] = 4 };
        using (var f = new File3dm())
        {
            Base(f);
            foreach (var (k, v) in wanted) Set(f.Settings, k, v);
            Assert.True(f.Write(source, 8));
        }
        Dictionary<string, object?> before;
        using (var f = File3dm.Read(source)) before = wanted.Keys.Concat(["CurrentColor", "CurrentPlotColor"]).ToDictionary(k => k, k => Get(f.Settings, k));
        var m = ModelReader.FromFile(source);
        Assert.DoesNotContain(m.Losses, l => l.Contains("setting"));
        string target = Path.Combine(folder, "written.3dm");
        ModelWriter.Write(m, target, 8);
        using var back = File3dm.Read(target);
        foreach (var (k, v) in before) Assert.Equal(v, Get(back.Settings, k));
    });

    /// <summary>
    /// Round 4, item 5 (Sol's repro): any exception anywhere in a write ends in an outcome and removes the staging files;
    /// here an InvalidOperationException once everything is staged.
    /// </summary>
    [RhinoFact]
    public void AnyExceptionBeforeTheFirstReplacementEndsCleanly() => host.Run(() =>
    {
        var (m, target) = Target("unexpected-staged");
        string absent = Path.Combine(Path.GetDirectoryName(target)!, "absent.3dm");
        IReadOnlyList<WriteOutcome> outcomes = [];
        Hook(ref ModelWrite.AfterStaging, _ => throw new InvalidOperationException("something unforeseen (injected)"),
            () => outcomes = ModelWrite.WriteAll([new WriteJob(m, target, FileVersion.Of(target)), new WriteJob(m, absent, null)], backup: false, 8));
        Assert.All(outcomes, o => Assert.False(o.Written));
        Assert.All(outcomes, o => Assert.Contains("no file was changed", o.Message));
        Assert.Equal("the file on disk before the write", File.ReadAllText(target));
        Assert.False(File.Exists(absent));
        Assert.Empty(Leftovers(Path.GetDirectoryName(target)!));
    });

    /// <summary>
    /// Round 4, item 4 (Sol's repro): a concurrent save to an absent target before the first replacement fails for the
    /// other program (the name is reserved, held empty), so the write stays all or nothing: both files are written.
    /// </summary>
    [RhinoFact]
    public void AConcurrentSaveBeforeTheFirstReplacementCantSplitTheWrite() => host.Run(() =>
    {
        var (m, first) = Target("reserved");
        string absent = Path.Combine(Path.GetDirectoryName(first)!, "absent.3dm");
        string? other = null;
        IReadOnlyList<WriteOutcome> outcomes = [];
        Hook(ref ModelWrite.BeforePublish, p =>
        {
            if (p != first) return;
            try { File.WriteAllText(absent, "saved by someone else"); other = "saved"; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { other = ex.GetType().Name; }
        }, () => outcomes = ModelWrite.WriteAll([new WriteJob(m, first, FileVersion.Of(first)), new WriteJob(m, absent, null)], backup: false, 8));
        output.WriteLine($"the other save: {other}");
        Assert.NotEqual("saved", other);
        Assert.All(outcomes, o => Assert.True(o.Written, o.Message));
        Assert.Equal(m.Fingerprint.Value, ModelReader.FromFile(absent).Fingerprint.Value);
        Assert.Empty(Leftovers(Path.GetDirectoryName(first)!));
        // A crash with the name reserved leaves the placeholder, which says what it is.
        string again = Path.Combine(Path.GetDirectoryName(first)!, "again.3dm");
        Hook(ref ModelWrite.BeforePublish, _ => throw new Interruption("Rhino stopped (injected)"),
            () => Assert.Throws<Interruption>(() => ModelWrite.WriteAll([new WriteJob(m, again, null)], backup: false, 8)));
        Assert.Equal(ModelWrite.Marker(again), File.ReadAllBytes(again));
        Assert.Contains("empty DittoHopper placeholder", ModelWrite.Interrupted(again)!.Message);
    });

    /// <summary>Round 4, item 6: a stream that can't be flushed to disk stops the write before any replacement.</summary>
    [RhinoFact]
    public void AStreamThatCantBeFlushedStopsTheWrite() => host.Run(() =>
    {
        var (m, target) = Target("stream-flush");
        File.WriteAllText(target + ":note", "a stream to keep");
        NativeFile.FailStreamFlush = true;
        IReadOnlyList<WriteOutcome> outcomes;
        try { outcomes = ModelWrite.WriteAll([new WriteJob(m, target, FileVersion.Of(target))], backup: false, 8); }
        finally { NativeFile.FailStreamFlush = false; }
        Assert.False(Assert.Single(outcomes).Written);
        Assert.Contains("flushed", outcomes[0].Message);
        Assert.Equal("the file on disk before the write", File.ReadAllText(target));
        Assert.Empty(Leftovers(Path.GetDirectoryName(target)!));
    });

    /// <summary>
    /// Round 4, item 2: every ModelSettings field is checked against the file a write builds (a field added later fails
    /// this test until it is), and the current layer is read, carried and written; one the Model doesn't hold is listed.
    /// </summary>
    [RhinoFact]
    public void EveryModelSettingIsCheckedAndTheCurrentLayerSurvives() => host.Run(() =>
    {
        var fields = typeof(ModelSettings).GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(p => p.Name).Order();
        Assert.Equal(fields, ModelFingerprint.SettingsChecks.Keys.Order());
        string folder = Folder("current-layer");
        string source = Path.Combine(folder, "source.3dm");
        Guid current;
        using (var f = new File3dm())
        {
            Base(f);
            int roofs = Model.Layer(f, "Roofs", Color.Green);
            current = f.AllLayers.FindIndex(roofs)!.Id;
            typeof(File3dmSettings).GetProperty("CurrentLayerId")!.SetValue(f.Settings, current);
            f.Settings.ModelAbsoluteTolerance = 0.0123;
            f.Settings.ModelRelativeTolerance = 0.0456;
            Assert.True(f.Write(source, 8));
        }
        var m = ModelReader.FromFile(source);
        Assert.Equal(current, m.Settings.CurrentLayer);
        Assert.DoesNotContain(m.Losses, l => l.Contains("current layer") || l.Contains("tolerance"));
        string target = Path.Combine(folder, "written.3dm");
        ModelWriter.Write(m, target, 8);
        using (var back = File3dm.Read(target))
        {
            Assert.Equal(current, typeof(File3dmSettings).GetProperty("CurrentLayerId")!.GetValue(back.Settings));
            Assert.Equal(0.0123, back.Settings.ModelAbsoluteTolerance);
            Assert.Equal(0.0456, back.Settings.ModelRelativeTolerance);
        }
        // A filtered Model without the current layer: listed, not silent.
        var walls = ModelFilter.Layers(m, new LayerPatterns(["Walls"]));
        Assert.Contains(walls.Losses, l => l.Contains("current layer isn't in this Model"));
    });

    /// <summary>Round 3, item 7: no exception escapes the commit without an outcome, at any step.</summary>
    [RhinoFact]
    public void AnUnexpectedExceptionAnywhereEndsInAnOutcome() => host.Run(() =>
    {
        var (m, target) = Target("unexpected");
        IReadOnlyList<WriteOutcome> outcomes = [];
        Hook(ref ModelWrite.BeforePublish, _ => throw new InvalidOperationException("something unforeseen (injected)"),
            () => outcomes = ModelWrite.WriteAll([new WriteJob(m, target, FileVersion.Of(target))], backup: true, 8));
        Assert.False(Assert.Single(outcomes).Written);
        Assert.Contains("the original file was put back", outcomes[0].Message);
        Assert.Equal("the file on disk before the write", File.ReadAllText(target));
        // After the new file is in: written, and the old file's place is said.
        Hook(ref ModelWrite.BeforeBackup, _ => throw new InvalidOperationException("something unforeseen (injected)"),
            () => outcomes = ModelWrite.WriteAll([new WriteJob(m, target, FileVersion.Of(target))], backup: true, 8));
        var written = Assert.Single(outcomes);
        Assert.True(written.Written, written.Message);
        Assert.NotNull(written.Recovery);
        Assert.Equal("the file on disk before the write", File.ReadAllText(written.Recovery!));
    });

    // ---- Round 5: the side files are the record ----

    public static IEnumerable<object[]> Steps => [["staged"], ["checked"], ["prepared"], ["reserved"], ["aside"], ["published"]];

    /// <summary>The folder Clean up moves leftovers into, beside <paramref name="folder"/>'s targets, and what is there.</summary>
    private static string Recovered(string folder) => Path.Combine(folder, ModelWrite.RecoveredFolder);

    /// <summary>What Clean up moved into <see cref="Recovered"/> (the auto-write locks there left out).</summary>
    private static IEnumerable<string> RecoveredFiles(string folder) =>
        Directory.Exists(Recovered(folder)) ? Directory.EnumerateFiles(Recovered(folder)).Select(f => Path.GetFileName(f)).Where(f => !f.EndsWith(".dittohopper-autowrite-off", StringComparison.Ordinal)) : [];

    /// <summary>
    /// Round 5 (coordinator decision): an interruption at each step leaves side files whose presence says where it stopped.
    /// The next review reads them, the write refuses until they are resolved, and Clean up resolves only what is safe:
    /// it never deletes an original, and puts one back only where its target is missing.
    /// </summary>
    [RhinoTheory]
    [MemberData(nameof(Steps))]
    public void EachInterruptionLeavesAStateTheNextReviewReads(string step) => host.Run(() =>
    {
        var (m, target) = Target("state-" + step, exists: step is not ("reserved" or "prepared"));
        string folder = Path.GetDirectoryName(target)!;
        var job = new WriteJob(m, target, FileVersion.Of(target));
        void Crash(string _) => throw new Interruption("Rhino stopped (injected)");
        var write = () => ModelWrite.WriteAll([job], backup: step == "published", 8);
        switch (step)
        {
            case "staged": Hook(ref ModelWrite.AfterTemp, Crash, () => Assert.Throws<Interruption>(write)); break;
            case "checked": Hook(ref ModelWrite.BeforeLock, Crash, () => Assert.Throws<Interruption>(write)); break;
            case "prepared": Hook(ref ModelWrite.BeforeReserve, Crash, () => Assert.Throws<Interruption>(write)); break;
            case "reserved": Hook(ref ModelWrite.BeforePublish, Crash, () => Assert.Throws<Interruption>(write)); break;
            case "aside": Hook(ref ModelWrite.AfterAside, Crash, () => Assert.Throws<Interruption>(write)); break;
            case "published": Hook(ref ModelWrite.BeforeBackup, Crash, () => Assert.Throws<Interruption>(write)); break;
        }
        string staging = ModelWrite.StagingPath(target), original = ModelWrite.OriginalPath(target);
        var left = ModelWrite.Interrupted(target);
        Assert.NotNull(left);
        output.WriteLine($"{step}: {left!.Message} (clean up: {left.CanCleanUp})");
        // The next write refuses while they are there.
        var refused = Assert.Single(ModelWrite.WriteAll([new WriteJob(m, target, FileVersion.Of(target))], backup: false, 8));
        Assert.False(refused.Written);
        Assert.Contains("an earlier write left files here", refused.Message);
        string result = ModelWrite.CleanUp(target);
        output.WriteLine("  " + result);
        Assert.Equal(ModelWrite.AutoLockMarker(target), File.ReadAllBytes(ModelWrite.AutoLockPath(target))); // round 10: automatic writes locked
        switch (step)
        {
            case "staged" or "checked":
                Assert.Contains("staging file", left.Message);
                Assert.True(left.CanCleanUp);
                Assert.False(File.Exists(staging));
                Assert.Equal("the file on disk before the write", File.ReadAllText(target));
                Assert.Null(ModelWrite.Interrupted(target));
                break;
            case "prepared":
                Assert.Contains("while reserving this name", left.Message);
                Assert.Contains("target.3dm.dittohopper-placeholder", left.Message);
                Assert.True(left.CanCleanUp);
                Assert.Contains(@"moved the unfinished placeholder to .dittohopper-recovered\target.3dm.dittohopper-placeholder; delete it when you're sure", result);
                Assert.False(File.Exists(ModelWrite.PlaceholderPath(target)));
                Assert.False(File.Exists(target));
                Assert.Null(ModelWrite.Interrupted(target));
                break;
            case "reserved":
                Assert.Contains("empty DittoHopper placeholder", left.Message);
                Assert.Contains("staging file", left.Message);
                Assert.True(left.CanCleanUp);
                Assert.False(File.Exists(target));
                Assert.False(File.Exists(staging));
                Assert.Null(ModelWrite.Interrupted(target));
                break;
            case "aside":
                Assert.Contains("a previous write was interrupted; your original is at target.3dm.dittohopper-original beside it", left.Message);
                Assert.True(left.CanCleanUp);
                Assert.Contains("put your original back", result);
                Assert.Equal("the file on disk before the write", File.ReadAllText(target));
                Assert.False(File.Exists(original));
                Assert.False(File.Exists(staging));
                Assert.Null(ModelWrite.Interrupted(target));
                break;
            case "published":
                Assert.Contains("interrupted after the new file was written; the previous version is at target.3dm.dittohopper-original", left.Message);
                Assert.False(left.CanCleanUp);
                Assert.Contains("left target.3dm.dittohopper-original alone", result);
                Assert.Equal("the file on disk before the write", File.ReadAllText(original)); // never deleted
                Assert.Equal(m.Fingerprint.Value, ModelReader.FromFile(target).Fingerprint.Value);
                break;
        }
        Assert.DoesNotContain(Leftovers(folder), f => step != "published" || f != original);
        // Nothing Clean up removed is destroyed: it is all in .dittohopper-recovered (round 7).
        if (step != "published") Assert.NotEmpty(RecoveredFiles(folder)); // "aside" left its staging file too
        else Assert.Empty(RecoveredFiles(folder));
    });

    /// <summary>
    /// Round 5, blocker 4 (Sol's repro): an exception in this process right after the original moves aside puts it back at
    /// once, removes the staging file, and ends in an outcome.
    /// </summary>
    [RhinoFact]
    public void AnExceptionRightAfterTheMoveAsidePutsTheOriginalBack() => host.Run(() =>
    {
        var (m, target) = Target("aside-fault");
        IReadOnlyList<WriteOutcome> outcomes = [];
        Hook(ref ModelWrite.AfterAside, _ => throw new IOException("something failed (injected)"),
            () => outcomes = ModelWrite.WriteAll([new WriteJob(m, target, FileVersion.Of(target))], backup: false, 8));
        var outcome = Assert.Single(outcomes);
        Assert.False(outcome.Written);
        Assert.Contains("the original file was put back", outcome.Message);
        Assert.Equal("the file on disk before the write", File.ReadAllText(target));
        Assert.Empty(Leftovers(Path.GetDirectoryName(target)!));
        Assert.Null(ModelWrite.Interrupted(target));
    });

    /// <summary>Round 5, blocker 3a (Sol's repro): a publish that fails for an absent target leaves no placeholder and no staging file.</summary>
    [RhinoFact]
    public void AFailedPublishLeavesNoPlaceholder() => host.Run(() =>
    {
        var (m, target) = Target("publish-fault", exists: false);
        IReadOnlyList<WriteOutcome> outcomes = [];
        Hook(ref ModelWrite.BeforePublish, _ => throw new IOException("the move failed (injected)"),
            () => outcomes = ModelWrite.WriteAll([new WriteJob(m, target, null)], backup: false, 8));
        Assert.False(Assert.Single(outcomes).Written);
        Assert.False(File.Exists(target), "the placeholder was left behind");
        Assert.Empty(Leftovers(Path.GetDirectoryName(target)!));
        Assert.Null(ModelWrite.Interrupted(target));
    });

    /// <summary>
    /// Round 5, blocker 3b (Sol's repro): a file is a placeholder only when its content is exactly the marker. An empty
    /// file, another file, or the marker with more after it is the user's: never reported as ours, never deleted.
    /// </summary>
    [RhinoFact]
    public void OnlyTheExactMarkerIsAPlaceholder() => host.Run(() =>
    {
        string folder = Folder("markers");
        foreach (var (name, bytes) in new (string, byte[])[]
        {
            ("empty.3dm", []), ("text.3dm", "DITTOHOPPER-PLACEHOLDER"u8.ToArray()),
            ("longer.3dm", [.. ModelWrite.Marker(Path.Combine(folder, "longer.3dm")), (byte)'!']),
            ("other.3dm", ModelWrite.Marker(Path.Combine(folder, "another.3dm"))), // another target's marker
        })
        {
            string path = Path.Combine(folder, name);
            File.WriteAllBytes(path, bytes);
            Assert.False(ModelWrite.IsPlaceholder(path), name);
            Assert.Null(ModelWrite.Interrupted(path));
            ModelWrite.CleanUp(path);
            Assert.Equal(bytes, File.ReadAllBytes(path));
        }
        string ours = Path.Combine(folder, "ours.3dm");
        File.WriteAllBytes(ours, ModelWrite.Marker(ours));
        Assert.True(ModelWrite.IsPlaceholder(ours));
        Assert.Contains(@"moved the placeholder to .dittohopper-recovered\ours.3dm", ModelWrite.CleanUp(ours));
        // Round 6, item 4: the leaf name in the marker is compared without case, as Windows names are.
        string upper = Path.Combine(folder, "Upper.3dm");
        File.WriteAllBytes(upper, ModelWrite.Marker(Path.Combine(folder, "UPPER.3DM")));
        Assert.True(ModelWrite.IsPlaceholder(upper));
        Assert.False(File.Exists(ours));
    });

    /// <summary>
    /// Round 5, blocker 2: on a Rhino whose RhinoCommon can't read or write the current layer (before 8.36, simulated), the
    /// current layer is unknown, never silently null: every file lists it as a loss before Write.
    /// </summary>
    [RhinoFact]
    public void TheCurrentLayerIsAListedLossWhereRhinoCantCarryIt() => host.Run(() =>
    {
        string source = Path.Combine(Folder("current-layer-old-src"), "source.3dm");
        using (var f = new File3dm())
        {
            Base(f);
            Assert.True(f.Write(source, 8));
        }
        ModelFingerprint.CurrentLayerOverride = false;
        try
        {
            var m = ModelReader.FromFile(source);
            Assert.Null(m.Settings.CurrentLayer);
            Assert.Contains(m.Losses, l => l.Contains("current layer can't be carried on this Rhino version"));
            Assert.Contains(m.LossesFor(7), l => l.Contains("current layer can't be carried on this Rhino version"));
        }
        finally { ModelFingerprint.CurrentLayerOverride = null; }
        Assert.DoesNotContain(ModelReader.FromFile(source).Losses, l => l.Contains("current layer"));
    });

    /// <summary>
    /// Round 5, blocker 1: a SubD's runtime serial is normalised wherever it appears, block definitions included, so a
    /// Model with SubD written and read back fingerprints the same (it is no longer rewritten every time); an edit to it
    /// still shows.
    /// </summary>
    [RhinoFact]
    public void SubDIsStableThroughAWriteEvenInABlock() => host.Run(() =>
    {
        string folder = Folder("subd-block");
        string source = Path.Combine(folder, "source.3dm");
        SubD Box() => SubD.CreateFromMesh(Mesh.CreateFromBox(new BoundingBox(new Point3d(0, 0, 0), new Point3d(500, 500, 500)), 1, 1, 1));
        using (var f = new File3dm())
        {
            Model.Setup(f);
            f.Objects.AddSubD(Box());
            f.AllInstanceDefinitions.Add("Pod", "", Point3d.Origin, [Box()], [new ObjectAttributes()]);
            f.Objects.AddInstanceObject(new InstanceReferenceGeometry(f.AllInstanceDefinitions.FindName("Pod")!.Id, Transform.Translation(1000, 0, 0)), new ObjectAttributes());
            Assert.True(f.Write(source, 8));
        }
        var m = ModelReader.FromFile(source);
        string target = Path.Combine(folder, "written.3dm");
        ModelWriter.Write(m, target, 8);
        var back = ModelReader.FromFile(target);
        Assert.Equal(m.Fingerprint.Value, back.Fingerprint.Value);
        Assert.Equal(back.Fingerprint.Value, ModelFingerprint.OfFile(target).Value); // the file as it is: skipped next time
        // An edit to a SubD still differs.
        var plain = Box();
        var tagged = (SubD)plain.Duplicate();
        tagged.SetUserString("Panel", "P-1");
        Assert.False(ModelFingerprint.Normalised(plain).AsSpan().SequenceEqual(ModelFingerprint.Normalised(tagged)));
    });

    /// <summary>
    /// Round 7, item 4: real SubDs of several kinds parse as the known layout (CRCs checked), so the strict parse costs no
    /// needless writes: each compares equal to its own second round trip, and an edit still differs.
    /// </summary>
    [RhinoFact]
    public void RealSubDsHaveTheKnownLayout() => host.Run(() =>
    {
        SubD Box(int n) => SubD.CreateFromMesh(Mesh.CreateFromBox(new BoundingBox(new Point3d(0, 0, 0), new Point3d(500, 500, 500)), n, n, n));
        var tagged = Box(1);
        tagged.SetUserString("Panel", "P-1");
        var subdivided = Box(1);
        subdivided.Subdivide(1);
        var scaled = Box(2);
        scaled.Transform(Transform.Scale(Point3d.Origin, 2));
        var kinds = new (string, SubD)[]
        {
            ("box", Box(1)), ("denser box", Box(3)), ("user string", tagged), ("subdivided", subdivided), ("scaled", scaled),
            ("sphere", SubD.CreateFromMesh(Mesh.CreateQuadSphere(new Sphere(Point3d.Origin, 10), 2))),
        };
        var options = new SerializationOptions { WriteUserData = true, WriteRenderMeshes = false, WriteAnalysisMeshes = false };
        foreach (var (name, s) in kinds)
        {
            var layout = ArchiveNormaliser.SubDLayout.Parse(ArchiveNormaliser.Normalise(ModelFingerprint.Data(s.ToJSON(options))));
            output.WriteLine($"{name}: {layout}");
            Assert.True(layout is not null, name);
            var again = (SubD)global::Rhino.Runtime.CommonObject.FromJSON(((SubD)global::Rhino.Runtime.CommonObject.FromJSON(s.ToJSON(options))).ToJSON(options));
            Assert.True(ModelFingerprint.Normalised(s).AsSpan().SequenceEqual(ModelFingerprint.Normalised(again)), name);
        }
        var moved = Box(1);
        moved.Transform(Transform.Translation(0, 0, 1));
        Assert.False(ModelFingerprint.Normalised(Box(1)).AsSpan().SequenceEqual(ModelFingerprint.Normalised(moved)));
    });

    // ---- Round 7: Clean up never deletes; it moves leftovers aside ----

    /// <summary>
    /// Round 7, item 2 (coordinator decision): Clean up deletes nothing. A user's own file that happens to be named
    /// <c>X.3dm.dittohopper-staging</c> (Sol's round-6 repro), a prepared placeholder and a placeholder are each moved into
    /// <c>.dittohopper-recovered</c> beside the target, found there with their content, and the result names where each
    /// went. A second Clean up with the same names there takes free names, overwriting nothing.
    /// </summary>
    [RhinoFact]
    public void CleanUpNeverDeletesItMovesLeftoversAside() => host.Run(() =>
    {
        var (_, target) = Target("moved-aside", exists: false);
        string folder = Path.GetDirectoryName(target)!;
        string staging = ModelWrite.StagingPath(target), prepared = ModelWrite.PlaceholderPath(target);
        void Leave()
        {
            File.WriteAllText(staging, "a user's own file");
            File.WriteAllText(prepared, "half a placeholder");
            File.WriteAllBytes(target, ModelWrite.Marker(target));
        }
        Leave();
        string result = ModelWrite.CleanUp(target);
        output.WriteLine(result);
        foreach (string name in new[] { "target.3dm.dittohopper-staging", "target.3dm.dittohopper-placeholder", "target.3dm" })
            Assert.Contains($@"to .dittohopper-recovered\{name}; delete it when you're sure", result);
        Assert.Equal("a user's own file", File.ReadAllText(Path.Combine(Recovered(folder), "target.3dm.dittohopper-staging")));
        Assert.Equal("half a placeholder", File.ReadAllText(Path.Combine(Recovered(folder), "target.3dm.dittohopper-placeholder")));
        Assert.Equal(ModelWrite.Marker(target), File.ReadAllBytes(Path.Combine(Recovered(folder), "target.3dm")));
        Assert.False(File.Exists(target));
        Assert.Empty(Leftovers(folder));
        Assert.Null(ModelWrite.Interrupted(target));

        Leave();
        result = ModelWrite.CleanUp(target);
        Assert.Contains(@"to .dittohopper-recovered\target.3dm.dittohopper-staging (2)", result);
        Assert.Equal(6, RecoveredFiles(folder).Count());
        Assert.Equal("a user's own file", File.ReadAllText(Path.Combine(Recovered(folder), "target.3dm.dittohopper-staging")));
    });

    /// <summary>
    /// Round 7, item 1 (Sol's repro): another program's save replaces the placeholder between Clean up's check and its
    /// action. The file Clean up moves is opened first and verified through that handle, so the other program's file is
    /// found not to be a placeholder and stays at the target, untouched.
    /// </summary>
    [RhinoFact]
    public void CleanUpNeverMovesAnotherProgramsSave() => host.Run(() =>
    {
        var (_, target) = Target("cleanup-race", exists: false);
        File.WriteAllBytes(target, ModelWrite.Marker(target));
        Assert.True(ModelWrite.IsPlaceholder(target));
        string result = "";
        Hook(ref ModelWrite.BeforeCleanUpMove, path =>
        {
            if (!PathIdentity.Comparer.Equals(path, target)) return;
            File.Delete(target); // another program saves its model there, after the check
            File.WriteAllText(target, "another program's completed save");
        }, () => result = ModelWrite.CleanUp(target));
        output.WriteLine(result);
        Assert.Equal("another program's completed save", File.ReadAllText(target));
        Assert.Contains("left target.3dm alone: it is no longer a DittoHopper placeholder", result);
        Assert.Empty(RecoveredFiles(Path.GetDirectoryName(target)!));
    });

    /// <summary>Round 7: where the move can't be done (here, a file has the folder's name), the leftover stays where it is and the result says so.</summary>
    [RhinoFact]
    public void AMoveThatCantBeDoneLeavesTheFile() => host.Run(() =>
    {
        var (_, target) = Target("no-move");
        string staging = ModelWrite.StagingPath(target);
        File.WriteAllText(staging, "kept");
        File.WriteAllText(Recovered(Path.GetDirectoryName(target)!), "a file, not a folder");
        string result = ModelWrite.CleanUp(target);
        output.WriteLine(result);
        Assert.Contains("left target.3dm.dittohopper-staging in place: .dittohopper-recovered couldn't be made beside it", result);
        Assert.Equal("kept", File.ReadAllText(staging));
        Assert.Equal("the file on disk before the write", File.ReadAllText(target));
    });

    /// <summary>
    /// Round 7, item 5 (Sol's repro): the disk fills right after an absent target's placeholder is created, before its
    /// marker is written. The placeholder was owned from creation, so the abort removes it through its handle: nothing is
    /// left, and nothing is held.
    /// </summary>
    [RhinoFact]
    public void AFullDiskWhileReservingLeavesNothing() => host.Run(() =>
    {
        var (m, target) = Target("reserve-full", exists: false);
        IReadOnlyList<WriteOutcome> outcomes = [];
        Hook(ref ModelWrite.PlaceholderCreated, _ => throw new IOException("There is not enough space on the disk (injected)"),
            () => outcomes = ModelWrite.WriteAll([new WriteJob(m, target, null)], backup: false, 8));
        var outcome = Assert.Single(outcomes);
        output.WriteLine(outcome.Message);
        Assert.False(outcome.Written);
        Assert.Contains("its placeholder couldn't be written (There is not enough space on the disk (injected))", outcome.Message);
        Assert.False(File.Exists(target));
        Assert.Empty(Leftovers(Path.GetDirectoryName(target)!));
        Assert.Null(ModelWrite.Interrupted(target));
    });

    /// <summary>
    /// Round 7, item 5: where Windows also refuses to delete the partial placeholder, its handle is closed all the same
    /// (it can be opened exclusively at once), and the outcome names what was left; the next review shows it, and Clean up
    /// moves it aside.
    /// </summary>
    [RhinoFact]
    public void AReservationThatCantBeRemovedIsNamed() => host.Run(() =>
    {
        var (m, target) = Target("reserve-stuck", exists: false);
        string prepared = ModelWrite.PlaceholderPath(target);
        IReadOnlyList<WriteOutcome> outcomes = [];
        NativeFile.DeleteFault = _ => 5;
        try
        {
            Hook(ref ModelWrite.PlaceholderCreated, _ => throw new IOException("There is not enough space on the disk (injected)"),
                () => outcomes = ModelWrite.WriteAll([new WriteJob(m, target, null)], backup: false, 8));
        }
        finally { NativeFile.DeleteFault = null; }
        var outcome = Assert.Single(outcomes);
        output.WriteLine(outcome.Message);
        Assert.False(outcome.Written);
        Assert.Contains("target.3dm.dittohopper-placeholder (Windows error 5)", outcome.Message);
        Assert.Contains("couldn't be removed", outcome.Message);
        Assert.True(File.Exists(prepared));
        using (var h = NativeFile.OpenExclusive(prepared, out int error)) Assert.False(h.IsInvalid, $"still held (Windows error {error})");
        Assert.Contains("while reserving this name", ModelWrite.Interrupted(target)!.Message);
        string cleaned = ModelWrite.CleanUp(target);
        Assert.Contains(@"to .dittohopper-recovered\target.3dm.dittohopper-placeholder", cleaned);
        Assert.Contains(@"to .dittohopper-recovered\target.3dm.dittohopper-staging", cleaned); // its staging file couldn't be removed either
    });

    /// <summary>
    /// Round 8, item 3 (Sol's case 1): the write creates the parent folder, then creating the leaf fails. The parent it made
    /// is removed again; the folder that was there before is kept.
    /// </summary>
    [RhinoFact]
    public void WhenTheLeafFolderFailsTheParentItMadeIsRemoved() => host.Run(() =>
    {
        var (m, existing) = Target("folder-leaf-fails", exists: false);
        string root = Path.GetDirectoryName(existing)!;
        string parent = Path.Combine(root, "new"), leaf = Path.Combine(parent, "deeper");
        IReadOnlyList<WriteOutcome> outcomes = [];
        Hook(ref ModelWrite.BeforeFolderCreate, folder =>
        {
            if (PathIdentity.Comparer.Equals(folder, leaf)) throw new IOException("the leaf can't be made (injected)");
        }, () => outcomes = ModelWrite.WriteAll([new WriteJob(m, Path.Combine(leaf, "target.3dm"), null)], backup: false, 8));
        var outcome = Assert.Single(outcomes);
        output.WriteLine(outcome.Message);
        Assert.False(outcome.Written);
        Assert.False(Directory.Exists(parent), "the parent folder the write made is still there");
        Assert.True(Directory.Exists(root));
    });

    /// <summary>
    /// Round 8, item 3 (Sol's case 2): another program creates an empty folder just as the write would. It isn't the
    /// write's, so a failed write never removes it.
    /// </summary>
    [RhinoFact]
    public void AnEmptyFolderAnotherProgramMadeIsKept() => host.Run(() =>
    {
        var (m, existing) = Target("folder-concurrent", exists: false);
        string theirs = Path.Combine(Path.GetDirectoryName(existing)!, "new");
        IReadOnlyList<WriteOutcome> outcomes = [];
        Hook(ref ModelWrite.BeforeFolderCreate, folder =>
        {
            if (PathIdentity.Comparer.Equals(folder, theirs)) Directory.CreateDirectory(theirs); // another program, first
        }, () => Hook(ref ModelWrite.BeforePublish, _ => throw new IOException("the move failed (injected)"),
            () => outcomes = ModelWrite.WriteAll([new WriteJob(m, Path.Combine(theirs, "target.3dm"), null)], backup: false, 8)));
        Assert.False(Assert.Single(outcomes).Written);
        Assert.True(Directory.Exists(theirs), "another program's folder was removed");
        Assert.Empty(Directory.EnumerateFileSystemEntries(theirs));
    });

    /// <summary>
    /// Round 9, item 1: a folder level is created and opened in one call and held without delete sharing, so another
    /// program can't replace it with its own empty folder between its creation and the write identifying it (the window
    /// round 8 left). Held, it is the write's own, and a failed write removes it.
    /// </summary>
    [RhinoFact]
    public void AFolderTheWriteMadeCantBeReplacedMeanwhile() => host.Run(() =>
    {
        var (m, existing) = Target("folder-held", exists: false);
        string made = Path.Combine(Path.GetDirectoryName(existing)!, "new");
        bool replaced = false;
        IReadOnlyList<WriteOutcome> outcomes = [];
        Hook(ref ModelWrite.AfterFolderCreate, folder =>
        {
            if (!PathIdentity.Comparer.Equals(folder, made)) return;
            try
            {
                Directory.Delete(made); // another program replaces the new, empty folder with its own
                Directory.CreateDirectory(made);
                replaced = true;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }, () => Hook(ref ModelWrite.BeforePublish, _ => throw new IOException("the move failed (injected)"),
            () => outcomes = ModelWrite.WriteAll([new WriteJob(m, Path.Combine(made, "target.3dm"), null)], backup: false, 8)));
        Assert.False(Assert.Single(outcomes).Written);
        Assert.False(replaced, "another program replaced the folder the write had just made");
        Assert.False(Directory.Exists(made)); // the write's own, removed
    });

    /// <summary>
    /// Round 9, item 2: the reservation's path is tracked across its rename into place, so a rollback names the file where
    /// it is (at the target) even when Windows can't give the handle's path.
    /// </summary>
    [RhinoFact]
    public void ARollbackNamesTheReservationWhereItIsWithoutItsHandlesPath() => host.Run(() =>
    {
        var (m, a) = Target("rollback-tracked", exists: false);
        string b = Path.Combine(Path.GetDirectoryName(a)!, "second.3dm");
        IReadOnlyList<WriteOutcome> outcomes = [];
        Hook(ref ModelWrite.BeforePublish, path =>
        {
            if (!PathIdentity.Comparer.Equals(path, a)) return;
            NativeFile.FailFinalPath = true; // from here on, no handle's path can be read
            NativeFile.DeleteFault = _ => 5; // and Windows refuses every delete
            throw new IOException("the move failed (injected)");
        }, () =>
        {
            try { outcomes = ModelWrite.WriteAll([new WriteJob(m, a, null), new WriteJob(m, b, null)], backup: false, 8); }
            finally
            {
                NativeFile.FailFinalPath = false;
                NativeFile.DeleteFault = null;
            }
        });
        output.WriteLine(outcomes[1].Message);
        Assert.False(outcomes[1].Written);
        Assert.Contains($"{b} (Windows error 5) couldn't be removed", outcomes[1].Message);
        Assert.DoesNotContain("untouched", outcomes[1].Message);
        Assert.True(ModelWrite.IsPlaceholder(b));
    });

    /// <summary>
    /// Round 10: Clean up writes the auto-write lock before it moves any recovery evidence; the lock is DittoHopper's exact
    /// marker; a second Clean up leaves it as it is.
    /// </summary>
    [RhinoFact]
    public void CleanUpLocksAutoWriteBeforeMovingAnything() => host.Run(() =>
    {
        var (_, target) = Target("lock-first");
        File.WriteAllText(ModelWrite.StagingPath(target), "left by a write");
        bool lockedFirst = false;
        Hook(ref ModelWrite.BeforeCleanUpMove, _ => lockedFirst = ModelWrite.AutoWriteLocked(target) is not null, () => ModelWrite.CleanUp(target));
        Assert.True(lockedFirst, "Clean up moved a file before writing the auto-write lock");
        string marker = ModelWrite.AutoLockPath(target);
        Assert.Equal(Path.Combine(Recovered(Path.GetDirectoryName(target)!), "target.3dm.dittohopper-autowrite-off"), marker);
        Assert.Equal(ModelWrite.AutoLockMarker(target), File.ReadAllBytes(marker));
        Assert.StartsWith("DITTOHOPPER-AUTOWRITE-OFF v1\nA write to target.3dm was interrupted", File.ReadAllText(marker));
        File.WriteAllText(marker, "someone's own text"); // a second Clean up never writes over what is there
        ModelWrite.CleanUp(target);
        Assert.Equal("someone's own text", File.ReadAllText(marker));
    });

    /// <summary>
    /// Round 10, item 5: unlocking removes only DittoHopper's own marker, verified through the handle it is deleted with. A
    /// file with the marker's name and other content, or one held open by another program, stays, and says so.
    /// </summary>
    [RhinoFact]
    public void UnlockingRemovesOnlyOurOwnMarker() => host.Run(() =>
    {
        var (_, target) = Target("unlock");
        Assert.Null(ModelWrite.LockAutoWrite(target));
        string marker = ModelWrite.AutoLockPath(target);
        using (new FileStream(marker, FileMode.Open, FileAccess.Read, FileShare.Read)) // another program has it open
            Assert.Contains("can't be opened", ModelWrite.UnlockAutoWrite(target));
        Assert.True(File.Exists(marker));
        Assert.Null(ModelWrite.UnlockAutoWrite(target));
        Assert.False(File.Exists(marker));
        Assert.Null(ModelWrite.AutoWriteLocked(target));
        File.WriteAllText(marker, "someone's own text");
        Assert.Contains("isn't DittoHopper's marker", ModelWrite.UnlockAutoWrite(target));
        Assert.Equal("someone's own text", File.ReadAllText(marker));
        Assert.NotNull(ModelWrite.AutoWriteLocked(target)); // any file with its name keeps automatic writes off
    });

    /// <summary>
    /// Round 10, item 4 (Sol's repro): an exception during the rollback of the folders a write made (injected from the
    /// removal hook) still lets go of every folder handle: afterwards another program can rename and delete the folder.
    /// </summary>
    [RhinoFact]
    public void NoFolderHandleOutlivesARollbackThatThrows() => host.Run(() =>
    {
        var (m, existing) = Target("folder-throw", exists: false);
        string made = Path.Combine(Path.GetDirectoryName(existing)!, "new");
        Hook(ref ModelWrite.BeforeFolderRemove, _ => throw new IOException("the removal failed (injected)"),
            () => Hook(ref ModelWrite.BeforePublish, _ => throw new IOException("the move failed (injected)"),
                () => Assert.Throws<IOException>(() => ModelWrite.WriteAll([new WriteJob(m, Path.Combine(made, "target.3dm"), null)], backup: false, 8))));
        Assert.True(Directory.Exists(made)); // the removal threw, so the folder stayed
        Directory.Move(made, made + "-renamed"); // another program: no handle of the write's holds it
        Directory.Delete(made + "-renamed");
    });

    /// <summary>
    /// Round 8, item 4 (Sol's repro): a batch of two new files stops at the first; rolling back the second, Windows refuses
    /// to delete its reservation. That file's outcome names the placeholder left at its path and the Windows error, and
    /// never says untouched; the next review shows it, and Clean up moves it aside.
    /// </summary>
    [RhinoFact]
    public void ARollbackThatCantRemoveAReservationNamesIt() => host.Run(() =>
    {
        var (m, a) = Target("rollback-named", exists: false);
        string b = Path.Combine(Path.GetDirectoryName(a)!, "second.3dm");
        IReadOnlyList<WriteOutcome> outcomes = [];
        NativeFile.DeleteFault = at => PathIdentity.Comparer.Equals(at, b) ? 5 : 0;
        try
        {
            Hook(ref ModelWrite.BeforePublish, path =>
            {
                if (PathIdentity.Comparer.Equals(path, a)) throw new IOException("the move failed (injected)");
            }, () => outcomes = ModelWrite.WriteAll([new WriteJob(m, a, null), new WriteJob(m, b, null)], backup: false, 8));
        }
        finally { NativeFile.DeleteFault = null; }
        Assert.Equal(2, outcomes.Count);
        output.WriteLine(outcomes[1].Message);
        Assert.False(outcomes[1].Written);
        Assert.Contains($"{b} (Windows error 5) couldn't be removed", outcomes[1].Message);
        Assert.DoesNotContain("untouched", outcomes[1].Message);
        Assert.True(ModelWrite.IsPlaceholder(b));
        Assert.Contains("empty DittoHopper placeholder", ModelWrite.Interrupted(b)!.Message);
        Assert.Contains(@"moved the placeholder to .dittohopper-recovered\second.3dm", ModelWrite.CleanUp(b));
        Assert.False(File.Exists(a));
    });

    /// <summary>
    /// Round 7, item 6: a write into a folder it had to create, that publishes nothing, removes that folder again; a folder
    /// someone put a file into meanwhile, or one that was there before, is kept.
    /// </summary>
    [RhinoFact]
    public void AFailedWriteRemovesTheFolderItMade() => host.Run(() =>
    {
        var (m, existing) = Target("folder-made", exists: false);
        string made = Path.Combine(Path.GetDirectoryName(existing)!, "new", "deeper");
        string target = Path.Combine(made, "target.3dm");
        IReadOnlyList<WriteOutcome> outcomes = [];
        Hook(ref ModelWrite.BeforePublish, _ => throw new IOException("the move failed (injected)"),
            () => outcomes = ModelWrite.WriteAll([new WriteJob(m, target, null)], backup: false, 8));
        Assert.False(Assert.Single(outcomes).Written);
        Assert.False(Directory.Exists(Path.GetDirectoryName(made)), "the folders it made are still there");
        Assert.True(Directory.Exists(Path.GetDirectoryName(existing)));

        Hook(ref ModelWrite.BeforePublish, _ =>
        {
            File.WriteAllText(Path.Combine(made, "someone's.txt"), "put here meanwhile");
            throw new IOException("the move failed (injected)");
        }, () => outcomes = ModelWrite.WriteAll([new WriteJob(m, target, null)], backup: false, 8));
        Assert.False(Assert.Single(outcomes).Written);
        Assert.Equal("put here meanwhile", File.ReadAllText(Path.Combine(made, "someone's.txt")));
    });

    /// <summary>
    /// Round 6, item 5 (Sol's repro): an unexpected exception (not an I/O one) as a new file is published releases that
    /// row's placeholder and staging file through the normal path, and ends in an outcome.
    /// </summary>
    [RhinoFact]
    public void AnUnexpectedExceptionAtANewFilesPublishLeavesNothing() => host.Run(() =>
    {
        var (m, target) = Target("publish-unexpected", exists: false);
        IReadOnlyList<WriteOutcome> outcomes = [];
        Hook(ref ModelWrite.BeforePublish, _ => throw new InvalidOperationException("something unforeseen (injected)"),
            () => outcomes = ModelWrite.WriteAll([new WriteJob(m, target, null)], backup: false, 8));
        Assert.False(Assert.Single(outcomes).Written);
        Assert.False(File.Exists(target), "the placeholder was left behind");
        Assert.Empty(Leftovers(Path.GetDirectoryName(target)!));
        Assert.Null(ModelWrite.Interrupted(target));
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
            var outcome = Assert.Single(ModelWrite.WriteAll([new WriteJob(m, target, null)], backup: false, version));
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
