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
    internal readonly record struct Entry(GeometryBase Geometry, GeometrySignature Signature);

    private readonly IReadOnlyDictionary<Guid, Entry> geometry;
    /// <summary>Set on a <see cref="WithModel"/> view: the snapshot that owns the shared geometry.</summary>
    private readonly RhinoSnapshot? owner;
    private bool disposed;
    /// <summary>False for a <see cref="Rhino.Model"/>'s snapshot: the geometry is the Model's, so disposing releases nothing.</summary>
    private readonly bool owns;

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
        foreach (var e in geometry.Values) e.Geometry.Dispose();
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
        new(model, Geometry, Names, definitions, owner ?? this, owns) { DocumentSerialNumber = DocumentSerialNumber, DocumentVersion = DocumentVersion, LiveOrigins = LiveOrigins, DefinitionAttributes = DefinitionAttributes, DefinitionReferences = DefinitionReferences, UnverifiableDefinitions = UnverifiableDefinitions };

    /// <summary>
    /// A block definition's member geometry, in definition space (empty for a linked or unknown definition). Nested
    /// instances stay <see cref="InstanceReferenceGeometry"/>. Internal: the geometry is shared, never to be changed.
    /// </summary>
    internal IReadOnlyList<GeometryBase> DefinitionGeometry(Guid definitionId)
    {
        ObjectDisposedException.ThrowIf((owner ?? this).disposed, this);
        return definitions.TryGetValue(definitionId, out var members) ? members : [];
    }

    /// <summary>Reads a .3dm file without opening it in Rhino. The source label is the file name.</summary>
    public static RhinoSnapshot FromFile(string path)
    {
        using var file = File3dm.Read(path) ?? throw new IOException($"Could not read '{path}' as a Rhino file.");
        return FromFile(file, Path.GetFileName(path));
    }

    /// <summary>Snapshots an open <see cref="File3dm"/>. The file can be disposed afterwards.</summary>
    public static RhinoSnapshot FromFile(File3dm file, string label)
    {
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

        var members = new Dictionary<Guid, SourceObject>();
        foreach (var o in file.Objects)
        {
            var item = new SourceObject(o.Id, o.Geometry, o.Attributes);
            // Block member geometry is in the object table too, flagged as instance definition objects.
            if (o.Attributes.IsInstanceDefinitionObject) members[o.Id] = item;
            else src.Objects.Add(item);
        }
        foreach (var d in file.AllInstanceDefinitions)
        {
            bool linked = !string.IsNullOrEmpty(d.SourceArchive);
            var parts = linked ? [] : d.GetObjectIds().Where(members.ContainsKey).Select(id => members[id]).ToList();
            src.Blocks.Add(new SourceBlock(d.Id, d.Name ?? "", linked, parts));
        }
        return SnapshotReader.Read(src);
    }

    /// <summary>
    /// Snapshots a live document, including hidden and locked objects. Worksession reference objects and
    /// layers are skipped and noted in <see cref="SnapshotInfo.Skipped"/>.
    /// </summary>
    public static RhinoSnapshot FromDocument(RhinoDoc doc, string? label = null)
    {
        DocumentChanges.Start();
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
        var all = new ObjectEnumeratorSettings
        {
            NormalObjects = true, LockedObjects = true, HiddenObjects = true, IncludeLights = true,
            ReferenceObjects = true, DeletedObjects = false, IncludeGrips = false, IncludePhantoms = false, IdefObjects = false,
        };
        foreach (var o in doc.Objects.GetObjectList(all))
        {
            if (o.IsReference) referenceObjects++;
            else src.Objects.Add(new SourceObject(o.Id, o.Geometry, o.Attributes));
        }
        if (referenceObjects > 0) src.Skipped.Add($"{referenceObjects} worksession reference objects");
        if (referenceLayers > 0) src.Skipped.Add($"{referenceLayers} worksession reference layers");
        var snapshot = SnapshotReader.Read(src);
        snapshot.DocumentSerialNumber = doc.RuntimeSerialNumber;
        snapshot.DocumentVersion = version;
        snapshot.LiveOrigins = [new LiveOrigin(doc.RuntimeSerialNumber, version)];
        return snapshot;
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
/// piece from two of them (Sol's fifth review of PR #16). Grasshopper and Rhino call these from their UI thread, one at a
/// time, so the lock never waits in practice.
/// </summary>
public static class RhinoDiff
{
    private static readonly object gate = new();
    private static int running;

    /// <summary>The most calls that ran at once since <see cref="ResetConcurrency"/>: for a test that they never overlap.</summary>
    internal static int MostAtOnce { get; private set; }

    internal static void ResetConcurrency() => MostAtOnce = 0;

    /// <summary>Runs a diff or a tally alone: no other diff or tally runs until it returns.</summary>
    internal static T OneAtATime<T>(Func<T> call)
    {
        lock (gate)
        {
            MostAtOnce = Math.Max(MostAtOnce, Interlocked.Increment(ref running));
            try { return call(); }
            finally { Interlocked.Decrement(ref running); }
        }
    }

    public static DiffResult Diff(RhinoSnapshot a, RhinoSnapshot b, DiffSettings? settings = null) =>
        OneAtATime(() => ModelDiff.Diff(a.Model, b.Model, settings, new RhinoGeometryService(a, b)));

    /// <summary>The scope-free part of the diff (<see cref="ModelDiff.Match"/>), with Rhino answering the geometry ladder.</summary>
    public static MatchedDiff Match(RhinoSnapshot a, RhinoSnapshot b, DiffSettings? settings = null) =>
        OneAtATime(() => ModelDiff.Match(a.Model, b.Model, settings, new RhinoGeometryService(a, b)));
}

/// <summary>A live document a snapshot was copied from, and its <see cref="DocumentChanges.Count"/> then.</summary>
public readonly record struct LiveOrigin(uint Document, long Version)
{
    /// <summary>The document has changed or closed since, looked up now.</summary>
    public bool OutOfDate =>
        DocumentChanges.IsClosed(Document) || RhinoDoc.FromRuntimeSerialNumber(Document) is not { } doc || DocumentChanges.Count(doc) != Version;
}
