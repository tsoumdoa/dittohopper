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
    private static readonly Dictionary<object, HashSet<string>> retained = new(ReferenceEqualityComparer.Instance);

    /// <summary>How many files were actually read: for tests of the sharing.</summary>
    public static int Reads { get; private set; }

    /// <summary>The cache key of a file version and label.</summary>
    public static string Key(string fullPath, FileVersion version, string? label) =>
        $"{fullPath.ToUpperInvariant()}|{version.Length}|{version.WrittenTicks}|{label}";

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
            cache[key] = model;
            Reads++;
        }
        return model;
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
        get { lock (gate) return cache.Count; }
    }

    private static void Sweep()
    {
        var used = retained.Values.SelectMany(s => s).ToHashSet(StringComparer.Ordinal);
        foreach (var key in cache.Keys.Where(k => !used.Contains(k)).ToList()) cache.Remove(key);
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
        var byId = m.Layers.GroupBy(l => l.Id).ToDictionary(g => g.Key, g => g.First());
        var byIndex = m.Layers.GroupBy(l => l.Index).ToDictionary(g => g.Key, g => g.First());
        var paths = new Dictionary<Guid, string>();
        string PathOf(global::Rhino.DocObjects.Layer l)
        {
            if (paths.TryGetValue(l.Id, out var p)) return p;
            // Guard against a cycle in a malformed file.
            paths[l.Id] = l.Name ?? "";
            p = l.ParentLayerId != Guid.Empty && byId.TryGetValue(l.ParentLayerId, out var parent) ? PathOf(parent) + "::" + (l.Name ?? "") : l.Name ?? "";
            return paths[l.Id] = p;
        }
        var matching = m.Layers.Where(l => patterns.Matches(PathOf(l))).Select(l => l.Index).ToHashSet();
        var objects = m.Objects.Where(o => matching.Contains(o.SharedAttributes.LayerIndex)).ToList();

        // Block definitions the kept objects use, nested ones at any depth.
        var blocks = m.Blocks.GroupBy(b => b.Id).ToDictionary(g => g.Key, g => g.First());
        var usedBlocks = new HashSet<Guid>();
        void Use(global::Rhino.Geometry.GeometryBase g)
        {
            if (g is global::Rhino.Geometry.InstanceReferenceGeometry i && usedBlocks.Add(i.ParentIdefId) && blocks.TryGetValue(i.ParentIdefId, out var b))
                foreach (var member in b.Members) Use(member.Shared);
        }
        foreach (var o in objects) Use(o.Shared);
        var keptBlocks = m.Blocks.Where(b => usedBlocks.Contains(b.Id)).ToList();
        var everything = objects.Concat(keptBlocks.SelectMany(b => b.Members)).ToList();

        // The matching layers (empty ones too, as asked for), the layers the kept objects and definitions use, and parents.
        var layers = everything.Select(o => o.SharedAttributes.LayerIndex).Concat(matching).ToHashSet();
        foreach (int i in layers.ToList())
            for (var l = byIndex.GetValueOrDefault(i); l is not null && l.ParentLayerId != Guid.Empty && byId.TryGetValue(l.ParentLayerId, out var parent) && layers.Add(parent.Index);)
                l = parent;
        var keptLayers = m.Layers.Where(l => layers.Contains(l.Index)).ToList();
        var materials = everything.Where(o => o.SharedAttributes.MaterialIndex >= 0).Select(o => o.SharedAttributes.MaterialIndex)
            .Concat(keptLayers.Select(l => l.RenderMaterialIndex)).ToHashSet();
        var linetypes = everything.Where(o => o.SharedAttributes.LinetypeIndex >= 0).Select(o => o.SharedAttributes.LinetypeIndex)
            .Concat(keptLayers.Select(l => l.LinetypeIndex)).ToHashSet();
        var groups = everything.SelectMany(o => o.SharedAttributes.GetGroupList() ?? []).ToHashSet();

        var b = m.Edit();
        b.Objects.Clear();
        b.Objects.AddRange(objects);
        b.Blocks.Clear();
        b.Blocks.AddRange(keptBlocks);
        b.Layers.Clear();
        b.Layers.AddRange(keptLayers);
        b.Materials.RemoveAll(x => !materials.Contains(x.Index));
        b.Linetypes.RemoveAll(x => !linetypes.Contains(x.Index));
        b.Groups.RemoveAll(x => !groups.Contains(x.Index));
        return b.Build();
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
