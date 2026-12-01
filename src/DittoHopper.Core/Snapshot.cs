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
/// The geometry fingerprint: a canonical hash (see <see cref="CanonicalHash"/>) plus position-free and
/// placement measures. The geometry itself stays with the adapter, which answers the ladder's questions
/// through <see cref="IGeometryService"/>.
/// </summary>
public sealed record GeometrySignature
{
    /// <summary>Shape identity only: the same shape hashes equal however it is represented. Matching pass 3 uses it.</summary>
    public ulong Hash { get; init; }

    /// <summary>
    /// How the shape is represented, not the shape: e.g. a curve's type and its domain relative to its length.
    /// Equal <see cref="Hash"/> with a different representation is listed as Data-only, never a change. 0 = none.
    /// </summary>
    public ulong Representation { get; init; }

    public double Length { get; init; }
    public double Area { get; init; }
    public double Volume { get; init; }
    public Vec3 Centroid { get; init; }
    public BBox BBox { get; init; }

    // The topology summary, position-free and measured once: the adapter's same-shape gate, matching pass 4 and
    // ladder step 5 all compare it. Zero and false for points, text and other types without topology.

    /// <summary>A closed curve or mesh, or a solid Brep, extrusion or SubD.</summary>
    public bool Closed { get; init; }
    /// <summary>Faces of a Brep (an extrusion as its Brep), mesh or SubD.</summary>
    public int Faces { get; init; }
    /// <summary>Boundary loops: the naked edges joined into closed or open runs.</summary>
    public int BoundaryLoops { get; init; }
    /// <summary>Total length of the naked edges.</summary>
    public double BoundaryLength { get; init; }
    /// <summary>Disconnected pieces of a mesh; 0 for other types.</summary>
    public int Components { get; init; }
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
