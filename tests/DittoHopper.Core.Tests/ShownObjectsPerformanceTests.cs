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
}
