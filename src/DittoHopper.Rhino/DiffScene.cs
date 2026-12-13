using System.Collections.Concurrent;
using System.Drawing;
using System.Runtime.CompilerServices;
using Rhino.Display;
using Rhino.Geometry;
using RhinoDoc = Rhino.RhinoDoc;

namespace DittoHopper.Rhino;

/// <summary>
/// A diff as things to draw in the status colours, both sides converted to the viewport document's units (A's when
/// there is no document): what Diff Preview and Model Diff's preview draw.
/// Ownership: items point at the snapshots' geometry and are drawn through a model transform
/// (units, block placement); the only geometry created here is a Brep per extrusion. Nothing is disposed: dropping the
/// items lets the GC release it.
/// </summary>
public static class DiffScene
{
    public enum Status { Unchanged, Event, Added, Modified, Removed, Previous }

    /// <summary>
    /// One thing to draw: geometry in its own space, placed by <see cref="Xform"/>. <see cref="Id"/> is the top-level
    /// object it belongs to: the B object, or the A object for removed objects and A's previous state.
    /// </summary>
    public readonly struct Item
    {
        internal Item(GeometryBase geometry, Status status, Transform xform, Guid id)
        {
            Geometry = geometry;
            Status = status;
            Xform = xform;
            Id = id;
            Box = ComputeBox(geometry, xform);
        }

        public Status Status { get; }
        public Transform Xform { get; }
        public Guid Id { get; }

        /// <summary>The geometry to draw: a snapshot's (a Model's) own, so internal: never to be changed.</summary>
        internal GeometryBase Geometry { get; }

        /// <summary>The geometry's bounding box, placed.</summary>
        public BoundingBox Box { get; }

        /// <summary>True when the geometry is shaded (Brep, Mesh, or SubD).</summary>
        public bool HasFaces => Geometry is Brep or Mesh or SubD;

        private static BoundingBox ComputeBox(GeometryBase geometry, Transform xform)
        {
            if (xform.IsIdentity) return geometry.GetBoundingBox(false);
            if (xform.M01 == 0 && xform.M02 == 0 && xform.M10 == 0 && xform.M12 == 0 && xform.M20 == 0 && xform.M21 == 0
                && xform.M30 == 0 && xform.M31 == 0 && xform.M32 == 0 && xform.M33 == 1
                && xform.M00 > 0 && xform.M11 > 0 && xform.M22 > 0)
            {
                var b = geometry.GetBoundingBox(false);
                return b.IsValid ? new BoundingBox(xform * b.Min, xform * b.Max) : b;
            }
            return geometry.GetBoundingBox(xform);
        }
    }

    // The status palette from the design doc (the same colours the Grasshopper icons use).
    public static readonly Color Added = Color.FromArgb(34, 197, 94);
    public static readonly Color Removed = Color.FromArgb(239, 68, 68);
    public static readonly Color Modified = Color.FromArgb(245, 158, 11);
    public static readonly Color Event = Color.FromArgb(59, 130, 246);

    /// <summary>
    /// Unchanged context: a dark slate, not the icons' grey (#9CA3AF), which is almost exactly Rhino's default viewport
    /// background. This keeps a 3:1 luminance contrast on the default grey and on white.
    /// </summary>
    public static readonly Color UnchangedWire = Color.FromArgb(55, 65, 81);

    public static Color ColorOf(Status s) => s switch
    {
        Status.Added => Added,
        Status.Removed => Removed,
        Status.Modified => Modified,
        Status.Previous => Color.FromArgb(150, Modified),
        Status.Event => Event,
        _ => UnchangedWire,
    };

    /// <summary>
    /// Every B object with its status, removed A objects and, with <paramref name="ghost"/>, modified A objects as they
    /// were: the geometry the diff compared, never the live document's, so the drawing matches the statuses.
    /// </summary>
    public static List<Item> Build(DiffRun run, bool ghost, RhinoDoc? doc)
    {
        var units = run.OutputUnits(doc);
        var toDocA = Transform.Scale(Point3d.Origin, units.A);
        var toDocB = Transform.Scale(Point3d.Origin, units.B);
        var added = run.Added.ToHashSet();
        var modified = run.Modified.Where(p => p.B is not null).Select(p => p.B!.Value).ToHashSet();
        var events = run.ChangedThroughTables;

        var list = new List<Item>();
        foreach (var o in run.B.Model.Objects)
        {
            var status = added.Contains(o.Id) ? Status.Added
                : modified.Contains(o.Id) ? Status.Modified
                : events.Contains(o.Id) ? Status.Event
                : Status.Unchanged;
            Add(list, run.B, run.B.SharedGeometryOf(o.Id), status, toDocB, o.Id, 0);
        }
        foreach (var id in run.Removed)
            Add(list, run.A, run.A.SharedGeometryOf(id), Status.Removed, toDocA, id, 0);
        if (ghost)
            foreach (var pair in run.Modified)
                if (pair.A is Guid a) Add(list, run.A, run.A.SharedGeometryOf(a), Status.Previous, toDocA, a, 0);
        return list;
    }

    /// <summary>
    /// Every unchanged B object in the document's units (for Model Diff's Unchanged chip).
    /// </summary>
    public static List<Item> Unchanged(DiffRun run, RhinoDoc? doc)
    {
        var units = run.OutputUnits(doc);
        var toDocB = Transform.Scale(Point3d.Origin, units.B);
        var added = run.Added.ToHashSet();
        var modified = new HashSet<Guid>(run.Modified.Count);
        for (int i = 0; i < run.Modified.Count; i++)
            if (run.Modified[i].B is Guid b) modified.Add(b);
        var events = run.ChangedThroughTables;
        var objects = run.B.Model.Objects;
        var list = new List<Item>(Math.Max(0, objects.Count - added.Count - modified.Count));
        for (int i = 0; i < objects.Count; i++)
        {
            var id = objects[i].Id;
            if (added.Contains(id) || modified.Contains(id) || events.Contains(id)) continue;
            Add(list, run.B, run.B.SharedGeometryOf(id), Status.Unchanged, toDocB, id, 0);
        }
        return list;
    }

    /// <summary>
    /// The objects of one review row, for Model Diff's focused row: B's objects in <paramref name="status"/>, A's
    /// objects only in A as <see cref="Status.Removed"/> and, with <paramref name="ghost"/>, A's version of a matched
    /// object as <see cref="Status.Previous"/>. In the document's units, as <see cref="Build"/>.
    /// </summary>
    public static List<Item> Of(DiffRun run, IEnumerable<Core.ObjectPair> pairs, Status status, bool ghost, RhinoDoc? doc)
    {
        var units = run.OutputUnits(doc);
        var toDocA = Transform.Scale(Point3d.Origin, units.A);
        var toDocB = Transform.Scale(Point3d.Origin, units.B);
        var list = new List<Item>();
        var seq = pairs is IReadOnlyList<Core.ObjectPair> { Count: <= 1 } single ? single : pairs.Distinct();
        foreach (var pair in seq)
        {
            if (pair.B is Guid b) Add(list, run.B, run.B.SharedGeometryOf(b), status, toDocB, b, 0);
            if (pair.A is Guid a && (pair.B is null || ghost))
                Add(list, run.A, run.A.SharedGeometryOf(a), pair.B is null ? Status.Removed : Status.Previous, toDocA, a, 0);
        }
        return list;
    }

    /// <summary>
    /// Cached per-geometry read-only artifacts (<see cref="ConditionalWeakTable{TKey,TValue}"/>), never mutating snapshot geometry.
    /// </summary>
    private static readonly ConditionalWeakTable<Extrusion, Brep?> ExtrusionBreps = new();
    private static readonly ConditionalWeakTable<GeometryBase, Polyline[]> LocalOutlines = new();
    private static readonly ConditionalWeakTable<GeometryBase, CachedMesh> LocalShadedMeshes = new();
    private static readonly ConditionalWeakTable<Brep, CachedLines> LocalLinearBrepEdges = new();

    private sealed class CachedMesh(Mesh? mesh)
    {
        public Mesh? Mesh { get; } = mesh;
    }

    private sealed class CachedLines(Line[]? lines)
    {
        public Line[]? Lines { get; } = lines;
    }

    private static Polyline[] GetLocalOutlines(GeometryBase geometry) =>
        LocalOutlines.GetValue(geometry, static g => BuildLocalOutlines(g));

    private static Polyline[] BuildLocalOutlines(GeometryBase g)
    {
        var lines = new List<Polyline>();
        void AddCurve(Curve c)
        {
            if (c.TryGetPolyline(out var pl)) lines.Add(pl);
            else if (c.DivideByCount(48, true) is { } ts)
            {
                var poly = new Polyline(ts.Length);
                for (int i = 0; i < ts.Length; i++) poly.Add(c.PointAt(ts[i]));
                lines.Add(poly);
            }
        }
        switch (g)
        {
            case Curve c: AddCurve(c); break;
            case Brep brep:
                foreach (var edge in brep.Edges) AddCurve(edge);
                break;
            case Mesh mesh:
                if (mesh.GetNakedEdges() is { } naked) lines.AddRange(naked);
                break;
        }
        return lines.Count == 0 ? [] : [.. lines];
    }

    /// <summary>
    /// An item's outline as polylines in world space, for a dashed ghost: a curve, a Brep's edges, a mesh's naked
    /// edges. Empty for geometry without one (a point, a closed mesh, a SubD), which <see cref="DrawWires"/> draws thin instead.
    /// </summary>
    public static List<Polyline> Outline(Item item)
    {
        var cached = GetLocalOutlines(item.Geometry);
        if (cached.Length == 0) return [];
        var lines = new List<Polyline>(cached.Length);
        bool xform = !item.Xform.IsIdentity;
        for (int i = 0; i < cached.Length; i++)
        {
            var copy = new Polyline(cached[i]);
            if (xform) copy.Transform(item.Xform);
            lines.Add(copy);
        }
        return lines;
    }

    /// <summary>
    /// Returns cached world-space outline polylines for read-only viewport rendering; avoids cloning when <see cref="Item.Xform"/> is identity.
    /// </summary>
    internal static IReadOnlyList<Polyline> OutlineShared(Item item)
    {
        var cached = GetLocalOutlines(item.Geometry);
        if (cached.Length == 0 || item.Xform.IsIdentity) return cached;
        var lines = new Polyline[cached.Length];
        for (int i = 0; i < cached.Length; i++)
        {
            var copy = new Polyline(cached[i]);
            copy.Transform(item.Xform);
            lines[i] = copy;
        }
        return lines;
    }

    /// <summary>Draws an item's wires at <paramref name="width"/> pixels, a Brep's edges included (Rhino draws Brep wires one pixel wide).</summary>
    public static void DrawBold(DisplayPipeline p, Item item, Color color, int width)
    {
        bool pushed = !item.Xform.IsIdentity;
        if (pushed) p.PushModelTransform(item.Xform);
        try
        {
            if (item.Geometry is Brep brep)
                foreach (var edge in brep.Edges) p.DrawCurve(edge, color, width);
            else Wires(p, item.Geometry, color, width);
        }
        finally { if (pushed) p.PopModelTransform(); }
    }

    /// <summary>A block instance draws as its definition's members, nested ones included, placed by its transform.</summary>
    private static void Add(List<Item> list, RhinoSnapshot side, GeometryBase? g, Status status, Transform xform, Guid id, int depth)
    {
        switch (g)
        {
            case null:
                return;
            case InstanceReferenceGeometry instance:
                var placed = xform * instance.Xform;
                var members = depth < 16 ? side.DefinitionGeometry(instance.ParentIdefId) : [];
                if (members.Count == 0)
                    list.Add(new Item(new global::Rhino.Geometry.Point(Point3d.Origin), status, placed, id)); // linked or empty: its insertion point
                foreach (var member in members)
                    Add(list, side, member, status, placed, id, depth + 1);
                return;
            case Extrusion e:
                var brep = ExtrusionBreps.GetValue(e, static ext =>
                {
                    var b = ext.ToBrep(true);
                    if (b is null) return null;
                    bool transferred = false;
                    try
                    {
                        var em = ext.GetMesh(MeshType.Render) ?? ext.GetMesh(MeshType.Preview);
                        if (em is not null && em.Faces.Count > 0 && em.Vertices.Count > 0)
                        {
                            var dup = em.DuplicateMesh();
                            try
                            {
                                if (dup.Normals.Count != dup.Vertices.Count) dup.Normals.ComputeNormals();
                                dup.Compact();
                                LocalShadedMeshes.AddOrUpdate(b, new CachedMesh(dup));
                                dup = null!;
                            }
                            finally { dup?.Dispose(); }
                        }
                        transferred = true;
                        return b;
                    }
                    finally
                    {
                        if (!transferred) b.Dispose();
                    }
                });
                if (brep is not null) list.Add(new Item(brep, status, xform, id));
                return;
            default:
                list.Add(new Item(g, status, xform, id));
                return;
        }
    }

    private const int MaxCachedMaterials = 64;
    private static readonly ConcurrentDictionary<(int Argb, double Transparency), DisplayMaterial> Materials = new();
    private static readonly object MaterialsLock = new();

    private static bool TryGetCachedMaterial(Color color, double transparency, out DisplayMaterial material)
    {
        var key = (color.ToArgb(), transparency);
        if (Materials.TryGetValue(key, out material!)) return true;
        lock (MaterialsLock)
        {
            if (Materials.TryGetValue(key, out material!)) return true;
            if (Materials.Count < MaxCachedMaterials)
            {
                var created = new DisplayMaterial(color, transparency);
                if (Materials.TryAdd(key, created))
                {
                    material = created;
                    return true;
                }
                created.Dispose();
                if (Materials.TryGetValue(key, out material!)) return true;
            }
        }
        material = new DisplayMaterial(color, transparency);
        return false;
    }

    /// <summary>Shades a Brep, mesh or SubD item in <paramref name="color"/>; other geometry has no faces.</summary>
    public static void DrawShaded(DisplayPipeline p, Item item, Color color, double transparency)
    {
        if (!item.HasFaces) return;
        bool cached = TryGetCachedMaterial(color, transparency, out var material);
        try
        {
            bool pushed = !item.Xform.IsIdentity;
            if (pushed) p.PushModelTransform(item.Xform);
            try
            {
                switch (item.Geometry)
                {
                    case Brep b: p.DrawBrepShaded(b, material); break;
                    case Mesh m: p.DrawMeshShaded(m, material); break;
                    case SubD s: p.DrawSubDShaded(s, material); break;
                }
            }
            finally { if (pushed) p.PopModelTransform(); }
        }
        finally { if (!cached) material.Dispose(); }
    }

    public static void DrawWires(DisplayPipeline p, Item item, Color color, int width)
    {
        bool pushed = !item.Xform.IsIdentity;
        if (pushed) p.PushModelTransform(item.Xform);
        try { Wires(p, item.Geometry, color, width); }
        finally { if (pushed) p.PopModelTransform(); }
    }

    private static void Wires(DisplayPipeline p, GeometryBase g, Color c, int width)
    {
        switch (g)
        {
            case global::Rhino.Geometry.Point pt: p.DrawPoint(pt.Location, PointStyle.RoundSimple, 3 + width, c); break;
            case PointCloud cloud: p.DrawPointCloud(cloud, 1 + width, c); break;
            case Curve curve: p.DrawCurve(curve, c, width); break;
            case Brep brep: p.DrawBrepWires(brep, c, -1); break;
            case Mesh mesh: p.DrawMeshWires(mesh, c); break;
            case SubD subd: p.DrawSubDWires(subd, c, width); break;
            case TextDot dot: p.DrawDot(dot.Point, dot.Text, c, Color.White); break;
            default:
                var bbox = g.GetBoundingBox(false);
                if (bbox.IsValid) p.DrawBox(bbox, c, width);
                break;
        }
    }

    /// <summary>Draws visible wire items with frustum culling and consecutive transform coalescing.</summary>
    public static void DrawVisibleItemsWires(DisplayPipeline display, IReadOnlyList<Item> items, Color color, int width, bool isBold = false)
    {
        if (items.Count == 0) return;
        Span<int> visible = items.Count <= 256 ? stackalloc int[items.Count] : new int[items.Count];
        int count = 0;
        for (int i = 0; i < items.Count; i++)
            if (display.IsVisible(items[i].Box)) visible[count++] = i;
        if (count == 0) return;

        bool pushed = false;
        Transform current = Transform.Identity;
        try
        {
            for (int vi = 0; vi < count; vi++)
            {
                if ((vi & 63) == 63 && display.InterruptDrawing()) break;
                var item = items[visible[vi]];
                var xf = item.Xform;
                if (!xf.IsIdentity)
                {
                    if (!pushed || xf != current)
                    {
                        if (pushed)
                        {
                            display.PopModelTransform();
                            pushed = false;
                            current = Transform.Identity;
                        }
                        display.PushModelTransform(xf);
                        pushed = true;
                        current = xf;
                    }
                }
                else if (pushed)
                {
                    display.PopModelTransform();
                    pushed = false;
                    current = Transform.Identity;
                }
                if (isBold && item.Geometry is Brep brep)
                    foreach (var edge in brep.Edges) display.DrawCurve(edge, color, width);
                else
                    Wires(display, item.Geometry, color, width);
            }
        }
        finally { if (pushed) display.PopModelTransform(); }
    }

    /// <summary>Draws visible shaded fallback items with frustum culling and consecutive transform coalescing.</summary>
    private static void DrawVisibleItemsShaded(DisplayPipeline display, Item[] items, Color color, double transparency)
    {
        if (items.Length == 0) return;
        Span<int> visible = items.Length <= 256 ? stackalloc int[items.Length] : new int[items.Length];
        int count = 0;
        for (int i = 0; i < items.Length; i++)
            if (items[i].HasFaces && display.IsVisible(items[i].Box)) visible[count++] = i;
        if (count == 0) return;

        bool cached = TryGetCachedMaterial(color, transparency, out var material);
        try
        {
            bool pushed = false;
            Transform current = Transform.Identity;
            try
            {
                for (int vi = 0; vi < count; vi++)
                {
                    if ((vi & 63) == 63 && display.InterruptDrawing()) break;
                    ref readonly var item = ref items[visible[vi]];
                    var xf = item.Xform;
                    if (!xf.IsIdentity)
                    {
                        if (!pushed || xf != current)
                        {
                            if (pushed)
                            {
                                display.PopModelTransform();
                                pushed = false;
                                current = Transform.Identity;
                            }
                            display.PushModelTransform(xf);
                            pushed = true;
                            current = xf;
                        }
                    }
                    else if (pushed)
                    {
                        display.PopModelTransform();
                        pushed = false;
                        current = Transform.Identity;
                    }
                    switch (item.Geometry)
                    {
                        case Brep b: display.DrawBrepShaded(b, material); break;
                        case Mesh m: display.DrawMeshShaded(m, material); break;
                        case SubD s: display.DrawSubDShaded(s, material); break;
                    }
                }
            }
            finally { if (pushed) display.PopModelTransform(); }
        }
        finally { if (!cached) material.Dispose(); }
    }

    /// <summary>Splits ghost polylines into spatially local chunks with bounding boxes for frustum culling.</summary>
    public static (int Start, int Count, BoundingBox Box)[] ChunkPolylines(IReadOnlyList<Polyline> lines)
    {
        if (lines.Count == 0) return [];
        const int size = ChunkedRender.ChunkSize;
        int n = (lines.Count + size - 1) / size;
        var chunks = new (int Start, int Count, BoundingBox Box)[n];
        for (int ci = 0; ci < n; ci++)
        {
            int start = ci * size;
            int len = Math.Min(size, lines.Count - start);
            var box = BoundingBox.Empty;
            for (int i = start; i < start + len; i++) box.Union(lines[i].BoundingBox);
            chunks[ci] = (start, len, box);
        }
        return chunks;
    }

    /// <summary>Draws dashed ghost polylines in frustum-culled chunks, fast-pathing 2-point segments.</summary>
    public static void DrawGhostLines(DisplayPipeline display, IReadOnlyList<Polyline> lines, IReadOnlyList<(int Start, int Count, BoundingBox Box)> chunks, Color color)
    {
        for (int ci = 0; ci < chunks.Count; ci++)
        {
            var (start, count, box) = chunks[ci];
            if (!box.IsValid || !display.IsVisible(box)) continue;
            if (display.InterruptDrawing()) return;
            for (int i = start; i < start + count; i++)
            {
                var line = lines[i];
                if (line.Count == 2) display.DrawPatternedLine(line[0], line[1], color, 0x00FF00FF, 1);
                else display.DrawPatternedPolyline(line, color, 0x00FF00FF, 1, line.IsClosed);
            }
        }
    }

    private static Mesh? GetLocalShadedMesh(GeometryBase g) =>
        LocalShadedMeshes.GetValue(g, static geom => new CachedMesh(BuildLocalShadedMesh(geom))).Mesh;

    private static Mesh? BuildLocalShadedMesh(GeometryBase g)
    {
        if (g is Brep b)
        {
            var faces = b.Faces;
            int fCount = faces.Count;
            if (fCount == 0) return null;
            bool allPreMeshed = true;
            for (int i = 0; i < fCount; i++)
            {
                if ((faces[i].GetMesh(MeshType.Render) ?? faces[i].GetMesh(MeshType.Preview)) is null)
                {
                    allPreMeshed = false;
                    break;
                }
            }
            Mesh? combined = null;
            try
            {
                if (allPreMeshed)
                {
                    combined = new Mesh();
                    for (int i = 0; i < fCount; i++)
                    {
                        var fm = faces[i].GetMesh(MeshType.Render) ?? faces[i].GetMesh(MeshType.Preview);
                        if (fm is not null && fm.Faces.Count > 0) combined.Append(fm);
                    }
                }
                else
                {
                    var parts = Mesh.CreateFromBrep(b, MeshingParameters.FastRenderMesh);
                    if (parts is { Length: > 0 })
                    {
                        combined = parts[0];
                        int i = 1;
                        try
                        {
                            for (; i < parts.Length; i++)
                            {
                                if (parts[i].Faces.Count > 0) combined.Append(parts[i]);
                                parts[i].Dispose();
                            }
                        }
                        catch
                        {
                            for (; i < parts.Length; i++) parts[i]?.Dispose();
                            throw;
                        }
                    }
                }
                if (combined is null || combined.Vertices.Count == 0 || combined.Faces.Count == 0)
                    return null;
                if (combined.Normals.Count != combined.Vertices.Count) combined.Normals.ComputeNormals();
                combined.Compact();
                var result = combined;
                combined = null;
                return result;
            }
            finally { combined?.Dispose(); }
        }
        if (g is SubD s)
        {
            var m = Mesh.CreateFromSubD(s, 2);
            if (m is null) return null;
            try
            {
                if (m.Vertices.Count == 0 || m.Faces.Count == 0) return null;
                if (m.Normals.Count != m.Vertices.Count) m.Normals.ComputeNormals();
                m.Compact();
                var result = m;
                m = null;
                return result;
            }
            finally { m?.Dispose(); }
        }
        return null;
    }

    private static Line[]? GetLocalLinearBrepEdges(Brep b) =>
        LocalLinearBrepEdges.GetValue(b, static br => new CachedLines(BuildLocalLinearBrepEdges(br))).Lines;

    private static Line[]? BuildLocalLinearBrepEdges(Brep b)
    {
        var edges = b.Edges;
        int count = edges.Count;
        if (count == 0 || count > 10_000) return null;
        var lines = new Line[count];
        for (int i = 0; i < count; i++)
        {
            var edge = edges[i];
            if (!edge.IsLinear()) return null;
            lines[i] = new Line(edge.PointAtStart, edge.PointAtEnd);
        }
        return lines;
    }

    /// <summary>
    /// One spatially local batch (up to <see cref="ChunkedRender.ChunkSize"/> items of the same status) that lazily
    /// builds merged GPU meshes, line arrays, and point arrays on first viewport draw without mutating snapshots.
    /// </summary>
    public sealed class RenderChunk
    {
        internal const int MaxSingleMeshVertices = 50_000;
        internal const int MaxChunkMeshVertices = 100_000;
        internal const int MaxPolylinePoints = 20_000;

        private readonly Item[] items;
        private bool shadedBuilt, wiresBuilt;
        private Mesh[]? shadedMeshes;
        private Item[]? fallbackShaded;
        private Line[]? brepEdgeLines, curveLines;
        private Mesh[]? wireMeshes;
        private Point3d[]? points;
        private Item[]? fallbackWires;

        internal RenderChunk(Status status, BoundingBox box, Item[] items)
        {
            Status = status;
            Box = box;
            this.items = items;
        }

        public Status Status { get; }
        public BoundingBox Box { get; }
        public IReadOnlyList<Item> Items => items;

        public bool IsShadedBuilt => shadedBuilt;
        public bool IsWiresBuilt => wiresBuilt;
        internal IReadOnlyList<Mesh>? ShadedMeshesForTesting => shadedMeshes;
        public int ShadedMeshVertexCount { get { if (shadedMeshes is null) return 0; int n = 0; for (int i = 0; i < shadedMeshes.Length; i++) n += shadedMeshes[i].Vertices.Count; return n; } }
        public int FallbackShadedCount => fallbackShaded?.Length ?? 0;
        public int BrepEdgeLineCount => brepEdgeLines?.Length ?? 0;
        public int CurveLineCount => curveLines?.Length ?? 0;
        public int WireMeshVertexCount { get { if (wireMeshes is null) return 0; int n = 0; for (int i = 0; i < wireMeshes.Length; i++) n += wireMeshes[i].Vertices.Count; return n; } }
        public int PointCount => points?.Length ?? 0;
        public int FallbackWireCount => fallbackWires?.Length ?? 0;

        public void EnsureShaded()
        {
            if (shadedBuilt) return;
            List<Mesh>? meshes = null;
            Mesh? current = null;
            List<Item>? fallback = null;

            try
            {
                for (int i = 0; i < items.Length; i++)
                {
                    ref readonly var item = ref items[i];
                    if (!item.HasFaces) continue;

                    Mesh? src = null;
                    bool disposeSrc = false;
                    if (item.Geometry is Mesh m)
                    {
                        if (m.Vertices.Count == 0 || m.Faces.Count == 0) continue;
                        if (m.Vertices.Count > MaxSingleMeshVertices)
                        {
                            (fallback ??= []).Add(item);
                            continue;
                        }
                        src = m;
                    }
                    else
                    {
                        src = GetLocalShadedMesh(item.Geometry);
                        if (src is null)
                        {
                            (fallback ??= []).Add(item);
                            continue;
                        }
                    }

                    if (src.Vertices.Count > MaxSingleMeshVertices)
                    {
                        (fallback ??= []).Add(item);
                        continue;
                    }

                    if (!item.Xform.IsIdentity)
                    {
                        src = src.DuplicateMesh();
                        disposeSrc = true;
                    }

                    try
                    {
                        if (disposeSrc)
                        {
                            if (src.Normals.Count != src.Vertices.Count) src.Normals.ComputeNormals();
                            src.Transform(item.Xform);
                            if (item.Xform.Determinant < 0) src.Flip(true, true, true);
                        }
                        if (current is not null && current.Vertices.Count + src.Vertices.Count > MaxChunkMeshVertices)
                        {
                            FinalizeMesh(current);
                            (meshes ??= []).Add(current);
                            current = null;
                        }
                        if (current is null)
                        {
                            current = src.DuplicateMesh();
                            if (current.Normals.Count != current.Vertices.Count) current.Normals.ComputeNormals();
                        }
                        else
                        {
                            if (src.Normals.Count != src.Vertices.Count)
                            {
                                using var normalized = src.DuplicateMesh();
                                normalized.Normals.ComputeNormals();
                                current.Append(normalized);
                            }
                            else
                            {
                                current.Append(src);
                            }
                        }
                    }
                    finally
                    {
                        if (disposeSrc) src.Dispose();
                    }
                }

                if (current is not null && current.Vertices.Count > 0 && current.Faces.Count > 0)
                {
                    FinalizeMesh(current);
                    (meshes ??= []).Add(current);
                    current = null;
                }
                else
                {
                    current?.Dispose();
                    current = null;
                }

                shadedMeshes = meshes is { Count: > 0 } ? [.. meshes] : null;
                fallbackShaded = fallback is { Count: > 0 } ? [.. fallback] : null;
                shadedBuilt = true;
            }
            catch
            {
                current?.Dispose();
                if (meshes is not null)
                    foreach (var mesh in meshes) mesh.Dispose();
                throw;
            }
        }

        public void EnsureWires()
        {
            if (wiresBuilt) return;
            List<Line>? brepLines = null;
            List<Line>? cLines = null;
            List<Mesh>? wMeshes = null;
            Mesh? currentWireMesh = null;
            List<Point3d>? pts = null;
            List<Item>? fallback = null;

            try
            {
                for (int i = 0; i < items.Length; i++)
                {
                    ref readonly var item = ref items[i];
                    var xf = item.Xform;
                    bool hasXf = !xf.IsIdentity;
                    switch (item.Geometry)
                    {
                        case Brep brep:
                            if (GetLocalLinearBrepEdges(brep) is { } localEdges)
                            {
                                brepLines ??= [];
                                if (!hasXf) brepLines.AddRange(localEdges);
                                else
                                {
                                    for (int k = 0; k < localEdges.Length; k++)
                                    {
                                        var l = localEdges[k];
                                        brepLines.Add(new Line(xf * l.From, xf * l.To));
                                    }
                                }
                            }
                            else (fallback ??= []).Add(item);
                            break;

                        case LineCurve lc:
                            cLines ??= [];
                            cLines.Add(hasXf ? new Line(xf * lc.Line.From, xf * lc.Line.To) : lc.Line);
                            break;

                        case PolylineCurve pc when pc.PointCount >= 2 && pc.PointCount <= MaxPolylinePoints:
                            cLines ??= [];
                            AddPolylineSegments(cLines, pc, xf, hasXf);
                            break;

                        case Curve curve:
                            if (curve.IsLinear())
                            {
                                var p0 = curve.PointAtStart;
                                var p1 = curve.PointAtEnd;
                                cLines ??= [];
                                cLines.Add(hasXf ? new Line(xf * p0, xf * p1) : new Line(p0, p1));
                            }
                            else if (curve.TryGetPolyline(out var pl) && pl.Count >= 2 && pl.Count <= MaxPolylinePoints)
                            {
                                cLines ??= [];
                                AddPolylineSegments(cLines, pl, xf, hasXf);
                            }
                            else (fallback ??= []).Add(item);
                            break;

                        case Mesh mesh:
                            if (mesh.Vertices.Count == 0 || mesh.Faces.Count == 0) break;
                            if (mesh.Vertices.Count > MaxSingleMeshVertices)
                            {
                                (fallback ??= []).Add(item);
                                break;
                            }
                            if (currentWireMesh is not null && currentWireMesh.Vertices.Count + mesh.Vertices.Count > MaxChunkMeshVertices)
                            {
                                currentWireMesh.Compact();
                                (wMeshes ??= []).Add(currentWireMesh);
                                currentWireMesh = null;
                            }
                            if (!hasXf)
                            {
                                currentWireMesh ??= new Mesh();
                                currentWireMesh.Append(mesh);
                            }
                            else
                            {
                                using var copy = mesh.DuplicateMesh();
                                copy.Transform(xf);
                                currentWireMesh ??= new Mesh();
                                currentWireMesh.Append(copy);
                            }
                            break;

                        case global::Rhino.Geometry.Point pt:
                            var p = pt.Location;
                            if (hasXf) p.Transform(xf);
                            (pts ??= []).Add(p);
                            break;

                        default:
                            (fallback ??= []).Add(item);
                            break;
                    }
                }

                if (currentWireMesh is not null && currentWireMesh.Vertices.Count > 0)
                {
                    currentWireMesh.Compact();
                    (wMeshes ??= []).Add(currentWireMesh);
                    currentWireMesh = null;
                }
                else
                {
                    currentWireMesh?.Dispose();
                    currentWireMesh = null;
                }

                brepEdgeLines = brepLines is { Count: > 0 } ? [.. brepLines] : null;
                curveLines = cLines is { Count: > 0 } ? [.. cLines] : null;
                wireMeshes = wMeshes is { Count: > 0 } ? [.. wMeshes] : null;
                points = pts is { Count: > 0 } ? [.. pts] : null;
                fallbackWires = fallback is { Count: > 0 } ? [.. fallback] : null;
                wiresBuilt = true;
            }
            catch
            {
                currentWireMesh?.Dispose();
                if (wMeshes is not null)
                    foreach (var mesh in wMeshes) mesh.Dispose();
                throw;
            }
        }

        private static void FinalizeMesh(Mesh m)
        {
            if (m.Normals.Count != m.Vertices.Count) m.Normals.ComputeNormals();
            m.Compact();
        }

        private static void AddPolylineSegments(List<Line> dst, PolylineCurve pc, Transform xf, bool hasXf)
        {
            var prev = hasXf ? xf * pc.Point(0) : pc.Point(0);
            for (int k = 1; k < pc.PointCount; k++)
            {
                var next = hasXf ? xf * pc.Point(k) : pc.Point(k);
                dst.Add(new Line(prev, next));
                prev = next;
            }
        }

        private static void AddPolylineSegments(List<Line> dst, Polyline pl, Transform xf, bool hasXf)
        {
            var prev = hasXf ? xf * pl[0] : pl[0];
            for (int k = 1; k < pl.Count; k++)
            {
                var next = hasXf ? xf * pl[k] : pl[k];
                dst.Add(new Line(prev, next));
                prev = next;
            }
        }

        public void DrawShaded(DisplayPipeline display, Color color, double transparency)
        {
            if (!Box.IsValid || !display.IsVisible(Box)) return;
            EnsureShaded();
            if (shadedMeshes is { Length: > 0 } meshes)
            {
                bool cached = TryGetCachedMaterial(color, transparency, out var mat);
                try
                {
                    for (int i = 0; i < meshes.Length; i++)
                        display.DrawMeshShaded(meshes[i], mat);
                }
                finally { if (!cached) mat.Dispose(); }
            }
            if (fallbackShaded is { Length: > 0 } fallback)
                DrawVisibleItemsShaded(display, fallback, color, transparency);
        }

        public void DrawWires(DisplayPipeline display, Color color, int curveWidth, bool isBold)
        {
            if (!Box.IsValid || !display.IsVisible(Box)) return;
            EnsureWires();
            if (brepEdgeLines is { Length: > 0 } bLines)
                display.DrawLines(bLines, color, isBold ? curveWidth : 1);
            if (curveLines is { Length: > 0 } cLines)
                display.DrawLines(cLines, color, curveWidth);
            if (wireMeshes is { Length: > 0 } meshes)
                for (int i = 0; i < meshes.Length; i++)
                    display.DrawMeshWires(meshes[i], color, 1);
            if (points is { Length: > 0 } pts)
                display.DrawPoints(pts, PointStyle.RoundSimple, 3 + curveWidth, color);
            if (fallbackWires is { Length: > 0 } fallback)
                DrawVisibleItemsWires(display, fallback, color, curveWidth, isBold);
        }
    }

    /// <summary>
    /// Groups <see cref="Item"/>s by <see cref="Status"/> and 3D Morton order into <see cref="ChunkSize"/>-item
    /// <see cref="RenderChunk"/>s for frustum-culled, batched Rhino viewport drawing.
    /// </summary>
    public class ChunkedRender
    {
        public const int ChunkSize = 256;

        protected ChunkedRender(RenderChunk[] chunks) => Chunks = chunks;

        public IReadOnlyList<RenderChunk> Chunks { get; }
        public int ChunkCount => Chunks.Count;

        public static ChunkedRender Build(IReadOnlyList<Item> items)
        {
            if (items.Count == 0) return new ChunkedRender([]);
            var buckets = new List<Item>?[6];
            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                int s = (int)item.Status;
                (buckets[s] ??= []).Add(item);
            }
            var chunks = new List<RenderChunk>();
            for (int s = 0; s < 6; s++)
            {
                var bucket = buckets[s];
                if (bucket is null || bucket.Count == 0) continue;
                int n = bucket.Count;
                if (n <= ChunkSize)
                {
                    var arr = bucket.ToArray();
                    var box = BoundingBox.Empty;
                    for (int i = 0; i < arr.Length; i++) box.Union(arr[i].Box);
                    chunks.Add(new RenderChunk((Status)s, box, arr));
                    continue;
                }
                var order = SortByMorton(bucket, static item => item.Box);
                for (int start = 0; start < n; start += ChunkSize)
                {
                    int len = Math.Min(ChunkSize, n - start);
                    var arr = new Item[len];
                    var box = BoundingBox.Empty;
                    for (int k = 0; k < len; k++)
                    {
                        var it = bucket[order[start + k]];
                        arr[k] = it;
                        box.Union(it.Box);
                    }
                    chunks.Add(new RenderChunk((Status)s, box, arr));
                }
            }
            return new ChunkedRender([.. chunks]);
        }

        public void DrawShadedPreview(DisplayPipeline display)
        {
            for (int i = 0; i < Chunks.Count; i++)
            {
                if (display.InterruptDrawing()) return;
                var chunk = Chunks[i];
                if (chunk.Status is not (Status.Added or Status.Modified or Status.Removed)) continue;
                chunk.DrawShaded(display, ColorOf(chunk.Status), chunk.Status == Status.Removed ? 0.75 : 0.45);
            }
        }

        public void DrawWiresPreview(DisplayPipeline display, int activeWidth)
        {
            for (int i = 0; i < Chunks.Count; i++)
            {
                if (display.InterruptDrawing()) return;
                var chunk = Chunks[i];
                int w = chunk.Status is Status.Unchanged or Status.Previous ? 1 : activeWidth;
                chunk.DrawWires(display, ColorOf(chunk.Status), w, isBold: false);
            }
        }

        public void EnsureAllBuiltForTesting()
        {
            for (int i = 0; i < Chunks.Count; i++)
            {
                var c = Chunks[i];
                c.EnsureShaded();
                c.EnsureWires();
            }
        }

        protected static int[] SortByMorton<T>(IReadOnlyList<T> bucket, Func<T, BoundingBox> boxSelector)
        {
            int n = bucket.Count;
            var centerBox = BoundingBox.Empty;
            var centers = new Point3d[n];
            for (int i = 0; i < n; i++)
            {
                var b = boxSelector(bucket[i]);
                var pt = b.IsValid ? b.Center : Point3d.Origin;
                centers[i] = pt;
                centerBox.Union(pt);
            }
            var min = centerBox.Min;
            var max = centerBox.Max;
            var ext = max - min;
            var inv = new Vector3d(
                ext.X > 1e-12 ? 1.0 / ext.X : 0.0,
                ext.Y > 1e-12 ? 1.0 / ext.Y : 0.0,
                ext.Z > 1e-12 ? 1.0 / ext.Z : 0.0);
            var codes = new uint[n];
            var order = new int[n];
            for (int i = 0; i < n; i++)
            {
                var c = centers[i];
                codes[i] = (ExpandBits10(Quantize10((c.X - min.X) * inv.X)) << 2)
                         | (ExpandBits10(Quantize10((c.Y - min.Y) * inv.Y)) << 1)
                         | ExpandBits10(Quantize10((c.Z - min.Z) * inv.Z));
                order[i] = i;
            }
            Array.Sort(codes, order);
            return order;
        }

        private static uint Quantize10(double t) => (uint)(int)Math.Clamp(t * 1023.0, 0.0, 1023.0);

        private static uint ExpandBits10(uint v)
        {
            v = (v | (v << 16)) & 0x030000FFu;
            v = (v | (v << 8)) & 0x0300F00Fu;
            v = (v | (v << 4)) & 0x030C30C3u;
            v = (v | (v << 2)) & 0x09249249u;
            return v;
        }
    }

    /// <summary>
    /// A key-indexed <see cref="ChunkedRender"/> that supports O(focus) dirty-chunk identification and per-chunk
    /// exclusion of focused items without rebuilding the remaining scene chunks.
    /// </summary>
    public sealed class ChunkedRender<TKey> : ChunkedRender where TKey : notnull
    {
        private readonly TKey[][] chunkKeys;
        private readonly Dictionary<TKey, int> singleChunk;
        private readonly Dictionary<TKey, List<int>>? multiChunks;

        private ChunkedRender(RenderChunk[] chunks, TKey[][] chunkKeys, Dictionary<TKey, int> singleChunk, Dictionary<TKey, List<int>>? multiChunks)
            : base(chunks)
        {
            this.chunkKeys = chunkKeys;
            this.singleChunk = singleChunk;
            this.multiChunks = multiChunks;
        }

        public static ChunkedRender<TKey> Build<TSource>(IReadOnlyList<TSource> source, Func<TSource, Item> itemSelector, Func<TSource, TKey> keySelector)
        {
            if (source.Count == 0) return new ChunkedRender<TKey>([], [], [], null);
            var buckets = new List<(Item Item, TKey Key)>?[6];
            for (int i = 0; i < source.Count; i++)
            {
                var entry = source[i];
                var item = itemSelector(entry);
                int s = (int)item.Status;
                (buckets[s] ??= []).Add((item, keySelector(entry)));
            }

            var chunks = new List<RenderChunk>();
            var keysList = new List<TKey[]>();
            var single = new Dictionary<TKey, int>(source.Count);
            Dictionary<TKey, List<int>>? multi = null;

            void RecordKey(TKey key, int chunkIdx)
            {
                if (!single.TryGetValue(key, out int existing))
                {
                    single[key] = chunkIdx;
                }
                else if (existing >= 0 && existing != chunkIdx)
                {
                    multi ??= [];
                    multi[key] = [existing, chunkIdx];
                    single[key] = -1;
                }
                else if (existing < 0)
                {
                    var list = multi![key];
                    if (list[^1] != chunkIdx) list.Add(chunkIdx);
                }
            }

            for (int s = 0; s < 6; s++)
            {
                var bucket = buckets[s];
                if (bucket is null || bucket.Count == 0) continue;
                int n = bucket.Count;
                if (n <= ChunkSize)
                {
                    int ci = chunks.Count;
                    var arr = new Item[n];
                    var kArr = new TKey[n];
                    var box = BoundingBox.Empty;
                    for (int i = 0; i < n; i++)
                    {
                        var (it, k) = bucket[i];
                        arr[i] = it;
                        kArr[i] = k;
                        box.Union(it.Box);
                        RecordKey(k, ci);
                    }
                    chunks.Add(new RenderChunk((Status)s, box, arr));
                    keysList.Add(kArr);
                    continue;
                }
                var order = SortByMorton(bucket, static e => e.Item.Box);
                for (int start = 0; start < n; start += ChunkSize)
                {
                    int ci = chunks.Count;
                    int len = Math.Min(ChunkSize, n - start);
                    var arr = new Item[len];
                    var kArr = new TKey[len];
                    var box = BoundingBox.Empty;
                    for (int m = 0; m < len; m++)
                    {
                        var (it, k) = bucket[order[start + m]];
                        arr[m] = it;
                        kArr[m] = k;
                        box.Union(it.Box);
                        RecordKey(k, ci);
                    }
                    chunks.Add(new RenderChunk((Status)s, box, arr));
                    keysList.Add(kArr);
                }
            }

            return new ChunkedRender<TKey>([.. chunks], [.. keysList], single, multi);
        }

        public HashSet<int>? CollectAffectedChunks(HashSet<TKey> excluded)
        {
            if (excluded.Count == 0 || singleChunk.Count == 0) return null;
            HashSet<int>? affected = null;
            foreach (var key in excluded)
            {
                if (!singleChunk.TryGetValue(key, out int ci)) continue;
                affected ??= [];
                if (ci >= 0) affected.Add(ci);
                else if (multiChunks is not null && multiChunks.TryGetValue(key, out var list))
                    for (int i = 0; i < list.Count; i++) affected.Add(list[i]);
            }
            return affected;
        }

        public RenderChunk? BuildFilteredChunk(int chunkIndex, HashSet<TKey> excluded)
        {
            var orig = Chunks[chunkIndex];
            var origItems = orig.Items;
            var kArr = chunkKeys[chunkIndex];
            var kept = new List<Item>(origItems.Count);
            var box = BoundingBox.Empty;
            for (int i = 0; i < origItems.Count; i++)
            {
                if (excluded.Contains(kArr[i])) continue;
                var it = origItems[i];
                kept.Add(it);
                box.Union(it.Box);
            }
            return kept.Count == 0 ? null : new RenderChunk(orig.Status, box, [.. kept]);
        }
    }
}
