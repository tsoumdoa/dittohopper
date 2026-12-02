using DittoHopper.Core;
using Rhino.DocObjects;
using Rhino.Geometry;
using RhinoDoc = Rhino.RhinoDoc;

namespace DittoHopper.Rhino;

/// <summary>
/// Where a <see cref="Model"/> came from: a file at a version, or a live document at a change count. Write Model uses
/// these for the loop rule (a target read upstream) and for staleness (a live document that has changed since).
/// </summary>
public sealed record ModelOrigin
{
    /// <summary>The file's full path; null for a live document.</summary>
    public string? Path { get; init; }

    /// <summary>The file's version when it was read.</summary>
    public FileVersion? Version { get; init; }

    /// <summary>The live document's runtime serial number; null for a file.</summary>
    public uint? Document { get; init; }

    /// <summary>The live document's <see cref="DocumentChanges.Count"/> when it was copied.</summary>
    public long? ChangeCount { get; init; }

    /// <summary>
    /// The live document as it was captured, whole: carried through every Model derived from it (Filter Model shares its
    /// sources), so the commit-time live check compares the document with this, not with a filtered part of it.
    /// </summary>
    internal Model? Captured { get; set; }

    public static ModelOrigin File(string path, FileVersion? version) => new() { Path = path, Version = version };

    public static ModelOrigin Live(RhinoDoc doc, long count) => new() { Document = doc.RuntimeSerialNumber, ChangeCount = count, Path = doc.Path is { Length: > 0 } p ? PathIdentity.Canonical(p) : null };

    /// <summary>A live document's origin whose document has changed or closed since: what it holds is out of date.</summary>
    public bool OutOfDate =>
        Document is uint sn && (DocumentChanges.IsClosed(sn) || RhinoDoc.FromRuntimeSerialNumber(sn) is not { } doc || DocumentChanges.Count(doc) != ChangeCount);
}

/// <summary>Units and tolerances, and the current layer when known (a document has one; a file read here doesn't).</summary>
public sealed record ModelSettings(global::Rhino.UnitSystem Units, double AbsoluteTolerance, double AngleTolerance, double RelativeTolerance)
{
    public Guid? CurrentLayer { get; init; }
}

/// <summary>
/// One object of a <see cref="Model"/>: its id, geometry and attributes, frozen once in a Model: nothing can change them
/// afterwards. The geometry and attributes are private: the public constructor takes copies of what it is given, and
/// <see cref="Geometry"/> and <see cref="Attributes"/> hand out copies, so no caller can change an entry after it is
/// hashed. A Model made by copy-on-write shares every entry it doesn't replace, and the entry caches what the snapshot
/// derives from it, so such a Model hashes only the entries it changed.
/// </summary>
public sealed class ObjectEntry
{
    /// <summary>An entry of copies of <paramref name="geometry"/> and <paramref name="attributes"/>: the caller keeps its own.</summary>
    public ObjectEntry(Guid id, GeometryBase geometry, ObjectAttributes attributes) : this(id, geometry.Duplicate(), attributes.Duplicate(), owned: true) { }

    /// <summary>An entry that takes ownership of <paramref name="geometry"/> and <paramref name="attributes"/>: copies nobody else holds.</summary>
    internal ObjectEntry(Guid id, GeometryBase geometry, ObjectAttributes attributes, bool owned)
    {
        _ = owned;
        Id = id;
        Shared = geometry;
        SharedAttributes = attributes;
    }

    public Guid Id { get; }

    /// <summary>A copy of the geometry, the caller's to change.</summary>
    public GeometryBase Geometry => Shared.Duplicate();

    /// <summary>A copy of the attributes, the caller's to change. Table references are indices into the Model's tables.</summary>
    public ObjectAttributes Attributes => SharedAttributes.Duplicate();

    /// <summary>The entry's own geometry, shared by every Model holding the entry: never change it.</summary>
    internal GeometryBase Shared { get; }

    /// <summary>The entry's own attributes: never change them.</summary>
    internal ObjectAttributes SharedAttributes { get; }

    private readonly object gate = new();
    private (double Grid, double Tolerance, string Names, GeometryBase Owned, GeometrySignature Signature)? snapshot;
    private (double Grid, string Names, ulong Hash)? memberHash;

    private GeometryBase? copy;

    /// <summary>
    /// The entry's private copy of its geometry (a bare surface as the one-face Brep a document stores it as): what every
    /// snapshot, diff, tally and drawing of a Model holding the entry reads and measures, as a top-level object or a block
    /// member, never <see cref="Shared"/>. Made once and kept with the entry, so the Models sharing the entry (a split's
    /// parts, a filter, a merge, results held downstream) share one copy; released with the entry, by the garbage
    /// collector, never disposed by a snapshot.
    /// </summary>
    internal GeometryBase Copy
    {
        get
        {
            lock (gate) return copy ??= SnapshotReader.Owned(Shared);
        }
    }

    /// <summary>How many times this entry's snapshot record was computed: for tests of the caching.</summary>
    internal int SnapshotRuns { get; private set; }

    /// <summary>
    /// The snapshot's geometry (the entry's private <see cref="Copy"/>) and its
    /// signature, cached per hash grid and the table names its hash uses (<see cref="GeometryHasher.NamesKey"/>: none for
    /// most geometry, so a filtered or merged Model reuses the record). Never the entry's own geometry: measuring it (a
    /// mesh's closed flag, a Brep's boxes) caches derived values that a write would carry, and reading a Model must never
    /// change it (Sol's second review of PR #16). The diff, the tally and the drawing all query this copy.
    /// <para>
    /// Threads (Sol's fourth review): the copy is measured only under the entry's lock, here and in
    /// <see cref="MemberHash"/>, so two snapshots built at once (a whole and a filter, say) never measure it together; the
    /// lock is per entry, so a snapshot's parallel build stays parallel across entries. After that it is only read: by
    /// the diff's geometry ladder, which runs pairs in parallel but, matching being one to one, reads each object's copy
    /// from one pair on that pair's thread (a part sharing the whole's entry reads the same copy on both sides of one
    /// pair, still one thread); and by the diff, the tally and the preview, which run on Grasshopper's and Rhino's UI
    /// thread, one at a time. So no two threads read one copy at once.
    /// </para>
    /// </summary>
    internal (GeometryBase Owned, GeometrySignature Signature) Snapshot(double grid, double tolerance, HashNames names)
    {
        string namesKey = GeometryHasher.NamesKey(Shared, names);
        lock (gate)
        {
            if (snapshot is { } s && s.Grid == grid && s.Tolerance == tolerance && s.Names == namesKey) return (s.Owned, s.Signature);
            var owned = Copy;
            var signature = GeometryHasher.Signature(owned, GeometryHasher.Hash(owned, grid, names), tolerance);
            snapshot = (grid, tolerance, namesKey, owned, signature);
            SnapshotRuns++;
            return (owned, signature);
        }
    }

    /// <summary>A block member's geometry hash, cached like <see cref="Snapshot"/>, and computed under the same lock.</summary>
    internal ulong MemberHash(double grid, string namesKey, Func<ulong> compute)
    {
        lock (gate)
        {
            if (memberHash is { } m && m.Grid == grid && m.Names == namesKey) return m.Hash;
            ulong h = compute();
            memberHash = (grid, namesKey, h);
            return h;
        }
    }

}

/// <summary>
/// A block definition and its members. A linked definition (<see cref="SourceArchive"/>) keeps its name, not its content.
/// <see cref="Definition"/> is a private copy of the definition as read (its user text and other data), for the writer
/// to carry and to check that it carried; null when it was made in code.
/// </summary>
internal sealed record BlockEntry(Guid Id, string Name, string Description, string Url, string UrlDescription, string? SourceArchive,
    IReadOnlyList<ObjectEntry> Members)
{
    public bool Linked => !string.IsNullOrEmpty(SourceArchive);

    /// <summary>The definition's user text, carried by the writer.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> UserText { get; init; } = [];

    /// <summary>A private copy of the definition as read; null when it was made in code.</summary>
    public InstanceDefinitionGeometry? Definition { get; init; }
}

/// <summary>
/// Old id → new id for each table and the objects of one model that went into another (a Merge's input into the merged
/// Model): every id, kept ones included, so a tally can tell which object of the merge each input object is.
/// </summary>
internal sealed class IdMap
{
    public Dictionary<Guid, Guid> Objects { get; } = [];
    public Dictionary<Guid, Guid> Layers { get; } = [];
    public Dictionary<Guid, Guid> Blocks { get; } = [];
    public Dictionary<Guid, Guid> Materials { get; } = [];
    public Dictionary<Guid, Guid> Linetypes { get; } = [];
    public Dictionary<Guid, Guid> Groups { get; } = [];
}

/// <summary>One input of a Merge, with the ids its entries have in the merged Model.</summary>
internal sealed record MergeInput(Model Input, IdMap Map, string How);

/// <summary>
/// Where a Model's identities come from (v3b review: provenance decides a tally). A Split part, and any Model filtered
/// from one, is a part of <see cref="SplitOf"/>: its ids are the whole's. A merged Model, and any Model filtered from it,
/// records each input and the id every input entry has in it. In memory only: a Model read from a file has none, and a
/// tally of it falls back to matching.
/// </summary>
internal sealed record ModelLineage
{
    public Model? SplitOf { get; init; }
    public IReadOnlyList<MergeInput> MergedFrom { get; init; } = [];
}

/// <summary>
/// A whole .3dm in memory, immutable: objects (geometry and attributes, user text included), layers, block definitions,
/// materials, linetypes, dimension styles, groups, hatch patterns, document user text, units and tolerances; the tables
/// DittoHopper never edits carried from its one base source (<see cref="Carried"/>), with what couldn't be carried listed
/// in <see cref="Losses"/>; and where it came from (<see cref="Sources"/>).
/// <para>
/// Table references in attributes and layers are indices, as in a .3dm, into the Model's tables by each entry's own
/// <c>Index</c> (the base source's numbering; a filtered Model keeps the numbers of the entries it keeps). Write Model
/// renumbers them in the file it builds. Every entry is frozen: change one through <see cref="Edit"/>, which shares every
/// entry it doesn't replace. The snapshot the diff needs is derived once, lazily, and shares per-entry records with the
/// parent Model. A Model never holds a <c>File3dm</c> open.
/// </para>
/// </summary>
public sealed class Model
{
    internal Model(ModelBuilder b)
    {
        Name = b.Name;
        Label = b.Label;
        Sources = [.. b.Sources];
        Settings = b.Settings;
        Layers = [.. b.Layers];
        Materials = [.. b.Materials];
        Linetypes = [.. b.Linetypes];
        DimStyles = [.. b.DimStyles];
        Groups = [.. b.Groups];
        HatchPatterns = [.. b.HatchPatterns];
        if (b.HatchIndices.Count != b.HatchPatterns.Count)
            throw new InvalidOperationException($"A Model needs one index per hatch pattern ({b.HatchPatterns.Count} patterns, {b.HatchIndices.Count} indices).");
        HatchPatternIndices = [.. b.HatchIndices];
        Lineage = b.Lineage;
        Blocks = [.. b.Blocks];
        DocumentText = [.. b.DocumentText];
        Objects = [.. b.Objects];
        Carried = b.Carried;
        Report = [.. b.Report];
        Skipped = [.. b.Skipped];
        snapshot = new Lazy<RhinoSnapshot>(() => ModelSnapshots.Of(this));
        foreach (int v in ModelWriter.Versions) built[v] = new Lazy<ModelFingerprint.Built>(() => ModelFingerprint.Of(this, v));
    }

    private readonly Lazy<RhinoSnapshot> snapshot;
    private readonly Dictionary<int, Lazy<ModelFingerprint.Built>> built = [];

    /// <summary>{Name}: the file name without extension for a file, the document's name, or empty.</summary>
    public string Name { get; }

    /// <summary>What a diff calls it: "tower.3dm", "tower.3dm (last saved)", the document's name.</summary>
    public string Label { get; }

    public IReadOnlyList<ModelOrigin> Sources { get; }
    public ModelSettings Settings { get; }
    // The table entries are Rhino objects anyone could change, so they stay internal: frozen once in a Model, shared by
    // every Model made from it, and handed to no caller outside DittoHopper. Their names and counts are public.
    internal IReadOnlyList<Layer> Layers { get; }
    internal IReadOnlyList<Material> Materials { get; }
    internal IReadOnlyList<Linetype> Linetypes { get; }
    internal IReadOnlyList<DimensionStyle> DimStyles { get; }
    internal IReadOnlyList<Group> Groups { get; }
    internal IReadOnlyList<HatchPattern> HatchPatterns { get; }

    /// <summary>
    /// Each hatch pattern's index, the one a hatch's <c>PatternIndex</c> refers to (v3b review, item 4): a pattern read
    /// from a file reports <c>Index</c> -1, so the index is its place in the file's table; a document's is its own (a
    /// deleted pattern leaves a gap). The snapshot, the writer and Merge use this, never <c>HatchPattern.Index</c>.
    /// </summary>
    internal IReadOnlyList<int> HatchPatternIndices { get; }

    /// <summary>Where this Model's identities come from: a Split's whole, a Merge's inputs; null for one read or made otherwise.</summary>
    internal ModelLineage? Lineage { get; }

    /// <summary>Every layer's full path, in table order.</summary>
    public IReadOnlyList<string> LayerPaths => [.. DiffRun.LayerPaths(Snapshot.Model).Values];

    /// <summary>The block definitions' names.</summary>
    public IReadOnlyList<string> BlockNames => [.. Blocks.Select(b => b.Name)];
    internal IReadOnlyList<BlockEntry> Blocks { get; }
    public IReadOnlyList<KeyValuePair<string, string>> DocumentText { get; }
    public IReadOnlyList<ObjectEntry> Objects { get; }

    /// <summary>Opaque copies of the base source's other tables, written back unchanged.</summary>
    public CarriedTables Carried { get; }

    /// <summary>Notes from the components that made this Model (merge and split notes, from v3b), shown by Write Model.</summary>
    public IReadOnlyList<string> Report { get; }

    /// <summary>What was left out when it was read (worksession references, objects without geometry).</summary>
    public IReadOnlyList<string> Skipped { get; }

    /// <summary>What a write of this Model (version 8) can't carry: warnings Write Model shows on each file it affects.</summary>
    public IReadOnlyList<string> Losses => LossesFor(8);

    /// <summary>What a write of this Model in <paramref name="version"/> can't carry.</summary>
    public IReadOnlyList<string> LossesFor(int version) => Built(version).Losses;

    /// <summary>
    /// The exact fingerprint of the file a write of this Model in <paramref name="version"/> puts on disk, as read back:
    /// Write Model skips a file only when the file on disk, read as it is, has this fingerprint.
    /// </summary>
    public Fingerprint FingerprintFor(int version) => Built(version).Fingerprint;

    private ModelFingerprint.Built Built(int version) =>
        built.TryGetValue(version, out var b) ? b.Value : throw new ArgumentOutOfRangeException(nameof(version), $"Version must be 8 or 7, not {version}.");

    /// <summary>The snapshot the diff core takes: derived once, lazily, and shared, so never dispose it.</summary>
    public RhinoSnapshot Snapshot => snapshot.Value;

    /// <summary>Whether the snapshot was derived yet: for tests that something didn't need it.</summary>
    internal bool HasSnapshot => snapshot.IsValueCreated;

    /// <summary>The exact content fingerprint (<see cref="ModelFingerprint"/>): equal fingerprints mean nothing to write.</summary>
    public Fingerprint Fingerprint => FingerprintFor(8);

    /// <summary>The live document this Model is a copy of, when it is one.</summary>
    public ModelOrigin? LiveSource => Sources.FirstOrDefault(s => s.Document is not null);

    /// <summary>The files this Model was read from, through every component: the loop rule's provenance.</summary>
    public IEnumerable<string> SourceFiles => Sources.Select(s => s.Path).OfType<string>();

    /// <summary>A live document's Model whose document has changed since: Write Model waits for the next solution.</summary>
    public bool OutOfDate => Sources.Any(s => s.OutOfDate);

    /// <summary>Copy-on-write: a builder sharing every entry with this Model. Internal: only DittoHopper's components edit Models.</summary>
    internal ModelBuilder Edit() => new(this);

    public override string ToString() =>
        $"{(Label.Length > 0 ? Label : "(unnamed)")} · {Describe.Plural(Objects.Count, "object")} · {Describe.Plural(Layers.Count, "layer")} · {Settings.Units}";
}

/// <summary>
/// Builds a <see cref="Model"/>. From <see cref="Model.Edit"/> it starts with every entry of the input, shared; replace
/// only what changes, with entries made from copies (<see cref="ObjectEntry"/>'s public constructor copies). The input
/// Model is untouched. Internal: it holds the shared table entries.
/// </summary>
internal sealed class ModelBuilder
{
    internal ModelBuilder() { }

    internal ModelBuilder(Model m)
    {
        Name = m.Name;
        Label = m.Label;
        Sources.AddRange(m.Sources);
        Settings = m.Settings;
        Layers.AddRange(m.Layers);
        Materials.AddRange(m.Materials);
        Linetypes.AddRange(m.Linetypes);
        DimStyles.AddRange(m.DimStyles);
        Groups.AddRange(m.Groups);
        HatchPatterns.AddRange(m.HatchPatterns);
        HatchIndices.AddRange(m.HatchPatternIndices);
        Lineage = m.Lineage;
        Blocks.AddRange(m.Blocks);
        DocumentText.AddRange(m.DocumentText);
        Objects.AddRange(m.Objects);
        Carried = m.Carried;
        Report.AddRange(m.Report);
        Skipped.AddRange(m.Skipped);
    }

    public string Name { get; set; } = "";
    public string Label { get; set; } = "";
    public List<ModelOrigin> Sources { get; } = [];
    public ModelSettings Settings { get; set; } = new(global::Rhino.UnitSystem.Millimeters, 0.01, Math.PI / 180, 0.01);
    public List<Layer> Layers { get; } = [];
    public List<Material> Materials { get; } = [];
    public List<Linetype> Linetypes { get; } = [];
    public List<DimensionStyle> DimStyles { get; } = [];
    public List<Group> Groups { get; } = [];
    public List<HatchPattern> HatchPatterns { get; } = [];
    /// <summary>Each pattern's index (<see cref="Model.HatchPatternIndices"/>), one per pattern.</summary>
    public List<int> HatchIndices { get; } = [];
    public ModelLineage? Lineage { get; set; }
    public List<BlockEntry> Blocks { get; } = [];
    public List<KeyValuePair<string, string>> DocumentText { get; } = [];
    public List<ObjectEntry> Objects { get; } = [];
    public CarriedTables Carried { get; set; } = CarriedTables.Empty;
    public List<string> Report { get; } = [];
    public List<string> Skipped { get; } = [];

    public Model Build() => new(this);
}
