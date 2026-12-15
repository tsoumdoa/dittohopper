using DittoHopper.Core;

namespace DittoHopper.Rhino;

/// <summary>
/// The one cache of Models read from files, keyed by full path and <see cref="FileVersion"/>, shared by every reader:
/// Open Model, Model Diff's paths, and Write Model's file on disk. Each file version is read once while any reader uses
/// it. A reader names the entries it used in its last solve (<see cref="Retain"/>); an entry no reader retains is dropped
/// (never disposed: a Model holds no native file, and published data may still use it). Use on Rhino's UI thread.
/// </summary>
public static class ModelFiles
{
    private static readonly object gate = new();
    private static readonly Dictionary<string, Model> cache = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, RhinoSnapshot> snapshots = new(StringComparer.Ordinal);
    private static readonly Dictionary<object, HashSet<string>> retained = new(ReferenceEqualityComparer.Instance);

    /// <summary>How many files were actually read: for tests of the sharing.</summary>
    public static int Reads { get; private set; }

    /// <summary>The cache key of a file version and label.</summary>
    public static string Key(string fullPath, FileVersion version, string? label) =>
        $"{fullPath.ToUpperInvariant()}|{version.Length}|{version.WrittenTicks}|{label}";

    /// <summary>The cache key of a lean diff-only snapshot, optionally narrowed to layer patterns.</summary>
    public static string SnapshotKey(string fullPath, FileVersion version, string? label, LayerPatterns? layers = null)
    {
        string baseKey = Key(fullPath, version, label);
        if (layers is null || layers.MatchesAll) return "snap:" + baseKey;
        return "snap:" + baseKey + "|layers:" + string.Join("\n", layers.Text.Select(t => $"{t.Length}:{t}"));
    }

    /// <summary>
    /// The Model of <paramref name="fullPath"/> at <paramref name="version"/> (checked by the caller just before), read now
    /// unless a reader already has it. <paramref name="label"/> is the diff's name for it (default: the file name).
    /// Throws IOException when it can't be read.
    /// </summary>
    public static Model Get(string fullPath, FileVersion version, string? label, out string key)
    {
        key = Key(fullPath, version, label);
        lock (gate)
            if (cache.TryGetValue(key, out var hit)) return hit;
        var model = ModelReader.FromFile(fullPath, label);
        // What was read is what the key says, unless the file changed during the read: then key it by what it is now.
        lock (gate)
        {
            if (cache.TryGetValue(key, out var existing)) return existing;
            cache[key] = model;
            Reads++;
        }
        return model;
    }

    /// <summary>
    /// A lean <see cref="RhinoSnapshot"/> of <paramref name="fullPath"/> for diffing (skips authoring copies,
    /// <see cref="CarriedTables"/> and embedded bitmaps/history, and filters excluded layers before duplicating geometry).
    /// Reuses an already-cached <see cref="Model"/> for the same file version when one is loaded, so Open Model and
    /// Model Diff still read a shared file only once. Thread-safe.
    /// </summary>
    public static RhinoSnapshot GetSnapshot(string fullPath, FileVersion version, string? label, LayerPatterns? layers,
        out string key, CancellationToken cancellation = default)
    {
        string modelKey = Key(fullPath, version, label);
        string snapKey = SnapshotKey(fullPath, version, label, layers);
        lock (gate)
        {
            if (cache.TryGetValue(modelKey, out var modelHit))
            {
                if (layers is null || layers.MatchesAll)
                {
                    key = modelKey;
                    return modelHit.Snapshot;
                }
                // Filter the already-loaded Model without re-reading disk, cached under snapKey.
                if (snapshots.TryGetValue(snapKey, out var filteredHit))
                {
                    key = snapKey;
                    return filteredHit;
                }
                var filtered = ModelFilter.Layers(modelHit, layers).Snapshot;
                snapshots[snapKey] = filtered;
                key = snapKey;
                return filtered;
            }
            if (snapshots.TryGetValue(snapKey, out var snapHit))
            {
                key = snapKey;
                return snapHit;
            }
        }
        var snap = RhinoSnapshot.FromFile(fullPath, label, layers, cancellation);
        lock (gate)
        {
            if (snapshots.TryGetValue(snapKey, out var existing))
            {
                snap.Dispose();
                key = snapKey;
                return existing;
            }
            snapshots[snapKey] = snap;
            Reads++;
        }
        key = snapKey;
        return snap;
    }

    /// <summary>Returns an already-cached snapshot (or cached Model's snapshot) without touching disk; null on cache miss.</summary>
    public static RhinoSnapshot? TryGetCachedSnapshot(string fullPath, FileVersion version, string? label, LayerPatterns? layers, out string key)
    {
        string modelKey = Key(fullPath, version, label);
        string snapKey = SnapshotKey(fullPath, version, label, layers);
        lock (gate)
        {
            if (cache.TryGetValue(modelKey, out var modelHit))
            {
                if (layers is null || layers.MatchesAll)
                {
                    key = modelKey;
                    return modelHit.Snapshot;
                }
                if (snapshots.TryGetValue(snapKey, out var filteredHit))
                {
                    key = snapKey;
                    return filteredHit;
                }
            }
            if (snapshots.TryGetValue(snapKey, out var snapHit))
            {
                key = snapKey;
                return snapHit;
            }
        }
        key = snapKey;
        return null;
    }

    /// <summary><paramref name="reader"/> used exactly these entries in its last solve; entries nobody uses go.</summary>
    public static void Retain(object reader, IEnumerable<string> keys)
    {
        lock (gate)
        {
            var set = keys.ToHashSet(StringComparer.Ordinal);
            if (set.Count == 0) retained.Remove(reader);
            else retained[reader] = set;
            Sweep();
        }
    }

    /// <summary>The reader is gone (removed, or its definition closed).</summary>
    public static void Release(object reader) => Retain(reader, []);

    /// <summary>Entries held now: for tests.</summary>
    public static int Count
    {
        get { lock (gate) return cache.Count + snapshots.Count; }
    }

    private static void Sweep()
    {
        var used = retained.Values.SelectMany(s => s).ToHashSet(StringComparer.Ordinal);
        foreach (var key in cache.Keys.Where(k => !used.Contains(k)).ToList()) cache.Remove(key);
        foreach (var key in snapshots.Keys.Where(k => !used.Contains(k)).ToList()) snapshots.Remove(key);
    }
}

/// <summary>Filter Model's filter, and the obsolete Snapshot's Layers filter.</summary>
public static class ModelFilter
{
    /// <summary>
    /// Keeps the objects on layers matching <paramref name="patterns"/>, with the tables they need: the matching layers
    /// and every parent (so paths stay whole), the block definitions they use (nested ones at any depth) and those
    /// definitions' layers, the materials and linetypes those objects, layers and definitions
    /// reference, and the groups they belong to. Dimension styles (a file always has one, so an
    /// empty table would gain Rhino's default on write), hatch patterns, units, tolerances, document user text and the carried
    /// tables are kept whole. Every kept entry is shared with <paramref name="m"/>.
    /// </summary>
    public static Model Layers(Model m, LayerPatterns patterns)
    {
        if (patterns.MatchesAll) return m;
        var paths = Paths(m);
        var matching = m.Layers.Where(l => patterns.Matches(paths.GetValueOrDefault(l.Index))).Select(l => l.Index).ToHashSet();
        var objects = m.Objects.Where(o => matching.Contains(o.SharedAttributes.LayerIndex)).ToList();
        // The matching layers are kept even when empty: they were asked for.
        return Keep(m, objects, matching, out _);
    }

    /// <summary>
    /// Keeps the objects whose ids are in <paramref name="ids"/> (picked in Rhino, say), and of those only the ones on
    /// layers matching <paramref name="patterns"/> (empty: any layer), with the tables they need, as <see cref="Layers"/>
    /// keeps them: the layers they and the block definitions they use sit on, with every parent, and nothing else. Each
    /// kept object is the Model's own entry, its id and attributes as they are. Ids the Model doesn't hold are left out:
    /// <see cref="MissingIds"/> lists them.
    /// </summary>
    public static Model Objects(Model m, IReadOnlyCollection<Guid> ids, LayerPatterns patterns)
    {
        var wanted = ids.ToHashSet();
        var paths = patterns.MatchesAll ? null : Paths(m);
        var objects = m.Objects.Where(o => wanted.Contains(o.Id) && (paths is null || patterns.Matches(paths.GetValueOrDefault(o.SharedAttributes.LayerIndex)))).ToList();
        return Keep(m, objects, [], out _);
    }

    /// <summary>The ids in <paramref name="ids"/> that are no object of <paramref name="m"/>, each once, in their order.</summary>
    public static IReadOnlyList<Guid> MissingIds(Model m, IEnumerable<Guid> ids)
    {
        var present = m.Objects.Select(o => o.Id).ToHashSet();
        return [.. ids.Distinct().Where(id => !present.Contains(id))];
    }

    /// <summary>Every layer's full path, by its index in the Model (a cycle in a malformed file is cut).</summary>
    internal static Dictionary<int, string> Paths(Model m)
    {
        var byId = m.Layers.GroupBy(l => l.Id).ToDictionary(g => g.Key, g => g.First());
        var paths = new Dictionary<Guid, string>();
        string PathOf(global::Rhino.DocObjects.Layer l)
        {
            if (paths.TryGetValue(l.Id, out var p)) return p;
            // Guard against a cycle in a malformed file.
            paths[l.Id] = l.Name ?? "";
            p = l.ParentLayerId != Guid.Empty && byId.TryGetValue(l.ParentLayerId, out var parent) ? PathOf(parent) + "::" + (l.Name ?? "") : l.Name ?? "";
            return paths[l.Id] = p;
        }
        var result = new Dictionary<int, string>();
        foreach (var l in m.Layers) result.TryAdd(l.Index, PathOf(l));
        return result;
    }

    /// <summary>
    /// A Model of <paramref name="objects"/> (some of <paramref name="m"/>'s) with the tables they need: the layers they and
    /// the definitions they use sit on, <paramref name="layers"/> too, and every parent of those; the block definitions they
    /// use, nested ones at any depth (<paramref name="blocks"/>); the materials and linetypes those objects, layers and
    /// definitions reference; and the groups they are in. Dimension styles (a file always has one, so an empty table would
    /// gain Rhino's default on write), hatch patterns, units, tolerances, document user text and the carried tables are kept
    /// whole. Every kept entry is shared with <paramref name="m"/>. Filter Model's and Split Model's carry rules.
    /// </summary>
    internal static Model Keep(Model m, List<ObjectEntry> objects, IEnumerable<int> layers, out HashSet<Guid> blocks)
    {
        var byId = m.Layers.GroupBy(l => l.Id).ToDictionary(g => g.Key, g => g.First());
        var byIndex = m.Layers.GroupBy(l => l.Index).ToDictionary(g => g.Key, g => g.First());

        // Block definitions the kept objects use, nested ones at any depth, and the arrow blocks of every kept style and
        // annotation (v3b review, item 7: a style or a leader draws its arrows from a definition), with theirs.
        var definitions = m.Blocks.GroupBy(b => b.Id).ToDictionary(g => g.Key, g => g.First());
        var styles = m.DimStyles.GroupBy(d => d.Id).ToDictionary(g => g.Key, g => g.First());
        var usedBlocks = new HashSet<Guid>();
        void UseBlock(Guid id)
        {
            if (usedBlocks.Add(id) && definitions.TryGetValue(id, out var b))
                foreach (var member in b.Members) Use(member.Shared);
        }
        void Use(global::Rhino.Geometry.GeometryBase g)
        {
            if (g is global::Rhino.Geometry.InstanceReferenceGeometry i) UseBlock(i.ParentIdefId);
            foreach (var arrow in References.ArrowBlocks(g, id => styles.GetValueOrDefault(id))) UseBlock(arrow);
        }
        foreach (var d in m.DimStyles) foreach (var arrow in References.ArrowBlocks(d)) UseBlock(arrow);
        foreach (var o in objects) Use(o.Shared);
        blocks = usedBlocks;
        var keptBlocks = m.Blocks.Where(b => usedBlocks.Contains(b.Id)).ToList();
        var everything = objects.Concat(keptBlocks.SelectMany(b => b.Members)).ToList();

        // The layers the kept objects and definitions use, those asked for, and their parents.
        var kept = everything.Select(o => o.SharedAttributes.LayerIndex).Concat(layers).ToHashSet();
        foreach (int i in kept.ToList())
            for (var l = byIndex.GetValueOrDefault(i); l is not null && l.ParentLayerId != Guid.Empty && byId.TryGetValue(l.ParentLayerId, out var parent) && kept.Add(parent.Index);)
                l = parent;
        var keptLayers = m.Layers.Where(l => kept.Contains(l.Index)).ToList();
        var materials = everything.Where(o => o.SharedAttributes.MaterialIndex >= 0).Select(o => o.SharedAttributes.MaterialIndex)
            .Concat(keptLayers.Select(l => l.RenderMaterialIndex)).ToHashSet();
        var linetypes = everything.Where(o => o.SharedAttributes.LinetypeIndex >= 0).Select(o => o.SharedAttributes.LinetypeIndex)
            .Concat(keptLayers.Select(l => l.LinetypeIndex)).ToHashSet();
        var groups = everything.SelectMany(o => o.SharedAttributes.GetGroupList() ?? []).ToHashSet();

        var builder = m.Edit();
        builder.Objects.Clear();
        builder.Objects.AddRange(objects);
        builder.Blocks.Clear();
        builder.Blocks.AddRange(keptBlocks);
        builder.Layers.Clear();
        builder.Layers.AddRange(keptLayers);
        builder.Materials.RemoveAll(x => !materials.Contains(x.Index));
        builder.Linetypes.RemoveAll(x => !linetypes.Contains(x.Index));
        builder.Groups.RemoveAll(x => !groups.Contains(x.Index));
        // References to objects left out can't be carried: a text field naming one, a clipping plane's participation list.
        var allIds = m.Objects.Select(o => o.Id).ToHashSet();
        var keptIds = objects.Select(o => o.Id).ToHashSet();
        int fields = everything.Count(o => References.FieldIds(o.Shared).Any(id => !keptIds.Contains(id) && allIds.Contains(id)));
        int clips = everything.Count(o => References.Participation(o.Shared) is { } p && p.Objects.Any(id => !keptIds.Contains(id)));
        var lost = new List<string>();
        if (fields > 0) lost.Add($"{Describe.Plural(fields, "text")} {(fields == 1 ? "has a field" : "have fields")} naming an object this Model doesn't hold");
        if (clips > 0) lost.Add($"{Describe.Plural(clips, "clipping plane")} list{(clips == 1 ? "s" : "")} objects this Model doesn't hold in {(clips == 1 ? "its" : "their")} participation");
        if (lost.Count > 0) builder.Carried = builder.Carried.WithLost(lost);
        return builder.Build();
    }
}

/// <summary>The obsolete Snapshot's Layers filter, exactly as v2 had it.</summary>
public static class ModelFilterV2
{
    /// <summary>
    /// v2's projection: the matching layers and their parents, and the objects on matching layers; every other table
    /// (block definitions, materials, linetypes, groups, dimension styles, hatch patterns) is kept whole, so a v2
    /// definition with a filtered Snapshot reviews as it did in v2 (an unused block renamed is still a table event).
    /// </summary>
    public static Model Layers(Model m, LayerPatterns patterns)
    {
        if (patterns.MatchesAll) return m;
        var paths = DiffRun.LayerPaths(m.Snapshot.Model);
        var byId = m.Layers.GroupBy(l => l.Id).ToDictionary(g => g.Key, g => g.First());
        var matching = m.Layers.Where(l => patterns.Matches(paths.GetValueOrDefault(l.Id))).Select(l => l.Id).ToHashSet();
        var keep = new HashSet<Guid>(matching);
        foreach (var id in matching)
            for (var p = byId[id].ParentLayerId; p != Guid.Empty && byId.ContainsKey(p) && keep.Add(p);)
                p = byId[p].ParentLayerId;
        var matchingIndices = m.Layers.Where(l => matching.Contains(l.Id)).Select(l => l.Index).ToHashSet();
        var b = m.Edit();
        b.Layers.RemoveAll(l => !keep.Contains(l.Id));
        b.Objects.RemoveAll(o => !matchingIndices.Contains(o.SharedAttributes.LayerIndex));
        return b.Build();
    }
}
