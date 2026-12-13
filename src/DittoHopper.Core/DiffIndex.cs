namespace DittoHopper.Core;

/// <summary>
/// One diff with the two snapshot models it came from, so the shells can look up records, layer paths and how each
/// object fared. Immutable; lookups are built once, on first use. The Rhino adapter's DiffRun adds the geometry.
/// </summary>
public class DiffIndex
{
    private readonly Lazy<Index> index;

    public DiffIndex(DiffResult result, ModelSnapshot a, ModelSnapshot b)
    {
        Result = result;
        ModelA = a;
        ModelB = b;
        index = new Lazy<Index>(() => new Index(this));
    }

    public DiffResult Result { get; }
    public ModelSnapshot ModelA { get; }
    public ModelSnapshot ModelB { get; }

    public ObjectRecord? ObjectA(Guid id) => index.Value.ObjectsA.GetValueOrDefault(id);
    public ObjectRecord? ObjectB(Guid id) => index.Value.ObjectsB.GetValueOrDefault(id);

    /// <summary>Full path of an A object's layer.</summary>
    public string? LayerOfA(Guid id) => ObjectA(id) is { } o ? index.Value.LayersA.GetValueOrDefault(o.LayerId) : null;

    /// <summary>Full path of a B object's layer.</summary>
    public string? LayerOfB(Guid id) => ObjectB(id) is { } o ? index.Value.LayersB.GetValueOrDefault(o.LayerId) : null;

    /// <summary>Full layer paths by layer id.</summary>
    public IReadOnlyDictionary<Guid, string> LayerPathsA => index.Value.LayersA;
    public IReadOnlyDictionary<Guid, string> LayerPathsB => index.Value.LayersB;

    /// <summary>The match an A object is part of.</summary>
    public Match? MatchOfA(Guid a) => index.Value.Matches.GetValueOrDefault(a);

    /// <summary>The geometry ladder's verdict for a pair whose geometry hash differed.</summary>
    public GeometryChange? GeometryOf(ObjectPair pair) =>
        pair.A is Guid a && index.Value.Geometry.TryGetValue(a, out var g) && g.B == pair.B ? g : null;

    /// <summary>Every change set an object pair is in, in result order.</summary>
    public IReadOnlyList<ChangeSet> SetsOf(ObjectPair pair) => index.Value.SetsOf.TryGetValue(pair, out var sets) ? sets : [];

    /// <summary>Objects in A: matched or removed.</summary>
    public int ObjectsInA => Describe.ObjectsInA(Result);

    public IReadOnlyList<Guid> Added => index.Value.Added;
    public IReadOnlyList<Guid> Removed => index.Value.Removed;
    /// <summary>Modified pairs, each once, in change-set order. A pairing to review is not a modification.</summary>
    public IReadOnlyList<ObjectPair> Modified => index.Value.Modified;

    /// <summary>
    /// B objects that look different only because a table entry they take their appearance from changed: a layer's
    /// colour paints the objects whose colour is ByLayer, not those with their own; a rename or reparent paints
    /// everything on the layer and its sublayers; a block, material or linetype edit paints its users.
    /// </summary>
    public IReadOnlySet<Guid> ChangedThroughTables => index.Value.ThroughTables;

    /// <summary>
    /// The objects a table event is about, to highlight, zoom to and select: the users of the entry in B, or in A when it
    /// is gone from B (the objects on a layer, and its sublayers for a rename or reparent; a block's instances; a
    /// group's members; a material's or linetype's users), each with its other side when matched, then those whose
    /// own change it caused.
    /// Membership only: which of them look different is <see cref="ChangedThroughTables"/>, so a group rename, say,
    /// reaches its members without painting them as changed.
    /// </summary>
    public IReadOnlyList<ObjectPair> ObjectsOf(TableEvent e)
    {
        var ix = index.Value;
        var result = new List<ObjectPair>();
        var seen = new HashSet<ObjectPair>();
        void AddB(IReadOnlyList<ObjectRecord> objs)
        {
            for (int i = 0; i < objs.Count; i++)
            {
                var id = objs[i].Id;
                var pair = new ObjectPair(ix.MatchesB.GetValueOrDefault(id)?.A, id);
                if (seen.Add(pair)) result.Add(pair);
            }
        }
        void AddA(IReadOnlyList<ObjectRecord> objs)
        {
            for (int i = 0; i < objs.Count; i++)
            {
                var id = objs[i].Id;
                var pair = new ObjectPair(id, ix.Matches.GetValueOrDefault(id)?.B);
                if (seen.Add(pair)) result.Add(pair);
            }
        }
        void AddTable(SideIndex side, IReadOnlyDictionary<Guid, string> paths, Guid id, bool isB)
        {
            if (e.Table == TableKind.Layer && e.Kind is TableEventKind.Renamed or TableEventKind.Reparented)
            {
                var objs = side.UsersInLayerSubtree(paths, paths.GetValueOrDefault(id));
                if (isB) AddB(objs); else AddA(objs);
                return;
            }
            var list = side.Users(e.Table, id);
            if (isB) AddB(list); else AddA(list);
        }

        if (e.B is Guid b) AddTable(ix.SideB, ix.LayersB, b, isB: true);
        for (int i = 0; i < e.Shares.Count; i++) AddTable(ix.SideB, ix.LayersB, e.Shares[i].B, isB: true);
        // A's users only when the entry is gone from B (a deleted layer or group): otherwise B's are the ones to see.
        if (e.A is Guid a && e.B is null && e.Shares.Count == 0) AddTable(ix.SideA, ix.LayersA, a, isB: false);
        if (ix.SetsByRootCause.TryGetValue(e.Id, out var causedSets))
        {
            for (int i = 0; i < causedSets.Count; i++)
            {
                var objs = causedSets[i].Objects;
                for (int j = 0; j < objs.Count; j++)
                    if (seen.Add(objs[j])) result.Add(objs[j]);
            }
        }
        return result;
    }

    internal IReadOnlyList<ObjectRecord> UsersA(TableKind table, Guid id) => index.Value.SideA.Users(table, id);
    internal IReadOnlyList<ObjectRecord> UsersB(TableKind table, Guid id) => index.Value.SideB.Users(table, id);

    /// <summary>Multiplies B's lengths into A's units (1 when they agree or can't be converted).</summary>
    public double BToA => Units.MetersPer(ModelB.Info.Units) is double f && Units.MetersPer(ModelA.Info.Units) is double t ? f / t : 1;

    /// <summary>The layers a change set's objects sit on: B's, or A's for objects only in A.</summary>
    public IEnumerable<string> LayersOf(ChangeSet set) =>
        set.Objects.Select(p => p.B is Guid b ? LayerOfB(b) : p.A is Guid a ? LayerOfA(a) : null).OfType<string>();

    public override string ToString() => Describe.Report(Result, LayersOf);

    /// <summary>
    /// True when the object takes its material or linetype from <paramref name="id"/>: its own value, or its layer's
    /// when it uses the layer's.
    /// </summary>
    public static bool Uses(ModelSnapshot model, ObjectRecord o, Sourced<Guid> value, Func<LayerRecord, Guid> fromLayer, Guid id) =>
        value.Source switch
        {
            ValueSource.ByObject => value.Value == id,
            ValueSource.ByLayer => model.Layers.FirstOrDefault(l => l.Id == o.LayerId) is { } layer && fromLayer(layer) == id,
            _ => false,
        };

    /// <summary>The path itself or a sublayer of it.</summary>
    public static bool IsUnder(string? path, string? parent) =>
        path is not null && parent is not null &&
        (string.Equals(path, parent, StringComparison.OrdinalIgnoreCase)
         || (path.Length >= parent.Length + 2
             && path.StartsWith(parent, StringComparison.OrdinalIgnoreCase)
             && path[parent.Length] == ':' && path[parent.Length + 1] == ':'));

    /// <summary>Full layer paths from a snapshot's layer table.</summary>
    public static Dictionary<Guid, string> LayerPaths(ModelSnapshot model)
    {
        var byId = new Dictionary<Guid, LayerRecord>(model.Layers.Count);
        for (int i = 0; i < model.Layers.Count; i++) byId.TryAdd(model.Layers[i].Id, model.Layers[i]);
        var paths = new Dictionary<Guid, string>(byId.Count);
        foreach (var layer in byId.Values)
        {
            var names = new List<string>();
            var seen = new HashSet<Guid>();
            for (var l = layer; l is not null && seen.Add(l.Id); l = l.ParentId is Guid p ? byId.GetValueOrDefault(p) : null)
                names.Add(l.Name);
            names.Reverse();
            paths[layer.Id] = string.Join("::", names);
        }
        return paths;
    }

    internal sealed class LayerBucket
    {
        public readonly List<ObjectRecord> Objects = [];
        public readonly List<int> Indices = [];
    }

    internal sealed class SideIndex
    {
        private readonly ModelSnapshot model;
        private readonly Lazy<Dictionary<Guid, LayerRecord>> layersById;
        private readonly Lazy<Dictionary<Guid, LayerBucket>> onLayer;
        private readonly Lazy<Dictionary<Guid, List<ObjectRecord>>> byBlock;
        private readonly Lazy<Dictionary<Guid, List<ObjectRecord>>> byGroup;
        private readonly Lazy<Dictionary<Guid, List<ObjectRecord>>> byMaterial;
        private readonly Lazy<Dictionary<Guid, List<ObjectRecord>>> byLinetype;

        public SideIndex(ModelSnapshot model)
        {
            this.model = model;
            layersById = new(BuildLayers, LazyThreadSafetyMode.ExecutionAndPublication);
            onLayer = new(BuildOnLayer, LazyThreadSafetyMode.ExecutionAndPublication);
            byBlock = new(BuildByBlock, LazyThreadSafetyMode.ExecutionAndPublication);
            byGroup = new(BuildByGroup, LazyThreadSafetyMode.ExecutionAndPublication);
            byMaterial = new(BuildByMaterial, LazyThreadSafetyMode.ExecutionAndPublication);
            byLinetype = new(BuildByLinetype, LazyThreadSafetyMode.ExecutionAndPublication);
        }

        public Dictionary<Guid, LayerBucket> OnLayer => onLayer.Value;

        private Dictionary<Guid, LayerRecord> BuildLayers()
        {
            var dict = new Dictionary<Guid, LayerRecord>(model.Layers.Count);
            for (int i = 0; i < model.Layers.Count; i++) dict.TryAdd(model.Layers[i].Id, model.Layers[i]);
            return dict;
        }

        private Dictionary<Guid, LayerBucket> BuildOnLayer()
        {
            var map = new Dictionary<Guid, LayerBucket>();
            var objects = model.Objects;
            for (int i = 0; i < objects.Count; i++)
            {
                var o = objects[i];
                if (!map.TryGetValue(o.LayerId, out var bucket)) map[o.LayerId] = bucket = new LayerBucket();
                bucket.Objects.Add(o);
                bucket.Indices.Add(i);
            }
            return map;
        }

        private Dictionary<Guid, List<ObjectRecord>> BuildByBlock()
        {
            var map = new Dictionary<Guid, List<ObjectRecord>>();
            var objects = model.Objects;
            for (int i = 0; i < objects.Count; i++)
                if (objects[i].BlockDefinitionId is Guid def) Add(map, def, objects[i]);
            return map;
        }

        private Dictionary<Guid, List<ObjectRecord>> BuildByGroup()
        {
            var map = new Dictionary<Guid, List<ObjectRecord>>();
            var objects = model.Objects;
            for (int i = 0; i < objects.Count; i++)
            {
                var o = objects[i];
                if (o.GroupIds.Count == 1)
                    Add(map, o.GroupIds[0], o);
                else if (o.GroupIds.Count > 1)
                {
                    HashSet<Guid>? seen = o.GroupIds.Count > 8 ? [] : null;
                    for (int j = 0; j < o.GroupIds.Count; j++)
                    {
                        Guid gid = o.GroupIds[j];
                        if (seen is not null)
                        {
                            if (seen.Add(gid)) Add(map, gid, o);
                        }
                        else
                        {
                            bool dup = false;
                            for (int k = 0; k < j; k++) if (o.GroupIds[k] == gid) { dup = true; break; }
                            if (!dup) Add(map, gid, o);
                        }
                    }
                }
            }
            return map;
        }

        private Dictionary<Guid, List<ObjectRecord>> BuildByMaterial()
        {
            var map = new Dictionary<Guid, List<ObjectRecord>>();
            var layers = layersById.Value;
            var objects = model.Objects;
            for (int i = 0; i < objects.Count; i++)
            {
                var o = objects[i];
                if (o.Material.Source == ValueSource.ByObject) Add(map, o.Material.Value, o);
                else if (o.Material.Source == ValueSource.ByLayer && layers.TryGetValue(o.LayerId, out var layer))
                    Add(map, layer.MaterialId, o);
            }
            return map;
        }

        private Dictionary<Guid, List<ObjectRecord>> BuildByLinetype()
        {
            var map = new Dictionary<Guid, List<ObjectRecord>>();
            var layers = layersById.Value;
            var objects = model.Objects;
            for (int i = 0; i < objects.Count; i++)
            {
                var o = objects[i];
                if (o.Linetype.Source == ValueSource.ByObject) Add(map, o.Linetype.Value, o);
                else if (o.Linetype.Source == ValueSource.ByLayer && layers.TryGetValue(o.LayerId, out var layer))
                    Add(map, layer.LinetypeId, o);
            }
            return map;
        }

        private static void Add(Dictionary<Guid, List<ObjectRecord>> map, Guid key, ObjectRecord o)
        {
            if (!map.TryGetValue(key, out var list)) map[key] = list = [];
            list.Add(o);
        }

        public IReadOnlyList<ObjectRecord> Users(TableKind table, Guid id) => (table switch
        {
            TableKind.Layer => onLayer.Value.TryGetValue(id, out var bucket) ? bucket.Objects : null,
            TableKind.Block => byBlock.Value.GetValueOrDefault(id),
            TableKind.Group => byGroup.Value.GetValueOrDefault(id),
            TableKind.Material => byMaterial.Value.GetValueOrDefault(id),
            TableKind.Linetype => byLinetype.Value.GetValueOrDefault(id),
            _ => null,
        }) ?? [];

        /// <summary>Returns objects on <paramref name="parentPath"/> or any sublayer, preserving snapshot order.</summary>
        public IReadOnlyList<ObjectRecord> UsersInLayerSubtree(IReadOnlyDictionary<Guid, string> paths, string? parentPath)
        {
            if (parentPath is null) return [];
            LayerBucket? first = null;
            List<LayerBucket>? many = null;
            int total = 0;
            var map = onLayer.Value;
            foreach (var (lid, p) in paths)
            {
                if (!IsUnder(p, parentPath)) continue;
                if (!map.TryGetValue(lid, out var bucket) || bucket.Objects.Count == 0) continue;
                total += bucket.Objects.Count;
                if (first is null) first = bucket;
                else (many ??= [first]).Add(bucket);
            }
            if (first is null) return [];
            if (many is null) return first.Objects;
            var merged = new (int Order, ObjectRecord Obj)[total];
            int k = 0;
            for (int b = 0; b < many.Count; b++)
            {
                var bucket = many[b];
                for (int j = 0; j < bucket.Objects.Count; j++)
                    merged[k++] = (bucket.Indices[j], bucket.Objects[j]);
            }
            Array.Sort(merged, static (x, y) => x.Order.CompareTo(y.Order));
            var ordered = new ObjectRecord[total];
            for (int i = 0; i < total; i++) ordered[i] = merged[i].Obj;
            return ordered;
        }
    }

    private sealed class Index
    {
        public readonly Dictionary<Guid, ObjectRecord> ObjectsA, ObjectsB;
        public readonly Dictionary<Guid, string> LayersA, LayersB;
        public readonly Dictionary<Guid, Match> Matches, MatchesB;
        public readonly Dictionary<Guid, GeometryChange> Geometry;
        public readonly Dictionary<ObjectPair, List<ChangeSet>> SetsOf = [];
        public readonly Dictionary<string, List<ChangeSet>> SetsByRootCause = new(StringComparer.Ordinal);
        public readonly List<Guid> Added = [], Removed = [];
        public readonly List<ObjectPair> Modified = [];
        public readonly HashSet<Guid> ThroughTables;
        public readonly SideIndex SideB;
        private readonly Lazy<SideIndex> sideA;
        public SideIndex SideA => sideA.Value;

        public Index(DiffIndex run)
        {
            ObjectsA = ById(run.ModelA.Objects);
            ObjectsB = ById(run.ModelB.Objects);
            LayersA = LayerPaths(run.ModelA);
            LayersB = LayerPaths(run.ModelB);
            Matches = new Dictionary<Guid, Match>(run.Result.Matches.Count);
            MatchesB = new Dictionary<Guid, Match>(run.Result.Matches.Count);
            foreach (var m in run.Result.Matches)
            {
                Matches.TryAdd(m.A, m);
                MatchesB.TryAdd(m.B, m);
            }
            Geometry = new Dictionary<Guid, GeometryChange>(run.Result.Geometry.Count);
            foreach (var g in run.Result.Geometry) Geometry.TryAdd(g.A, g);
            var seen = new HashSet<ObjectPair>();
            foreach (var set in run.Result.ChangeSets)
            {
                if (set.RootCauseEventId is { } cause)
                {
                    if (!SetsByRootCause.TryGetValue(cause, out var list)) SetsByRootCause[cause] = list = [];
                    list.Add(set);
                }
                foreach (var pair in set.Objects)
                {
                    if (!SetsOf.TryGetValue(pair, out var sets)) SetsOf[pair] = sets = [];
                    sets.Add(set);
                    if (set.Kind == ChangeKind.Added && pair.B is Guid b) Added.Add(b);
                    else if (set.Kind == ChangeKind.Removed && pair.A is Guid a) Removed.Add(a);
                    // A fuzzy pairing on its own is review, not a change.
                    else if (set.Kind == ChangeKind.Modified && !Describe.IsPairing(set) && seen.Add(pair)) Modified.Add(pair);
                }
            }
            SideB = new SideIndex(run.ModelB);
            sideA = new Lazy<SideIndex>(() => new SideIndex(run.ModelA));
            ThroughTables = Painted(run.Result, SideB, LayersB);
        }

        private static Dictionary<Guid, ObjectRecord> ById(IReadOnlyList<ObjectRecord> objects)
        {
            var dict = new Dictionary<Guid, ObjectRecord>(objects.Count);
            for (int i = 0; i < objects.Count; i++) dict.TryAdd(objects[i].Id, objects[i]);
            return dict;
        }

        /// <summary>The B objects each table event changed through the table entry they use.</summary>
        private static HashSet<Guid> Painted(DiffResult r, SideIndex sideB, Dictionary<Guid, string> paths)
        {
            if (r.TableEvents.Count == 0) return [];
            var through = new HashSet<Guid>();
            void Paint(IReadOnlyList<ObjectRecord> objects)
            {
                for (int i = 0; i < objects.Count; i++) through.Add(objects[i].Id);
            }
            foreach (var e in r.TableEvents)
            {
                if (e.Table == TableKind.Layer)
                {
                    if (e.Kind == TableEventKind.Split)
                        foreach (var share in e.Shares)
                            if (sideB.OnLayer.TryGetValue(share.B, out var shareBucket)) Paint(shareBucket.Objects);
                    if (e.B is not Guid lb) continue;
                    switch (e.Kind)
                    {
                        case TableEventKind.Renamed or TableEventKind.Reparented:
                            string? path = paths.GetValueOrDefault(lb);
                            foreach (var (id, p) in paths)
                                if (IsUnder(p, path) && sideB.OnLayer.TryGetValue(id, out var subBucket)) Paint(subBucket.Objects);
                            break;
                        case TableEventKind.PropertyChanged:
                            if (sideB.OnLayer.TryGetValue(lb, out var layerBucket))
                            {
                                var layerObjs = layerBucket.Objects;
                                for (int i = 0; i < layerObjs.Count; i++)
                                {
                                    var o = layerObjs[i];
                                    bool match = e.Property switch
                                    {
                                        PropertyKind.Color => o.Color.Source == ValueSource.ByLayer,
                                        PropertyKind.Material => o.Material.Source == ValueSource.ByLayer,
                                        PropertyKind.Linetype => o.Linetype.Source == ValueSource.ByLayer,
                                        PropertyKind.PrintWidth => o.PrintWidth.Source == ValueSource.ByLayer,
                                        _ => true,
                                    };
                                    if (match) through.Add(o.Id);
                                }
                            }
                            break;
                    }
                }
                else if (e.B is Guid id && e.Kind is TableEventKind.Renamed or TableEventKind.PropertyChanged)
                {
                    if (e.Table is TableKind.Block or TableKind.Material or TableKind.Linetype)
                        Paint(sideB.Users(e.Table, id));
                }
            }
            return through;
        }
    }
}
