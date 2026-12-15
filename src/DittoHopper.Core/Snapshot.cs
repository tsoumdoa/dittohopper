namespace DittoHopper.Core;

/// <summary>
/// Everything the diff needs from one model, captured once. References between records are ids,
/// never names. Record order doesn't matter: the diff sorts everything it reads.
/// </summary>
public sealed record ModelSnapshot
{
    public required SnapshotInfo Info { get; init; }
    public IReadOnlyList<LayerRecord> Layers { get; init; } = [];
    public IReadOnlyList<BlockRecord> Blocks { get; init; } = [];
    public IReadOnlyList<TableRecord> Materials { get; init; } = [];
    public IReadOnlyList<TableRecord> Linetypes { get; init; } = [];
    public IReadOnlyList<GroupRecord> Groups { get; init; } = [];
    public IReadOnlyList<ObjectRecord> Objects { get; init; } = [];

    /// <summary>The layer that was current when the snapshot was taken; null when unknown (a .3dm file doesn't say).</summary>
    public Guid? CurrentLayerId { get; init; }

    /// <summary>Document user text (Rhino's document strings), by key. Diffed key by key, under the Document table.</summary>
    public IReadOnlyDictionary<string, string> DocumentText { get; init; } = new Dictionary<string, string>();

    /// <summary>The model's notes; null or empty when it has none. Diffed as text, under the Document table.</summary>
    public string? Notes { get; init; }
}

/// <summary>Where a snapshot came from and how its coordinates were hashed.</summary>
public sealed record SnapshotInfo
{
    /// <summary>A display label such as a file name. Not used by the diff.</summary>
    public string Source { get; init; } = "";

    public DateTimeOffset? CapturedAt { get; init; }
    public required UnitSystem Units { get; init; }
    public required double AbsoluteTolerance { get; init; }

    /// <summary>The model's angle tolerance in radians; null when the source doesn't say.</summary>
    public double? AngleTolerance { get; init; }

    /// <summary>
    /// Grid spacing the hashes were snapped to, in <see cref="Units"/>. The adapter hashes coordinates in the
    /// snapshot's own units. Two snapshots' hashes compare only when their grids are the same length in metres
    /// (a 1 mm grid and a 0.001 m grid match); otherwise pass 3 and block content comparison are skipped.
    /// </summary>
    public required double HashGrid { get; init; }

    /// <summary>What the snapshot left out, e.g. worksession references or linked blocks. Copied into the result header.</summary>
    public IReadOnlyList<string> Skipped { get; init; } = [];
}

/// <summary>Where an appearance value comes from. ByLayer first, so it is the default.</summary>
public enum ValueSource { ByLayer, ByObject, ByParent, ByMaterial }

/// <summary>An appearance value with its source. The value only counts when the source is ByObject.</summary>
public readonly record struct Sourced<T>(T Value, ValueSource Source);

/// <summary>A layer. Its full path is derived from <see cref="Name"/> and the parent chain.</summary>
public sealed record LayerRecord
{
    public required Guid Id { get; init; }
    public required string Name { get; init; }
    /// <summary>Null for a top-level layer.</summary>
    public Guid? ParentId { get; init; }
    /// <summary>ARGB.</summary>
    public int Color { get; init; } = unchecked((int)0xFF000000);
    /// <summary><see cref="Guid.Empty"/> = the default (continuous) linetype.</summary>
    public Guid LinetypeId { get; init; }
    /// <summary><see cref="Guid.Empty"/> = the default material.</summary>
    public Guid MaterialId { get; init; }
    public double PrintWidth { get; init; }
    public bool Visible { get; init; } = true;
    public bool Locked { get; init; }
}

/// <summary>A material or linetype. <see cref="ContentHash"/> covers its settings, not its name.</summary>
public sealed record TableRecord
{
    public required Guid Id { get; init; }
    public required string Name { get; init; }
    public ulong ContentHash { get; init; }
}

/// <summary>A block definition.</summary>
public sealed record BlockRecord
{
    public required Guid Id { get; init; }
    public required string Name { get; init; }

    /// <summary>
    /// Hash of the definition's own objects. A nested instance contributes only its placement (transform and
    /// attributes), never the nested definition's id, name or content. Which definition sits at which
    /// placement is in <see cref="Nested"/>, compared through the block map, so an inner edit or rename
    /// changes only the inner entry.
    /// </summary>
    public ulong ContentHash { get; init; }

    /// <summary>One entry per nested instance inside this definition (repeats allowed), in any order.</summary>
    public IReadOnlyList<NestedBlock> Nested { get; init; } = [];

    /// <summary>
    /// One entry per member object (nested instances included), in any order: its fingerprint (the hash it
    /// contributes to <see cref="ContentHash"/>, which leaves the layer out) and its layer. Compared as a
    /// multiset through the layer map, so a renamed layer changes nothing but a member moved to another does.
    /// </summary>
    public IReadOnlyList<BlockMember> Members { get; init; } = [];
}

/// <summary>A block definition's member: the hash of its geometry and attributes, and the layer it sits on.</summary>
public readonly record struct BlockMember(ulong Hash, Guid LayerId);

/// <summary>
/// A nested instance: the definition it places, and a hash of its placement (transform and attributes, the
/// same data it contributes to the parent's <see cref="BlockRecord.ContentHash"/>, on the snapshot's hash grid).
/// </summary>
public readonly record struct NestedBlock(Guid DefinitionId, ulong PlacementHash);

/// <summary>A group. Membership lives on the objects (<see cref="ObjectRecord.GroupIds"/>).</summary>
public sealed record GroupRecord
{
    public required Guid Id { get; init; }
    public string? Name { get; init; }
}

public enum ObjectKind
{
    Point, PointCloud, Curve, Surface, Brep, Extrusion, Mesh, SubD,
    InstanceReference, Annotation, Hatch, TextDot, Light, Other,
}

public static class ObjectKinds
{
    /// <summary>
    /// The kind family matching compares within: Extrusion, Surface and Brep are one family (the same solid is
    /// stored either way), so a converted object keeps its pair. Every other kind is its own family.
    /// </summary>
    public static ObjectKind Family(ObjectKind kind) => kind is ObjectKind.Extrusion or ObjectKind.Surface ? ObjectKind.Brep : kind;
}

/// <summary>One model-space object.</summary>
public sealed record ObjectRecord
{
    public required Guid Id { get; init; }
    public required ObjectKind Kind { get; init; }
    public required Guid LayerId { get; init; }
    public string? Name { get; init; }
    /// <summary>ARGB.</summary>
    public Sourced<int> Color { get; init; }
    public Sourced<Guid> Material { get; init; }
    public Sourced<Guid> Linetype { get; init; }
    public Sourced<double> PrintWidth { get; init; }
    public int DisplayOrder { get; init; }
    public IReadOnlyList<Guid> GroupIds { get; init; } = [];
    public IReadOnlyDictionary<string, string> UserText { get; init; } = new Dictionary<string, string>();
    /// <summary>Set for <see cref="ObjectKind.InstanceReference"/>.</summary>
    public Guid? BlockDefinitionId { get; init; }
    /// <summary>Set for <see cref="ObjectKind.InstanceReference"/>.</summary>
    public Xform? InstanceXform { get; init; }
    public GeometrySignature Geometry { get; init; } = new();
}

/// <summary>
/// Optional rejection hint. Equal keys do not establish geometric equality.
/// </summary>
public readonly record struct GeometryFastKey(ulong Key, BBox LooseBox, bool HasBox);

/// <summary>Position-free and placement measures of a geometry, computed lazily on demand.</summary>
public readonly record struct GeometryMeasures(
    double Length,
    double Area,
    double Volume,
    Vec3 Centroid,
    BBox BBox,
    bool Closed,
    int Faces,
    int BoundaryLoops,
    double BoundaryLength,
    int Components);

/// <summary>
/// The geometry fingerprint: a canonical hash (see <see cref="CanonicalHash"/>) plus position-free and
/// placement measures. Both the canonical hash and the expensive mass/topology measures can be deferred
/// via <see cref="Lazy"/> so unchanged objects need no mass properties.
/// The geometry itself stays with the adapter, which answers the ladder's questions through <see cref="IGeometryService"/>.
/// </summary>
public sealed record GeometrySignature
{
    private readonly Lazy<(ulong Hash, ulong Representation)>? lazyHash;
    private readonly Lazy<GeometryMeasures>? lazyMeasures;
    private readonly ulong hash;
    private readonly ulong representation;
    private readonly double length, area, volume, boundaryLength;
    private readonly Vec3 centroid;
    private readonly BBox bbox;
    private readonly bool closed;
    private readonly int faces, boundaryLoops, components;

    public GeometrySignature() { }

    // A record copy must let every subsequent init override the deferred value.
    private GeometrySignature(GeometrySignature source)
    {
        FastKey = source.FastKey;
        hash = source.Hash;
        representation = source.Representation;
        length = source.Length;
        area = source.Area;
        volume = source.Volume;
        centroid = source.Centroid;
        bbox = source.BBox;
        closed = source.Closed;
        faces = source.Faces;
        boundaryLoops = source.BoundaryLoops;
        boundaryLength = source.BoundaryLength;
        components = source.Components;
    }

    private GeometrySignature(
        GeometryFastKey? fastKey,
        Func<(ulong Hash, ulong Representation)> hashFactory,
        Func<GeometryMeasures> measuresFactory)
    {
        FastKey = fastKey;
        lazyHash = new Lazy<(ulong Hash, ulong Representation)>(hashFactory, LazyThreadSafetyMode.ExecutionAndPublication);
        lazyMeasures = new Lazy<GeometryMeasures>(measuresFactory, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <summary>
    /// Creates a lazy signature whose canonical hash/representation and mass/topology measures are computed
    /// at most once, on first access (thread-safe).
    /// </summary>
    public static GeometrySignature Lazy(
        GeometryFastKey? fastKey,
        Func<(ulong Hash, ulong Representation)> hashFactory,
        Func<GeometryMeasures> measuresFactory) =>
        new(fastKey, hashFactory, measuresFactory);

    /// <summary>Optional non-authoritative prefilter.</summary>
    public GeometryFastKey? FastKey { get; init; }

    /// <summary>True when canonical hash has already been computed (or was supplied eagerly): for tests.</summary>
    public bool HasComputedHash => lazyHash is null || lazyHash.IsValueCreated;

    /// <summary>True when mass/topology measures have already been computed (or were supplied eagerly): for tests.</summary>
    public bool HasComputedMeasures => lazyMeasures is null || lazyMeasures.IsValueCreated;

    /// <summary>Forces computation of <see cref="Hash"/> and <see cref="Representation"/> if deferred.</summary>
    public void EnsureHash()
    {
        if (lazyHash is not null) _ = lazyHash.Value;
    }

    /// <summary>Forces computation of mass/topology measures if deferred.</summary>
    public void EnsureMeasures()
    {
        if (lazyMeasures is not null) _ = lazyMeasures.Value;
    }

    /// <summary>Shape identity only: the same shape hashes equal however it is represented. Matching pass 3 uses it.</summary>
    public ulong Hash
    {
        get => lazyHash is not null ? lazyHash.Value.Hash : hash;
        init => hash = value;
    }

    /// <summary>
    /// How the shape is represented, not the shape: e.g. a curve's type and its domain relative to its length.
    /// Equal <see cref="Hash"/> with a different representation is listed as Data-only, never a change. 0 = none.
    /// </summary>
    public ulong Representation
    {
        get => lazyHash is not null ? lazyHash.Value.Representation : representation;
        init => representation = value;
    }

    public double Length
    {
        get => lazyMeasures is not null ? lazyMeasures.Value.Length : length;
        init => length = value;
    }

    public double Area
    {
        get => lazyMeasures is not null ? lazyMeasures.Value.Area : area;
        init => area = value;
    }

    public double Volume
    {
        get => lazyMeasures is not null ? lazyMeasures.Value.Volume : volume;
        init => volume = value;
    }

    public Vec3 Centroid
    {
        get => lazyMeasures is not null ? lazyMeasures.Value.Centroid : centroid;
        init => centroid = value;
    }

    public BBox BBox
    {
        get => lazyMeasures is not null ? lazyMeasures.Value.BBox : bbox;
        init => bbox = value;
    }

    // The topology summary, position-free and measured once: the adapter's same-shape gate, matching pass 4 and
    // ladder step 5 all compare it. Zero and false for points, text and other types without topology.

    /// <summary>A closed curve or mesh, or a solid Brep, extrusion or SubD.</summary>
    public bool Closed
    {
        get => lazyMeasures is not null ? lazyMeasures.Value.Closed : closed;
        init => closed = value;
    }

    /// <summary>Faces of a Brep (an extrusion as its Brep), mesh or SubD.</summary>
    public int Faces
    {
        get => lazyMeasures is not null ? lazyMeasures.Value.Faces : faces;
        init => faces = value;
    }

    /// <summary>Boundary loops: the naked edges joined into closed or open runs.</summary>
    public int BoundaryLoops
    {
        get => lazyMeasures is not null ? lazyMeasures.Value.BoundaryLoops : boundaryLoops;
        init => boundaryLoops = value;
    }

    /// <summary>Total length of the naked edges.</summary>
    public double BoundaryLength
    {
        get => lazyMeasures is not null ? lazyMeasures.Value.BoundaryLength : boundaryLength;
        init => boundaryLength = value;
    }

    /// <summary>Disconnected pieces of a mesh; 0 for other types.</summary>
    public int Components
    {
        get => lazyMeasures is not null ? lazyMeasures.Value.Components : components;
        init => components = value;
    }

    public bool Equals(GeometrySignature? other) =>
        other is not null &&
        Hash == other.Hash &&
        Representation == other.Representation &&
        Length.Equals(other.Length) &&
        Area.Equals(other.Area) &&
        Volume.Equals(other.Volume) &&
        Centroid.Equals(other.Centroid) &&
        BBox.Equals(other.BBox) &&
        Closed == other.Closed &&
        Faces == other.Faces &&
        BoundaryLoops == other.BoundaryLoops &&
        BoundaryLength.Equals(other.BoundaryLength) &&
        Components == other.Components;

    public override int GetHashCode()
    {
        var hc = new HashCode();
        hc.Add(Hash);
        hc.Add(Representation);
        hc.Add(Length);
        hc.Add(Area);
        hc.Add(Volume);
        hc.Add(Centroid);
        hc.Add(BBox);
        hc.Add(Closed);
        hc.Add(Faces);
        hc.Add(BoundaryLoops);
        hc.Add(BoundaryLength);
        hc.Add(Components);
        return hc.ToHashCode();
    }
}

/// <summary>What a member's reference resolved to (round 5): a table entry, a special index, or nothing.</summary>
public enum MemberRefKind
{
    /// <summary>An entry of the model's table: by id (compared through a table map), or by <see cref="MemberRef.Key"/>.</summary>
    Entry,
    /// <summary>A negative or special index (a built-in hatch pattern, a system linetype, the default material…): itself.</summary>
    Special,
    /// <summary>An index that resolves to nothing: it can't be verified.</summary>
    Unresolved,
}

/// <summary>
/// A reference a block member makes, resolved (round 5): an entry by id or by a key (a name, a content key), a special
/// index as itself, or unresolved. Never a shared placeholder: two different references never resolve alike.
/// </summary>
public readonly record struct MemberRef(MemberRefKind Kind, Guid Id = default, int Index = 0, string? Key = null)
{
    public static MemberRef Entry(Guid id) => new(MemberRefKind.Entry, Id: id);
    public static MemberRef Keyed(string key) => new(MemberRefKind.Entry, Key: key);
    public static MemberRef Special(int index) => new(MemberRefKind.Special, Index: index);
    public static MemberRef Unresolved(int index) => new(MemberRefKind.Unresolved, Index: index);
}

/// <summary>
/// A block definition's member as a tally compares it across grids or units (rounds 4 and 5): its full content, as
/// opennurbs serialises it and normalised, with every index-valued reference set aside (layer, material, linetype,
/// groups, a hatch's pattern), and those references resolved: table entries by id, compared through the tally's table
/// maps (id, path, name, provenance); a nested definition by id, through the block map; a dimension style and a font by
/// name, a hatch pattern by its content key; a special index as itself. Two members are the same only when all of it is,
/// and an unresolved reference is never the same as anything.
/// </summary>
public sealed record DefinitionMember(string Content, MemberRef Layer, MemberRef Material, MemberRef Linetype, IReadOnlyList<MemberRef> Groups,
    Guid? Nested, MemberRef? Style, MemberRef? Pattern, MemberRef? Font = null);
