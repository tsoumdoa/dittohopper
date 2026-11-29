using System.Drawing;
using System.Windows.Forms;
using DittoHopper.Core;
using DittoHopper.Rhino;
using DittoHopper.Rhino.Tests;
using GH_IO.Serialization;
using Grasshopper.GUI;
using Grasshopper.GUI.Canvas;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Types;
using Rhino;
using Rhino.FileIO;
using Rhino.Geometry;
using Xunit;
using Xunit.Abstractions;

namespace DittoHopper.Grasshopper.Tests;

/// <summary>The Review component, solved headless: outputs, Ok, stale, ticks in the .gh file, the panel's hit regions.</summary>
[Collection("Rhino")]
[Trait("Category", "RhinoIntegration")]
public sealed class ReviewComponentTests(RhinoHost host, ITestOutputHelper output)
{
    /// <summary>Snapshot A and B → Model Diff → Review, with optional Scope and Gate.</summary>
    internal sealed record Definition(GH_Document Doc, SnapshotComponent A, SnapshotComponent B, ModelDiffComponent Diff, ReviewComponent Review)
    {
        public DiffRun Changes => ((ResultGoo)Assert.Single(Gh.Out(Review, 0))).Value;
        public List<IGH_Goo> Focus => Gh.Out(Review, 1);
        public bool Ok => ((GH_Boolean)Assert.Single(Gh.Out(Review, 2))).Value;
        public ReviewRow Row(string name) => Review.Review!.Rows.Single(r => r.Name == name);
        public IGH_Goo DiffOutput => Assert.Single(Gh.Out(Diff, 4));
    }

    /// <summary>B from <paramref name="b"/>: a .3dm path, or null for the active document, live.</summary>
    internal static Definition Solve(string a, string? b, string? scope = null, string? gate = null)
    {
        var doc = new GH_Document { Enabled = true };
        var d = new Definition(doc, Gh.Add<SnapshotComponent>(doc), Gh.Add<SnapshotComponent>(doc), Gh.Add<ModelDiffComponent>(doc), Gh.Add<ReviewComponent>(doc));
        Gh.Set(d.A.Params.Input[0], new GH_String(a));
        if (b is not null) Gh.Set(d.B.Params.Input[0], new GH_String(b));
        Gh.Wire(d.A.Params.Output[0], d.Diff.Params.Input[0]);
        Gh.Wire(d.B.Params.Output[0], d.Diff.Params.Input[1]);
        Gh.Wire(d.Diff.Params.Output[4], d.Review.Params.Input[0]);
        if (scope is not null) Gh.Set(d.Review.Params.Input[1], new GH_String(scope));
        if (gate is not null) Gh.Set(d.Review.Params.Input[2], new GH_String(gate));
        Gh.Solve(doc);
        return d;
    }

    /// <summary>The wall moved 500 mm, the column nudged 0.05 mm (outside the Walls scope: needs a look), a line added on Walls.</summary>
    private static FixturePair Pair(string name) => FixturePair.Create(name, BuildModel, b =>
    {
        Model.Transform(b, "wall", Transform.Translation(500, 0, 0));
        Model.Transform(b, "column", Transform.Translation(0.05, 0, 0));
        Model.Add(b, new LineCurve(new Point3d(0, 1000, 0), new Point3d(4000, 1000, 0)), LayerIndex(b, "Walls"), "new-line", "L-01");
    });

    [RhinoFact]
    public void TheReviewSolvesOutputsThePickedRowsTheFocusAndOk() => host.Run(() =>
    {
        Gh.Load();
        var pair = Pair("review-outputs");
        var d = Solve(pair.A, pair.B, scope: "Walls", gate: "Structure::Slabs");
        using var doc = d.Doc;
        var review = d.Review.Review!;
        foreach (var row in review.Rows) output.WriteLine($"[{row.Group}] {row.Name} · {row.Description} · {string.Join(", ", row.Flags)}");
        Assert.True(Gh.Errors(d.Review).Length == 0, Gh.Errors(d.Review));

        // Scope overrides the result's (none) for the review only: Model Diff's own result has no scope.
        Assert.Null(d.Diff.Params.Output[4].VolatileData.AllData(true).OfType<ResultGoo>().Single().Value.Result.Settings.ScopeGlob);
        Assert.Equal("Walls", d.Review.Run!.Result.Settings.ScopeText);
        Assert.Equal(["Needs a look", "In scope · Walls"], review.Groups.Select(g => g.Label));
        Assert.Equal("C-01", Assert.Single(review.Groups[0].Rows).Name);

        // Nothing ticked: Changes passes on every visible row, which is every row.
        Assert.Same(d.Review.Run, d.Changes);
        Assert.Empty(d.Focus);
        Assert.False(d.Ok);
        Assert.Equal("Ok = false · 1 to check", d.Review.Verdict.OkText);
        Assert.Equal(VerdictTone.Pass, d.Review.Verdict.Tone);

        // Ticking expires the Review only: Model Diff keeps its output.
        var before = d.DiffOutput;
        d.Review.ToggleTick(d.Row("C-01"));
        Assert.Same(before, d.DiffOutput);
        Assert.True(d.Ok);
        Assert.Equal(["C-01"], d.Changes.Result.ChangeSets.Select(s => review.Rows.Single(r => r.Set?.Id == s.Id).Name));
        Assert.Equal("Ok", d.Review.Message);

        // Focus: B's geometry, in the document's units; the preview draws it bold and A as a ghost.
        d.Review.Focus(d.Row("W-01"));
        Assert.Same(before, d.DiffOutput);
        var wall = ((GH_Brep)Assert.Single(d.Focus)).Value.GetBoundingBox(true);
        Assert.Equal(500 * MillimetresToDoc(), wall.Min.X, 3);
        Assert.Equal([DiffScene.Status.Modified, DiffScene.Status.Previous], d.Review.FocusItems.Select(i => i.Status).Order());
        Assert.True(d.Review.ClippingBox.IsValid);
        Assert.True(d.Review.IsPreviewCapable);

        // A failing gate makes Ok false however much is ticked.
        Gh.Set(d.Review.Params.Input[2], new GH_String("Structure::*"));
        Gh.Solve(d.Doc);
        Assert.False(d.Ok);
        Assert.Equal(VerdictTone.Fail, d.Review.Verdict.Tone);
        Assert.Equal("Ok = false · gate", d.Review.Verdict.OkText);
        Assert.True(d.Review.Checklist.IsTicked(d.Row("C-01"))); // a new gate keeps the ticks

        // B is a file: nothing to select.
        Assert.Equal(0, d.Review.SelectInRhino());
        Assert.Equal("B is a file, so there is nothing in the document to select.", d.Review.Status);
    });

    [RhinoFact]
    public void ChangesFallsBackToTheVisibleRowsWhenNothingIsTicked() => host.Run(() =>
    {
        Gh.Load();
        var pair = Pair("review-visible");
        var d = Solve(pair.A, pair.B, scope: "Walls");
        using var doc = d.Doc;
        var run = d.Review.Run!;

        // Modified off: what's left is the added line.
        d.Review.ToggleFilter(RowFilter.Modified);
        var visible = d.Changes;
        Assert.NotSame(run, visible);
        var added = Assert.Single(visible.Result.ChangeSets);
        Assert.Equal(ChangeKind.Added, added.Kind);
        Assert.Empty(visible.Result.TableEvents);
        Assert.Same(run.A, visible.A); // the same snapshots: Diff Filter and Diff Preview read their geometry

        // Diff Filter takes it.
        var filter = Gh.Add<DiffFilterComponent>(d.Doc);
        Gh.Wire(d.Review.Params.Output[0], filter.Params.Input[0]);
        Gh.Solve(d.Doc);
        Assert.Equal(["L-01 · added · Walls"], Gh.Texts(filter, 1));

        // A tick is an explicit pick: the wall is passed on though the chip hides it, and the line no longer is.
        d.Review.ToggleTick(d.Row("W-01"));
        Assert.Equal(PropertyKind.Transform, Assert.Single(d.Changes.Result.ChangeSets).Change!.Property);
        Assert.StartsWith("W-01 · moved 500 mm in X", Assert.Single(Gh.Texts(filter, 1)));
        d.Review.ToggleTick(d.Row("W-01"));
        Assert.Equal(ChangeKind.Added, Assert.Single(d.Changes.Result.ChangeSets).Kind);
    });

    /// <summary>
    /// B is the open document: once it changes after the review, the review is stale (no PASS, Ok false) even while the
    /// snapshot upstream is held back, until a solve with a new diff.
    /// </summary>
    [RhinoFact]
    public void AStaleReviewIsNeverOk() => host.Run(() =>
    {
        Gh.Load();
        var pair = FixturePair.Create("review-stale", BuildModel, _ => { });
        var rhino = RhinoDoc.OpenHeadless(pair.A);
        var previous = RhinoDoc.ActiveDoc;
        RhinoDoc.ActiveDoc = rhino;
        try
        {
            Move(rhino, "wall", 500);
            var d = Solve(pair.A, null, gate: "Structure::*");
            using var doc = d.Doc;
            Assert.Equal("Live", d.B.Message);
            Assert.Same(rhino, d.Review.BDocument);
            Assert.False(d.Review.Stale);
            Assert.True(d.Ok);
            Assert.Equal(VerdictTone.Pass, d.Review.Verdict.Tone);

            // Select in Rhino works on live B.
            d.Review.Focus(d.Row("W-01"));
            Assert.Equal(1, d.Review.SelectInRhino());
            Assert.Single(rhino.Objects.GetSelectedObjects(false, false));

            // The result is held back (as a Data Dam would), then the column moves: the Review alone solves again.
            var held = new global::Grasshopper.Kernel.Parameters.Param_GenericObject();
            held.CreateAttributes();
            d.Doc.AddObject(held, false);
            held.PersistentData.Append(d.DiffOutput);
            d.Review.Params.Input[0].RemoveAllSources();
            Gh.Wire(held, d.Review.Params.Input[0]);
            Gh.Solve(d.Doc);
            Assert.True(d.Ok);
            Move(rhino, "column", 100);
            Assert.True(d.Review.Stale);
            Assert.Equal(VerdictTone.Stale, d.Review.Verdict.Tone);
            Assert.Equal("Model changed since this review", d.Review.Verdict.Text);
            d.Review.ExpireSolution(false);
            Gh.Solve(d.Doc);
            Assert.False(d.Ok);
            Assert.Equal("Ok = false · stale", d.Review.Verdict.OkText);

            // The next diff describes the model again: the gate now sees the column.
            d.Review.Params.Input[0].RemoveAllSources();
            Gh.Wire(d.Diff.Params.Output[4], d.Review.Params.Input[0]);
            d.B.ExpireSolution(false);
            Gh.Solve(d.Doc);
            Assert.False(d.Review.Stale);
            Assert.False(d.Ok);
            Assert.Equal(VerdictTone.Fail, d.Review.Verdict.Tone);
            Assert.StartsWith("Gate Structure::*: 1 object on Structure::Columns: moved 100 mm in X", d.Review.Verdict.Text);
        }
        finally
        {
            RhinoDoc.ActiveDoc = previous;
            rhino.Dispose();
        }
    });

    /// <summary>Ticks, chips, tab, focus and size are saved in the .gh file and come back on open; a changed change comes back unticked.</summary>
    [RhinoFact]
    public void TicksAndSizeSurviveSavingTheDefinition() => host.Run(() =>
    {
        Gh.Load();
        Gh.Register();
        var pair = Pair("review-save");
        var d = Solve(pair.A, pair.B, scope: "Walls", gate: "Structure::Slabs");
        string folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "dittohopper-tests", Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            d.Review.ToggleTick(d.Row("C-01"));
            d.Review.ToggleTick(d.Row("W-01"));
            d.Review.Focus(d.Row("L-01"));
            d.Review.ToggleFilter(RowFilter.Events);
            d.Review.SetTab(ReviewTab.Unchanged);
            d.Review.PanelSize = new SizeF(610, 700);
            Assert.True(d.Ok);

            // One component through a binary chunk, as GH copies and undoes it.
            var chunk = new GH_LooseChunk("review");
            Assert.True(d.Review.Write(chunk));
            var bytes = chunk.Serialize_Binary();
            var read = new GH_LooseChunk("review");
            read.Deserialize_Binary(bytes);
            var copy = new ReviewComponent();
            copy.CreateAttributes();
            Assert.True(copy.Read(read));
            Assert.Equal(new SizeF(610, 700), copy.PanelSize);
            Assert.Equal(2, copy.Checklist.Ticks.Count);
            Assert.Equal(d.Review.Checklist.Ticks.OrderBy(t => t.Key), copy.Checklist.Ticks.OrderBy(t => t.Key));
            Assert.Equal([RowFilter.Events], copy.Checklist.Hidden);
            Assert.Equal(ReviewTab.Unchanged, copy.Checklist.Tab);
            Assert.Equal(d.Review.Checklist.FocusKey, copy.Checklist.FocusKey);

            // The whole definition through a .gh file, opened and solved again.
            string path = Path.Combine(folder, "review.gh");
            var archive = new GH_Archive();
            Assert.True(archive.AppendObject(d.Doc, "Definition"));
            Assert.True(archive.WriteToFile(path, true, false));
            d.Doc.Dispose();
            var opened = new GH_Archive();
            Assert.True(opened.ReadFromFile(path));
            using var reopened = new GH_Document { Enabled = true };
            Assert.True(opened.ExtractObject(reopened, "Definition"));
            Gh.Solve(reopened);
            var again = reopened.Objects.OfType<ReviewComponent>().Single();
            Assert.Equal(new SizeF(610, 700), again.PanelSize);
            Assert.Equal(2, again.Checklist.Ticked);
            Assert.Equal("L-01", again.Checklist.Focused!.Name);
            Assert.True(((GH_Boolean)Assert.Single(Gh.Out(again, 2))).Value);

            // The column moves further in a new revision of B (the same objects, by GUID): its tick clears, the wall's stays.
            string revised = Path.Combine(folder, "B2.3dm");
            using (var b2 = File3dm.Read(pair.B))
            {
                Model.Transform(b2, "column", Transform.Translation(0.03, 0, 0));
                Assert.True(b2.Write(revised, 8));
            }
            var snapB = reopened.Objects.OfType<SnapshotComponent>().Single(s => Gh.Out(s, 0).OfType<SnapshotGoo>().Single().Value.Model.Info.Source == "B.3dm");
            Gh.Set(snapB.Params.Input[0], new GH_String(revised));
            Gh.Solve(reopened);
            Assert.Equal(1, again.Checklist.Ticked);
            Assert.True(again.Checklist.IsTicked(again.Review!.Rows.Single(r => r.Name == "W-01")));
            Assert.False(again.Checklist.IsTicked(again.Review.Rows.Single(r => r.Name == "C-01")));
            Assert.Contains(again.RuntimeMessages(GH_RuntimeMessageLevel.Remark), m => m.StartsWith("1 ticked change cleared", StringComparison.Ordinal));
            Assert.False(((GH_Boolean)Assert.Single(Gh.Out(again, 2))).Value);
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    });

    /// <summary>
    /// The panel's hit regions are in canvas units, the same at any zoom; a click on a row's tick box ticks it, on the
    /// row focuses it, on a chip toggles it; zoomed out, clicks fall through to the canvas.
    /// </summary>
    [RhinoFact]
    public void ThePanelsHitRegionsHoldAtAnyZoomAndClicksAct() => host.Run(() =>
    {
        Gh.Load();
        var pair = Pair("review-hits");
        var d = Solve(pair.A, pair.B, scope: "Walls");
        using var doc = d.Doc;
        var attributes = (ReviewAttributes)d.Review.Attributes;
        attributes.Pivot = new PointF(100, 50);
        attributes.ExpireLayout();
        attributes.PerformLayout();
        var body = attributes.Body;
        output.WriteLine($"bounds {attributes.Bounds}, body {body}");
        Assert.Equal(ReviewComponent.DefaultSize.Width, body.Width, 1);
        Assert.Equal(ReviewComponent.DefaultSize.Height, body.Height, 1);
        // Inputs on the left, outputs on the right, stacked at the top as in the mock.
        Assert.All(d.Review.Params.Input, p => Assert.True(p.Attributes.Bounds.Right <= body.Left + 1));
        Assert.All(d.Review.Params.Output, p => Assert.True(p.Attributes.Bounds.Left >= body.Right - 1));
        Assert.True(d.Review.Params.Input[2].Attributes.Bounds.Bottom < body.Top + 120);
        // No capsule: the card is the component. Grips sit on its edges, where wires attach; the names' boxes outside.
        Assert.Equal(body, attributes.Bounds);
        Assert.All(d.Review.Params.Input, p => Assert.Equal(body.Left, p.Attributes.InputGrip.X));
        Assert.All(d.Review.Params.Output, p => Assert.Equal(body.Right, p.Attributes.OutputGrip.X));
        Assert.All(d.Review.Params.Input.Concat(d.Review.Params.Output), p =>
            Assert.InRange((p.Attributes is EdgeParamAttributes e ? e.Grip : default).Y, body.Top + 30, body.Top + 120));
        Assert.True(attributes.Extent.Left < body.Left && attributes.Extent.Right > body.Right);
        Assert.False(attributes.IsPickRegion(new PointF(attributes.Extent.Left + 2, body.Bottom - 10)));
        Assert.False(attributes.AllowMessageBalloon);

        List<ReviewPanel.Hit> Paint(float zoom)
        {
            using var bitmap = new Bitmap((int)(attributes.Bounds.Right * zoom) + 10, (int)(attributes.Bounds.Bottom * zoom) + 10);
            using var g = Graphics.FromImage(bitmap);
            g.ScaleTransform(zoom, zoom);
            float scroll = 0;
            attributes.Panel.Paint(g, body, d.Review.View, ref scroll, null, zoom);
            return [.. attributes.Panel.Hits];
        }
        var at1 = Paint(1);
        var at3 = Paint(3);
        Assert.Equal(at1.Count, at3.Count);
        for (int i = 0; i < at1.Count; i++)
        {
            Assert.Equal(at1[i].Part, at3[i].Part);
            Assert.True(Math.Abs(at1[i].Rect.X - at3[i].Rect.X) < 0.5 && Math.Abs(at1[i].Rect.Y - at3[i].Rect.Y) < 0.5, $"{at1[i]} vs {at3[i]}");
        }
        var rows = at1.Where(h => h.Part == ReviewPanel.Part.Row).ToList();
        Assert.Equal(d.Review.Review!.Rows.Count, rows.Count);
        Assert.Equal(5, at1.Count(h => h.Part == ReviewPanel.Part.Chip));
        Assert.Contains(at1, h => h.Part == ReviewPanel.Part.Grip);

        using var canvas = new GH_Canvas();
        GH_CanvasMouseEvent Click(PointF p) => new(System.Drawing.Point.Round(p), p, MouseButtons.Left, 1, 0);
        PointF Centre(RectangleF r) => new(r.X + r.Width / 2, r.Y + r.Height / 2);
        var nudge = d.Row("C-01");
        int index = d.Review.Review.Rows.ToList().IndexOf(nudge);
        var tick = at1.Single(h => h.Part == ReviewPanel.Part.Tick && h.Index == index);
        Assert.Equal(GH_ObjectResponse.Handled, attributes.RespondToMouseDown(canvas, Click(Centre(tick.Rect))));
        Assert.True(d.Review.Checklist.IsTicked(d.Row("C-01")));
        at1 = Paint(1);
        var row = at1.Single(h => h.Part == ReviewPanel.Part.Row && h.Index == index);
        Assert.Equal(GH_ObjectResponse.Handled, attributes.RespondToMouseDown(canvas, Click(new PointF(row.Rect.X + row.Rect.Width * 0.6f, row.Rect.Y + 6))));
        Assert.Equal("C-01", d.Review.Checklist.Focused!.Name);
        at1 = Paint(1);
        var chip = at1.Single(h => h.Part == ReviewPanel.Part.Chip && h.Index == (int)RowFilter.Added);
        attributes.RespondToMouseDown(canvas, Click(Centre(chip.Rect)));
        Assert.True(d.Review.Checklist.IsHidden(RowFilter.Added));

        // Zoomed out: the panel is a summary and the click is the canvas's.
        canvas.Viewport.Zoom = 0.4f;
        attributes.RespondToMouseDown(canvas, Click(Centre(chip.Rect)));
        Assert.True(d.Review.Checklist.IsHidden(RowFilter.Added));
        Paint(0.4f);
        Assert.True(attributes.Panel.Summary);
    });

    /// <summary>The result held back as a Data Dam would hold it: Review reads it from a parameter that keeps it.</summary>
    private static global::Grasshopper.Kernel.Parameters.Param_GenericObject Hold(Definition d, params IGH_Goo[] results)
    {
        var held = new global::Grasshopper.Kernel.Parameters.Param_GenericObject();
        held.CreateAttributes();
        d.Doc.AddObject(held, false);
        foreach (var r in results) held.PersistentData.Append(r);
        d.Review.Params.Input[0].RemoveAllSources();
        Gh.Wire(held, d.Review.Params.Input[0]);
        Gh.Solve(d.Doc);
        return held;
    }

    /// <summary>A solution that expires nothing itself: whatever it recomputes was expired by something else.</summary>
    private static void Unrelated(GH_Document doc) => doc.NewSolution(false, GH_SolutionMode.Silent);

    private static bool? OkOut(Definition d) => Gh.Out(d.Review, 2).OfType<GH_Boolean>().SingleOrDefault()?.Value;

    /// <summary>
    /// A True Ok from a held result turns False by itself when live B changes, closes, or changed while the definition
    /// was unloaded: the Review expires itself, so the next solution, whatever triggers it, recomputes it. No test step
    /// expires the Review.
    /// </summary>
    [RhinoFact]
    public void AHeldOkTurnsFalseByItselfWhenLiveBChangesClosesOrChangedWhileUnloaded() => host.Run(() =>
    {
        Gh.Load();
        var pair = FixturePair.Create("review-held-ok", BuildModel, _ => { });
        var previous = RhinoDoc.ActiveDoc;

        // 1. An edit.
        var rhino = RhinoDoc.OpenHeadless(pair.A);
        RhinoDoc.ActiveDoc = rhino;
        try
        {
            Move(rhino, "wall", 500);
            var d = Solve(pair.A, null, gate: "Structure::*");
            using var doc = d.Doc;
            Hold(d, d.DiffOutput);
            Assert.Equal(true, OkOut(d));
            Move(rhino, "column", 100); // counted as DocumentChanges' handlers count it
            Unrelated(d.Doc);
            Assert.Equal(false, OkOut(d));
            Assert.Equal(VerdictTone.Stale, d.Review.Verdict.Tone);
        }
        finally
        {
            RhinoDoc.ActiveDoc = previous;
            rhino.Dispose();
        }

        // 2. A close. Headless documents raise no RhinoDoc events, so close is counted as the CloseDocument handler does.
        rhino = RhinoDoc.OpenHeadless(pair.A);
        RhinoDoc.ActiveDoc = rhino;
        try
        {
            var d = Solve(pair.A, null, gate: "Structure::*");
            using var doc = d.Doc;
            Hold(d, d.DiffOutput);
            Assert.Equal(true, OkOut(d));
            DocumentChanges.NoteClosed(rhino);
            Unrelated(d.Doc);
            Assert.Equal(false, OkOut(d));
            Assert.True(d.Review.Stale);
            Assert.Null(d.Review.BDocument);
        }
        finally
        {
            RhinoDoc.ActiveDoc = previous;
            rhino.Dispose();
        }

        // 3. An edit while the definition was unloaded: nothing listened, so loading it checks again.
        rhino = RhinoDoc.OpenHeadless(pair.A);
        RhinoDoc.ActiveDoc = rhino;
        try
        {
            var d = Solve(pair.A, null, gate: "Structure::*");
            using var doc = d.Doc;
            Hold(d, d.DiffOutput);
            Assert.Equal(true, OkOut(d));
            d.Doc.Context = GH_DocumentContext.Unloaded;
            Move(rhino, "column", 100);
            d.Doc.Context = GH_DocumentContext.Loaded;
            Unrelated(d.Doc);
            Assert.Equal(false, OkOut(d));
        }
        finally
        {
            RhinoDoc.ActiveDoc = previous;
            rhino.Dispose();
        }
    });

    /// <summary>One Review shows one result: with several, the first, a warning, and one set of outputs.</summary>
    [RhinoFact]
    public void ReviewShowsOneResultWhenGivenSeveral() => host.Run(() =>
    {
        Gh.Load();
        var first = Pair("review-many-1");
        var second = FixturePair.Create("review-many-2", BuildModel, b => Model.Transform(b, "slab", Transform.Translation(0, 0, 10)));
        var d = Solve(first.A, first.B, gate: "Structure::Slabs");
        using var doc = d.Doc;
        var other = Solve(second.A, second.B);
        var firstResult = d.DiffOutput;
        Hold(d, firstResult, other.DiffOutput);
        other.Doc.Dispose();

        Assert.Contains("Review shows one result; this input has 2.", Gh.Errors(d.Review));
        Assert.Same(((ResultGoo)firstResult).Value, d.Review.Run);
        // Raw counts, nulls included: one entry each, not one per input item.
        Assert.Single(d.Review.Params.Output[0].VolatileData.AllData(false));
        Assert.Single(d.Review.Params.Output[2].VolatileData.AllData(false));
        Assert.Empty(d.Review.Params.Output[1].VolatileData.AllData(false)); // nothing focused
        Assert.Equal(1, d.Review.Params.Output[0].VolatileData.PathCount);
        Assert.Contains(d.Review.Review!.Rows, r => r.Name == "C-01");
        Assert.DoesNotContain(d.Review.Review.Rows, r => r.Name == "S-01");
        Assert.Equal(VerdictTone.Pass, d.Review.Verdict.Tone); // the second result's slab move would fail this gate
    });

    /// <summary>A click on a part painted before the component solved again does nothing but repaint.</summary>
    [RhinoFact]
    public void AClickOnARowPaintedBeforeANewResultIsIgnored() => host.Run(() =>
    {
        Gh.Load();
        var pair = Pair("review-stale-hit");
        var swapped = FixturePair.Create("review-stale-hit-2", BuildModel, b =>
        {
            Model.Transform(b, "slab", Transform.Translation(0, 0, 10));
            Model.Transform(b, "wall", Transform.Translation(500, 0, 0));
        });
        var d = Solve(pair.A, pair.B, scope: "Walls");
        using var doc = d.Doc;
        var attributes = (ReviewAttributes)d.Review.Attributes;
        attributes.PerformLayout();
        void Paint()
        {
            using var bitmap = new Bitmap(1200, 1000);
            using var g = Graphics.FromImage(bitmap);
            float scroll = 0;
            attributes.Panel.Paint(g, attributes.Body, d.Review.View, ref scroll, null, 1);
        }
        Paint();
        var first = attributes.Panel.Hits.First(h => h.Part == ReviewPanel.Part.Tick);
        output.WriteLine($"painted: {first.Row!.Name}");

        // A different result arrives before the panel repaints: the rows under the old tick boxes have moved.
        Gh.Set(d.A.Params.Input[0], new GH_String(swapped.A));
        Gh.Set(d.B.Params.Input[0], new GH_String(swapped.B));
        Gh.Solve(d.Doc);
        using var canvas = new GH_Canvas();
        var at = new PointF(first.Rect.X + first.Rect.Width / 2, first.Rect.Y + first.Rect.Height / 2);
        Assert.Equal(GH_ObjectResponse.Handled, attributes.RespondToMouseDown(canvas, new GH_CanvasMouseEvent(System.Drawing.Point.Round(at), at, MouseButtons.Left, 1, 0)));
        Assert.Equal(0, d.Review.Checklist.Ticked);

        // Once repainted, the same spot ticks the row now shown there.
        Paint();
        var now = attributes.Panel.HitAt(at);
        Assert.Equal(ReviewPanel.Part.Tick, now.Part);
        attributes.RespondToMouseDown(canvas, new GH_CanvasMouseEvent(System.Drawing.Point.Round(at), at, MouseButtons.Left, 1, 0));
        Assert.True(d.Review.Checklist.IsTicked(now.Row!));
        Assert.Equal(1, d.Review.Checklist.Ticked);
    });

    /// <summary>A corrupt, hostile or foreign saved state loads as defaults (or what of it is sound) and never throws.</summary>
    [RhinoFact]
    public void MalformedSavedStateLoadsWithDefaults() => host.Run(() =>
    {
        Gh.Load();
        var review = new ReviewComponent();
        review.CreateAttributes();
        var root = new GH_LooseChunk("review");
        Assert.True(review.Write(root));
        root.RemoveChunk("DittoReview");
        var bad = root.CreateChunk("DittoReview");
        bad.SetString("Version", "two");
        bad.SetSingle("Width", float.NaN);
        bad.SetSingle("Height", float.PositiveInfinity);
        bad.SetInt32("Tab", 99);
        bad.SetString("Hidden", "Bogus,Added,,Added");
        bad.SetInt32("TickCount", int.MaxValue);
        bad.SetInt32("Focus", 7);
        bad.SetString("AckKey", 0, "k");
        var copy = new ReviewComponent();
        copy.CreateAttributes();
        Assert.True(copy.Read(root));
        Assert.Equal(ReviewComponent.DefaultSize, copy.PanelSize);
        Assert.Equal(ReviewTab.Changes, copy.Checklist.Tab);
        Assert.Equal([RowFilter.Added], copy.Checklist.Hidden);
        Assert.Null(copy.Checklist.FocusKey);
        Assert.Empty(copy.Checklist.Ticks);

        // The right version, but an ack without its print, a huge size and a wrong-typed width.
        var odd = new GH_LooseChunk("odd");
        odd.SetInt32("Version", ReviewComponent.SavedVersion);
        odd.SetString("Width", "wide");
        odd.SetSingle("Height", 1e9f);
        odd.SetString("AckKey", 0, "a");
        odd.SetString("AckPrint", 0, "p");
        odd.SetString("AckKey", 5, "orphan");
        odd.SetString("AckPrint", 9, "orphan print");
        var state = SavedState.Read(odd);
        Assert.Equal([new KeyValuePair<string, string>("a", "p")], state.Ticks);
        copy.PanelSize = state.Size;
        Assert.Equal(ReviewComponent.DefaultSize.Width, copy.PanelSize.Width);
        Assert.Equal(ReviewComponent.MaximumSide, copy.PanelSize.Height);
        Assert.Equal(SavedState.Defaults.Size, SavedState.Read(null).Size);
    });

    /// <summary>
    /// When Result goes empty, the verdict, outputs and preview of the last result go too; the ticks stay and come back
    /// with the result. The preview also stays off while the component's preview is off.
    /// </summary>
    [RhinoFact]
    public void AnEmptyResultClearsTheVerdictAndPreviewButKeepsTheTicks() => host.Run(() =>
    {
        Gh.Load();
        var pair = Pair("review-empty");
        var d = Solve(pair.A, pair.B, scope: "Walls", gate: "Structure::Slabs");
        using var doc = d.Doc;
        d.Review.ToggleTick(d.Row("C-01"));
        d.Review.Focus(d.Row("W-01"));
        Assert.True(d.Ok);
        Assert.True(d.Review.ClippingBox.IsValid);

        // The preview toggle: nothing to draw, nothing in the clipping box.
        d.Review.Hidden = true;
        Assert.False(d.Review.ClippingBox.IsValid);
        d.Review.DrawViewportWires(null!); // returns before touching the pipeline
        d.Review.DrawViewportMeshes(null!);
        d.Review.Hidden = false;
        Assert.True(d.Review.ClippingBox.IsValid);

        var source = d.Review.Params.Input[0].Sources.Single();
        d.Review.Params.Input[0].RemoveAllSources();
        Gh.Solve(d.Doc);
        Assert.Null(d.Review.Run);
        Assert.Null(d.Review.Review);
        Assert.Empty(Gh.Out(d.Review, 2));
        Assert.Empty(d.Review.FocusItems);
        Assert.False(d.Review.ClippingBox.IsValid);
        Assert.Equal("No result", d.Review.Verdict.Text);
        Assert.False(d.Review.Verdict.Ok);
        Assert.NotEmpty(d.Review.Checklist.Ticks);

        Gh.Wire(source, d.Review.Params.Input[0]);
        Gh.Solve(d.Doc);
        Assert.True(d.Review.Checklist.IsTicked(d.Row("C-01")));
        Assert.True(d.Ok);
    });

    /// <summary>
    /// Sol's repro: with a held result, Gate changes from two items [Walls, Structure::Slabs] to one item holding both
    /// names on two lines. That is a different gate (its one pattern matches no layer), not the cached one.
    /// </summary>
    [RhinoFact]
    public void AGateOfOneTwoLineItemIsNotTheGateOfTwoItems() => host.Run(() =>
    {
        Gh.Load();
        var pair = Pair("review-gate-key");
        var d = Solve(pair.A, pair.B);
        using var doc = d.Doc;
        Hold(d, d.DiffOutput);
        Gh.Set(d.Review.Params.Input[2], new GH_String("Walls"), new GH_String("Structure::Slabs"));
        Gh.Solve(d.Doc);
        Assert.Equal(VerdictTone.Fail, d.Review.Verdict.Tone); // the wall moved
        Assert.Equal(["Walls", "Structure::Slabs"], d.Review.Review!.Gate!.Layers.Split(", "));

        Gh.Set(d.Review.Params.Input[2], new GH_String("Walls\nStructure::Slabs"));
        Gh.Solve(d.Doc);
        Assert.Contains("No layer in A or B matches Walls\nStructure::Slabs", Gh.Errors(d.Review));
        Assert.StartsWith("No layer in A or B matches", Assert.Single(d.Review.Review!.Gate!.Why));

        // Scope too: two items, then one two-line item.
        Gh.Set(d.Review.Params.Input[1], new GH_String("Walls"), new GH_String("Structure::*"));
        Gh.Solve(d.Doc);
        Assert.Equal("Walls, Structure::*", d.Review.Run!.Result.Settings.ScopeText);
        Gh.Set(d.Review.Params.Input[1], new GH_String("Walls\nStructure::*"));
        Gh.Solve(d.Doc);
        Assert.Equal(["Walls\nStructure::*"], d.Review.Run!.Result.Settings.ScopePatterns);
    });

    /// <summary>Edits B's document from inside a solution, as a component that writes to the model would.</summary>
    private sealed class EditDuringSolve : GH_Component
    {
        public RhinoDoc? Rhino;
        public int Edits;
        public EditDuringSolve() : base("Edit during solve", "Edit", "Test only.", "Test", "Test") { }
        public override Guid ComponentGuid => new("0d1c3f3e-5a3b-4a8e-9e44-3c6c1e0f7a11");
        protected override void RegisterInputParams(GH_InputParamManager p) { }
        protected override void RegisterOutputParams(GH_OutputParamManager p) { }
        public bool SawReviewSolving;
        public ReviewComponent? Review;

        protected override void SolveInstance(IGH_DataAccess da)
        {
            if (Rhino is null) return;
            for (int i = 0; i < Edits; i++) Move(Rhino, "column", 10);
            SawReviewSolving = OnPingDocument()!.SolutionState == GH_ProcessStep.Process;
        }
    }

    private static object? Field(GH_Document doc, string name) =>
        typeof(GH_Document).GetField(name, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(doc);

    /// <summary>
    /// Ok describes the model as of the start of the solution that computed it. An edit made during a solution doesn't
    /// expire Review in it: its outputs hold, and the next solution (which the edit schedules, no sooner than the live
    /// Snapshot's debounce) recomputes Ok. Several edits in one solution schedule one check.
    /// </summary>
    [RhinoFact]
    public void AnEditDuringASolutionIsPickedUpByTheNextOne() => host.Run(() =>
    {
        Gh.Load();
        var pair = FixturePair.Create("review-nested", BuildModel, _ => { });
        var rhino = RhinoDoc.OpenHeadless(pair.A);
        var previous = RhinoDoc.ActiveDoc;
        RhinoDoc.ActiveDoc = rhino;
        try
        {
            var d = Solve(pair.A, null, gate: "Structure::*");
            using var doc = d.Doc;
            Hold(d, d.DiffOutput);
            Assert.Equal(true, OkOut(d));
            var editor = new EditDuringSolve { Rhino = rhino, Edits = 3, Review = d.Review };
            editor.CreateAttributes();
            d.Doc.AddObject(editor, false);
            int before = ((System.Collections.IList)Field(d.Doc, "m_scheduleDelegates")!).Count;

            Unrelated(d.Doc); // the editor solves (it was just added) and moves the column three times mid-solve
            Assert.True(editor.SawReviewSolving);
            Assert.True(d.Review.Stale);
            Assert.Equal(true, OkOut(d)); // as of the start of that solution: nothing changed mid-solve
            Assert.Equal(GH_SolutionPhase.Computed, d.Review.Phase);
            int pending = ((System.Collections.IList)Field(d.Doc, "m_scheduleDelegates")!).Count - before;
            Assert.InRange(pending, 1, 2); // Review's one check (coalesced), and possibly the live Snapshot's refresh
            Assert.True((int)Field(d.Doc, "m_scheduleDelay")! >= SnapshotComponent.RefreshDelay);

            // The next solution runs the scheduled check first: Ok is recomputed against the edited model.
            editor.Edits = 0;
            Unrelated(d.Doc);
            Assert.Equal(false, OkOut(d));
        }
        finally
        {
            RhinoDoc.ActiveDoc = previous;
            rhino.Dispose();
        }
    });

    /// <summary>
    /// The live Snapshot waits <see cref="SnapshotComponent.RefreshDelay"/> after an edit, so typing doesn't rebuild the
    /// diff per keystroke. Review's own stale check must not shorten that: the document's pending solution waits at
    /// least as long, and the diff upstream is not rebuilt by the edit itself.
    /// </summary>
    [RhinoFact]
    public void AStaleCheckWaitsForTheLiveSnapshotsDebounce() => host.Run(() =>
    {
        Gh.Load();
        var pair = FixturePair.Create("review-debounce", BuildModel, _ => { });
        var rhino = RhinoDoc.OpenHeadless(pair.A);
        var previous = RhinoDoc.ActiveDoc;
        RhinoDoc.ActiveDoc = rhino;
        try
        {
            var d = Solve(pair.A, null, gate: "Structure::*");
            using var doc = d.Doc;
            Assert.Equal(true, OkOut(d));
            var diff = d.DiffOutput;
            Move(rhino, "column", 100);
            Assert.True((int)Field(d.Doc, "m_scheduleDelay")! >= SnapshotComponent.RefreshDelay,
                $"a solution was scheduled after {Field(d.Doc, "m_scheduleDelay")} ms");
            Assert.Equal(GH_SolutionPhase.Computed, d.Diff.Phase); // the edit expired Review alone
            Assert.Same(diff, d.DiffOutput);
        }
        finally
        {
            RhinoDoc.ActiveDoc = previous;
            rhino.Dispose();
        }
    });

    /// <summary>The document watch lives only while there is a live result, and never while the definition is unloaded.</summary>
    [RhinoFact]
    public void TheWatchEndsWithTheResultAndStaysOffWhileUnloaded() => host.Run(() =>
    {
        Gh.Load();
        var pair = FixturePair.Create("review-watch", BuildModel, _ => { });
        var rhino = RhinoDoc.OpenHeadless(pair.A);
        var previous = RhinoDoc.ActiveDoc;
        RhinoDoc.ActiveDoc = rhino;
        try
        {
            var d = Solve(pair.A, null);
            using var doc = d.Doc;
            Assert.True(d.Review.Watching);

            var source = d.Review.Params.Input[0].Sources.Single();
            d.Review.Params.Input[0].RemoveAllSources();
            Gh.Solve(d.Doc);
            Assert.False(d.Review.Watching);
            Gh.Wire(source, d.Review.Params.Input[0]);
            Gh.Solve(d.Doc);
            Assert.True(d.Review.Watching);

            d.Doc.Context = GH_DocumentContext.Unloaded;
            Assert.False(d.Review.Watching);
            Gh.Solve(d.Doc); // forced, while unloaded
            Assert.False(d.Review.Watching);
            d.Doc.Context = GH_DocumentContext.Loaded;
            Assert.True(d.Review.Watching);
        }
        finally
        {
            RhinoDoc.ActiveDoc = previous;
            rhino.Dispose();
        }
    });

    private static GH_TooltipDisplayEventArgs Tooltip() =>
        (GH_TooltipDisplayEventArgs)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(GH_TooltipDisplayEventArgs));

    /// <summary>A Boolean parameter downstream of Review's Ok: what a consumer reads in each solution.</summary>
    private static global::Grasshopper.Kernel.Parameters.Param_Boolean Reader(Definition d)
    {
        var reader = new global::Grasshopper.Kernel.Parameters.Param_Boolean();
        reader.CreateAttributes();
        d.Doc.AddObject(reader, false);
        reader.AddSource(d.Review.Params.Output[2]);
        return reader;
    }

    private static bool? Read(global::Grasshopper.Kernel.Parameters.Param_Boolean reader) =>
        reader.VolatileData.AllData(true).OfType<GH_Boolean>().SingleOrDefault()?.Value;

    /// <summary>
    /// Sol's repro: the live diff is held, Rhino switches documents, and the original (headless) B is disposed without a
    /// close notification. The next solution, whatever starts it, must not hand a downstream reader the cached True: the
    /// top-level solution start expires Review and its downstream first.
    /// </summary>
    [RhinoFact]
    public void AMissedCloseCannotLeaveACachedOkTrueForANewSolution() => host.Run(() =>
    {
        Gh.Load();
        var pair = FixturePair.Create("review-missed-close", BuildModel, _ => { });
        var rhino = RhinoDoc.OpenHeadless(pair.A);
        var other = RhinoDoc.CreateHeadless(null);
        var previous = RhinoDoc.ActiveDoc;
        RhinoDoc.ActiveDoc = rhino;
        try
        {
            var d = Solve(pair.A, null, gate: "Structure::*");
            using var doc = d.Doc;
            Hold(d, d.DiffOutput);
            var reader = Reader(d);
            Gh.Solve(d.Doc);
            Assert.Equal(true, Read(reader));

            RhinoDoc.ActiveDoc = other;
            uint serial = rhino.RuntimeSerialNumber;
            rhino.Dispose(); // headless: no close event reaches DocumentChanges
            Assert.False(DocumentChanges.IsClosed(serial), "this repro needs a close nobody heard");
            Assert.True(d.Review.Stale);

            Unrelated(d.Doc);
            Assert.Equal(false, Read(reader));
            Assert.Equal(false, OkOut(d));
        }
        finally
        {
            RhinoDoc.ActiveDoc = previous;
            other.Dispose();
            if (RhinoDoc.FromRuntimeSerialNumber(rhino.RuntimeSerialNumber) is not null) rhino.Dispose();
        }
    });

    /// <summary>Feeds Review's Gate, and moves B's column while it solves: so it runs before Review in the same solution.</summary>
    private sealed class GateEditor : GH_Component
    {
        public RhinoDoc? Rhino;
        public int Edits;
        public GateEditor() : base("Gate editor", "GateEdit", "Test only.", "Test", "Test") { }
        public override Guid ComponentGuid => new("6f7b2a10-27d4-4a0e-8c45-0e2b0d6a3c21");
        protected override void RegisterInputParams(GH_InputParamManager p) { }
        protected override void RegisterOutputParams(GH_OutputParamManager p) => p.AddTextParameter("Gate", "Gate", "Test only.", GH_ParamAccess.item);

        protected override void SolveInstance(IGH_DataAccess da)
        {
            if (Rhino is not null) for (int i = 0; i < Edits; i++) Move(Rhino, "column", 100);
            da.SetData(0, "Structure::*");
        }
    }

    /// <summary>
    /// Sol's repro: a component wired into Review's Gate moves a column before Review runs. Ok reflects the model as of
    /// the start of the solution, whatever runs first: the downstream reader still reads True in that solution, and False
    /// in the follow-up the edit schedules.
    /// </summary>
    [RhinoFact]
    public void OkReflectsTheModelAtTheStartOfTheSolutionWhateverRunsFirst() => host.Run(() =>
    {
        Gh.Load();
        var pair = FixturePair.Create("review-order", BuildModel, _ => { });
        var rhino = RhinoDoc.OpenHeadless(pair.A);
        var previous = RhinoDoc.ActiveDoc;
        RhinoDoc.ActiveDoc = rhino;
        try
        {
            var d = Solve(pair.A, null);
            using var doc = d.Doc;
            Hold(d, d.DiffOutput);
            var editor = new GateEditor { Rhino = rhino };
            editor.CreateAttributes();
            d.Doc.AddObject(editor, false);
            d.Review.Params.Input[2].RemoveAllSources();
            Gh.Wire(editor.Params.Output[0], d.Review.Params.Input[2]);
            var reader = Reader(d);
            Gh.Solve(d.Doc);
            Assert.Equal(true, Read(reader));

            editor.Edits = 1;
            editor.ExpireSolution(false);
            Unrelated(d.Doc); // the editor moves the column, then Review solves in the same solution
            Assert.True(d.Review.Stale);
            Assert.Equal(true, Read(reader)); // as of the start of this solution

            editor.Edits = 0;
            Unrelated(d.Doc); // the follow-up the edit scheduled
            Assert.Equal(false, Read(reader));
        }
        finally
        {
            RhinoDoc.ActiveDoc = previous;
            rhino.Dispose();
        }
    });

    /// <summary>Sol's repro: Result disconnected while the solver is off. Nothing solves, but the watch goes with the result.</summary>
    [RhinoFact]
    public void DisconnectingResultWithTheSolverOffReleasesTheWatch() => host.Run(() =>
    {
        Gh.Load();
        var pair = FixturePair.Create("review-solver-off", BuildModel, _ => { });
        var rhino = RhinoDoc.OpenHeadless(pair.A);
        var previous = RhinoDoc.ActiveDoc;
        RhinoDoc.ActiveDoc = rhino;
        try
        {
            var d = Solve(pair.A, null);
            using var doc = d.Doc;
            Assert.True(d.Review.Watching);
            // The solver off, as Grasshopper's "Disable solver" leaves it: expiring solves nothing.
            GH_Document.EnableSolutions = false;
            d.Doc.Enabled = false;
            try
            {
                long solutions = d.Doc.SolutionHistory.Count;
                d.Review.Params.Input[0].RemoveAllSources();
                d.Review.Params.Input[0].ExpireSolution(true); // as the canvas does when a wire is removed
                Assert.Equal(solutions, d.Doc.SolutionHistory.Count); // nothing solved
                Assert.Null(d.Review.Run);
                Assert.False(d.Review.Watching);
            }
            finally
            {
                d.Doc.Enabled = true;
                GH_Document.EnableSolutions = true;
            }
        }
        finally
        {
            RhinoDoc.ActiveDoc = previous;
            rhino.Dispose();
        }
    });

    /// <summary>
    /// Sol's repro: empty canvas just outside the card (beside it, near its bottom) must not pick Review. Only the card
    /// picks the component; the names outside it belong to their parameters (tooltip, menu, wiring).
    /// </summary>
    [RhinoFact]
    public void OnlyTheCardPicksTheComponent() => host.Run(() =>
    {
        Gh.Load();
        var pair = Pair("review-pick");
        var d = Solve(pair.A, pair.B);
        using var doc = d.Doc;
        var attributes = (ReviewAttributes)d.Review.Attributes;
        attributes.Pivot = new PointF(100, 50);
        attributes.ExpireLayout();
        attributes.PerformLayout();
        var card = attributes.Body;
        Assert.False(attributes.IsPickRegion(new PointF(card.Left - 10, card.Bottom - 10)));
        Assert.False(attributes.IsPickRegion(new PointF(card.Right + 10, card.Bottom - 10)));
        Assert.True(attributes.IsPickRegion(new PointF(card.Left + 5, card.Bottom - 5)));
        Assert.True(attributes.IsPickRegion(new PointF(card.Right - 5, card.Top + 5)));

        // What the canvas finds under the mouse: nothing beside the card; the component on the card and on a name
        // outside it, as on any component's parameter name; and there the tooltip is that parameter's.
        Assert.Null(d.Doc.FindAttribute(new PointF(card.Left - 10, card.Bottom - 10), false));
        Assert.Same(attributes, d.Doc.FindAttribute(new PointF(card.Left + 200, card.Bottom - 60), false));
        var result = d.Review.Params.Input[0].Attributes;
        var onName = new PointF(result.Bounds.Left + 4, result.InputGrip.Y - 4);
        Assert.False(attributes.Body.Contains(onName));
        Assert.Same(attributes, d.Doc.FindAttribute(onName, false));
        Assert.True(attributes.IsTooltipRegion(onName));
        var tip = Tooltip(); // no public constructor: the canvas makes these
        attributes.SetupTooltip(onName, tip);
        output.WriteLine($"tooltip on the name: {tip.Title} · {tip.Text}");
        Assert.Contains("Result", tip.Title + " " + tip.Text);
        var ok = d.Review.Params.Output[2].Attributes;
        var onOk = new PointF(ok.Bounds.Right - 4, ok.OutputGrip.Y - 4);
        Assert.Same(attributes, d.Doc.FindAttribute(onOk, false));
        var okTip = Tooltip();
        attributes.SetupTooltip(onOk, okTip);
        Assert.Contains("Ok", okTip.Title + " " + okTip.Text);
    });

    private static void Move(RhinoDoc doc, string truth, double dx)
    {
        foreach (var o in doc.Objects)
            if (o.Attributes.GetUserString(Model.TruthKey) == truth)
            {
                doc.Objects.Transform(o, Transform.Translation(dx, 0, 0), true);
                // A headless document raises no events: count the change as DocumentChanges' handlers do.
                DocumentChanges.Note(doc);
                return;
            }
        throw new InvalidOperationException($"No {truth}.");
    }

    private static double MillimetresToDoc() =>
        RhinoDoc.ActiveDoc is { } doc ? RhinoMath.UnitScale(global::Rhino.UnitSystem.Millimeters, doc.ModelUnitSystem) : 1;

    /// <summary>A slab on Structure, a column on Structure::Columns and a wall on Walls, named so they match by key.</summary>
    internal static void BuildModel(File3dm f)
    {
        Model.Setup(f);
        int structure = Model.Layer(f, "Structure");
        int columns = Model.Layer(f, "Columns", parent: structure);
        int slabs = Model.Layer(f, "Slabs", parent: structure);
        int walls = Model.Layer(f, "Walls");
        Model.Add(f, Brep.CreateFromBox(new BoundingBox(new Point3d(0, 0, -200), new Point3d(8000, 8000, 0))), slabs, "slab", "S-01");
        Model.Add(f, Brep.CreateFromBox(new BoundingBox(new Point3d(0, 0, 0), new Point3d(300, 300, 3000))), columns, "column", "C-01");
        Model.Add(f, Brep.CreateFromBox(new BoundingBox(new Point3d(0, 4000, 0), new Point3d(4000, 4200, 3000))), walls, "wall", "W-01");
    }

    internal static int LayerIndex(File3dm f, string name)
    {
        foreach (var l in f.AllLayers)
            if (l.Name == name) return l.Index;
        throw new InvalidOperationException($"No layer '{name}'.");
    }
}
