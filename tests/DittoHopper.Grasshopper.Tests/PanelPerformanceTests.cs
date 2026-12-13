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
        var state = new PanelState();
        state.Attach(review);
        state.Focus(review.Rows[3]);
        var view = new ReviewPanel.View(review, state, state.Verdict(false), "A → B", false, null, state.Revision);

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
        var state = new PanelState();
        state.Attach(review);
        state.Focus(review.Rows[0]); // the card is part of the cached layout
        var view = new ReviewPanel.View(review, state, state.Verdict(false), "A → B", true, "A note in the card.", state.Revision);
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

    [Fact]
    public void LargeRealisticListColdPaintResizeFocusAndScrollStayFast()
    {
        var a = new SnapshotBuilder();
        var walls = a.Layer("Walls");
        var extraLayers = Enumerable.Range(0, 50).Select(i => a.Layer($"Zone-{i:00}::Panels")).ToList();
        var ids = new List<Guid>(20_000);
        for (int i = 0; i < 20_000; i++)
        {
            var layer = i % 3 == 0 ? walls : extraLayers[i % extraLayers.Count];
            int idx = i;
            ids.Add(a.Object(layer, o => o with { Name = $"Item-{idx:00000}" }));
        }
        var b = a.Clone();
        for (int i = 0; i < ids.Count; i++)
        {
            int idx = i;
            string newName = i % 4 == 0
                ? $"Item-{idx:00000}-Revised-Long-Description-For-Two-Line-Wrapping-In-ReviewPanel"
                : $"Item-{idx:00000}b";
            b.Edit(ids[i], o => o with { Name = newName });
        }
        var (ma, mb) = (a.Build(), b.Build());
        var review = Review.Build(new DiffIndex(ModelDiff.Diff(ma, mb, new DiffSettings { ScopeGlob = "Walls" }), ma, mb));
        Assert.Equal(20_000, review.Rows.Count);
        var state = new PanelState();
        state.Attach(review);

        var panel = new ReviewPanel();
        using var bitmap = new Bitmap(700, 800);
        using var g = Graphics.FromImage(bitmap);
        var body = new RectangleF(20, 20, 466, 548);
        float scroll = 0;

        ReviewPanel.View MakeView() => new(review, state, state.Verdict(false), "A.3dm → B.3dm", false, null, state.Revision);

        var coldSw = Stopwatch.StartNew();
        panel.Paint(g, body, MakeView(), ref scroll, null, 1);
        coldSw.Stop();

        // Check visible row hits are non-overlapping and ordered top-to-bottom.
        var initialRows = panel.Hits.Where(h => h.Part == ReviewPanel.Part.Row).ToList();
        Assert.InRange(initialRows.Count, 2, 40);
        for (int i = 0; i < initialRows.Count - 1; i++)
            Assert.True(initialRows[i].Rect.Bottom <= initialRows[i + 1].Rect.Top + 0.01f,
                $"Overlap between row {i} ({initialRows[i].Rect}) and {i + 1} ({initialRows[i + 1].Rect})");

        // 20 width-changing resize frames.
        var resizeSw = Stopwatch.StartNew();
        for (int i = 0; i < 20; i++)
        {
            var resized = new RectangleF(20, 20, 340 + i * 10, 548);
            panel.Paint(g, resized, MakeView(), ref scroll, null, 1);
        }
        resizeSw.Stop();

        // 20 focus switches (including deep rows + card build).
        var focusSw = Stopwatch.StartNew();
        for (int i = 0; i < 20; i++)
        {
            state.Focus(review.Rows[(i * 997) % review.Rows.Count]);
            panel.Paint(g, body, MakeView(), ref scroll, null, 1);
        }
        focusSw.Stop();

        // 50 warm scroll + hover repaints.
        var warmView = MakeView();
        long beforeBytes = GC.GetAllocatedBytesForCurrentThread();
        var warmSw = Stopwatch.StartNew();
        for (int i = 0; i < 50; i++)
        {
            scroll = (i * 17_389f) % panel.MaxScroll;
            panel.Paint(g, body, warmView, ref scroll, review.Rows[i], 1);
        }
        warmSw.Stop();
        double warmMs = warmSw.Elapsed.TotalMilliseconds / 50;
        double warmKb = (GC.GetAllocatedBytesForCurrentThread() - beforeBytes) / 1024.0 / 50;

        output.WriteLine($"20k rows: cold {coldSw.Elapsed.TotalMilliseconds:0.0} ms; resize {resizeSw.Elapsed.TotalMilliseconds / 20:0.0} ms/frame; focus {focusSw.Elapsed.TotalMilliseconds / 20:0.0} ms/switch; warm {warmMs:0.00} ms and {warmKb:0.0} KB/repaint");

        Assert.True(coldSw.Elapsed.TotalMilliseconds < 250, $"cold {coldSw.Elapsed.TotalMilliseconds:0.0} ms");
        Assert.True(resizeSw.Elapsed.TotalMilliseconds < 400, $"20 resizes {resizeSw.Elapsed.TotalMilliseconds:0.0} ms");
        Assert.True(focusSw.Elapsed.TotalMilliseconds < 250, $"20 focuses {focusSw.Elapsed.TotalMilliseconds:0.0} ms");
        Assert.True(warmMs < 15, $"warm {warmMs:0.00} ms");
        Assert.True(warmKb < 128, $"warm {warmKb:0.0} KB");

        // Scrolling to bottom reaches the last row cleanly.
        var lastRow = review.Rows[^1];
        scroll = panel.MaxScroll;
        panel.Paint(g, body, warmView, ref scroll, null, 1);
        Assert.Contains(panel.Hits, h => h.Part == ReviewPanel.Part.Row && ReferenceEquals(h.Row, lastRow));

        // Deep focused row FocusExtent aligns accurately with the row when scrolled to FocusExtent.Top.
        var deep = review.Rows[15_000];
        state.Focus(deep);
        panel.Paint(g, body, MakeView(), ref scroll, null, 1);
        Assert.False(panel.FocusExtent.IsEmpty);
        scroll = panel.FocusExtent.Top;
        panel.Paint(g, body, MakeView(), ref scroll, null, 1);
        var deepHit = panel.Hits.FirstOrDefault(h => h.Part == ReviewPanel.Part.Row && ReferenceEquals(h.Row, deep));
        Assert.Equal(ReviewPanel.Part.Row, deepHit.Part);
        Assert.Contains(panel.Hits, h => h.Part == ReviewPanel.Part.Zoom && ReferenceEquals(h.Row, deep));
    }

    [Fact]
    public void StationaryPanUsesBitmapCacheAndPreservesShiftedHitsAcrossZooms()
    {
        var a = new SnapshotBuilder();
        var layer = a.Layer("Walls");
        var ids = Enumerable.Range(0, 100).Select(i => a.Object(layer, o => o with { Name = $"W-{i:000}" })).ToList();
        var b = a.Clone();
        foreach (var (id, i) in ids.Select((id, i) => (id, i))) b.Edit(id, o => o with { Name = $"Wall {i:000}" });
        var (ma, mb) = (a.Build(), b.Build());
        var review = Review.Build(new DiffIndex(ModelDiff.Diff(ma, mb), ma, mb));
        var state = new PanelState();
        state.Attach(review);
        state.Focus(review.Rows[1]);
        var view = new ReviewPanel.View(review, state, state.Verdict(false), "A.3dm → B.3dm", false, null, state.Revision);

        var panel = new ReviewPanel();
        using var bmp = new Bitmap(900, 1200);
        using var g = Graphics.FromImage(bmp);
        var body0 = new RectangleF(20, 20, 466, 548);
        float s1 = 45f;
        // Frame 1 (direct)
        panel.Paint(g, body0, view, ref s1, null, 1);
        var baselineHits = panel.Hits.Select(h => (h.Part, h.Rect, h.Index, h.Row)).ToList();
        var baseListArea = panel.ListArea;

        // Frame 2 (same state -> promotes to bitmap cache)
        float s2 = s1;
        panel.Paint(g, body0, view, ref s2, null, 1);
        Assert.Equal(s1, s2);

        // Frame 3 (pan body origin -> hits offscreen bitmap and shifts Hit rects accurately)
        const float dx = 35f, dy = 27f;
        var pannedBody = new RectangleF(body0.X + dx, body0.Y + dy, body0.Width, body0.Height);
        float s3 = s1;
        panel.Paint(g, pannedBody, view, ref s3, null, 1);
        Assert.Equal(s1, s3);
        Assert.Equal(baselineHits.Count, panel.Hits.Count);
        for (int i = 0; i < baselineHits.Count; i++)
        {
            Assert.Equal(baselineHits[i].Part, panel.Hits[i].Part);
            Assert.Equal(baselineHits[i].Index, panel.Hits[i].Index);
            Assert.Same(baselineHits[i].Row, panel.Hits[i].Row);
            Assert.Equal(baselineHits[i].Rect.X + dx, panel.Hits[i].Rect.X, 3);
            Assert.Equal(baselineHits[i].Rect.Y + dy, panel.Hits[i].Rect.Y, 3);
            Assert.Equal(baselineHits[i].Rect.Width, panel.Hits[i].Rect.Width, 3);
            Assert.Equal(baselineHits[i].Rect.Height, panel.Hits[i].Rect.Height, 3);
        }
        Assert.Equal(baseListArea.X + dx, panel.ListArea.X, 3);
        Assert.Equal(baseListArea.Y + dy, panel.ListArea.Y, 3);

        // Zoom change (2x) invalidates and paints crisp at 2x scale, keeping canvas-space hits consistent.
        using var bmp2 = new Bitmap(1200, 1400);
        using var g2 = Graphics.FromImage(bmp2);
        g2.ScaleTransform(2f, 2f);
        float sZoom = s1;
        panel.Paint(g2, body0, view, ref sZoom, null, 2f);
        Assert.Equal(baselineHits.Count, panel.Hits.Count);

        // ReleaseCache + repaint works cleanly.
        panel.ReleaseCache();
        float s4 = s1;
        panel.Paint(g, body0, view, ref s4, null, 1);
        Assert.Equal(baselineHits.Count, panel.Hits.Count);
    }
}
