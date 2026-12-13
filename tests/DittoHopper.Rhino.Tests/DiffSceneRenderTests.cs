using System.Diagnostics;
using System.Drawing;
using DittoHopper.Core;
using DittoHopper.Rhino;
using Rhino;
using Rhino.Display;
using Rhino.FileIO;
using Rhino.Geometry;
using Xunit;
using Xunit.Abstractions;
using Point = Rhino.Geometry.Point;

namespace DittoHopper.Rhino.Tests;

/// <summary>
/// Headless Rhino verification for <see cref="DiffScene.ChunkedRender"/>, outline caching, mirrored block transforms,
/// key-filtered chunk rebuilds, and real <see cref="ViewCapture"/> pipeline drawing without mutating input snapshots.
/// </summary>
[Collection("Rhino")]
[Trait("Category", "RhinoIntegration")]
public sealed class DiffSceneRenderTests(RhinoHost host, ITestOutputHelper output)
{
    [RhinoFact]
    public void ChunkedRenderBatchesLinearGeometryPreservesCurvedFallbacksAndDrawsCleanlyInRhino() => host.Run(() =>
    {
        using var a = new File3dm();
        using var b = new File3dm();
        foreach (var f in new[] { a, b }) Model.Setup(f);
        int wallsA = Model.Layer(a, "Walls");
        int wallsB = Model.Layer(b, "Walls");

        // Block with a mirrored instance (Determinant < 0) and a box extrusion/brep member.
        var blkBox = Brep.CreateFromBox(new BoundingBox(0, 0, 0, 500, 500, 500));
        int blkB = Model.Block(b, "UnitBlk", [blkBox], [new global::Rhino.DocObjects.ObjectAttributes { LayerIndex = wallsB }]);
        b.Objects.AddInstanceObject(blkB, Transform.Mirror(Plane.WorldYZ), Model.Attr(wallsB, "mirrored-blk"));

        // > 256 Modified/Added items across two spatial clusters so Morton chunking creates multiple chunks.
        for (int i = 0; i < 320; i++)
        {
            double x = (i % 20) * 1000.0;
            double y = (i / 20) * 1000.0;
            var uid = $"item-{i:000}";

            var boxA = Brep.CreateFromBox(new BoundingBox(x, y, 0, x + 200, y + 200, 300));
            var boxB = Brep.CreateFromBox(new BoundingBox(x + 25, y, 0, x + 225, y + 200, 300));
            var atA = Model.Attr(wallsA, uid, uid);
            var atB = Model.Attr(wallsB, uid, uid);
            a.Objects.AddBrep(boxA, atA);
            b.Objects.AddBrep(boxB, atB);
        }

        // Curved Brep (cylinder), Extrusion, Mesh, LineCurve, PolylineCurve, ArcCurve, Point.
        var cyl = new Cylinder(new Circle(new Point3d(-2000, 0, 0), 150), 800).ToBrep(true, true);
        b.Objects.AddBrep(cyl, Model.Attr(wallsB, "curved-brep", "curved-brep"));

        var extProfile = new PolylineCurve([Point3d.Origin, new Point3d(300, 0, 0), new Point3d(300, 300, 0), Point3d.Origin]);
        var ext = Extrusion.Create(extProfile, 400, true);
        if (ext is not null) b.Objects.AddExtrusion(ext, Model.Attr(wallsB, "ext", "ext"));

        var mesh = Mesh.CreateFromBox(new BoundingBox(-1500, 0, 0, -1000, 400, 400), 2, 2, 2);
        b.Objects.AddMesh(mesh, Model.Attr(wallsB, "mesh", "mesh"));

        b.Objects.AddCurve(new LineCurve(new Point3d(0, -1000, 0), new Point3d(500, -1000, 0)), Model.Attr(wallsB, "line", "line"));
        b.Objects.AddCurve(new PolylineCurve([new Point3d(0, -1500, 0), new Point3d(300, -1500, 0), new Point3d(300, -1200, 0)]), Model.Attr(wallsB, "poly", "poly"));
        b.Objects.AddCurve(new ArcCurve(new Circle(new Point3d(-500, -1000, 0), 200)), Model.Attr(wallsB, "arc", "arc"));
        b.Objects.AddPoint(new Point3d(-800, -1000, 0), Model.Attr(wallsB, "pt", "pt"));

        using var sa = RhinoSnapshot.FromFile(a, "A");
        using var sb = RhinoSnapshot.FromFile(b, "B");
        var diff = RhinoDiff.Diff(sa, sb);
        var run = new DiffRun(diff, sa, sb);
        using var rhino = RhinoDoc.CreateHeadless(null);
        var sceneItems = DiffScene.Build(run, ghost: true, rhino);

        // 1. Non-keyed ChunkedRender batches into multiple chunks and builds meshes + wires lazily cleanly.
        var render = DiffScene.ChunkedRender.Build(sceneItems);
        Assert.True(render.ChunkCount >= 3, $"Expected >= 3 chunks across Modified/Added/Previous, got {render.ChunkCount}");
        Assert.All(render.Chunks, c =>
        {
            Assert.False(c.IsShadedBuilt);
            Assert.False(c.IsWiresBuilt);
        });
        render.EnsureAllBuiltForTesting();
        Assert.All(render.Chunks, c =>
        {
            Assert.True(c.IsShadedBuilt);
            Assert.True(c.IsWiresBuilt);
            Assert.True(c.Box.IsValid);
        });

        int totalBrepLines = render.Chunks.Sum(c => c.BrepEdgeLineCount);
        int totalCurveLines = render.Chunks.Sum(c => c.CurveLineCount);
        int totalPoints = render.Chunks.Sum(c => c.PointCount);
        int totalWireMeshVerts = render.Chunks.Sum(c => c.WireMeshVertexCount);
        int totalShadedVerts = render.Chunks.Sum(c => c.ShadedMeshVertexCount);
        int totalFallbackWires = render.Chunks.Sum(c => c.FallbackWireCount);

        output.WriteLine($"chunks={render.ChunkCount}, brepLines={totalBrepLines}, curveLines={totalCurveLines}, points={totalPoints}, wireMeshVerts={totalWireMeshVerts}, shadedVerts={totalShadedVerts}, fallbackWires={totalFallbackWires}");

        Assert.True(totalBrepLines >= 320 * 12); // linear boxes batched
        Assert.True(totalCurveLines >= 3); // LineCurve (1) + PolylineCurve (2)
        Assert.Equal(1, totalPoints);
        Assert.True(totalWireMeshVerts >= mesh.Vertices.Count);
        Assert.True(totalShadedVerts > 0);
        // Curved cylinder + arc stay in fallback wires (exact visual parity)
        Assert.True(totalFallbackWires >= 2);

        // 2. OutlineShared & Outline return identical polyline counts and mutating returned outlines does not corrupt cache.
        var prevItem = sceneItems.First(i => i.Status == DiffScene.Status.Previous);
        var o1 = DiffScene.Outline(prevItem);
        var o2 = DiffScene.OutlineShared(prevItem);
        Assert.Equal(o1.Count, o2.Count);
        Assert.True(o1.Count > 0);
        int origCount = o1[0].Count;
        o1[0].Clear();
        Assert.Equal(origCount, DiffScene.Outline(prevItem)[0].Count);
        Assert.Equal(origCount, DiffScene.OutlineShared(prevItem)[0].Count);
        for (int i = 1; i < o1.Count; i++)
            Assert.Equal(o1[i].Count, o2[i].Count);

        // 2b. Negative-determinant (mirrored) block transform computes outward normals & mirrored coordinates.
        var mirroredBox = Brep.CreateFromBox(new BoundingBox(100, 0, 0, 300, 200, 200));
        var mirroredItem = new DiffScene.Item(mirroredBox, DiffScene.Status.Added, Transform.Mirror(Plane.WorldYZ), Guid.NewGuid());
        var mirroredRender = DiffScene.ChunkedRender.Build([mirroredItem]);
        var mirroredChunk = Assert.Single(mirroredRender.Chunks);
        mirroredChunk.EnsureShaded();
        var mergedMirror = Assert.Single(mirroredChunk.ShadedMeshesForTesting!);
        var center = new Point3d(-200, 100, 100);
        Assert.All(mergedMirror.Vertices, v => Assert.InRange(v.X, -300.1, -99.9));
        // Stored vertex normals used for GPU shading must point outward before recomputing face normals.
        Assert.Equal(mergedMirror.Vertices.Count, mergedMirror.Normals.Count);
        for (int vi = 0; vi < mergedMirror.Vertices.Count; vi++)
        {
            var vp = (Point3d)mergedMirror.Vertices[vi];
            var vn = (Vector3d)mergedMirror.Normals[vi];
            Assert.True(vn.Length > 0.5, $"Mirrored vertex {vi} stored normal was zero: {vn}");
            Assert.True(vn * (vp - center) > 0, $"Mirrored vertex {vi} stored normal pointed inward: {vn}");
        }
        mergedMirror.FaceNormals.ComputeFaceNormals();
        for (int fi = 0; fi < mergedMirror.Faces.Count; fi++)
        {
            var fc = mergedMirror.Faces.GetFaceCenter(fi);
            var fn = (Vector3d)mergedMirror.FaceNormals[fi];
            Assert.True(fn * (fc - center) > 0, $"Mirrored face {fi} normal pointed inward: {fn}");
        }

        // 3. Keyed ChunkedRender<Guid> identifies affected chunks across >= 3 chunks with repeated keys per chunk.
        var multiKey = Guid.NewGuid();
        var spanItems = new List<DiffScene.Item>(600);
        for (int i = 0; i < 600; i++)
        {
            var pos = new Point3d(i * 50, 0, 0);
            bool isMulti = i is 0 or 1 or 260 or 261 or 540 or 541;
            var id = isMulti ? multiKey : Guid.NewGuid();
            spanItems.Add(new DiffScene.Item(new global::Rhino.Geometry.Point(pos), DiffScene.Status.Modified, Transform.Identity, id));
        }
        var keyed = DiffScene.ChunkedRender<Guid>.Build(spanItems, static it => it, static it => it.Id);
        Assert.Equal(3, keyed.Chunks.Count);
        var exclude = new HashSet<Guid> { multiKey };
        var affected = keyed.CollectAffectedChunks(exclude);
        Assert.NotNull(affected);
        Assert.Equal(3, affected!.Count);
        foreach (int ci in affected)
        {
            var filtered = keyed.BuildFilteredChunk(ci, exclude);
            Assert.NotNull(filtered);
            Assert.DoesNotContain(filtered!.Items, it => it.Id == multiKey);
            Assert.Equal(keyed.Chunks[ci].Items.Count - 2, filtered.Items.Count);
            filtered.EnsureShaded();
            filtered.EnsureWires();
        }

        // 4. Verify polyline chunking bounds unconditionally, and exercise real DisplayPipeline when Rhino has a window.
        var ghostPolys = sceneItems.Where(i => i.Status == DiffScene.Status.Previous).SelectMany(DiffScene.OutlineShared).ToList();
        var polyChunks = DiffScene.ChunkPolylines(ghostPolys);
        Assert.NotEmpty(polyChunks);
        Assert.All(polyChunks, pc =>
        {
            Assert.True(pc.Count > 0);
            Assert.True(pc.Box.IsValid);
        });

        if (RhinoHost.ScreenshotFolder is not null)
        {
            var view = rhino.Views.FirstOrDefault() ?? rhino.Views.Add("TestView", DefinedViewportProjection.Perspective, new Rectangle(0, 0, 400, 300), true);
            view.ActiveViewport.DisplayMode = DisplayModeDescription.FindByName("Shaded") ?? view.ActiveViewport.DisplayMode;
            var conduit = new TestSceneConduit(render, ghostPolys.Take(5).ToList())
            {
                Enabled = true,
            };
            try
            {
                view.ActiveViewport.ZoomBoundingBox(conduit.Box);
                var cap = new ViewCapture { Width = 320, Height = 240, ScaleScreenItems = false };
                using var bmp = cap.CaptureToBitmap(view);
                Assert.NotNull(bmp);
                Assert.Equal(320, bmp!.Width);
            }
            finally
            {
                conduit.Enabled = false;
            }
        }
    });

    private sealed class TestSceneConduit : DisplayConduit
    {
        private readonly DiffScene.ChunkedRender render;
        private readonly IReadOnlyList<Polyline> ghostLines;
        private readonly (int Start, int Count, BoundingBox Box)[] ghostChunks;
        public BoundingBox Box { get; }

        public TestSceneConduit(DiffScene.ChunkedRender render, IReadOnlyList<Polyline> ghostLines)
        {
            this.render = render;
            this.ghostLines = ghostLines;
            ghostChunks = DiffScene.ChunkPolylines(ghostLines);
            var b = BoundingBox.Empty;
            foreach (var c in render.Chunks) b.Union(c.Box);
            Box = b;
        }

        protected override void CalculateBoundingBox(CalculateBoundingBoxEventArgs e) => e.IncludeBoundingBox(Box);

        protected override void PostDrawObjects(DrawEventArgs e)
        {
            render.DrawShadedPreview(e.Display);
            render.DrawWiresPreview(e.Display, 2);
            DiffScene.DrawGhostLines(e.Display, ghostLines, ghostChunks, Color.FromArgb(210, DiffScene.Removed));
        }
    }
}
