using DittoHopper.Core;
using Rhino.DocObjects;
using Rhino.FileIO;
using Rhino.Geometry;
using RhinoDoc = Rhino.RhinoDoc;

namespace DittoHopper.Rhino;

/// <summary>
/// Builds a fresh <c>File3dm</c> from a <see cref="Model"/> and serialises it. A file that was read is never changed in
/// place and written back. Table entries keep their ids (block definitions included); table indices are renumbered as
/// the new file numbers them, and every reference follows. Render and analysis meshes are never written: Rhino rebuilds
/// them. A written file carries no author (its revision history isn't written) and no local path: the bytes are made in
/// memory (<see cref="Bytes"/>), never by Rhino writing to the staging path.
/// </summary>
public static class ModelWriter
{
    /// <summary>The .3dm versions Write Model writes: 8 (the default) and 7. Older ones can't hold SubD and other data.</summary>
    public static readonly IReadOnlyList<int> Versions = [8, 7];

    /// <summary>The write options: the version, user data, and no render or analysis meshes.</summary>
    public static File3dmWriteOptions Options(int version)
    {
        var o = new File3dmWriteOptions { Version = version, SaveUserData = true };
        o.EnableRenderMeshes(ObjectType.AnyObject, false);
        o.EnableAnalysisMeshes(ObjectType.AnyObject, false);
        return o;
    }

    /// <summary>The bytes a write of <paramref name="m"/> puts on disk.</summary>
    public static byte[] Bytes(Model m, int version)
    {
        if (!Versions.Contains(version)) throw new ArgumentOutOfRangeException(nameof(version), $"Version must be 8 or 7, not {version}.");
        using var file = Build(m, []);
        return CarriedTables.Bytes(file, Options(version));
    }

    /// <summary>Writes <paramref name="m"/> to <paramref name="path"/> directly (no temp file, no checks): for tests.</summary>
    public static void Write(Model m, string path, int version) => File.WriteAllBytes(path, Bytes(m, version));

    /// <summary>
    /// The file a write of <paramref name="m"/> puts on disk, in memory; the caller disposes it. Everything the Model holds
    /// that this file can't hold is added to <paramref name="losses"/>, never dropped silently.
    /// </summary>
    public static File3dm Build(Model m, List<string> losses)
    {
        var f = new File3dm();
        try
        {
            var s = m.Settings;
            f.Settings.ModelUnitSystem = s.Units;
            f.Settings.ModelAbsoluteTolerance = s.AbsoluteTolerance;
            f.Settings.ModelAngleToleranceRadians = s.AngleTolerance;
            f.Settings.ModelRelativeTolerance = s.RelativeTolerance;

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
                if (b.Linked)
                {
                    losses.Add($"linked block definition '{b.Name}' is written as a link to {b.SourceArchive}; its content isn't compared");
                    if (f.AllInstanceDefinitions.AddLinked(b.SourceArchive, b.Name, b.Description) < 0)
                        throw new InvalidDataException($"Block definition '{b.Name}' could not be added.");
                }
                else if (f.AllInstanceDefinitions.Add(b.Name, b.Description, b.Url, b.UrlDescription, Point3d.Origin,
                    b.Members.Select(e => remap.Geometry(e.Shared)), b.Members.Select(e => remap.Attributes(e.SharedAttributes, null))) < 0)
                    throw new InvalidDataException($"Block definition '{b.Name}' could not be added.");
                // A definition keeps its id, so instances (and nested definitions) still point to it.
                if (f.AllInstanceDefinitions.FindName(b.Name) is { } d && d.Id != b.Id) d.Id = b.Id;
            }

            // Lights come from the carried tables, with their ids and attributes: only those the Model still holds.
            var lights = m.Objects.Where(o => o.Shared is Light).Select(o => o.Id).ToHashSet();
            m.Carried.WriteTo(f, (id, layer) => lights.Contains(id) ? Math.Max(0, layers[layer]) : null, losses);
            int uncarried = lights.Count(id => !m.Carried.Lights.Contains(id));
            if (uncarried > 0 && !m.Carried.Lost.Any(l => l.Contains("light")))
                losses.Add($"{Describe.Plural(uncarried, "light")} can't be written (RhinoCommon writes lights only from a file they were read from): left out");

            int text = 0;
            var unwritten = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var o in m.Objects)
            {
                if (o.Shared is Light) continue;
                var a = remap.Attributes(o.SharedAttributes, o.Id);
                var g = remap.Geometry(o.Shared);
                bool ok = true;
                try
                {
                    switch (g)
                    {
                        case TextEntity t:
                            // RhinoCommon's File3dm can't add a TextEntity: plain text with its plane, height, font, bold, italic
                            // and justification is what it can write.
                            text++;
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
                            ok = f.Objects.Add(g, a) == o.Id;
                            break;
                    }
                }
                catch (NotSupportedException)
                {
                    ok = false;
                }
                if (!ok) unwritten[g.GetType().Name] = unwritten.GetValueOrDefault(g.GetType().Name) + 1;
            }
            if (text > 0) losses.Add($"{Describe.Plural(text, "text object")} {(text == 1 ? "is" : "are")} written as plain text: formatting beyond font, bold and italic isn't carried");
            foreach (var (kind, n) in unwritten.OrderBy(k => k.Key))
                losses.Add($"{Describe.Plural(n, kind + " object")} can't be written by RhinoCommon's file writer and {(n == 1 ? "is" : "are")} left out");
            // Adding plain text can add a dimension style (named after the font) that the Model doesn't have: drop it, so
            // the file holds the Model's tables only. Such text falls back to the default style.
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
        public bool Has(int old) => map.ContainsKey(old);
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

    /// <summary>Attributes and geometry renumbered into the new file's tables; the entry's own when nothing moved.</summary>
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

        /// <summary>A hatch on a table pattern follows it; a built-in pattern (not in the table) keeps its own index.</summary>
        public GeometryBase Geometry(GeometryBase g)
        {
            if (g is not Hatch h || patterns.Identity || !patterns.Has(h.PatternIndex)) return g;
            var copy = (Hatch)h.Duplicate();
            copy.PatternIndex = patterns[h.PatternIndex];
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
                if (m.Shared is InstanceReferenceGeometry i && byId.TryGetValue(i.ParentIdefId, out var nested)) Visit(nested);
            state[b.Id] = true;
            order.Add(b);
        }
        foreach (var b in blocks) Visit(b);
        return order;
    }
}

/// <summary>One file to write: the Model, the target, and the version of the file on disk that the review diffed (null: none).</summary>
public sealed record WriteJob(Model Model, string Path, FileVersion? Reviewed);

/// <summary>
/// What happened to one file: written (with its new version and, with Backup, where the old file went), or why not and
/// in what state every file was left.
/// </summary>
public sealed record WriteOutcome(string Path, bool Written, string Message, FileVersion? Version = null)
{
    /// <summary>The backup of the replaced file, when Backup kept one.</summary>
    public string? Backup { get; init; }
}

/// <summary>
/// Write Model's write, atomic per file:
/// <list type="number">
/// <item>Each target is checked: unchanged on disk since the review (its version, or still absent), not open in Rhino, no
/// Rhino lock file beside it, not held by another program.</item>
/// <item>Each file's bytes go to a staging file created exclusively (<see cref="FileMode.CreateNew"/>) in the target's
/// folder, on the same volume. If any staging fails, none is swapped in and every target is untouched.</item>
/// <item>Every target is checked again once all are staged, and once more just before its swap.</item>
/// <item>A target the review saw absent is committed with a move that fails if a file appeared there meanwhile. A target
/// the review saw is replaced (<c>ReplaceFile</c>), with the old file moved to a backup name chosen so it overwrites
/// nothing: <c>name.bak.3dm</c>, else <c>name.bak-2.3dm</c> and so on, never a file of the plan. Without Backup the old
/// file goes to a unique hidden name and is deleted once the swap succeeds.</item>
/// <item>A failed replace is handled by <c>ReplaceFile</c>'s documented failure modes: the original is restored when
/// Windows moved it to the backup name, and every outcome says where each file is.</item>
/// </list>
/// A set of files can't be swapped atomically: a swap that fails after others succeeded is reported per file. With a
/// Gate (<c>allOrNothing</c>), a target that fails a check before any swap stops the whole write. Use on Rhino's UI
/// thread, never during a solution.
/// </summary>
public static class ModelWrite
{
    /// <summary>
    /// Test hooks, each with the target path, a throw being a fault: after each staging file is written, after every
    /// target is staged (before the second check), and just before each swap (before the last check).
    /// </summary>
    internal static Action<string>? AfterTemp, AfterStaging, BeforeSwap;

    /// <summary>The replace itself (staged file, target, backup name): <c>File.Replace</c>, or a test's fault.</summary>
    internal static Action<string, string, string> ReplaceFile = (source, target, backup) => File.Replace(source, target, backup, ignoreMetadataErrors: true);

    /// <summary>The first backup name tried for <paramref name="path"/>: <c>name.bak.3dm</c> beside it.</summary>
    public static string BackupPath(string path) => Path.Combine(Path.GetDirectoryName(path)!, Path.GetFileNameWithoutExtension(path) + ".bak.3dm");

    /// <summary>
    /// A backup name for <paramref name="path"/> that overwrites nothing: <c>name.bak.3dm</c>, else <c>name.bak-2.3dm</c>
    /// and so on, skipping existing files and every path in <paramref name="reserved"/> (canonical).
    /// </summary>
    public static string UniqueBackup(string path, ISet<string> reserved)
    {
        string folder = Path.GetDirectoryName(path)!, name = Path.GetFileNameWithoutExtension(path);
        for (int n = 1; ; n++)
        {
            string candidate = Path.Combine(folder, n == 1 ? $"{name}.bak.3dm" : $"{name}.bak-{n}.3dm");
            if (!File.Exists(candidate) && !Directory.Exists(candidate) && !reserved.Contains(PathIdentity.Canonical(candidate)) && Refusal(candidate, held: false) is null)
                return candidate;
        }
    }

    /// <summary>
    /// Why <paramref name="path"/> must not be written now, or null: it is open as a document in this Rhino (Rhino's next
    /// save would overwrite the write), a Rhino lock file sits beside it (another Rhino session has it open), or another
    /// program holds it (checked only with <paramref name="held"/>: it opens the file for a moment).
    /// </summary>
    public static string? Refusal(string path, bool held = true)
    {
        string target = PathIdentity.Canonical(path);
        foreach (var doc in RhinoDoc.OpenDocuments(true))
            if (doc.Path is { Length: > 0 } open && PathIdentity.Comparer.Equals(PathIdentity.Canonical(open), target))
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

    /// <summary>A target as the review saw it: its version then (null: absent), checked against the disk now.</summary>
    private static string? Check(WriteJob job)
    {
        var now = FileVersion.Of(job.Path);
        if (now != job.Reviewed)
            return job.Reviewed is null ? "a file appeared there since this review; review again" : now is null
                ? "it was deleted or moved since this review; review again" : "changed on disk since this review; review again";
        return Refusal(job.Path);
    }

    /// <param name="planned">Every path the plan shows, unchanged files included: never used as a backup name.</param>
    /// <param name="allOrNothing">With a Gate: one file that can't be written stops the whole write, as an issue set is all or nothing.</param>
    public static IReadOnlyList<WriteOutcome> WriteAll(IReadOnlyList<WriteJob> jobs, bool backup, int version, bool allOrNothing,
        IEnumerable<string>? planned = null)
    {
        var outcomes = new WriteOutcome?[jobs.Count];
        for (int i = 0; i < jobs.Count; i++)
            if (Check(jobs[i]) is { } why) outcomes[i] = new WriteOutcome(jobs[i].Path, false, "not written: " + why);
        if (allOrNothing && outcomes.Any(o => o is not null)) return AllStopped(jobs, outcomes);

        // Names the write will use: never a target, a planned file, or another backup.
        var reserved = new HashSet<string>(jobs.Select(j => PathIdentity.Canonical(j.Path)).Concat((planned ?? []).Select(PathIdentity.Canonical)), PathIdentity.Comparer);
        var staged = new string?[jobs.Count];
        var old = new string?[jobs.Count];
        try
        {
            for (int i = 0; i < jobs.Count; i++)
            {
                if (outcomes[i] is not null) continue;
                byte[] bytes = ModelWriter.Bytes(jobs[i].Model, version);
                string folder = Path.GetDirectoryName(jobs[i].Path)!;
                Directory.CreateDirectory(folder);
                staged[i] = CreateExclusive(folder, Path.GetFileNameWithoutExtension(jobs[i].Path), bytes, reserved);
                AfterTemp?.Invoke(jobs[i].Path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or NotSupportedException or ArgumentException)
        {
            foreach (var s in staged) Delete(s);
            return [.. jobs.Select((j, i) => outcomes[i] ?? new WriteOutcome(j.Path, false, $"not written: a staging file could not be written ({ex.Message}); no file was changed"))];
        }

        // Everything is staged: check every target again before any swap.
        foreach (var job in jobs) AfterStaging?.Invoke(job.Path);
        for (int i = 0; i < jobs.Count; i++)
            if (staged[i] is not null && Check(jobs[i]) is { } why)
            {
                Delete(staged[i]);
                staged[i] = null;
                outcomes[i] = new WriteOutcome(jobs[i].Path, false, "not written: " + why);
            }
        if (allOrNothing && outcomes.Any(o => o is not null))
        {
            foreach (var s in staged) Delete(s);
            return AllStopped(jobs, outcomes);
        }

        for (int i = 0; i < jobs.Count; i++)
        {
            if (staged[i] is not { } temp) continue;
            var job = jobs[i];
            try
            {
                BeforeSwap?.Invoke(job.Path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Delete(temp);
                outcomes[i] = new WriteOutcome(job.Path, false, $"not written: {ex.Message}; the file on disk is untouched");
                continue;
            }
            if (Check(job) is { } why)
            {
                Delete(temp);
                outcomes[i] = new WriteOutcome(job.Path, false, "not written: " + why);
                continue;
            }
            if (job.Reviewed is null)
            {
                try
                {
                    File.Move(temp, job.Path, overwrite: false); // fails if a file appeared meanwhile
                    outcomes[i] = new WriteOutcome(job.Path, true, "written (new file)", FileVersion.Of(job.Path));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Delete(temp);
                    outcomes[i] = new WriteOutcome(job.Path, false, $"not written: {(File.Exists(job.Path) ? "a file appeared there just before the write; it is untouched" : ex.Message)}");
                }
                continue;
            }
            string backupName = backup ? UniqueBackup(job.Path, reserved) : UniqueHidden(job.Path, reserved);
            reserved.Add(PathIdentity.Canonical(backupName));
            old[i] = backupName;
            outcomes[i] = Replace(job, temp, backupName, backup);
        }
        return [.. outcomes.Select((o, i) => o ?? new WriteOutcome(jobs[i].Path, false, "not written"))];
    }

    private static WriteOutcome[] AllStopped(IReadOnlyList<WriteJob> jobs, WriteOutcome?[] outcomes) =>
        [.. jobs.Select((j, i) => outcomes[i] ?? new WriteOutcome(j.Path, false,
            "not written: another file can't be written, and with a Gate the write is all or nothing; no file was changed"))];

    /// <summary>
    /// Swaps the staged file in, moving the old one to <paramref name="backupName"/>. On a failure, follows
    /// <c>ReplaceFile</c>'s documented outcomes (1175: both files kept their names; 1176: both kept their names when a backup
    /// name is given; 1177: the old file is at the backup name and the target is missing, so it is moved back) and checks
    /// the disk to say exactly where each file is.
    /// </summary>
    private static WriteOutcome Replace(WriteJob job, string temp, string backupName, bool keepBackup)
    {
        try
        {
            ReplaceFile(temp, job.Path, backupName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            int code = ex.HResult & 0xFFFF;
            var state = new List<string>();
            if (!File.Exists(job.Path) && File.Exists(backupName))
            {
                // 1177 (or anything that left the target missing): put the original back.
                try
                {
                    File.Move(backupName, job.Path, overwrite: false);
                    state.Add("the original file was put back");
                }
                catch (Exception restore) when (restore is IOException or UnauthorizedAccessException)
                {
                    state.Add($"the original file is at {backupName} ({restore.Message}); the target is missing");
                }
            }
            else state.Add(File.Exists(job.Path) ? "the file on disk is untouched" : "the target is missing");
            if (File.Exists(temp))
            {
                Delete(temp);
                state.Add(File.Exists(temp) ? $"the new file is left at {temp}" : "the new file was discarded");
            }
            string reason = code is 32 or 33 ? "another program holds it" : ex.Message.TrimEnd('.');
            return new WriteOutcome(job.Path, false, $"not written: {reason} (ReplaceFile error {code}); {string.Join("; ", state)}");
        }
        if (!keepBackup)
        {
            Delete(backupName);
            return new WriteOutcome(job.Path, true, "written", FileVersion.Of(job.Path));
        }
        return new WriteOutcome(job.Path, true, $"written, the old file kept as {Path.GetFileName(backupName)}", FileVersion.Of(job.Path)) { Backup = backupName };
    }

    /// <summary>A staging file created exclusively (never an existing file) in <paramref name="folder"/>, holding <paramref name="bytes"/>.</summary>
    private static string CreateExclusive(string folder, string name, byte[] bytes, ISet<string> reserved)
    {
        for (int attempt = 0; ; attempt++)
        {
            string path = Path.Combine(folder, $"~{name}.dittohopper-{Guid.NewGuid():N}.tmp");
            try
            {
                using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(bytes);
                    stream.Flush(flushToDisk: true);
                }
                reserved.Add(PathIdentity.Canonical(path));
                return path;
            }
            catch (IOException) when (File.Exists(path) && attempt < 8)
            {
                // That name was taken; another random one.
            }
        }
    }

    /// <summary>A hidden name for the old file during a swap without Backup: deleted once the swap succeeds.</summary>
    private static string UniqueHidden(string path, ISet<string> reserved)
    {
        string folder = Path.GetDirectoryName(path)!, name = Path.GetFileNameWithoutExtension(path);
        while (true)
        {
            string candidate = Path.Combine(folder, $"~{name}.dittohopper-old-{Guid.NewGuid():N}.tmp");
            if (!File.Exists(candidate) && !reserved.Contains(PathIdentity.Canonical(candidate))) return candidate;
        }
    }

    private static void Delete(string? path)
    {
        if (path is null) return;
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
