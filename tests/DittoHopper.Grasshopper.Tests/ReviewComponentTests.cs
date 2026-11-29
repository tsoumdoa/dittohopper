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
        Assert.Equal("Walls", d.Review.Run!.Result.Settings.ScopeGlob);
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
            Assert.Contains(again.RuntimeMessages(GH_RuntimeMessageLevel.Remark), m => m.StartsWith("1 tick cleared", StringComparison.Ordinal));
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

        List<ReviewPanel.Hit> Paint(float zoom)
        {
            using var bitmap = new Bitmap((int)(attributes.Bounds.Right * zoom) + 10, (int)(attributes.Bounds.Bottom * zoom) + 10);
            using var g = Graphics.FromImage(bitmap);
            g.ScaleTransform(zoom, zoom);
            float scroll = 0;
            attributes.Panel.Paint(g, body, d.Review, ref scroll, null, zoom);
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
        var row = at1.Single(h => h.Part == ReviewPanel.Part.Row && h.Index == index);
        Assert.Equal(GH_ObjectResponse.Handled, attributes.RespondToMouseDown(canvas, Click(new PointF(row.Rect.X + row.Rect.Width * 0.6f, row.Rect.Y + 6))));
        Assert.Equal("C-01", d.Review.Checklist.Focused!.Name);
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
