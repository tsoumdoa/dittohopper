using System.Diagnostics;
using Xunit;
using Xunit.Abstractions;

namespace DittoHopper.Core.Tests;

/// <summary>
/// What a row shows (<see cref="PanelState.ShownObjects"/>) on a large review: memoized per review and chips, with a fast
/// path for a row of one change set, so a pass over 10,000 one-object rows (the viewport's, or the list's) allocates
/// little, and a focus or layout change doesn't compute it again (review round 3, item 6).
/// </summary>
public sealed class ShownObjectsPerformanceTests(ITestOutputHelper output)
{
    [Fact]
    public void APassOver10000OneObjectRowsAllocatesLittle()
    {
        var a = new SnapshotBuilder();
        var layer = a.Layer("Walls");
        var ids = Enumerable.Range(0, 10_000).Select(i => a.Object(layer, o => o with { Name = $"W-{i:00000}" })).ToList();
        var b = a.Clone();
        foreach (var (id, i) in ids.Select((id, i) => (id, i))) b.Edit(id, o => o with { Name = $"Wall {i:00000}" });
        var (ma, mb) = (a.Build(), b.Build());
        var review = Review.Build(new DiffIndex(ModelDiff.Diff(ma, mb), ma, mb));
        Assert.Equal(10_000, review.Rows.Count);
        var state = new PanelState();
        state.Attach(review);

        long Pass()
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            int shown = 0;
            foreach (var row in state.Drawn) shown += state.ShownObjects(row).Count;
            Assert.Equal(10_000, shown);
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }
        long first = Pass();
        state.Focus(review.Rows[5]); // a focus change: nothing to compute again
        long second = Pass();
        output.WriteLine($"first pass {first / 1024.0:0} KB, after a focus change {second / 1024.0:0} KB");
        Assert.True(first < 2 * 1024 * 1024, $"{first / 1024.0:0} KB on the first pass");
        Assert.True(second < 512 * 1024, $"{second / 1024.0:0} KB after a focus change");
    }

    [Fact]
    public void LargeRealisticReviewBuildObjectsOfAndCardStayFast()
    {
        var a = new SnapshotBuilder();
        var layers = Enumerable.Range(0, 100).Select(i => a.Layer($"Layer-{i:000}")).ToList();
        var mats = Enumerable.Range(0, 50).Select(i => { var id = a.NewId(); a.Materials.Add(new TableRecord { Id = id, Name = $"Mat-{i:00}" }); return id; }).ToList();
        var ltypes = Enumerable.Range(0, 50).Select(i => { var id = a.NewId(); a.Linetypes.Add(new TableRecord { Id = id, Name = $"Lt-{i:00}" }); return id; }).ToList();
        var blocks = Enumerable.Range(0, 20).Select(i => a.Block($"Blk-{i:00}", content: (ulong)(i + 1))).ToList();
        var groups = Enumerable.Range(0, 20).Select(i => a.Group($"Grp-{i:00}")).ToList();

        var ids = new List<Guid>(10_000);
        for (int i = 0; i < 10_000; i++)
        {
            var layer = layers[i % layers.Count];
            var mat = mats[i % mats.Count];
            var lt = ltypes[i % ltypes.Count];
            var grp = groups[i % groups.Count];
            if (i % 50 == 0)
            {
                var def = blocks[(i / 50) % blocks.Count];
                ids.Add(a.Instance(layer, def, Xform.Identity));
            }
            else
            {
                int idx = i;
                ids.Add(a.Object(layer, o => o with
                {
                    Name = $"Obj-{idx:00000}",
                    Material = new Sourced<Guid>(mat, ValueSource.ByObject),
                    Linetype = new Sourced<Guid>(lt, ValueSource.ByObject),
                    GroupIds = [grp],
                }));
            }
        }

        var b = a.Clone();
        // ~60 table events across layers, materials, linetypes, blocks, groups.
        for (int i = 0; i < 20; i++) b.EditLayer(layers[i], l => l with { Name = $"LayerRenamed-{i:000}" });
        for (int i = 0; i < 15; i++) b.Materials[i] = b.Materials[i] with { Name = $"MatRenamed-{i:00}" };
        for (int i = 0; i < 15; i++) b.Linetypes[i] = b.Linetypes[i] with { Name = $"LtRenamed-{i:00}" };
        for (int i = 0; i < 5; i++) b.EditBlock(blocks[i], blk => blk with { Name = $"BlkRenamed-{i:00}" });
        for (int i = 0; i < 5; i++) b.Groups[i] = b.Groups[i] with { Name = $"GrpRenamed-{i:00}" };

        // 5,000-object shared color ChangeSet + 4,900 individual name edits + 50 user-text keys.
        for (int i = 0; i < 5000; i++)
            b.Edit(ids[i], o => o with { Color = new Sourced<int>(unchecked((int)0xFF112233), ValueSource.ByObject) });
        for (int i = 5000; i < 9900; i++)
        {
            int idx = i;
            if (idx % 50 != 0)
                b.Edit(ids[i], o => o with { Name = $"Edited-{idx:00000}" });
        }
        for (int k = 0; k < 50; k++)
        {
            string key = $"ut-{k:00}";
            b.Edit(ids[k], o => o with { UserText = new Dictionary<string, string>(o.UserText) { [key] = "v2" } });
        }

        var (ma, mb) = (a.Build(), b.Build());
        var diff = ModelDiff.Diff(ma, mb);
        var index = new DiffIndex(diff, ma, mb);

        var sw = Stopwatch.StartNew();
        var review = Review.Build(index);
        var bigRow = review.Rows.OrderByDescending(r => r.Objects.Count).First();
        var card = review.Card(bigRow);
        var state = new PanelState();
        state.Attach(review);
        _ = state.Shown;
        _ = state.Drawn;
        _ = state.Changes;
        int modCount = state.Count(RowFilter.Modified);
        for (int i = 0; i < 50; i++) state.Move(+1);
        long buildCardStateMs = sw.ElapsedMilliseconds;

        var byObjSw = Stopwatch.StartNew();
        var byObject = review.ObjectGroups(ObjectGrouping.ByObject);
        byObjSw.Stop();

        output.WriteLine($"build+card+state+50moves: {buildCardStateMs} ms ({review.Rows.Count} rows, bigRow={bigRow.Objects.Count} objs, modCount={modCount}); lazy ByObject: {byObjSw.ElapsedMilliseconds} ms ({byObject.Count} groups)");
        Assert.True(bigRow.Objects.Count >= 5000);
        Assert.NotEmpty(card.Changed);
        Assert.NotEmpty(byObject);
        Assert.True(buildCardStateMs < 5000, $"Review build+card+state took {buildCardStateMs} ms");
    }

    [Fact]
    public void LazySideIndexAndIsUnderHandleAllTableKindsAndZeroTableEvents()
    {
        Assert.True(DiffIndex.IsUnder("Walls", "walls"));
        Assert.True(DiffIndex.IsUnder("Walls::Interior", "walls"));
        Assert.True(DiffIndex.IsUnder("Walls::Interior::Trim", "WALLS::INTERIOR"));
        Assert.True(DiffIndex.IsUnder("Walls::", "Walls"));
        Assert.False(DiffIndex.IsUnder("Walls:", "Walls"));
        Assert.False(DiffIndex.IsUnder("Walls2::Interior", "Walls"));
        Assert.False(DiffIndex.IsUnder("Walls::Interior", null));
        Assert.False(DiffIndex.IsUnder(null, "Walls"));

        // 1. Zero table events fast-path in Painted/ThroughTables.
        var a0 = new SnapshotBuilder();
        var l0 = a0.Layer("Walls");
        var o0 = a0.Object(l0, o => o with { Name = "Plain" });
        var b0 = a0.Clone();
        b0.Edit(o0, o => o with { Name = "Plain-2" });
        var idx0 = new DiffIndex(ModelDiff.Diff(a0.Build(), b0.Build()), a0.Build(), b0.Build());
        Assert.Empty(idx0.ChangedThroughTables);

        // 2. All table kinds queried through ObjectsOf & ChangedThroughTables (including >8 groups per object).
        var a = new SnapshotBuilder();
        var parentLayer = a.Layer("Building");
        var walls = a.Layer("Walls", parent: parentLayer);
        var mat = a.NewId();
        a.Materials.Add(new TableRecord { Id = mat, Name = "Concrete" });
        var lt = a.NewId();
        a.Linetypes.Add(new TableRecord { Id = lt, Name = "Dashed" });
        var grpIds = Enumerable.Range(0, 10).Select(i => a.Group($"G-{i:00}")).ToList();
        var blk = a.Block("Window", content: 42);

        a.EditLayer(walls, l => l with { MaterialId = mat, LinetypeId = lt });
        var byObj = a.Object(walls, o => o with
        {
            Name = "Custom",
            Material = new Sourced<Guid>(mat, ValueSource.ByObject),
            Linetype = new Sourced<Guid>(lt, ValueSource.ByObject),
            GroupIds = grpIds,
        });
        var byLayer = a.Object(walls, o => o with
        {
            Name = "ByLayer",
            Material = new Sourced<Guid>(Guid.Empty, ValueSource.ByLayer),
            Linetype = new Sourced<Guid>(Guid.Empty, ValueSource.ByLayer),
            GroupIds = [grpIds[0], grpIds[0], grpIds[1]],
        });
        var inst = a.Instance(parentLayer, blk, Xform.Identity);

        var b = a.Clone();
        b.EditLayer(parentLayer, l => l with { Name = "Building2" });
        b.Materials[0] = b.Materials[0] with { Name = "Concrete-v2" };
        b.Linetypes[0] = b.Linetypes[0] with { Name = "Dashed-v2" };
        b.EditBlock(blk, d => d with { Name = "Window-v2" });
        b.Groups[9] = b.Groups[9] with { Name = "G-09-renamed" };

        var (ma, mb) = (a.Build(), b.Build());
        var diff = ModelDiff.Diff(ma, mb);
        var idx = new DiffIndex(diff, ma, mb);

        Assert.Contains(byObj, idx.ChangedThroughTables);
        Assert.Contains(byLayer, idx.ChangedThroughTables);
        Assert.Contains(inst, idx.ChangedThroughTables);

        var layerEvt = diff.TableEvents.Single(e => e.Table == TableKind.Layer);
        var layerObjs = idx.ObjectsOf(layerEvt);
        Assert.Contains(new ObjectPair(byObj, byObj), layerObjs);
        Assert.Contains(new ObjectPair(inst, inst), layerObjs);

        var groupEvt = diff.TableEvents.Single(e => e.Table == TableKind.Group);
        Assert.Single(idx.ObjectsOf(groupEvt), new ObjectPair(byObj, byObj));

        var matEvt = diff.TableEvents.Single(e => e.Table == TableKind.Material);
        Assert.Equal(2, idx.ObjectsOf(matEvt).Count);

        var ltEvt = diff.TableEvents.Single(e => e.Table == TableKind.Linetype);
        Assert.Equal(2, idx.ObjectsOf(ltEvt).Count);

        var blkEvt = diff.TableEvents.Single(e => e.Table == TableKind.Block);
        Assert.Single(idx.ObjectsOf(blkEvt), new ObjectPair(inst, inst));
    }

    [Fact]
    public void LayerSubtreeObjectsOfPreservesInterleavedSnapshotOrderAndSupportsConcurrentFirstAccess()
    {
        var a = new SnapshotBuilder();
        var parentLayer = a.Layer("Building");
        var childLayer = a.Layer("Walls", parent: parentLayer);
        var reparentedHost = a.Layer("Archive");
        var movedChild = a.Layer("Fixtures", parent: reparentedHost);

        // Interleave objects across parent and child layers in snapshot order: [child1, parent1, child2].
        var child1 = a.Object(childLayer, o => o with { Name = "Child-1" });
        var parent1 = a.Object(parentLayer, o => o with { Name = "Parent-1" });
        var child2 = a.Object(childLayer, o => o with { Name = "Child-2" });
        var moved1 = a.Object(movedChild, o => o with { Name = "Moved-1" });
        var parent2 = a.Object(parentLayer, o => o with { Name = "Parent-2" });
        var moved2 = a.Object(movedChild, o => o with { Name = "Moved-2" });

        // Rename event on parentLayer; reparent event moving movedChild under parentLayer.
        var b = a.Clone();
        b.EditLayer(parentLayer, l => l with { Name = "BuildingRenamed" });
        var renamedDiff = ModelDiff.Diff(a.Build(), b.Build());
        var renamedIdx = new DiffIndex(renamedDiff, a.Build(), b.Build());
        var renameEvt = renamedDiff.TableEvents.Single(e => e.Table == TableKind.Layer && e.Kind == TableEventKind.Renamed);

        var expectedRenameOrder = new[]
        {
            new ObjectPair(child1, child1),
            new ObjectPair(parent1, parent1),
            new ObjectPair(child2, child2),
            new ObjectPair(parent2, parent2),
        };
        var results = new IReadOnlyList<ObjectPair>[8];
        Parallel.For(0, 8, i => results[i] = renamedIdx.ObjectsOf(renameEvt));
        for (int i = 0; i < 8; i++) Assert.Equal(expectedRenameOrder, results[i]);

        // Separate diff with Reparented event on a non-renamed subtree.
        var c = a.Clone();
        c.EditLayer(movedChild, l => l with { ParentId = parentLayer });
        var (mcA, mcB) = (a.Build(), c.Build());
        var reparentDiff = ModelDiff.Diff(mcA, mcB);
        var reparentIdx = new DiffIndex(reparentDiff, mcA, mcB);
        var reparentEvt = reparentDiff.TableEvents.Single(e => e.Table == TableKind.Layer && e.Kind == TableEventKind.Reparented);
        Assert.Equal([new ObjectPair(moved1, moved1), new ObjectPair(moved2, moved2)], reparentIdx.ObjectsOf(reparentEvt));
    }
}
