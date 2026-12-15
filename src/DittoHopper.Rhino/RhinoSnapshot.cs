using DittoHopper.Core;
using Rhino.DocObjects;
using Rhino.FileIO;
using Rhino.Geometry;
using RhinoDoc = Rhino.RhinoDoc;

namespace DittoHopper.Rhino;

/// <summary>
/// A Core <see cref="ModelSnapshot"/> of a .3dm file or a live document, plus the geometry it was taken from,
/// which <see cref="RhinoGeometryService"/> needs for the geometry ladder. Call from a thread that may use
/// RhinoCommon; hashing runs in parallel internally.
/// <para>
/// The snapshot owns copies of the geometry. Dispose it only when nothing else can still use it; otherwise drop
/// it and the geometry's finalizers release it (the Grasshopper components do this, since their outputs may
/// outlive their caches). <see cref="Model"/> stays usable after disposal, since it is plain data; diffing with
/// the geometry ladder needs both snapshots undisposed.
/// </para>
/// </summary>
public sealed class RhinoSnapshot : IDisposable
{
    internal readonly record struct Entry(GeometryBase Geometry, GeometrySignature Signature, bool Private);

    private readonly IReadOnlyDictionary<Guid, Entry> geometry;
    /// <summary>Set on a <see cref="WithModel"/> view: the snapshot that owns the shared geometry.</summary>
    private readonly RhinoSnapshot? owner;
    private bool disposed;
    /// <summary>False for a <see cref="Rhino.Model"/>'s snapshot: the geometry is the Model's, so disposing releases nothing.</summary>
    private readonly bool owns;
    internal Guid[] StyleBlocks { get; init; } = [];
    internal Dictionary<Guid, Guid[]> AnnotationBlocks { get; init; } = [];
    internal Dictionary<Guid, Guid[]> BlockDependencies { get; init; } = [];

    private readonly IReadOnlyDictionary<Guid, IReadOnlyList<GeometryBase>> definitions;

    internal RhinoSnapshot(ModelSnapshot model, IReadOnlyDictionary<Guid, Entry> geometry, HashNames names,
        IReadOnlyDictionary<Guid, IReadOnlyList<GeometryBase>> definitions, RhinoSnapshot? owner = null, bool owns = true)
    {
        this.owns = owns;
        Model = model;
        this.geometry = geometry;
        Names = names;
        this.definitions = definitions;
        this.owner = owner;
    }

    public ModelSnapshot Model { get; }

    /// <summary>The runtime serial number of the document this is a live snapshot of; null for a file.</summary>
    public uint? DocumentSerialNumber { get; internal set; }

    /// <summary>
    /// For a live snapshot, <see cref="DocumentChanges.Count"/> of its document when it was taken: when the count has
    /// moved since, the document has changed and the snapshot is out of date. Null for a file.
    /// </summary>
    public long? DocumentVersion { get; internal set; }

    /// <summary>
    /// Every live document this snapshot's content was copied from, each with its <see cref="DocumentChanges.Count"/> when
    /// it was copied (Sol's review round 2, item 1): one for a live snapshot, all of them for a Model built from several (a
    /// merge of two open documents). The snapshot is out of date when any of them has changed or closed.
    /// <see cref="DocumentSerialNumber"/> and <see cref="DocumentVersion"/> stay the first, the document a live B is.
    /// </summary>
    public IReadOnlyList<LiveOrigin> LiveOrigins { get; internal set; } = [];

    /// <summary>A live origin has changed or closed since, looked up now.</summary>
    public bool LiveOutOfDate => LiveOrigins.Any(o => o.OutOfDate);

    /// <summary>
    /// Each definition's members' attributes, index by index with <see cref="DefinitionGeometry"/>: a Model's own (shared,
    /// its to dispose) for a Model's snapshot, else copies this snapshot owns and disposes with its geometry (round 4).
    /// </summary>
    internal IReadOnlyDictionary<Guid, IReadOnlyList<ObjectAttributes>> DefinitionAttributes { get; set; } = new Dictionary<Guid, IReadOnlyList<ObjectAttributes>>();

    /// <summary>Each definition's members' references, resolved when it was read, index by index (round 4).</summary>
    internal IReadOnlyDictionary<Guid, IReadOnlyList<DefinitionMember>> DefinitionReferences { get; set; } = new Dictionary<Guid, IReadOnlyList<DefinitionMember>>();

    /// <summary>Definitions whose members can't be compared across grids: one holds a clipping plane's participation lists (round 6).</summary>
    internal IReadOnlySet<Guid> UnverifiableDefinitions { get; set; } = new HashSet<Guid>();

    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, IReadOnlyList<DefinitionMember>?> definitionKeys = new();

    /// <summary>
    /// A block definition's members as a tally compares them across grids or units (rounds 3 and 4): each member's full
    /// content, its geometry and attributes as opennurbs serialises them, normalised, with its own id and every
    /// index-valued reference set aside (<see cref="ModelFingerprint.MemberContent"/>), and those references resolved (its
    /// layer, material, linetype and groups by id, a nested definition by id, a style or hatch pattern by name). Null when
    /// the members can't all be read (a linked definition, say). Computed on first use.
    /// </summary>
    internal IReadOnlyList<DefinitionMember>? DefinitionKey(Guid definitionId) => (owner ?? this).definitionKeys.GetOrAdd(definitionId, id =>
    {
        var geometry = DefinitionGeometry(id);
        if (UnverifiableDefinitions.Contains(id) || !DefinitionAttributes.TryGetValue(id, out var attributes) || !DefinitionReferences.TryGetValue(id, out var references)
            || attributes.Count != geometry.Count || references.Count != geometry.Count
            || Model.Blocks.FirstOrDefault(b => b.Id == id) is not { } record || record.Members.Count != geometry.Count
            || geometry.Any(g => References.Participation(g) is not null)) // layer indices inside the geometry: unresolvable (round 5)
            return null;
        return [.. geometry.Select((g, i) => references[i] with { Content = ModelFingerprint.MemberContent(g, attributes[i]) })];
    });

    /// <summary>Owned copies of the top-level geometry, by object id.</summary>
    internal IReadOnlyDictionary<Guid, Entry> Geometry
    {
        get
        {
            ObjectDisposedException.ThrowIf((owner ?? this).disposed, this);
            return geometry;
        }
    }

    /// <summary>Releases the geometry copies. The model data stays readable.</summary>
    public void Dispose()
    {
        if (owner is not null || disposed || !owns) return;
        disposed = true;
        // Complete both lazy values while their private native source is still alive.
        foreach (var e in geometry.Values)
        {
            if (!e.Private) continue;
            e.Signature.EnsureHash();
            e.Signature.EnsureMeasures();
            e.Geometry.Dispose();
        }
        foreach (var g in definitions.Values.SelectMany(d => d)) g.Dispose();
        // The member attributes it copied (round 4): only a snapshot that owns its geometry made copies.
        foreach (var a in DefinitionAttributes.Values.SelectMany(d => d)) a.Dispose();
    }

    internal HashNames Names { get; }

    /// <summary>A copy of a top-level object's geometry, the caller's to change; null when there is none.</summary>
    public GeometryBase? GeometryOf(Guid id) => SharedGeometryOf(id)?.Duplicate();

    /// <summary>The snapshot's own geometry of an object (a Model's, for a Model's snapshot): never change it.</summary>
    internal GeometryBase? SharedGeometryOf(Guid id) => Geometry.TryGetValue(id, out var e) ? e.Geometry : null;

    /// <summary>
    /// A view of this snapshot with a narrowed model, such as one filtered to some layers. <paramref name="model"/>
    /// must hold a subset of this snapshot's records. The view shares the geometry and owns none of it: disposing
    /// the view does nothing, and it is unusable once this snapshot is disposed.
    /// </summary>
    public RhinoSnapshot WithModel(ModelSnapshot model) =>
        new(model, Geometry, Names, definitions, owner ?? this, owns) { StyleBlocks = StyleBlocks, AnnotationBlocks = AnnotationBlocks, BlockDependencies = BlockDependencies, DocumentSerialNumber = DocumentSerialNumber, DocumentVersion = DocumentVersion, LiveOrigins = LiveOrigins, DefinitionAttributes = DefinitionAttributes, DefinitionReferences = DefinitionReferences, UnverifiableDefinitions = UnverifiableDefinitions };

    /// <summary>
    /// A block definition's member geometry, in definition space (empty for a linked or unknown definition). Nested
    /// instances stay <see cref="InstanceReferenceGeometry"/>. Internal: the geometry is shared, never to be changed.
    /// </summary>
    internal IReadOnlyList<GeometryBase> DefinitionGeometry(Guid definitionId)
    {
        ObjectDisposedException.ThrowIf((owner ?? this).disposed, this);
        return definitions.TryGetValue(definitionId, out var members) ? members : [];
    }

    /// <summary>Projects a raw snapshot without accessing the original file or live document.</summary>
    public RhinoSnapshot Filter(LayerPatterns patterns)
    {
        if (patterns.MatchesAll) return this;
        var paths = DiffIndex.LayerPaths(Model);
        var layers = paths.Where(p => patterns.Matches(p.Value)).Select(p => p.Key).ToHashSet();
        var objects = Model.Objects.Where(o => layers.Contains(o.LayerId)).ToList();
        var blocks = ModelFilter.Closure(StyleBlocks.Concat(objects.Select(o => o.BlockDefinitionId).OfType<Guid>())
            .Concat(objects.SelectMany(o => AnnotationBlocks.GetValueOrDefault(o.Id) ?? [])),
            id => BlockDependencies.GetValueOrDefault(id) ?? []);
        var members = blocks.SelectMany(id => DefinitionReferences.GetValueOrDefault(id) ?? []).ToList();
        layers.UnionWith(members.Select(m => m.Layer.Id));
        var byId = Model.Layers.ToDictionary(l => l.Id);
        foreach (var id in layers.ToList())
            for (var l = byId.GetValueOrDefault(id); l?.ParentId is Guid parent && layers.Add(parent);)
                l = byId.GetValueOrDefault(parent);
        var kept = Model.Layers.Where(l => layers.Contains(l.Id)).ToList();
        var materials = objects.Select(o => o.Material.Value).Concat(kept.Select(l => l.MaterialId)).Concat(members.Select(m => m.Material.Id)).ToHashSet();
        var lines = objects.Select(o => o.Linetype.Value).Concat(kept.Select(l => l.LinetypeId)).Concat(members.Select(m => m.Linetype.Id)).ToHashSet();
        var groups = objects.SelectMany(o => o.GroupIds).Concat(members.SelectMany(m => m.Groups.Select(g => g.Id))).ToHashSet();
        return WithModel(Model with
        {
            Objects = objects, Layers = kept, Blocks = [.. Model.Blocks.Where(b => blocks.Contains(b.Id))],
            Materials = [.. Model.Materials.Where(m => materials.Contains(m.Id))],
            Linetypes = [.. Model.Linetypes.Where(l => lines.Contains(l.Id))],
            Groups = [.. Model.Groups.Where(g => groups.Contains(g.Id))],
        });
    }

    /// <summary>Reads a .3dm file without opening it in Rhino. The source label is the file name.</summary>
    public static RhinoSnapshot FromFile(string path) => FromFile(path, label: null, layers: null, cancellation: default);

    /// <summary>
    /// Reads a .3dm file without opening it in Rhino, optionally filtering to objects on layers matching
    /// <paramref name="layers"/> before duplicating or hashing geometry. Thread-safe (uses standalone File3dm).
    /// </summary>
    public static RhinoSnapshot FromFile(string path, string? label = null, LayerPatterns? layers = null, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        using var file = File3dm.Read(path)
            ?? throw new IOException($"Could not read '{path}' as a Rhino file.");
        cancellation.ThrowIfCancellationRequested();
        return FromFile(file, label ?? Path.GetFileName(path), layers, cancellation);
    }

    /// <summary>Snapshots an open <see cref="File3dm"/>. The file can be disposed afterwards.</summary>
    public static RhinoSnapshot FromFile(File3dm file, string label, LayerPatterns? layers = null, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        var src = new ModelSource
        {
            Label = label,
            Units = file.Settings.ModelUnitSystem,
            Tolerance = file.Settings.ModelAbsoluteTolerance,
            AngleTolerance = file.Settings.ModelAngleToleranceRadians,
        };
        // File3dm tables: enumerate with foreach; their IList indexers and CopyTo return nulls (RhinoCommon 8.36).
        foreach (var l in file.AllLayers) src.Layers.Add(l);
        foreach (var m in file.AllMaterials) src.Materials.Add(m);
        foreach (var l in file.AllLinetypes) src.Linetypes.Add(l);
        foreach (var g in file.AllGroups) src.Groups.Add(g);
        // A pattern read from a file reports Index -1: its index is its place in the table (v3b review, item 4).
        int pattern = 0;
        foreach (var p in file.AllHatchPatterns) src.HatchPatterns[pattern++] = GeometryHasher.PatternKey(p);
        foreach (var d in file.AllDimStyles)
        {
            src.DimStyles[d.Id] = d.Name ?? "";
            src.StyleObjects[d.Id] = d;
        }
        for (int i = 0; i < file.Strings.Count; i++)
            if (file.Strings.GetKey(i) is { } key) src.DocumentText[key] = file.Strings.GetValue(i) ?? "";
        src.Notes = file.Notes?.Notes;

        bool filter = layers is { MatchesAll: false };
        HashSet<int>? matchingLayers = filter ? MatchingLayerIndices(src.Layers, layers!) : null;

        var members = new Dictionary<Guid, SourceObject>();
        foreach (var o in file.Objects)
        {
            cancellation.ThrowIfCancellationRequested();
            if (o.Attributes.IsInstanceDefinitionObject)
            {
                members[o.Id] = new SourceObject(o.Id, o.Geometry, o.Attributes);
            }
            else if (matchingLayers is null || matchingLayers.Contains(o.Attributes.LayerIndex))
            {
                src.Objects.Add(new SourceObject(o.Id, o.Geometry, o.Attributes));
            }
        }
        foreach (var d in file.AllInstanceDefinitions)
        {
            bool linked = !string.IsNullOrEmpty(d.SourceArchive);
            var parts = linked ? [] : d.GetObjectIds().Where(members.ContainsKey).Select(id => members[id]).ToList();
            src.Blocks.Add(new SourceBlock(d.Id, d.Name ?? "", linked, parts));
        }
        if (filter) PruneFilteredTables(src, matchingLayers!);
        return SnapshotReader.Read(src, cancellation);
    }

    // Incremental per-document cache of owned copies + lazy signatures keyed by RhinoObject.RuntimeSerialNumber,
    // so editing one object in a large live Rhino document re-duplicates and re-hashes only that object.
    private sealed record CachedLiveGeometry(uint DataCrc, double Grid, double Tolerance, string NamesKey, GeometryBase Owned, GeometrySignature Signature);
    private static readonly object liveCacheGate = new();
    private static readonly Dictionary<uint, Dictionary<uint, CachedLiveGeometry>> liveCache = [];
    private static bool liveCacheHooked;

    internal static int CachedObjects(uint document)
    {
        lock (liveCacheGate) return liveCache.GetValueOrDefault(document)?.Count ?? 0;
    }

    private static void EnsureLiveCacheHooked()
    {
        if (liveCacheHooked) return;
        liveCacheHooked = true;
        DocumentChanges.Closed += doc =>
        {
            lock (liveCacheGate) liveCache.Remove(doc.RuntimeSerialNumber);
        };
    }

    /// <summary>
    /// Snapshots a live document, including hidden and locked objects. Worksession reference objects and
    /// layers are skipped and noted in <see cref="SnapshotInfo.Skipped"/>.
    /// </summary>
    public static RhinoSnapshot FromDocument(RhinoDoc doc, string? label = null, LayerPatterns? layers = null, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        DocumentChanges.Start();
        EnsureLiveCacheHooked();
        long version = DocumentChanges.Count(doc);
        DocumentChanges.Seen(doc);
        var src = new ModelSource
        {
            Label = label ?? (string.IsNullOrEmpty(doc.Name) ? "Untitled" : doc.Name),
            Units = doc.ModelUnitSystem,
            Tolerance = doc.ModelAbsoluteTolerance,
            AngleTolerance = doc.ModelAngleToleranceRadians,
            CurrentLayer = doc.Layers.CurrentLayer?.Id,
        };
        int referenceLayers = 0, referenceObjects = 0;
        foreach (var l in doc.Layers)
        {
            if (l.IsDeleted) continue;
            if (l.IsReference) referenceLayers++;
            else src.Layers.Add(l);
        }
        foreach (var m in doc.Materials) if (!m.IsDeleted) src.Materials.Add(m);
        foreach (var l in doc.Linetypes) if (!l.IsDeleted) src.Linetypes.Add(l);
        foreach (var g in doc.Groups) if (!g.IsDeleted) src.Groups.Add(g);
        foreach (var p in doc.HatchPatterns) if (!p.IsDeleted) src.HatchPatterns[p.Index] = GeometryHasher.PatternKey(p);
        foreach (var d in doc.DimStyles)
            if (!d.IsDeleted)
            {
                src.DimStyles[d.Id] = d.Name ?? "";
                src.StyleObjects[d.Id] = d;
            }
        for (int i = 0; i < doc.Strings.Count; i++)
            if (doc.Strings.GetKey(i) is { } key) src.DocumentText[key] = doc.Strings.GetValue(i) ?? "";
        src.Notes = doc.Notes;
        foreach (var d in doc.InstanceDefinitions)
        {
            if (d is null || d.IsDeleted) continue;
            bool linked = d.UpdateType is InstanceDefinitionUpdateType.Linked or InstanceDefinitionUpdateType.LinkedAndEmbedded || d.IsReference;
            var parts = linked ? [] : d.GetObjects().Select(o => new SourceObject(o.Id, o.Geometry, o.Attributes)).ToList();
            src.Blocks.Add(new SourceBlock(d.Id, d.Name ?? "", linked, parts));
        }

        bool filter = layers is { MatchesAll: false };
        HashSet<int>? matchingLayers = filter ? MatchingLayerIndices(src.Layers, layers!) : null;
        var names = new HashNames(src.HatchPatterns, src.DimStyles, src.Blocks.ToDictionary(b => b.Id, b => b.Name));
        double grid = src.Tolerance;
        bool canCache = grid > 0 && double.IsFinite(grid);
        Dictionary<uint, CachedLiveGeometry>? docCache = null;
        HashSet<uint>? seenSerials = null;
        if (canCache)
        {
            lock (liveCacheGate)
            {
                if (!liveCache.TryGetValue(doc.RuntimeSerialNumber, out docCache))
                    liveCache[doc.RuntimeSerialNumber] = docCache = [];
            }
            seenSerials = [];
        }

        var all = new ObjectEnumeratorSettings
        {
            NormalObjects = true, LockedObjects = true, HiddenObjects = true, IncludeLights = true,
            ReferenceObjects = true, DeletedObjects = false, IncludeGrips = false, IncludePhantoms = false, IdefObjects = false,
        };
        foreach (var o in doc.Objects.GetObjectList(all))
        {
            cancellation.ThrowIfCancellationRequested();
            if (o.IsReference)
            {
                referenceObjects++;
                continue;
            }
            seenSerials?.Add(o.RuntimeSerialNumber);
            if (matchingLayers is not null && !matchingLayers.Contains(o.Attributes.LayerIndex)) continue;
            var geom = o.Geometry;
            if (geom is null)
            {
                src.Objects.Add(new SourceObject(o.Id, null, o.Attributes));
                continue;
            }
            if (docCache is not null && GeometryHasher.SupportsDataCrcFastPath(geom))
            {
                uint rsn = o.RuntimeSerialNumber;
                uint crc = geom.DataCRC(0);
                if (crc != 0)
                {
                    string nk = GeometryHasher.NamesKey(geom, names);
                    CachedLiveGeometry? hit;
                    lock (liveCacheGate) docCache.TryGetValue(rsn, out hit);
                    if (hit is not null && hit.DataCrc == crc && hit.Grid == grid && hit.Tolerance == src.Tolerance && hit.NamesKey == nk)
                    {
                        src.Objects.Add(new SourceObject(o.Id, hit.Owned, o.Attributes, Owned: true, CachedSignature: hit.Signature));
                        continue;
                    }
                    var copy = SnapshotReader.Owned(geom);
                    var sig = GeometryHasher.LazySignature(copy, grid, src.Tolerance, names, new object());
                    var created = new CachedLiveGeometry(crc, grid, src.Tolerance, nk, copy, sig);
                    lock (liveCacheGate) docCache[rsn] = created;
                    src.Objects.Add(new SourceObject(o.Id, copy, o.Attributes, Owned: true, CachedSignature: sig));
                    continue;
                }
            }
            src.Objects.Add(new SourceObject(o.Id, geom, o.Attributes));
        }
        if (docCache is not null && seenSerials is not null)
        {
            lock (liveCacheGate)
            {
                foreach (uint dead in docCache.Keys.Where(k => !seenSerials.Contains(k)).ToList())
                    docCache.Remove(dead);
            }
        }
        if (referenceObjects > 0) src.Skipped.Add($"{referenceObjects} worksession reference objects");
        if (referenceLayers > 0) src.Skipped.Add($"{referenceLayers} worksession reference layers");
        if (filter) PruneFilteredTables(src, matchingLayers!);
        var snapshot = SnapshotReader.Read(src, cancellation);
        snapshot.DocumentSerialNumber = doc.RuntimeSerialNumber;
        snapshot.DocumentVersion = version;
        snapshot.LiveOrigins = [new LiveOrigin(doc.RuntimeSerialNumber, version)];
        return snapshot;
    }

    private static HashSet<int> MatchingLayerIndices(List<Layer> layers, LayerPatterns patterns)
    {
        var byId = new Dictionary<Guid, Layer>(layers.Count);
        foreach (var l in layers) byId.TryAdd(l.Id, l);
        var paths = new Dictionary<Guid, string>(layers.Count);
        string PathOf(Layer l)
        {
            if (paths.TryGetValue(l.Id, out var p)) return p;
            paths[l.Id] = l.Name ?? "";
            p = l.ParentLayerId != Guid.Empty && byId.TryGetValue(l.ParentLayerId, out var parent)
                ? PathOf(parent) + "::" + (l.Name ?? "")
                : l.Name ?? "";
            return paths[l.Id] = p;
        }
        var matching = new HashSet<int>();
        foreach (var l in layers)
            if (patterns.Matches(PathOf(l))) matching.Add(l.Index);
        return matching;
    }

    /// <summary>
    /// Narrows tables to what the filtered objects need (matching <see cref="ModelFilter.Layers"/> semantics):
    /// matching layers + parents + layers of used block definitions, transitively used block definitions, and
    /// referenced materials, linetypes and groups.
    /// </summary>
    private static void PruneFilteredTables(ModelSource src, HashSet<int> matchingLayers)
    {
        var byId = new Dictionary<Guid, Layer>(src.Layers.Count);
        var byIndex = new Dictionary<int, Layer>(src.Layers.Count);
        foreach (var l in src.Layers) { byId.TryAdd(l.Id, l); byIndex.TryAdd(l.Index, l); }

        var defs = new Dictionary<Guid, SourceBlock>(src.Blocks.Count);
        foreach (var b in src.Blocks) defs.TryAdd(b.Id, b);
        var usedBlocks = ModelFilter.Closure(src.StyleObjects.Values.SelectMany(References.ArrowBlocks)
            .Concat(src.Objects.SelectMany(o => ModelFilter.Dependencies(o.Geometry, src.StyleObjects))),
            id => defs.TryGetValue(id, out var b) ? b.Members.SelectMany(o => ModelFilter.Dependencies(o.Geometry, src.StyleObjects)) : []);

        src.Blocks.RemoveAll(b => !usedBlocks.Contains(b.Id));
        var everything = src.Objects.Concat(src.Blocks.SelectMany(b => b.Members)).ToList();

        var keptLayers = new HashSet<int>(matchingLayers);
        foreach (var o in everything) keptLayers.Add(o.Attributes.LayerIndex);
        foreach (int idx in keptLayers.ToList())
            for (var l = byIndex.GetValueOrDefault(idx); l is not null && l.ParentLayerId != Guid.Empty && byId.TryGetValue(l.ParentLayerId, out var parent) && keptLayers.Add(parent.Index);)
                l = parent;
        src.Layers.RemoveAll(l => !keptLayers.Contains(l.Index));

        var materials = everything.Where(o => o.Attributes.MaterialIndex >= 0).Select(o => o.Attributes.MaterialIndex)
            .Concat(src.Layers.Select(l => l.RenderMaterialIndex)).ToHashSet();
        var linetypes = everything.Where(o => o.Attributes.LinetypeIndex >= 0).Select(o => o.Attributes.LinetypeIndex)
            .Concat(src.Layers.Select(l => l.LinetypeIndex)).ToHashSet();
        var groups = everything.SelectMany(o => o.Attributes.GetGroupList() ?? []).ToHashSet();
        src.Materials.RemoveAll(m => !materials.Contains(m.Index));
        src.Linetypes.RemoveAll(l => !linetypes.Contains(l.Index));
        src.Groups.RemoveAll(g => !groups.Contains(g.Index));
    }

    /// <summary>
    /// "What did I change this session?": A is the document's file as last saved, B is the document now.
    /// Throws when the document has never been saved, since there is no last save to compare with. The caller
    /// owns (and disposes) both snapshots.
    /// </summary>
    public static (RhinoSnapshot LastSave, RhinoSnapshot Current) DocumentVsLastSave(RhinoDoc doc)
    {
        string? path = doc.Path;
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
            throw new InvalidOperationException(
                "This document has not been saved yet, so there is no last save to compare it with. Save it once, then compare.");
        string name = Path.GetFileName(path);
        using var file = File3dm.Read(path) ?? throw new IOException($"Could not read the last save, '{path}'.");
        var lastSave = FromFile(file, name + " (last save)");
        try
        {
            return (lastSave, FromDocument(doc, name + " (open)"));
        }
        catch
        {
            lastSave.Dispose();
            throw;
        }
    }
}

/// <summary>
/// Diffs two Rhino snapshots with the geometry ladder enabled. One diff or tally runs at a time, process-wide
/// (<see cref="OneAtATime{T}"/>): the ladder reads the snapshots' cached geometry, which Models share, from several
/// threads within one call (one pair per object, so one thread per piece), and two calls at once could reach the same
/// piece from two of them. Synchronous callers and workers share the same cancellable queue.
/// </summary>
public static class RhinoDiff
{
    private static readonly SemaphoreSlim gate = new(1, 1);
    private static readonly AsyncLocal<bool> inside = new();

    internal static T OneAtATime<T>(Func<T> call, CancellationToken cancellation = default)
    {
        if (inside.Value) throw new InvalidOperationException("Recursive Rhino comparisons are unsupported.");
        gate.Wait(cancellation);
        inside.Value = true;
        try { return call(); }
        finally { inside.Value = false; gate.Release(); }
    }

    public static DiffResult Diff(RhinoSnapshot a, RhinoSnapshot b, DiffSettings? settings = null, CancellationToken cancellation = default) =>
        ModelDiff.Flag(Match(a, b, settings, cancellation));

    public static MatchedDiff Match(RhinoSnapshot a, RhinoSnapshot b, DiffSettings? settings = null, CancellationToken cancellation = default) =>
        OneAtATime(() => ModelDiff.Match(a.Model, b.Model, settings, new RhinoGeometryService(a, b), cancellation), cancellation);
}

/// <summary>A live document a snapshot was copied from, and its <see cref="DocumentChanges.Count"/> then.</summary>
public readonly record struct LiveOrigin(uint Document, long Version)
{
    /// <summary>The document has changed or closed since, looked up now.</summary>
    public bool OutOfDate =>
        DocumentChanges.IsClosed(Document) || RhinoDoc.FromRuntimeSerialNumber(Document) is not { } doc || DocumentChanges.Count(doc) != Version;
}
