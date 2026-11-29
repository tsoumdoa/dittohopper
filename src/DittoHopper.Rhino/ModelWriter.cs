using DittoHopper.Core;
using Rhino.DocObjects;
using Rhino.FileIO;
using Rhino.Geometry;
using RhinoDoc = Rhino.RhinoDoc;

namespace DittoHopper.Rhino;

/// <summary>
/// Builds a fresh <c>File3dm</c> from a <see cref="Model"/> and writes it. A file that was read is never changed in place
/// and written back. Table entries keep their ids (block definitions included); table indices are renumbered as the new
/// file numbers them, and every reference follows. Render and analysis meshes are never written: Rhino rebuilds them.
/// </summary>
public static class ModelWriter
{
    /// <summary>The .3dm versions Write Model writes: 8 (the default) and 7. Older ones can't hold SubD and other data.</summary>
    public static readonly IReadOnlyList<int> Versions = [8, 7];

    /// <summary>What a write of <paramref name="m"/> loses, as warnings: text formatting, objects no file can hold here, the carried tables' losses.</summary>
    internal static IReadOnlyList<string> Losses(Model m)
    {
        var lost = new List<string>(m.Carried.Lost);
        var all = m.Objects.Concat(m.Blocks.SelectMany(b => b.Members)).ToList();
        int text = all.Count(o => o.Geometry is TextEntity);
        if (text > 0) lost.Add($"{Describe.Plural(text, "text object")} {(text == 1 ? "is" : "are")} written as plain text: formatting isn't carried");
        foreach (var kind in all.Where(o => !Writable(o.Geometry)).GroupBy(o => o.Geometry.GetType().Name).OrderBy(g => g.Key))
            lost.Add($"{Describe.Plural(kind.Count(), kind.Key + " object")} can't be written by RhinoCommon's file writer and {(kind.Count() == 1 ? "is" : "are")} left out");
        foreach (var b in m.Blocks.Where(b => b.Linked))
            lost.Add($"linked block definition '{b.Name}' is written as a link to {b.SourceArchive}; its content isn't compared");
        return lost;
    }

    /// <summary>Geometry the file writer adds as it is (text is added as plain text).</summary>
    private static bool Writable(GeometryBase g) => g is global::Rhino.Geometry.Point or PointCloud or Curve or Surface or Brep or Mesh or SubD or Hatch
        or TextDot or InstanceReferenceGeometry or LinearDimension or AngularDimension or RadialDimension or OrdinateDimension or TextEntity
        or global::Rhino.Geometry.Light;

    /// <summary>The write options: the version, user data, and no render or analysis meshes.</summary>
    public static File3dmWriteOptions Options(int version)
    {
        var o = new File3dmWriteOptions { Version = version, SaveUserData = true };
        o.EnableRenderMeshes(ObjectType.AnyObject, false);
        o.EnableAnalysisMeshes(ObjectType.AnyObject, false);
        return o;
    }

    /// <summary>Writes <paramref name="m"/> to <paramref name="path"/> directly (no temp file): for tests and for <see cref="ModelWrite"/>'s temp files.</summary>
    public static void Write(Model m, string path, int version)
    {
        if (!Versions.Contains(version)) throw new ArgumentOutOfRangeException(nameof(version), $"Version must be 8 or 7, not {version}.");
        using var file = Build(m);
        if (!file.WriteWithLog(path, Options(version), out string log))
            throw new IOException($"Rhino could not write '{Path.GetFileName(path)}'{(string.IsNullOrWhiteSpace(log) ? "." : ": " + log.Trim())}");
    }

    /// <summary>The file a write of <paramref name="m"/> puts on disk, in memory. The caller disposes it.</summary>
    public static File3dm Build(Model m)
    {
        var f = new File3dm();
        try
        {
            var s = m.Settings;
            f.Settings.ModelUnitSystem = s.Units;
            f.Settings.ModelAbsoluteTolerance = s.AbsoluteTolerance;
            f.Settings.ModelAngleToleranceRadians = s.AngleTolerance;
            f.Settings.ModelRelativeTolerance = s.RelativeTolerance;
            m.Carried.WriteTo(f);

            var patterns = Add(f.AllHatchPatterns, m.HatchPatterns);
            var linetypes = Add(f.AllLinetypes, m.Linetypes);
            var materials = Add(f.AllMaterials, m.Materials);
            Add(f.AllDimStyles, m.DimStyles);
            var layers = Add(f.AllLayers, m.Layers);
            var groups = Add(f.AllGroups, m.Groups);
            if (!linetypes.Identity || !materials.Identity)
                foreach (var l in m.Layers)
                    if (f.AllLayers.FindIndex(layers[l.Index]) is { } added)
                    {
                        added.LinetypeIndex = linetypes[l.LinetypeIndex];
                        added.RenderMaterialIndex = materials[l.RenderMaterialIndex];
                    }
            var remap = new Remap(layers, materials, linetypes, groups, patterns);

            foreach (var b in Ordered(m.Blocks))
            {
                int index = b.Linked
                    ? f.AllInstanceDefinitions.AddLinked(b.SourceArchive, b.Name, b.Description)
                    : f.AllInstanceDefinitions.Add(b.Name, b.Description, b.Url, b.UrlDescription, Point3d.Origin,
                        b.Members.Select(e => remap.Geometry(e.Geometry)), b.Members.Select(e => remap.Attributes(e.Attributes, null)));
                if (index < 0) throw new InvalidDataException($"Block definition '{b.Name}' could not be added.");
                // A definition keeps its id, so instances (and nested definitions) still point to it.
                if (f.AllInstanceDefinitions.FindName(b.Name) is { } d && d.Id != b.Id) d.Id = b.Id;
            }
            foreach (var o in m.Objects)
            {
                var a = remap.Attributes(o.Attributes, o.Id);
                var g = remap.Geometry(o.Geometry);
                switch (g)
                {
                    case TextEntity t:
                        f.Objects.AddText(t.PlainText, t.Plane, t.TextHeight, t.Font?.FaceName ?? "Arial", t.Font?.Bold ?? false, t.Font?.Italic ?? false, t.Justification, a);
                        break;
                    case LinearDimension d:
                        f.Objects.AddLinearDimension(d, a);
                        break;
                    case AngularDimension d:
                        f.Objects.AddAngularDimension(d, a);
                        break;
                    case RadialDimension d:
                        f.Objects.AddRadialDimension(d, a);
                        break;
                    case OrdinateDimension d:
                        f.Objects.AddOrdinateDimension(d, a);
                        break;
                    default:
                        if (!Writable(g)) break; // listed in Losses
                        try { f.Objects.Add(g, a); }
                        catch (NotSupportedException) { } // listed in Losses for the kinds known; anything else is a round-trip loss the next review shows
                        break;
                }
            }
            // Adding plain text can add a dimension style (named after the font) that the Model doesn't have: drop it, so
            // the file holds the Model's tables only. Such text falls back to the default style, as its formatting is lost anyway.
            var styles = m.DimStyles.Select(d => d.Id).ToHashSet();
            foreach (var extra in f.AllDimStyles.Where(d => !styles.Contains(d.Id)).ToList()) f.AllDimStyles.Delete(extra);
            foreach (var (key, value) in m.DocumentText)
            {
                int slash = key.IndexOf('\\');
                if (slash > 0) f.Strings.SetString(key[..slash], key[(slash + 1)..], value);
                else f.Strings.SetString(key, value);
            }
            return f;
        }
        catch
        {
            f.Dispose();
            throw;
        }
    }

    /// <summary>Old index → new index for one table; <see cref="Identity"/> when nothing moved.</summary>
    private sealed class IndexMap(Dictionary<int, int> map)
    {
        public bool Identity { get; } = map.All(kv => kv.Key == kv.Value);
        public int this[int old] => map.TryGetValue(old, out int i) ? i : (Identity ? old : -1);
    }

    private static IndexMap Add<T>(File3dmCommonComponentTable<T> table, IEnumerable<T> items) where T : ModelComponent
    {
        var olds = new List<(int Index, Guid Id)>();
        foreach (var item in items)
        {
            table.Add(item);
            olds.Add((item.Index, item.Id));
        }
        var now = new Dictionary<Guid, int>();
        foreach (var item in table) now.TryAdd(item.Id, item.Index);
        return new IndexMap(olds.Where(o => now.ContainsKey(o.Id)).GroupBy(o => o.Index).ToDictionary(g => g.Key, g => now[g.First().Id]));
    }

    /// <summary>Attributes and geometry renumbered into the new file's tables; shared as they are when nothing moved.</summary>
    private sealed class Remap(IndexMap layers, IndexMap materials, IndexMap linetypes, IndexMap groups, IndexMap patterns)
    {
        private readonly bool identity = layers.Identity && materials.Identity && linetypes.Identity && groups.Identity;

        public ObjectAttributes Attributes(ObjectAttributes a, Guid? id)
        {
            if (identity && (id is null || a.ObjectId == id)) return a;
            var copy = a.Duplicate();
            if (id is Guid set) copy.ObjectId = set;
            if (identity) return copy;
            copy.LayerIndex = Math.Max(0, layers[a.LayerIndex]);
            if (a.MaterialIndex >= 0) copy.MaterialIndex = materials[a.MaterialIndex];
            if (a.LinetypeIndex >= 0) copy.LinetypeIndex = linetypes[a.LinetypeIndex];
            var list = a.GetGroupList() ?? [];
            if (list.Length > 0)
            {
                copy.RemoveFromAllGroups();
                foreach (int g in list) if (groups[g] is int n and >= 0) copy.AddToGroup(n);
            }
            return copy;
        }

        public GeometryBase Geometry(GeometryBase g)
        {
            if (g is not Hatch h || patterns.Identity) return g;
            var copy = (Hatch)h.Duplicate();
            copy.PatternIndex = Math.Max(0, patterns[h.PatternIndex]);
            return copy;
        }
    }

    /// <summary>Block definitions with every nested definition before the definitions that use it.</summary>
    private static List<BlockEntry> Ordered(IReadOnlyList<BlockEntry> blocks)
    {
        var byId = blocks.GroupBy(b => b.Id).ToDictionary(g => g.Key, g => g.First());
        var order = new List<BlockEntry>();
        var state = new Dictionary<Guid, bool>(); // false: visiting; true: done
        void Visit(BlockEntry b)
        {
            if (state.TryGetValue(b.Id, out _)) return; // done, or a cycle: write it where it stands
            state[b.Id] = false;
            foreach (var m in b.Members)
                if (m.Geometry is InstanceReferenceGeometry i && byId.TryGetValue(i.ParentIdefId, out var nested)) Visit(nested);
            state[b.Id] = true;
            order.Add(b);
        }
        foreach (var b in blocks) Visit(b);
        return order;
    }
}

/// <summary>One file to write: the Model, the target, and the version of the file on disk that the review diffed (null: none).</summary>
public sealed record WriteJob(Model Model, string Path, FileVersion? Reviewed);

/// <summary>What happened to one file: written (with its new version), or why not.</summary>
public sealed record WriteOutcome(string Path, bool Written, string Message, FileVersion? Version = null);

/// <summary>
/// Write Model's write, atomic per file: each file is written to a temp file in its target's folder (the same volume),
/// and only when every temp file is written are they swapped in, with <see cref="File.Replace(string, string, string?, bool)"/>
/// (or a move, for a new file). If any temp file fails, none is swapped in and every target is untouched. With Backup,
/// the replaced file is kept as <c>name.bak.3dm</c>, one generation. A set of files can't be swapped atomically: a swap
/// that fails after others succeeded is reported per file. Before anything is written, each target is checked again: a
/// file that changed on disk since the review, is open in Rhino, has a Rhino lock file beside it or is held by another
/// program is not written. Use on Rhino's UI thread, never during a solution.
/// </summary>
public static class ModelWrite
{
    /// <summary>Test hooks: called after each temp file is written, and before each swap, with the target path; a throw is a fault.</summary>
    internal static Action<string>? AfterTemp, BeforeSwap;

    /// <summary>The backup of <paramref name="path"/>: <c>name.bak.3dm</c> beside it.</summary>
    public static string BackupPath(string path) => Path.Combine(Path.GetDirectoryName(path)!, Path.GetFileNameWithoutExtension(path) + ".bak.3dm");

    /// <summary>
    /// Why <paramref name="path"/> must not be written now, or null: it is open as a document in this Rhino (Rhino's next
    /// save would overwrite the write), a Rhino lock file sits beside it (another Rhino session has it open), or another
    /// program holds it (checked only with <paramref name="held"/>: it opens the file for a moment).
    /// </summary>
    public static string? Refusal(string path, bool held = true)
    {
        foreach (var doc in RhinoDoc.OpenDocuments(true))
            if (doc.Path is { Length: > 0 } open && string.Equals(Path.GetFullPath(open), path, StringComparison.OrdinalIgnoreCase))
                return "open in Rhino: close it or write elsewhere";
        foreach (string lockFile in LockFiles(path))
            if (File.Exists(lockFile)) return $"another Rhino has it open ({Path.GetFileName(lockFile)} beside it): close it there or write elsewhere";
        if (held && File.Exists(path))
        {
            try
            {
                using var _ = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException)
            {
                return "another program holds it: close it there or write elsewhere";
            }
            catch (UnauthorizedAccessException)
            {
                return "it is read-only or not writable here";
            }
        }
        return null;
    }

    /// <summary>The lock files Rhino may keep beside an open model: <c>name.rhl</c> and <c>name.3dm.rhl</c>.</summary>
    public static IEnumerable<string> LockFiles(string path) =>
        [Path.ChangeExtension(path, ".rhl"), path + ".rhl"];

    /// <param name="allOrNothing">With a Gate: one file that can't be written stops the whole write, as an issue set is all or nothing.</param>
    public static IReadOnlyList<WriteOutcome> WriteAll(IReadOnlyList<WriteJob> jobs, bool backup, int version, bool allOrNothing)
    {
        var outcomes = new WriteOutcome?[jobs.Count];
        for (int i = 0; i < jobs.Count; i++)
        {
            var job = jobs[i];
            if (FileVersion.Of(job.Path) != job.Reviewed)
                outcomes[i] = new WriteOutcome(job.Path, false, "changed on disk since this review; review again");
            else if (Refusal(job.Path) is { } why)
                outcomes[i] = new WriteOutcome(job.Path, false, "not written: " + why);
        }
        if (allOrNothing && outcomes.Any(o => o is not null))
            return [.. jobs.Select((j, i) => outcomes[i] ?? new WriteOutcome(j.Path, false,
                "not written: another file can't be written, and with a Gate the write is all or nothing"))];

        // Every temp file first; any failure, and nothing is swapped in.
        var temps = new string?[jobs.Count];
        try
        {
            for (int i = 0; i < jobs.Count; i++)
            {
                if (outcomes[i] is not null) continue;
                string folder = Path.GetDirectoryName(jobs[i].Path)!;
                Directory.CreateDirectory(folder);
                temps[i] = Path.Combine(folder, $"~{Path.GetFileNameWithoutExtension(jobs[i].Path)}.dittohopper-{System.Environment.ProcessId}-{i}.tmp");
                ModelWriter.Write(jobs[i].Model, temps[i]!, version);
                AfterTemp?.Invoke(jobs[i].Path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or NotSupportedException)
        {
            foreach (var t in temps) Delete(t);
            return [.. jobs.Select((j, i) => outcomes[i] ?? new WriteOutcome(j.Path, false, $"not written: a temp file could not be written ({ex.Message}); no file was changed"))];
        }

        for (int i = 0; i < jobs.Count; i++)
        {
            if (temps[i] is not { } temp) continue;
            string path = jobs[i].Path;
            try
            {
                BeforeSwap?.Invoke(path);
                if (File.Exists(path)) File.Replace(temp, path, backup ? BackupPath(path) : null, ignoreMetadataErrors: true);
                else File.Move(temp, path);
                outcomes[i] = new WriteOutcome(path, true, "written", FileVersion.Of(path));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Delete(temp);
                outcomes[i] = new WriteOutcome(path, false, "not written: " + (IsSharing(ex) ? "another program holds it" : ex.Message));
            }
        }
        return [.. outcomes.Select((o, i) => o ?? new WriteOutcome(jobs[i].Path, false, "not written"))];
    }

    private static bool IsSharing(Exception ex) => (ex.HResult & 0xFFFF) is 32 or 33;

    private static void Delete(string? path)
    {
        if (path is null) return;
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
