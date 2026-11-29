using System.Diagnostics;
using System.Drawing;
using DittoHopper.Core;
using DittoHopper.Core.Tests;
using Xunit;
using Xunit.Abstractions;

namespace DittoHopper.Grasshopper.Tests;

/// <summary>
/// The panel's repaint cost on a large review, without Rhino: the layout is kept between paints, and only the rows in
/// view are drawn and hit-tested. The bounds are generous (a slow machine passes); they catch a return to laying out
/// every row on every paint, which cost milliseconds and megabytes.
/// </summary>
public sealed class PanelPerformanceTests(ITestOutputHelper output)
{
    [Fact]
    public void AWarmRepaintOf5000RowsDrawsOnlyWhatIsInView()
    {
        var a = new SnapshotBuilder();
        var layer = a.Layer("Walls");
        var ids = Enumerable.Range(0, 5000).Select(i => a.Object(layer, o => o with { Name = $"W-{i:0000}" })).ToList();
        var b = a.Clone();
        foreach (var (id, i) in ids.Select((id, i) => (id, i))) b.Edit(id, o => o with { Name = $"Wall {i:0000}" });
        var (ma, mb) = (a.Build(), b.Build());
        var review = Review.Build(new DiffIndex(ModelDiff.Diff(ma, mb), ma, mb));
        Assert.Equal(5000, review.Rows.Count);
        var checklist = new ReviewChecklist();
        checklist.Attach(review);
        checklist.Focus(review.Rows[3]);
        var view = new ReviewPanel.View(review, checklist, checklist.Verdict(false), "A → B", false, null, checklist.Revision);

        var panel = new ReviewPanel();
        using var bitmap = new Bitmap(600, 700);
        using var g = Graphics.FromImage(bitmap);
        var body = new RectangleF(20, 20, 466, 548);
        float scroll = 0;
        var cold = Stopwatch.StartNew();
        panel.Paint(g, body, view, ref scroll, null, 1);
        cold.Stop();
        Assert.True(panel.MaxScroll > 100_000, $"content {panel.ContentHeight}");
        int rowHits = panel.Hits.Count(h => h.Part == ReviewPanel.Part.Row);
        Assert.InRange(rowHits, 1, 40); // the rows in view, not 5,000

        const int repaints = 50;
        long before = GC.GetAllocatedBytesForCurrentThread();
        var warm = Stopwatch.StartNew();
        for (int i = 0; i < repaints; i++)
        {
            scroll = i * 997 % panel.MaxScroll; // scrolling around: the layout stays, the visible rows change
            panel.Paint(g, body, view, ref scroll, review.Rows[i], 1);
        }
        warm.Stop();
        double ms = warm.Elapsed.TotalMilliseconds / repaints;
        double kb = (GC.GetAllocatedBytesForCurrentThread() - before) / 1024.0 / repaints;
        output.WriteLine($"cold {cold.Elapsed.TotalMilliseconds:0} ms; warm {ms:0.00} ms and {kb:0} KB per repaint");
        Assert.True(ms < 25, $"{ms:0.00} ms per warm repaint");
        Assert.True(kb < 256, $"{kb:0} KB per warm repaint");
    }

    /// <summary>
    /// Sol's repro: the cached layout (the focused row's card included) must not keep the Graphics of the paint that
    /// built it. Repainting the same revision with a fresh Graphics, after the first was disposed, must not throw.
    /// </summary>
    [Fact]
    public void RepaintingTheSameRevisionWithAFreshGraphicsWorks()
    {
        var a = new SnapshotBuilder();
        var walls = a.Layer("Walls");
        var grid = a.Layer("Grid");
        var w = a.Object(walls, o => o with { Name = "W-01" });
        var g0 = a.Object(grid, o => o with { Name = "Grid-A" });
        var b = a.Clone();
        b.Edit(w, o => o with { Name = "W-01b" });
        b.Edit(g0, o => o with { Color = new Sourced<int>(unchecked((int)0xFFFF0000), ValueSource.ByObject) });
        var (ma, mb) = (a.Build(), b.Build());
        var review = Review.Build(new DiffIndex(ModelDiff.Diff(ma, mb, new DiffSettings { ScopeGlob = "Walls" }), ma, mb));
        var checklist = new ReviewChecklist();
        checklist.Attach(review);
        checklist.Focus(review.Rows[0]); // the card is part of the cached layout
        var view = new ReviewPanel.View(review, checklist, checklist.Verdict(false), "A → B", true, "A note in the card.", checklist.Revision);
        var panel = new ReviewPanel();
        var body = new RectangleF(10, 10, 466, 548);
        float scroll = 0;
        using (var first = new Bitmap(500, 600))
        using (var g = Graphics.FromImage(first))
            panel.Paint(g, body, view, ref scroll, null, 1);
        var hits = panel.Hits.Select(h => (h.Part, h.Rect)).ToList();
        using var second = new Bitmap(500, 600);
        using var g2 = Graphics.FromImage(second);
        panel.Paint(g2, body, view, ref scroll, null, 1); // threw ArgumentException from MeasureString before
        Assert.Equal(hits, panel.Hits.Select(h => (h.Part, h.Rect)));
        Assert.Contains(panel.Hits, h => h.Part == ReviewPanel.Part.Zoom);
    }
}
