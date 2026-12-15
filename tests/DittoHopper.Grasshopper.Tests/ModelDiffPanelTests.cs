using DittoHopper.Core;
using DittoHopper.Rhino;
using DittoHopper.Rhino.Tests;
using Model = DittoHopper.Rhino.Tests.Model;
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

/// <summary>
/// Model Diff with its review panel (formerly the Review component), solved headless: outputs, Pass, stale, the panel's
/// state in the .gh file, the panel's hit regions, and the caching that keeps panel work from diffing again.
/// </summary>
[Collection("Rhino")]
[Trait("Category", "RhinoIntegration")]
public sealed class ModelDiffPanelTests(RhinoHost host, ITestOutputHelper output)
{
    /// <summary>Snapshot A and B → Model Diff (the panel), with optional Scope and Gate.</summary>
    internal sealed record Definition(GH_Document Doc, SnapshotComponent A, SnapshotComponent B, ModelDiffComponent Diff)
    {
        public DiffRun Changes => ((ResultGoo)Assert.Single(Gh.Out(Diff, 1))).Value;
        public List<IGH_Goo> Focus => Gh.Out(Diff, 2);
        public ReviewRow Row(string name) => Diff.Review!.Rows.Single(r => r.Name == name);
        /// <summary>Model Diff's whole Result.</summary>
        public IGH_Goo DiffOutput => Assert.Single(Gh.Out(Diff, 0));
        /// <summary>Snapshot B's output: what a Data Dam would hold back.</summary>
        public IGH_Goo BOutput => Assert.Single(Gh.Out(B, 0));
        /// <summary>Pass: null when there is no data (no Gate).</summary>
        public bool? Pass => Gh.Out(Diff, 3).OfType<GH_Boolean>().SingleOrDefault()?.Value;
    }

    /// <summary>B from <paramref name="b"/>: a .3dm path, or null for the active document, live.</summary>
    internal static Definition Solve(string a, string? b, string? scope = null, string? gate = null)
    {
        var doc = new GH_Document { Enabled = true };
        var d = new Definition(doc, Gh.Add<SnapshotComponent>(doc), Gh.Add<SnapshotComponent>(doc), Gh.Add<ModelDiffComponent>(doc));
        Gh.Set(d.A.Params.Input[0], new GH_String(a));
        if (b is not null) Gh.Set(d.B.Params.Input[0], new GH_String(b));
        Gh.Wire(d.A.Params.Output[0], d.Diff.Params.Input[0]);
        Gh.Wire(d.B.Params.Output[0], d.Diff.Params.Input[1]);
        if (scope is not null) Gh.Set(d.Diff.Params.Input[3], new GH_String(scope));
        if (gate is not null) Gh.Set(d.Diff.Params.Input[4], new GH_String(gate));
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
    public void ModelDiffOutputsTheVisibleRowsTheFocusAndPass() => host.Run(() =>
    {
        Gh.Load();
        var pair = Pair("review-outputs");
        var d = Solve(pair.A, pair.B, scope: "Walls", gate: "Structure::Slabs");
        using var doc = d.Doc;
        var review = d.Diff.Review!;
        foreach (var row in review.Rows) output.WriteLine($"[{row.Group}] {row.Name} · {row.Description} · {string.Join(", ", row.Flags)}");
        Assert.True(Gh.Errors(d.Diff).Length == 0, Gh.Errors(d.Diff));

        // Scope is Model Diff's own input now: the whole Result carries it.
        Assert.Equal("Walls", ((ResultGoo)d.DiffOutput).Value.Result.Settings.ScopeText);
        Assert.Same(d.Diff.Run, ((ResultGoo)d.DiffOutput).Value);
        Assert.Equal(true, d.Pass); // Structure::Slabs: nothing on it changed
        // Every change is to an object: the Objects section only, the flagged row first.
        Assert.All(review.Groups, g => Assert.Equal(ReviewSection.Objects, g.Section));
        Assert.Equal("C-01", review.Groups[0].Rows[0].Name);
        Assert.Equal("C-01", Assert.Single(review.Rows, r => r.NeedsLook).Name);

        // Every chip on: Changes passes on every visible row, which is every row.
        Assert.Same(d.Diff.Run, d.Changes);
        Assert.Empty(d.Focus);
        Assert.Equal(VerdictTone.Pass, d.Diff.Verdict.Tone);
        Assert.Equal("1 needs a look", d.Diff.Verdict.Note);
        Assert.Equal("Pass", d.Diff.Message);

        // Focus solves Model Diff again, but never diffs again: the same run, the same match. B's geometry, in the
        // document's units; the preview draws it bold and A as a ghost.
        var before = d.Diff.Run;
        int matches = d.Diff.MatchRuns, flags = d.Diff.FlagRuns;
        d.Diff.Focus(d.Row("W-01"));
        Assert.Same(before, d.Diff.Run);
        Assert.Equal((matches, flags), (d.Diff.MatchRuns, d.Diff.FlagRuns));
        Assert.Equal(true, d.Pass);
        var wall = ((GH_Brep)Assert.Single(d.Focus)).Value.GetBoundingBox(true);
        Assert.Equal(500 * MillimetresToDoc(), wall.Min.X, 3);
        Assert.Equal([DiffScene.Status.Modified, DiffScene.Status.Previous], d.Diff.FocusItems.Select(i => i.Status).Order());
        Assert.True(d.Diff.ClippingBox.IsValid);
        Assert.True(d.Diff.IsPreviewCapable);

        // A failing gate.
        Gh.Set(d.Diff.Params.Input[4], new GH_String("Structure::*"));
        Gh.Solve(d.Doc);
        Assert.Equal(false, d.Pass);
        Assert.Equal(VerdictTone.Fail, d.Diff.Verdict.Tone);
        Assert.Equal("Fail", d.Diff.Message);
        Assert.Equal("W-01", d.Diff.State.Focused!.Name); // a new gate keeps the focus

        // B is a file: nothing to select.
        Assert.Equal(0, d.Diff.SelectInRhino());
        Assert.Equal("B is a file, so there is nothing in the document to select.", d.Diff.Status);
    });

    [RhinoFact]
    public void ChangesIsTheRowsTheChipsShow() => host.Run(() =>
    {
        Gh.Load();
        var pair = Pair("review-visible");
        var d = Solve(pair.A, pair.B, scope: "Walls");
        using var doc = d.Doc;
        var run = d.Diff.Run!;

        // Modified off: what's left is the added line.
        d.Diff.ToggleFilter(RowFilter.Modified);
        var visible = d.Changes;
        Assert.NotSame(run, visible);
        var added = Assert.Single(visible.Result.ChangeSets);
        Assert.Equal(ChangeKind.Added, added.Kind);
        Assert.Empty(visible.Result.TableEvents);
        Assert.Same(run.A, visible.A); // the same snapshots: Diff Filter and Diff Preview read their geometry

        // Diff Filter takes it.
        var filter = Gh.Add<DiffFilterComponent>(d.Doc);
        Gh.Wire(d.Diff.Params.Output[1], filter.Params.Input[0]);
        Gh.Solve(d.Doc);
        Assert.Equal(["L-01 · added · Walls"], Gh.Texts(filter, 1));

        // Added off too, Modified on: the wall and the column, and Diff Filter follows.
        d.Diff.ToggleFilter(RowFilter.Added);
        d.Diff.ToggleFilter(RowFilter.Modified);
        Assert.Equal(["C-01", "W-01"], d.Changes.Result.ChangeSets.Select(s => d.Diff.Review!.Rows.Single(r => r.Set?.Id == s.Id).Name).Order());
        Assert.Equal(2, Gh.Texts(filter, 1).Count);

        // Every chip on again: the whole diff.
        d.Diff.ToggleFilter(RowFilter.Added);
        Assert.Same(d.Diff.Run, d.Changes);
    });

    /// <summary>
    /// B is the open document: once it changes after the diff, the diff is stale (no PASS, Pass false) even while the
    /// snapshot upstream is held back, until a solve with a new diff.
    /// </summary>
    [RhinoFact]
    public void AStaleDiffIsNeverAPass() => host.Run(() =>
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
            Assert.Same(rhino, d.Diff.BDocument);
            Assert.False(d.Diff.Stale);
            Assert.Equal(true, d.Pass);
            Assert.Equal(VerdictTone.Pass, d.Diff.Verdict.Tone);

            // Select in Rhino works on live B.
            d.Diff.Focus(d.Row("W-01"));
            Assert.Equal(1, d.Diff.SelectInRhino());
            Assert.Single(rhino.Objects.GetSelectedObjects(false, false));

            // B's snapshot is held back (as a Data Dam would), then the column moves: Model Diff alone solves again.
            Hold(d, d.BOutput);
            Assert.Equal(true, d.Pass);
            Move(rhino, "column", 100);
            Assert.True(d.Diff.Stale);
            Assert.Equal(VerdictTone.Stale, d.Diff.Verdict.Tone);
            Assert.Equal("Model changed since this diff", d.Diff.Verdict.Text);
            Assert.Equal(false, d.Diff.Verdict.Pass);
            d.Diff.ExpireSolution(false);
            Gh.Solve(d.Doc);
            Assert.Equal(false, d.Pass);

            // The next diff describes the model again: the gate now sees the column.
            d.Diff.Params.Input[1].RemoveAllSources();
            Gh.Wire(d.B.Params.Output[0], d.Diff.Params.Input[1]);
            d.B.ExpireSolution(false);
            Gh.Solve(d.Doc);
            Assert.False(d.Diff.Stale);
            Assert.Equal(false, d.Pass);
            Assert.Equal(VerdictTone.Fail, d.Diff.Verdict.Tone);
            Assert.StartsWith("Gate Structure::*: 1 object on Structure::Columns: moved 100 mm in X", d.Diff.Verdict.Text);
        }
        finally
        {
            RhinoDoc.ActiveDoc = previous;
            rhino.Dispose();
        }
    });

    /// <summary>Chips, tab, focus and size are saved in the .gh file and come back on open.</summary>
    [RhinoFact]
    public void ChipsFocusAndSizeSurviveSavingTheDefinition() => host.Run(() =>
    {
        Gh.Load();
        Gh.Register();
        var pair = Pair("review-save");
        var d = Solve(pair.A, pair.B, scope: "Walls", gate: "Structure::Slabs");
        string folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "dittohopper-tests", Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            d.Diff.Focus(d.Row("L-01"));
            d.Diff.ToggleFilter(RowFilter.Events);
            d.Diff.SetTab(ReviewTab.Unchanged);
            d.Diff.PanelSize = new SizeF(610, 700);
            Assert.Equal(true, d.Pass);

            // One component through a binary chunk, as GH copies and undoes it.
            var chunk = new GH_LooseChunk("review");
            Assert.True(d.Diff.Write(chunk));
            var bytes = chunk.Serialize_Binary();
            var read = new GH_LooseChunk("review");
            read.Deserialize_Binary(bytes);
            var copy = new ModelDiffComponent();
            copy.CreateAttributes();
            Assert.True(copy.Read(read));
            Assert.Equal(new SizeF(610, 700), copy.PanelSize);
            Assert.Equal([RowFilter.Events], copy.State.Hidden);
            Assert.Equal(ReviewTab.Unchanged, copy.State.Tab);
            Assert.Equal(d.Diff.State.FocusKey, copy.State.FocusKey);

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
            var again = reopened.Objects.OfType<ModelDiffComponent>().Single();
            Assert.Equal(new SizeF(610, 700), again.PanelSize);
            Assert.Equal("L-01", again.State.Focused!.Name);
            Assert.Equal([RowFilter.Events], again.State.Hidden);
            Assert.True(((GH_Boolean)Assert.Single(Gh.Out(again, 3))).Value);

            // A new revision of B (the column moves further): the focus stays on its row, and the gate still passes.
            string revised = Path.Combine(folder, "B2.3dm");
            using (var b2 = File3dm.Read(pair.B))
            {
                Model.Transform(b2, "column", Transform.Translation(0.03, 0, 0));
                Assert.True(b2.Write(revised, 8));
            }
            var snapB = reopened.Objects.OfType<SnapshotComponent>().Single(s => Gh.Out(s, 0).OfType<ModelGoo>().Single().Value.Label == "B.3dm");
            Gh.Set(snapB.Params.Input[0], new GH_String(revised));
            Gh.Solve(reopened);
            Assert.StartsWith("Moved 0.08 mm", again.Review!.Rows.Single(r => r.Name == "C-01").Description);
            Assert.Equal("L-01", again.State.Focused!.Name);
            Assert.True(((GH_Boolean)Assert.Single(Gh.Out(again, 3))).Value);
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    });

    /// <summary>
    /// The panel's hit regions are in canvas units, the same at any zoom; a click on a row focuses it, on a chip toggles
    /// it; zoomed out, clicks fall through to the canvas. A row has no tick box: its stripe starts at the left padding.
    /// </summary>
    [RhinoFact]
    public void ThePanelsHitRegionsHoldAtAnyZoomAndClicksAct() => host.Run(() =>
    {
        Gh.Load();
        var pair = Pair("review-hits");
        var d = Solve(pair.A, pair.B, scope: "Walls");
        using var doc = d.Doc;
        var attributes = (ReviewAttributes)d.Diff.Attributes;
        attributes.Pivot = new PointF(100, 50);
        attributes.ExpireLayout();
        attributes.PerformLayout();
        var body = attributes.Body;
        output.WriteLine($"bounds {attributes.Bounds}, body {body}");
        Assert.Equal(ModelDiffComponent.DefaultSize.Width, body.Width, 1);
        Assert.Equal(ModelDiffComponent.DefaultSize.Height, body.Height, 1);
        // Inputs on the left, outputs on the right, stacked at the top as in the mock.
        Assert.All(d.Diff.Params.Input, p => Assert.True(p.Attributes.Bounds.Right <= body.Left + 1));
        Assert.All(d.Diff.Params.Output, p => Assert.True(p.Attributes.Bounds.Left >= body.Right - 1));
        Assert.True(d.Diff.Params.Input[4].Attributes.Bounds.Bottom < body.Top + 170); // five rows, from the top
        // No capsule: the card is the component. Grips sit on its edges, where wires attach; the names' boxes outside.
        Assert.Equal(body, attributes.Bounds);
        Assert.All(d.Diff.Params.Input, p => Assert.Equal(body.Left, p.Attributes.InputGrip.X));
        Assert.All(d.Diff.Params.Output, p => Assert.Equal(body.Right, p.Attributes.OutputGrip.X));
        Assert.All(d.Diff.Params.Input.Concat(d.Diff.Params.Output), p =>
            Assert.InRange((p.Attributes is EdgeParamAttributes e ? e.Grip : default).Y, body.Top + 30, body.Top + 190));
        Assert.True(attributes.Extent.Left < body.Left && attributes.Extent.Right > body.Right);
        Assert.False(attributes.IsPickRegion(new PointF(attributes.Extent.Left + 2, body.Bottom - 10)));
        Assert.False(attributes.AllowMessageBalloon);

        List<ReviewPanel.Hit> Paint(float zoom)
        {
            using var bitmap = new Bitmap((int)(attributes.Bounds.Right * zoom) + 10, (int)(attributes.Bounds.Bottom * zoom) + 10);
            using var g = Graphics.FromImage(bitmap);
            g.ScaleTransform(zoom, zoom);
            float scroll = 0;
            attributes.Panel.Paint(g, body, d.Diff.View, ref scroll, null, zoom);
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
        Assert.Equal(d.Diff.Review!.Rows.Count, rows.Count);
        Assert.Equal(5, at1.Count(h => h.Part == ReviewPanel.Part.Chip));
        Assert.Contains(at1, h => h.Part == ReviewPanel.Part.Grip);

        using var canvas = new GH_Canvas();
        GH_CanvasMouseEvent Click(PointF p) => new(System.Drawing.Point.Round(p), p, MouseButtons.Left, 1, 0);
        PointF Centre(RectangleF r) => new(r.X + r.Width / 2, r.Y + r.Height / 2);
        var nudge = d.Row("C-01");
        var row = at1.Single(h => h.Part == ReviewPanel.Part.Row && ReferenceEquals(h.Row, nudge));
        Assert.Equal(body.Left, row.Rect.Left, 1); // the whole row is the row: nothing else at its left edge
        Assert.Equal(ReviewPanel.Part.Row, attributes.Panel.HitAt(new PointF(row.Rect.X + 12, row.Rect.Y + 8)).Part);
        Assert.Equal(GH_ObjectResponse.Handled, attributes.RespondToMouseDown(canvas, Click(new PointF(row.Rect.X + 12, row.Rect.Y + 8))));
        Assert.Equal("C-01", d.Diff.State.Focused!.Name);
        at1 = Paint(1);
        var chip = at1.Single(h => h.Part == ReviewPanel.Part.Chip && h.Index == (int)RowFilter.Added);
        attributes.RespondToMouseDown(canvas, Click(Centre(chip.Rect)));
        Assert.True(d.Diff.State.IsHidden(RowFilter.Added));

        // Zoomed out: the panel is a summary and the click is the canvas's.
        canvas.Viewport.Zoom = 0.4f;
        attributes.RespondToMouseDown(canvas, Click(Centre(chip.Rect)));
        Assert.True(d.Diff.State.IsHidden(RowFilter.Added));
        Paint(0.4f);
        Assert.True(attributes.Panel.Summary);
    });

    /// <summary>
    /// B's snapshot held back as a Data Dam would hold it: Model Diff reads B from a parameter that keeps it, so a live
    /// B's document can move on while the diff still describes the snapshot.
    /// </summary>
    private static global::Grasshopper.Kernel.Parameters.Param_GenericObject Hold(Definition d, params IGH_Goo[] snapshots)
    {
        var held = new global::Grasshopper.Kernel.Parameters.Param_GenericObject();
        held.CreateAttributes();
        d.Doc.AddObject(held, false);
        foreach (var r in snapshots) held.PersistentData.Append(r);
        d.Diff.Params.Input[1].RemoveAllSources();
        Gh.Wire(held, d.Diff.Params.Input[1]);
        Gh.Solve(d.Doc);
        return held;
    }

    /// <summary>A solution that expires nothing itself: whatever it recomputes was expired by something else.</summary>
    private static void Unrelated(GH_Document doc) => doc.NewSolution(false, GH_SolutionMode.Silent);

    private static bool? PassOut(Definition d) => Gh.Out(d.Diff, 3).OfType<GH_Boolean>().SingleOrDefault()?.Value;

    /// <summary>
    /// A True Pass from a held result turns False by itself when live B changes, closes, or changed while the definition
    /// was unloaded: Model Diff expires itself, so the next solution, whatever triggers it, recomputes it. No test step
    /// expires Model Diff.
    /// </summary>
    [RhinoFact]
    public void AHeldPassTurnsFalseByItselfWhenLiveBChangesClosesOrChangedWhileUnloaded() => host.Run(() =>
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
            Hold(d, d.BOutput);
            Assert.Equal(true, PassOut(d));
            Move(rhino, "column", 100); // counted as DocumentChanges' handlers count it
            Unrelated(d.Doc);
            Assert.Equal(false, PassOut(d));
            Assert.Equal(VerdictTone.Stale, d.Diff.Verdict.Tone);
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
            Hold(d, d.BOutput);
            Assert.Equal(true, PassOut(d));
            DocumentChanges.NoteClosed(rhino);
            Unrelated(d.Doc);
            Assert.Equal(false, PassOut(d));
            Assert.True(d.Diff.Stale);
            Assert.Null(d.Diff.BDocument);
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
            Hold(d, d.BOutput);
            Assert.Equal(true, PassOut(d));
            d.Doc.Context = GH_DocumentContext.Unloaded;
            Move(rhino, "column", 100);
            d.Doc.Context = GH_DocumentContext.Loaded;
            Unrelated(d.Doc);
            Assert.Equal(false, PassOut(d));
        }
        finally
        {
            RhinoDoc.ActiveDoc = previous;
            rhino.Dispose();
        }
    });

    /// <summary>
    /// One Model Diff gives one verdict (v3b): several items on A are the first, with a warning; two or more Models on B are
    /// a tally of A against them, not several diffs (a stated breaking change: in v2 the first B was used, with a warning).
    /// Either way, one set of outputs.
    /// </summary>
    [RhinoFact]
    public void ModelDiffGivesOneVerdictForSeveralItems() => host.Run(() =>
    {
        Gh.Load();
        var first = Pair("review-many-1");
        var second = FixturePair.Create("review-many-2", BuildModel, b => Model.Transform(b, "slab", Transform.Translation(0, 0, 10)));
        var d = Solve(first.A, first.B, gate: "Structure::Slabs");
        using var doc = d.Doc;
        var other = Solve(second.A, second.B);
        var firstB = d.BOutput;
        Hold(d, firstB, other.BOutput);
        other.Doc.Dispose();

        // Two on B: a tally of A (the whole) against the two (the parts).
        Assert.DoesNotContain("B has 2 items", Gh.Errors(d.Diff));
        Assert.Null(d.Diff.Run);
        Assert.NotNull(d.Diff.Tally);
        Assert.Equal(2, d.Diff.Tally!.Parts.Count);
        Assert.StartsWith("TALLY", d.Diff.Verdict.Badge);
        // Raw counts, nulls included: one entry each, not one per input item.
        Assert.Single(d.Diff.Params.Output[0].VolatileData.AllData(false));
        Assert.Single(d.Diff.Params.Output[1].VolatileData.AllData(false));
        Assert.Single(d.Diff.Params.Output[3].VolatileData.AllData(false));
        Assert.Empty(d.Diff.Params.Output[2].VolatileData.AllData(false)); // nothing focused
        Assert.Equal(1, d.Diff.Params.Output[1].VolatileData.PathCount);

        // Two on A, one on B: the first A, with a warning, and a diff.
        var heldA = new global::Grasshopper.Kernel.Parameters.Param_String();
        heldA.CreateAttributes();
        d.Doc.AddObject(heldA, false);
        heldA.PersistentData.Append(new GH_String(first.A));
        heldA.PersistentData.Append(new GH_String(second.A));
        d.Diff.Params.Input[0].RemoveAllSources();
        Gh.Wire(heldA, d.Diff.Params.Input[0]);
        Hold(d, firstB);
        Assert.Contains("Model Diff compares one A with one B; A has 2 items. Using the first.", Gh.Errors(d.Diff));
        Assert.Null(d.Diff.Tally);
        Assert.Same(((ModelGoo)firstB).Value.Snapshot, d.Diff.Run!.B);
        Assert.Single(d.Diff.Params.Output[0].VolatileData.AllData(false));
        Assert.Single(d.Diff.Params.Output[3].VolatileData.AllData(false));
        Assert.Contains(d.Diff.Review!.Rows, r => r.Name == "C-01");
        Assert.DoesNotContain(d.Diff.Review.Rows, r => r.Name == "S-01");
        Assert.Equal(VerdictTone.Pass, d.Diff.Verdict.Tone); // the second pair's slab move would fail this gate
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
        var attributes = (ReviewAttributes)d.Diff.Attributes;
        attributes.PerformLayout();
        void Paint()
        {
            using var bitmap = new Bitmap(1200, 1000);
            using var g = Graphics.FromImage(bitmap);
            float scroll = 0;
            attributes.Panel.Paint(g, attributes.Body, d.Diff.View, ref scroll, null, 1);
        }
        Paint();
        var first = attributes.Panel.Hits.First(h => h.Part == ReviewPanel.Part.Row);
        output.WriteLine($"painted: {first.Row!.Name}");

        // A different result arrives before the panel repaints: the rows under the old hit regions have moved.
        Gh.Set(d.A.Params.Input[0], new GH_String(swapped.A));
        Gh.Set(d.B.Params.Input[0], new GH_String(swapped.B));
        Gh.Solve(d.Doc);
        using var canvas = new GH_Canvas();
        var at = new PointF(first.Rect.X + first.Rect.Width / 2, first.Rect.Y + first.Rect.Height / 2);
        Assert.Equal(GH_ObjectResponse.Handled, attributes.RespondToMouseDown(canvas, new GH_CanvasMouseEvent(System.Drawing.Point.Round(at), at, MouseButtons.Left, 1, 0)));
        Assert.Null(d.Diff.State.Focused);

        // Once repainted, the same spot focuses the row now shown there.
        Paint();
        var now = attributes.Panel.HitAt(at);
        Assert.Equal(ReviewPanel.Part.Row, now.Part);
        attributes.RespondToMouseDown(canvas, new GH_CanvasMouseEvent(System.Drawing.Point.Round(at), at, MouseButtons.Left, 1, 0));
        Assert.Same(now.Row, d.Diff.State.Focused);
    });

    /// <summary>
    /// A corrupt, hostile or foreign saved state loads as defaults (or what of it is sound) and never throws. An older
    /// format's ticks are ignored, and the rest of it loads.
    /// </summary>
    [RhinoFact]
    public void MalformedSavedStateLoadsWithDefaults() => host.Run(() =>
    {
        Gh.Load();
        var review = new ModelDiffComponent();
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
        var copy = new ModelDiffComponent();
        copy.CreateAttributes();
        Assert.True(copy.Read(root));
        Assert.Equal(ModelDiffComponent.DefaultSize, copy.PanelSize);
        Assert.Equal(ReviewTab.Changes, copy.State.Tab);
        Assert.Equal([RowFilter.Added], copy.State.Hidden);
        Assert.Null(copy.State.FocusKey);

        // A huge size and a wrong-typed width.
        var odd = new GH_LooseChunk("odd");
        odd.SetInt32("Version", ModelDiffComponent.SavedVersion);
        odd.SetString("Width", "wide");
        odd.SetSingle("Height", 1e9f);
        var state = SavedState.Read(odd);
        copy.PanelSize = state.Size;
        Assert.Equal(ModelDiffComponent.DefaultSize.Width, copy.PanelSize.Width);
        Assert.Equal(ModelDiffComponent.MaximumSide, copy.PanelSize.Height);
        Assert.Equal(SavedState.Defaults.Size, SavedState.Read(null).Size);

        // Format 2, as 0.2.0-beta.2 builds before this one wrote it: ticks as AckKey/AckPrint pairs. They are ignored; the
        // size, tab, chips, focus and Compact load.
        static void Version2(GH_IWriter w)
        {
            w.SetInt32("Version", 2);
            w.SetSingle("Width", 500);
            w.SetSingle("Height", 600);
            w.SetInt32("Tab", (int)ReviewTab.Unchanged);
            w.SetBoolean("Compact", true);
            w.SetString("Hidden", "Events");
            w.SetString("Focus", "row-0123");
            w.SetString("AckKey", 0, "member-1");
            w.SetString("AckPrint", 0, "print-1");
            w.SetString("AckKey", 1, "member-2");
        }
        var older = new GH_LooseChunk("v2");
        Version2(older);
        var v2 = SavedState.Read(older);
        Assert.Equal(new SizeF(500, 600), v2.Size);
        Assert.Equal(ReviewTab.Unchanged, v2.Tab);
        Assert.Equal([RowFilter.Events], v2.Hidden);
        Assert.Equal("row-0123", v2.Focus);
        Assert.True(v2.Compact);
        var fromV2 = new ModelDiffComponent();
        fromV2.CreateAttributes();
        var holder = new GH_LooseChunk("holder");
        Assert.True(fromV2.Write(holder));
        holder.RemoveChunk("DittoReview");
        Version2(holder.CreateChunk("DittoReview"));
        Assert.True(fromV2.Read(holder));
        Assert.Equal(new SizeF(500, 600), fromV2.PanelSize);
        Assert.True(fromV2.Compact);
        Assert.Equal(ReviewTab.Unchanged, fromV2.State.Tab);
    });

    /// <summary>
    /// When A goes empty, the verdict, outputs and preview of the last diff go too; the chips and focus stay and come
    /// back with it. The preview also stays off while the component's preview is off.
    /// </summary>
    [RhinoFact]
    public void AnEmptyAClearsTheVerdictAndPreviewButKeepsTheFocus() => host.Run(() =>
    {
        Gh.Load();
        var pair = Pair("review-empty");
        var d = Solve(pair.A, pair.B, scope: "Walls", gate: "Structure::Slabs");
        using var doc = d.Doc;
        d.Diff.Focus(d.Row("W-01"));
        d.Diff.ToggleFilter(RowFilter.Added);
        Assert.Equal(true, d.Pass);
        Assert.True(d.Diff.ClippingBox.IsValid);

        // The preview toggle: nothing to draw, nothing in the clipping box.
        d.Diff.Hidden = true;
        Assert.False(d.Diff.ClippingBox.IsValid);
        d.Diff.DrawViewportWires(null!); // returns before touching the pipeline
        d.Diff.DrawViewportMeshes(null!);
        d.Diff.Hidden = false;
        Assert.True(d.Diff.ClippingBox.IsValid);

        var source = d.Diff.Params.Input[0].Sources.Single();
        d.Diff.Params.Input[0].RemoveAllSources();
        Gh.Solve(d.Doc);
        Assert.Null(d.Diff.Run);
        Assert.Null(d.Diff.Review);
        Assert.Empty(Gh.Out(d.Diff, 3));
        Assert.Empty(d.Diff.FocusItems);
        Assert.False(d.Diff.ClippingBox.IsValid);
        Assert.Equal("No result", d.Diff.Verdict.Text);
        Assert.Null(d.Diff.Verdict.Pass);
        Assert.NotNull(d.Diff.State.FocusKey);

        Gh.Wire(source, d.Diff.Params.Input[0]);
        Gh.Solve(d.Doc);
        Assert.Equal("W-01", d.Diff.State.Focused!.Name);
        Assert.True(d.Diff.State.IsHidden(RowFilter.Added));
        Assert.Equal(true, d.Pass);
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
        Hold(d, d.BOutput);
        Gh.Set(d.Diff.Params.Input[4], new GH_String("Walls"), new GH_String("Structure::Slabs"));
        Gh.Solve(d.Doc);
        Assert.Equal(VerdictTone.Fail, d.Diff.Verdict.Tone); // the wall moved
        Assert.Equal(["Walls", "Structure::Slabs"], d.Diff.Review!.Gate!.Layers.Split(", "));

        Gh.Set(d.Diff.Params.Input[4], new GH_String("Walls\nStructure::Slabs"));
        Gh.Solve(d.Doc);
        Assert.Contains("No layer in A or B matches Walls\nStructure::Slabs", Gh.Errors(d.Diff));
        Assert.StartsWith("No layer in A or B matches", Assert.Single(d.Diff.Review!.Gate!.Why));

        // Scope too: two items, then one two-line item.
        Gh.Set(d.Diff.Params.Input[3], new GH_String("Walls"), new GH_String("Structure::*"));
        Gh.Solve(d.Doc);
        Assert.Equal("Walls, Structure::*", d.Diff.Run!.Result.Settings.ScopeText);
        Gh.Set(d.Diff.Params.Input[3], new GH_String("Walls\nStructure::*"));
        Gh.Solve(d.Doc);
        Assert.Equal(["Walls\nStructure::*"], d.Diff.Run!.Result.Settings.ScopePatterns);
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
        public ModelDiffComponent? Review;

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
    /// Pass describes the model as of the start of the solution that computed it. An edit made during a solution doesn't
    /// expire Model Diff in it: its outputs hold, and the next solution (which the edit schedules, no sooner than the live
    /// Snapshot's debounce) recomputes Pass. Several edits in one solution schedule one check.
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
            Hold(d, d.BOutput);
            Assert.Equal(true, PassOut(d));
            var editor = new EditDuringSolve { Rhino = rhino, Edits = 3, Review = d.Diff };
            editor.CreateAttributes();
            d.Doc.AddObject(editor, false);
            int before = ((System.Collections.IList)Field(d.Doc, "m_scheduleDelegates")!).Count;

            Unrelated(d.Doc); // the editor solves (it was just added) and moves the column three times mid-solve
            Assert.True(editor.SawReviewSolving);
            Assert.True(d.Diff.Stale);
            Assert.Equal(true, PassOut(d)); // as of the start of that solution: nothing changed mid-solve
            Assert.Equal(GH_SolutionPhase.Computed, d.Diff.Phase);
            int pending = ((System.Collections.IList)Field(d.Doc, "m_scheduleDelegates")!).Count - before;
            Assert.InRange(pending, 1, 2); // Model Diff's one check (coalesced), and possibly the live Snapshot's refresh
            Assert.True((int)Field(d.Doc, "m_scheduleDelay")! >= SnapshotSource.RefreshDelay);

            // The next solution runs the scheduled check first: Pass is recomputed against the edited model.
            editor.Edits = 0;
            Unrelated(d.Doc);
            Assert.Equal(false, PassOut(d));
        }
        finally
        {
            RhinoDoc.ActiveDoc = previous;
            rhino.Dispose();
        }
    });

    /// <summary>
    /// The live Snapshot waits <see cref="SnapshotSource.RefreshDelay"/> after an edit, so typing doesn't rebuild the
    /// diff per keystroke. Model Diff's own stale check must not shorten that: the document's pending solution waits at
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
            Assert.Equal(true, PassOut(d));
            int matches = d.Diff.MatchRuns;
            Move(rhino, "column", 100);
            Assert.True((int)Field(d.Doc, "m_scheduleDelay")! >= SnapshotSource.RefreshDelay,
                $"a solution was scheduled after {Field(d.Doc, "m_scheduleDelay")} ms");
            Assert.Equal(GH_SolutionPhase.Computed, d.B.Phase); // the live snapshot waits for its debounce
            Assert.Equal(matches, d.Diff.MatchRuns); // nothing diffed by the edit itself
        }
        finally
        {
            RhinoDoc.ActiveDoc = previous;
            rhino.Dispose();
        }
    });

    /// <summary>The document watch lives only while there is a live result, and never while the definition is unloaded.</summary>
    [RhinoFact]
    public void TheWatchEndsWithAAndStaysOffWhileUnloaded() => host.Run(() =>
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
            Assert.True(d.Diff.Watching);

            var source = d.Diff.Params.Input[0].Sources.Single();
            d.Diff.Params.Input[0].RemoveAllSources();
            Gh.Solve(d.Doc);
            Assert.False(d.Diff.Watching);
            Gh.Wire(source, d.Diff.Params.Input[0]);
            Gh.Solve(d.Doc);
            Assert.True(d.Diff.Watching);

            d.Doc.Context = GH_DocumentContext.Unloaded;
            Assert.False(d.Diff.Watching);
            Gh.Solve(d.Doc); // forced, while unloaded
            Assert.False(d.Diff.Watching);
            d.Doc.Context = GH_DocumentContext.Loaded;
            Assert.True(d.Diff.Watching);
        }
        finally
        {
            RhinoDoc.ActiveDoc = previous;
            rhino.Dispose();
        }
    });

    private static GH_TooltipDisplayEventArgs Tooltip() =>
        (GH_TooltipDisplayEventArgs)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(GH_TooltipDisplayEventArgs));

    /// <summary>A Boolean parameter downstream of Model Diff's Pass: what a consumer reads in each solution.</summary>
    private static global::Grasshopper.Kernel.Parameters.Param_Boolean Reader(Definition d)
    {
        var reader = new global::Grasshopper.Kernel.Parameters.Param_Boolean();
        reader.CreateAttributes();
        d.Doc.AddObject(reader, false);
        reader.AddSource(d.Diff.Params.Output[3]);
        return reader;
    }

    private static bool? Read(global::Grasshopper.Kernel.Parameters.Param_Boolean reader) =>
        reader.VolatileData.AllData(true).OfType<GH_Boolean>().SingleOrDefault()?.Value;

    /// <summary>
    /// Sol's repro: the live diff is held, Rhino switches documents, and the original (headless) B is disposed without a
    /// close notification. The next solution, whatever starts it, must not hand a downstream reader the cached True: the
    /// top-level solution start expires Model Diff and its downstream first.
    /// </summary>
    [RhinoFact]
    public void AMissedCloseCannotLeaveACachedPassTrueForANewSolution() => host.Run(() =>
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
            Hold(d, d.BOutput);
            var reader = Reader(d);
            Gh.Solve(d.Doc);
            Assert.Equal(true, Read(reader));

            RhinoDoc.ActiveDoc = other;
            uint serial = rhino.RuntimeSerialNumber;
            rhino.Dispose(); // headless: no close event reaches DocumentChanges
            Assert.False(DocumentChanges.IsClosed(serial), "this repro needs a close nobody heard");
            Assert.True(d.Diff.Stale);

            Unrelated(d.Doc);
            Assert.Equal(false, Read(reader));
            Assert.Equal(false, PassOut(d));
        }
        finally
        {
            RhinoDoc.ActiveDoc = previous;
            other.Dispose();
            if (RhinoDoc.FromRuntimeSerialNumber(rhino.RuntimeSerialNumber) is not null) rhino.Dispose();
        }
    });

    /// <summary>
    /// Feeds Model Diff's Gate, and edits B's document while it solves (moves an object, or disposes the document): so it
    /// runs before Model Diff in the same solution.
    /// </summary>
    private sealed class GateEditor : GH_Component
    {
        public RhinoDoc? Rhino;
        public int Edits;
        public string Truth = "column", Gate = "Structure::*";
        public double Dx = 100;
        /// <summary>Dispose <see cref="Rhino"/> (headless: no close event), making <see cref="Other"/> the active document.</summary>
        public bool DisposeIt;
        public RhinoDoc? Other;
        /// <summary>Count the edit as a subscribed event would: only once tracking has started.</summary>
        public bool AsEvent;
        /// <summary>Make this the active document while it solves (once).</summary>
        public RhinoDoc? SwitchTo;
        public GateEditor() : base("Gate editor", "GateEdit", "Test only.", "Test", "Test") { }
        public override Guid ComponentGuid => new("6f7b2a10-27d4-4a0e-8c45-0e2b0d6a3c21");
        protected override void RegisterInputParams(GH_InputParamManager p) { }
        protected override void RegisterOutputParams(GH_OutputParamManager p) => p.AddTextParameter("Gate", "Gate", "Test only.", GH_ParamAccess.item);

        protected override void SolveInstance(IGH_DataAccess da)
        {
            if (Rhino is not null) for (int i = 0; i < Edits; i++) Move(Rhino, Truth, Dx, asEvent: AsEvent);
            if (SwitchTo is not null)
            {
                RhinoDoc.ActiveDoc = SwitchTo;
                SwitchTo = null;
            }
            if (DisposeIt && Rhino is not null)
            {
                RhinoDoc.ActiveDoc = Other;
                Rhino.Dispose();
                Rhino = null;
            }
            da.SetData(0, Gate);
        }
    }

    private static GateEditor Editor(GH_Document doc, ModelDiffComponent diff, RhinoDoc rhino)
    {
        var editor = new GateEditor { Rhino = rhino };
        editor.CreateAttributes();
        doc.AddObject(editor, false);
        diff.Params.Input[4].RemoveAllSources();
        Gh.Wire(editor.Params.Output[0], diff.Params.Input[4]);
        return editor;
    }

    /// <summary>Model Diff in the live-B setup: a .3dm path in A (a text parameter, as a Panel would feed it), B empty with Compare with open doc enabled.</summary>
    private static (GH_Document Doc, ModelDiffComponent Diff, global::Grasshopper.Kernel.Parameters.Param_String APath) Minimal(string a, string? gate = null, GH_Document? into = null)
    {
        var doc = into ?? new GH_Document { Enabled = true };
        var diff = Gh.Add<ModelDiffComponent>(doc);
        diff.SetCompareWithOpenDoc(true);
        var path = new global::Grasshopper.Kernel.Parameters.Param_String();
        path.CreateAttributes();
        doc.AddObject(path, false);
        path.PersistentData.Append(new GH_String(a));
        Gh.Wire(path, diff.Params.Input[0]);
        if (gate is not null) Gh.Set(diff.Params.Input[4], new GH_String(gate));
        return (doc, diff, path);
    }

    private static bool? PassOf(ModelDiffComponent diff) => Gh.Out(diff, 3).OfType<GH_Boolean>().SingleOrDefault()?.Value;

    private static global::Grasshopper.Kernel.Parameters.Param_Boolean ReaderOf(GH_Document doc, ModelDiffComponent diff)
    {
        var reader = new global::Grasshopper.Kernel.Parameters.Param_Boolean();
        reader.CreateAttributes();
        doc.AddObject(reader, false);
        reader.AddSource(diff.Params.Output[3]);
        return reader;
    }

    /// <summary>
    /// Sol's repro: a component wired into Model Diff's Gate moves a column before Model Diff runs. Pass reflects the model as of
    /// the start of the solution, whatever runs first: the downstream reader still reads True in that solution, and False
    /// in the follow-up the edit schedules.
    /// </summary>
    [RhinoFact]
    public void PassReflectsTheModelAtTheStartOfTheSolutionWhateverRunsFirst() => host.Run(() =>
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
            Hold(d, d.BOutput);
            var editor = new GateEditor { Rhino = rhino };
            editor.CreateAttributes();
            d.Doc.AddObject(editor, false);
            d.Diff.Params.Input[4].RemoveAllSources();
            Gh.Wire(editor.Params.Output[0], d.Diff.Params.Input[4]);
            var reader = Reader(d);
            Gh.Solve(d.Doc);
            Assert.Equal(true, Read(reader));

            editor.Edits = 1;
            editor.ExpireSolution(false);
            Unrelated(d.Doc); // the editor moves the column, then Model Diff solves in the same solution
            Assert.True(d.Diff.Stale);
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

    /// <summary>Sol's repro: A disconnected while the solver is off. Nothing solves, but the watch goes with it.</summary>
    [RhinoFact]
    public void DisconnectingAWithTheSolverOffReleasesTheWatch() => host.Run(() =>
    {
        Gh.Load();
        var pair = FixturePair.Create("review-solver-off", BuildModel, _ => { });
        var rhino = RhinoDoc.OpenHeadless(pair.A);
        var previous = RhinoDoc.ActiveDoc;
        RhinoDoc.ActiveDoc = rhino;
        try
        {
            var d = Minimal(pair.A);
            using var doc = d.Doc;
            Gh.Solve(doc);
            Assert.True(d.Diff.Watching);
            Assert.True(d.Diff.Sources.WatchingFiles);
            int cachedFiles = ModelFiles.Count;
            // The solver off, as Grasshopper's "Disable solver" leaves it: expiring solves nothing.
            GH_Document.EnableSolutions = false;
            d.Doc.Enabled = false;
            try
            {
                long solutions = d.Doc.SolutionHistory.Count;
                d.Diff.Params.Input[0].RemoveAllSources();
                d.Diff.Params.Input[0].ExpireSolution(true); // as the canvas does when a wire is removed
                Assert.Equal(solutions, d.Doc.SolutionHistory.Count); // nothing solved
                Assert.Null(d.Diff.Run);
                Assert.False(d.Diff.Watching);
                Assert.False(d.Diff.Sources.WatchingFiles);
                Assert.Equal(cachedFiles - 1, ModelFiles.Count); // no later solve to release the file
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
    /// Sol's repro: empty canvas just outside the card (beside it, near its bottom) must not pick Model Diff. Only the card
    /// picks the component; the names outside it belong to their parameters (tooltip, menu, wiring).
    /// </summary>
    [RhinoFact]
    public void OnlyTheCardPicksTheComponent() => host.Run(() =>
    {
        Gh.Load();
        var pair = Pair("review-pick");
        var d = Solve(pair.A, pair.B);
        using var doc = d.Doc;
        var attributes = (ReviewAttributes)d.Diff.Attributes;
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
        var result = d.Diff.Params.Input[0].Attributes;
        var onName = new PointF(result.Bounds.Left + 4, result.InputGrip.Y - 4);
        Assert.False(attributes.Body.Contains(onName));
        Assert.Same(attributes, d.Doc.FindAttribute(onName, false));
        Assert.True(attributes.IsTooltipRegion(onName));
        var tip = Tooltip(); // no public constructor: the canvas makes these
        attributes.SetupTooltip(onName, tip);
        output.WriteLine($"tooltip on the name: {tip.Title} · {tip.Text}");
        Assert.Contains("The model before", tip.Title + " " + tip.Text); // A's own description
        var pass = d.Diff.Params.Output[3].Attributes;
        var onPass = new PointF(pass.Bounds.Right - 4, pass.OutputGrip.Y - 4);
        Assert.Same(attributes, d.Doc.FindAttribute(onPass, false));
        var passTip = Tooltip();
        attributes.SetupTooltip(onPass, passTip);
        Assert.Contains("Pass", passTip.Title + " " + passTip.Text);
    });

    /// <summary>
    /// The diff is matched only for other snapshots or settings, flagged again only for another Scope, and reviewed again
    /// only for another Gate: focus, chips, tabs and Compact never diff. Counts the actual computations.
    /// </summary>
    [RhinoFact]
    public void PanelWorkNeverDiffsAgainAndScopeOnlyReflags() => host.Run(() =>
    {
        Gh.Load();
        var pair = Pair("diff-caching");
        var d = Solve(pair.A, pair.B, scope: "Walls", gate: "Structure::Slabs");
        using var doc = d.Doc;
        (int, int, int) Counts() => (d.Diff.MatchRuns, d.Diff.FlagRuns, d.Diff.ReviewBuilds);
        void Log(string step) => output.WriteLine($"{step}: matched {d.Diff.MatchRuns}, flagged {d.Diff.FlagRuns}, reviewed {d.Diff.ReviewBuilds}");
        Log("first solve");
        Assert.Equal((1, 1, 1), Counts());

        d.Diff.Focus(d.Row("W-01"));
        d.Diff.ToggleFilter(RowFilter.Added);
        d.Diff.SetTab(ReviewTab.Unchanged);
        d.Diff.SetCompact(true);
        d.Diff.SetCompact(false);
        d.Diff.Move(+1);
        Gh.Solve(d.Doc);
        Log("focus, chips, tab, Compact, ▼");
        Assert.Equal((1, 1, 1), Counts());

        Gh.Set(d.Diff.Params.Input[4], new GH_String("Walls"));
        Gh.Solve(d.Doc);
        Log("a new Gate");
        Assert.Equal((1, 1, 2), Counts());

        Gh.Set(d.Diff.Params.Input[3], new GH_String("Structure::*"));
        Gh.Solve(d.Doc);
        Log("a new Scope");
        Assert.Equal((1, 2, 3), Counts());
        Assert.Equal("Structure::*", d.Diff.Run!.Result.Settings.ScopeText);

        d.A.ExpireSolution(false); // the same file version: the cached snapshot
        Gh.Solve(d.Doc);
        Log("A recomputed, same file");
        Assert.Equal((1, 2, 3), Counts());

        var settings = Gh.Add<DiffSettingsComponent>(d.Doc);
        Gh.Set(settings.Params.Input[2], new GH_String("color"));
        Gh.Wire(settings.Params.Output[0], d.Diff.Params.Input[2]);
        Gh.Solve(d.Doc);
        Log("new settings");
        Assert.Equal((2, 3, 4), Counts());
    });

    /// <summary>
    /// The minimal setup: a .3dm path into A, B empty. Model Diff reads the file and the open document itself, with the
    /// same caching as Snapshot: re-solving reads nothing again; an edit gives a new live snapshot and a new diff.
    /// </summary>
    [RhinoFact]
    public void APathInAAndBEmptyDiffsTheOpenDocumentLive() => host.Run(() =>
    {
        Gh.Load();
        var pair = FixturePair.Create("diff-minimal", BuildModel, _ => { });
        var rhino = RhinoDoc.OpenHeadless(pair.A);
        var previous = RhinoDoc.ActiveDoc;
        RhinoDoc.ActiveDoc = rhino;
        try
        {
            Move(rhino, "wall", 500);
            using var doc = new GH_Document { Enabled = true };
            var diff = Gh.Add<ModelDiffComponent>(doc);
            Gh.Set<IGH_Goo>(diff.Params.Input[0], new GH_String(pair.A));
            // With only A connected and CompareWithOpenDoc off (the default), nothing is read or diffed yet.
            Gh.Solve(doc);
            Assert.Null(diff.Run);
            Assert.Equal(0, diff.Sources.Taken);
            Assert.False(diff.Sources.Live);
            Assert.True(diff.View.NeedsB);
            Assert.Equal("Connect B", diff.Message);

            // Opting in ("Compare with open doc") diffs A against the active Rhino document live.
            diff.SetCompareWithOpenDoc(true);
            Gh.Solve(doc);
            Assert.True(Gh.Errors(diff).Length == 0, Gh.Errors(diff));
            Assert.Equal(rhino.RuntimeSerialNumber, diff.Run!.B.DocumentSerialNumber);
            Assert.Equal("W-01", Assert.Single(diff.Review!.Rows).Name);
            Assert.Equal(2, diff.Sources.Taken); // the file and the document
            Assert.True(diff.Sources.Live);
            Assert.True(diff.Watching);

            diff.ExpireSolution(false);
            Gh.Solve(doc);
            Assert.Equal(2, diff.Sources.Taken);
            Assert.Equal(1, diff.MatchRuns);

            Move(rhino, "column", 100);
            diff.ExpireSolution(false); // what the debounced refresh does after the edit
            Gh.Solve(doc);
            Assert.Equal(3, diff.Sources.Taken);
            Assert.Equal(2, diff.MatchRuns);
            Assert.Equal(2, diff.Review!.Rows.Count);

            // A bad path is an error on Model Diff, not a crash.
            Gh.Set<IGH_Goo>(diff.Params.Input[0], new GH_String(Path.Combine(Path.GetTempPath(), "dittohopper-missing.3dm")));
            Gh.Solve(doc);
            Assert.Contains("File not found", string.Join(" ", diff.RuntimeMessages(GH_RuntimeMessageLevel.Error)));
        }
        finally
        {
            RhinoDoc.ActiveDoc = previous;
            rhino.Dispose();
        }
    });

    /// <summary>Compact: a small card from the right-click menu, saved with the component, with the grips and names as normal.</summary>
    [RhinoFact]
    public void CompactIsASmallCardSavedWithTheDefinition() => host.Run(() =>
    {
        Gh.Load();
        var pair = Pair("diff-compact");
        var d = Solve(pair.A, pair.B, gate: "Structure::*");
        using var doc = d.Doc;
        using var menu = new System.Windows.Forms.ContextMenuStrip();
        d.Diff.AppendAdditionalMenuItems(menu);
        var item = menu.Items.OfType<System.Windows.Forms.ToolStripMenuItem>().Single(i => i.Text == "Compact");
        Assert.False(item.Checked);
        item.PerformClick();
        Assert.True(d.Diff.Compact);

        var attributes = (ReviewAttributes)d.Diff.Attributes;
        attributes.ExpireLayout();
        attributes.PerformLayout();
        Assert.Equal(ModelDiffComponent.CompactSize, attributes.Body.Size);
        Assert.All(d.Diff.Params.Input, p => Assert.InRange(p.Attributes.InputGrip.Y, attributes.Body.Top, attributes.Body.Bottom));
        Assert.All(d.Diff.Params.Output, p => Assert.InRange(p.Attributes.OutputGrip.Y, attributes.Body.Top, attributes.Body.Bottom));
        using (var bitmap = new Bitmap(600, 400))
        using (var g = Graphics.FromImage(bitmap))
        {
            float scroll = 0;
            attributes.Panel.Paint(g, attributes.Body, d.Diff.View, ref scroll, null, 1);
        }
        Assert.True(attributes.Panel.Summary);
        Assert.DoesNotContain(attributes.Panel.Hits, h => h.Part == ReviewPanel.Part.Grip); // no resizing a Compact card

        var chunk = new GH_LooseChunk("diff");
        Assert.True(d.Diff.Write(chunk));
        var copy = new ModelDiffComponent();
        copy.CreateAttributes();
        Assert.True(copy.Read(chunk));
        Assert.True(copy.Compact);
        Assert.False(SavedState.Defaults.Compact);
    });

    // ---- Sol round 4 ----

    /// <summary>
    /// Sol's repro (1): B is the open document itself, and a component upstream of Model Diff moves the wall back during
    /// the solution, so B agrees with A by the time Model Diff reads it. The model at the start of that solution had the
    /// wall moved: the verdict must not PASS. It is STALE with Pass False, and the follow-up solution the edit asks for
    /// diffs the edited model properly.
    /// </summary>
    [RhinoFact]
    public void AnEditDuringTheSolutionBeforeALiveBIsReadIsStaleNotAPass() => host.Run(() =>
    {
        Gh.Load();
        var pair = FixturePair.Create("r4-restore", BuildModel, _ => { });
        var rhino = RhinoDoc.OpenHeadless(pair.A);
        var previous = RhinoDoc.ActiveDoc;
        RhinoDoc.ActiveDoc = rhino;
        try
        {
            Move(rhino, "wall", 500);
            var (doc, diff, _) = Minimal(pair.A);
            using var _doc = doc;
            var editor = Editor(doc, diff, rhino);
            editor.Truth = "wall";
            editor.Dx = -500;
            editor.Gate = "Walls";
            Gh.Solve(doc);
            Assert.Equal(false, PassOf(diff)); // the wall moved
            Assert.Equal(VerdictTone.Fail, diff.Verdict.Tone);

            editor.Edits = 1;
            editor.ExpireSolution(false);
            Unrelated(doc); // the editor moves the wall back, then Model Diff reads B: identical to A now
            Assert.Equal(false, PassOf(diff));
            Assert.True(diff.Stale);
            Assert.Equal(VerdictTone.Stale, diff.Verdict.Tone);

            editor.Edits = 0;
            Unrelated(doc); // the follow-up: its start includes the edit
            Assert.False(diff.Stale);
            Assert.Equal(true, PassOf(diff));
            Assert.Equal(VerdictTone.Pass, diff.Verdict.Tone);
        }
        finally
        {
            RhinoDoc.ActiveDoc = previous;
            rhino.Dispose();
        }
    });

    /// <summary>
    /// Sol's repro (1): B is the open document itself and Pass is True; then another document becomes the open one, and
    /// a solution runs before any refresh notification. A downstream reader must not get the cached True: the result
    /// was of a document that is no longer "this document".
    /// </summary>
    [RhinoFact]
    public void ADocumentSwitchBeforeTheRefreshCannotLeaveACachedPassTrue() => host.Run(() =>
    {
        Gh.Load();
        var pair = FixturePair.Create("r4-switch", BuildModel, _ => { });
        var rhino = RhinoDoc.OpenHeadless(pair.A);
        var other = RhinoDoc.CreateHeadless(null);
        var previous = RhinoDoc.ActiveDoc;
        RhinoDoc.ActiveDoc = rhino;
        try
        {
            var (doc, diff, _) = Minimal(pair.A, gate: "Structure::*");
            using var _doc = doc;
            var reader = ReaderOf(doc, diff);
            Gh.Solve(doc);
            Assert.Equal(true, Read(reader));

            RhinoDoc.ActiveDoc = other; // headless: no event reaches anything
            Unrelated(doc);
            Assert.NotEqual(true, Read(reader));
            Assert.NotEqual(rhino.RuntimeSerialNumber, diff.Run?.B.DocumentSerialNumber);
        }
        finally
        {
            RhinoDoc.ActiveDoc = previous;
            other.Dispose();
            rhino.Dispose();
        }
    });

    /// <summary>
    /// Sol's repro (1): a held B whose document is disposed during the solution, before Model Diff runs. As of that
    /// solution's start the document was open and unchanged, so the verdict holds in it (whatever runs first); the next
    /// solution's start no longer has the document, and Pass turns False.
    /// </summary>
    [RhinoFact]
    public void AHeldBDisposedDuringTheSolutionKeepsItsStartVerdictUntilTheNext() => host.Run(() =>
    {
        Gh.Load();
        var pair = FixturePair.Create("r4-dispose", BuildModel, _ => { });
        var rhino = RhinoDoc.OpenHeadless(pair.A);
        var other = RhinoDoc.CreateHeadless(null);
        var previous = RhinoDoc.ActiveDoc;
        RhinoDoc.ActiveDoc = rhino;
        uint serial = rhino.RuntimeSerialNumber;
        try
        {
            var d = Solve(pair.A, null);
            using var doc = d.Doc;
            Hold(d, d.BOutput);
            var editor = Editor(d.Doc, d.Diff, rhino);
            editor.Other = other;
            var reader = Reader(d);
            Gh.Solve(d.Doc);
            Assert.Equal(true, Read(reader));

            editor.DisposeIt = true;
            editor.ExpireSolution(false);
            Unrelated(d.Doc); // the editor disposes B's document, then Model Diff solves in the same solution
            Assert.Null(RhinoDoc.FromRuntimeSerialNumber(serial));
            Assert.Equal(true, Read(reader)); // as of the start of this solution

            Unrelated(d.Doc);
            Assert.Equal(false, Read(reader));
        }
        finally
        {
            RhinoDoc.ActiveDoc = previous;
            other.Dispose();
            if (RhinoDoc.FromRuntimeSerialNumber(serial) is { } still) still.Dispose();
        }
    });

    /// <summary>
    /// Sol's repro (2): B is connected to a Snapshot of a missing file. B must never fall back to the open document
    /// (identical to A here, so the gate would pass): the result goes, Pass is False with a Gate, and the error names B.
    /// A connected A with no model is the same.
    /// </summary>
    [RhinoFact]
    public void AConnectedInputThatGetsNoModelIsAnErrorNotTheOpenDocument() => host.Run(() =>
    {
        Gh.Load();
        var pair = FixturePair.Create("r4-errored-b", BuildModel, _ => { });
        var rhino = RhinoDoc.OpenHeadless(pair.A);
        var previous = RhinoDoc.ActiveDoc;
        RhinoDoc.ActiveDoc = rhino;
        try
        {
            var (doc, diff, _) = Minimal(pair.A, gate: "Structure::*");
            using var _doc = doc;
            Gh.Solve(doc);
            Assert.Equal(true, PassOf(diff)); // B empty: the open document, identical to A
            Assert.True(diff.Sources.Live);

            var missing = Gh.Add<SnapshotComponent>(doc);
            Gh.Set(missing.Params.Input[0], new GH_String(Path.Combine(Path.GetTempPath(), "dittohopper-no-such-file.3dm")));
            Gh.Wire(missing.Params.Output[0], diff.Params.Input[1]);
            Gh.Solve(doc);
            Assert.NotEmpty(missing.RuntimeMessages(GH_RuntimeMessageLevel.Error));
            Assert.Equal(false, PassOf(diff));
            Assert.Null(diff.Run);
            Assert.Empty(diff.FocusItems);
            Assert.False(diff.Sources.Live);
            Assert.False(diff.Watching);
            Assert.Contains("B is connected but gets no model", string.Join(" ", diff.RuntimeMessages(GH_RuntimeMessageLevel.Error)));
            Assert.Equal(VerdictTone.NoGate, diff.Verdict.Tone);
            Assert.Equal("No result", diff.Verdict.Text);

            // A connected to the failing Snapshot: the same, naming A.
            diff.Params.Input[1].RemoveAllSources();
            diff.Params.Input[0].RemoveAllSources();
            Gh.Wire(missing.Params.Output[0], diff.Params.Input[0]);
            Gh.Solve(doc);
            Assert.Equal(false, PassOf(diff));
            Assert.Null(diff.Run);
            Assert.Contains("A is connected but gets no model", string.Join(" ", diff.RuntimeMessages(GH_RuntimeMessageLevel.Error)));
        }
        finally
        {
            RhinoDoc.ActiveDoc = previous;
            rhino.Dispose();
        }
    });

    /// <summary>
    /// Sol's repro (3): with B the open document itself, both listeners (Model Diff's and its snapshot source's) end when
    /// A is disconnected with the solver off, never start while the definition is unloaded (even when it is made to
    /// solve), and a refresh that comes due while it is unloaded does nothing.
    /// </summary>
    [RhinoFact]
    public void TheLiveWatchEndsWithTheResultAndNeverRunsWhileUnloaded() => host.Run(() =>
    {
        Gh.Load();
        var pair = FixturePair.Create("r4-watch", BuildModel, _ => { });
        var rhino = RhinoDoc.OpenHeadless(pair.A);
        var previous = RhinoDoc.ActiveDoc;
        RhinoDoc.ActiveDoc = rhino;
        try
        {
            var (doc, diff, path) = Minimal(pair.A);
            using var _doc = doc;
            Gh.Solve(doc);
            Assert.True(diff.Watching);
            Assert.True(diff.Sources.Watching);

            // The solver off, as Grasshopper's "Disable solver" leaves it.
            GH_Document.EnableSolutions = false;
            doc.Enabled = false;
            try
            {
                diff.Params.Input[0].RemoveAllSources();
                diff.Params.Input[0].ExpireSolution(true);
                Assert.False(diff.Watching);
                Assert.False(diff.Sources.Watching);
            }
            finally
            {
                doc.Enabled = true;
                GH_Document.EnableSolutions = true;
            }
            Gh.Wire(path, diff.Params.Input[0]);
            Gh.Solve(doc);
            Assert.True(diff.Sources.Watching);

            doc.Context = GH_DocumentContext.Unloaded;
            Assert.False(diff.Sources.Watching);
            Gh.Solve(doc); // forced, while unloaded
            Assert.False(diff.Watching);
            Assert.False(diff.Sources.Watching);
            doc.Context = GH_DocumentContext.Loaded;
            Assert.True(diff.Sources.Watching);

            // A refresh asked for while loaded, coming due after the definition was unloaded: nothing.
            int refreshes = diff.Sources.Refreshes;
            long now = 0;
            SnapshotSource.Clock = () => now;
            Move(rhino, "wall", 10);
            now = 10_000;
            doc.Context = GH_DocumentContext.Unloaded;
            Unrelated(doc);
            Assert.Equal(refreshes, diff.Sources.Refreshes);
        }
        finally
        {
            SnapshotSource.Clock = () => Environment.TickCount64;
            RhinoDoc.ActiveDoc = previous;
            rhino.Dispose();
        }
    });

    /// <summary>
    /// Sol's repro (round 4): A is a .3dm path, and the file is overwritten while the result is held. An unrelated
    /// solution must not reuse the result. (A replacement that keeps the length and both timestamps is out of scope:
    /// files follow Grasshopper's file semantics.)
    /// </summary>
    [RhinoFact]
    public void AnOverwrittenFileIsNeverReusedByAnUnrelatedSolution() => host.Run(() =>
    {
        Gh.Load();
        var pair = FixturePair.Create("r4-file", BuildModel, _ => { });
        var five = FixturePair.Create("r4-file-5", BuildModel, b => Model.Transform(b, "column", Transform.Translation(0, 0, 5)));
        string folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "dittohopper-tests", Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            string a = Path.Combine(folder, "A.3dm");
            File.Copy(five.B, a);
            using var doc = new GH_Document { Enabled = true };
            var diff = Gh.Add<ModelDiffComponent>(doc);
            Gh.Set<IGH_Goo>(diff.Params.Input[0], new GH_String(a));
            Gh.Set<IGH_Goo>(diff.Params.Input[1], new GH_String(five.B));
            Gh.Set(diff.Params.Input[4], new GH_String("Structure::*"));
            Gh.Solve(doc);
            Assert.Equal(true, PassOf(diff)); // A is B's copy

            // 1. An ordinary overwrite: the column where it was.
            File.Copy(pair.B, a, overwrite: true);
            Unrelated(doc);
            Assert.Equal(false, PassOf(diff));

            // 2. Back to B's copy: the diff follows again.
            File.Copy(five.B, a, overwrite: true);
            Unrelated(doc);
            Assert.Equal(true, PassOf(diff));
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    });

    // ---- Sol round 5 ----

    /// <summary>
    /// Sol's cold-start repro (1): document tracking hasn't started when the definition is built. In the very first
    /// solution, a component upstream of Model Diff moves the wall back so B agrees with A, reported as Rhino's event
    /// would report it. Tracking must already be on (it starts when the first DittoHopper component is added), so the
    /// edit counts and the verdict is STALE, not a PASS of a model the solution didn't start with.
    /// </summary>
    [RhinoFact]
    public void AnEditInTheFirstLiveSolutionIsCountedFromAColdStart() => host.Run(() =>
    {
        Gh.Load();
        var pair = FixturePair.Create("r5-cold", BuildModel, _ => { });
        var rhino = RhinoDoc.OpenHeadless(pair.A);
        var previous = RhinoDoc.ActiveDoc;
        RhinoDoc.ActiveDoc = rhino;
        try
        {
            Move(rhino, "wall", 500);
            DocumentChanges.Stop(); // as in a fresh Rhino session: nothing subscribed yet
            var (doc, diff, _) = Minimal(pair.A);
            using var _doc = doc;
            var editor = Editor(doc, diff, rhino);
            editor.Truth = "wall";
            editor.Dx = -500;
            editor.Gate = "Walls";
            editor.Edits = 1;
            editor.AsEvent = true;
            Gh.Solve(doc); // the first solution
            Assert.Equal(false, PassOf(diff));
            Assert.True(diff.Stale);
        }
        finally
        {
            DocumentChanges.Start();
            RhinoDoc.ActiveDoc = previous;
            rhino.Dispose();
        }
    });

    /// <summary>
    /// Sol's repro (4 in round 5): a file read by a Snapshot wired into Model Diff gets the same solution-start check as
    /// a path in A: overwritten on disk, an unrelated solution re-reads it, and the change reaches Model Diff through the
    /// wire.
    /// </summary>
    [RhinoFact]
    public void AFileReadThroughASnapshotIsCheckedLikeAPathInA() => host.Run(() =>
    {
        Gh.Load();
        var pair = FixturePair.Create("r5-snap-file", BuildModel, _ => { });
        var five = FixturePair.Create("r5-snap-file-5", BuildModel, b => Model.Transform(b, "column", Transform.Translation(0, 0, 5)));
        string folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "dittohopper-tests", Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            string a = Path.Combine(folder, "A.3dm");
            File.Copy(five.B, a);
            using var doc = new GH_Document { Enabled = true };
            var snap = Gh.Add<SnapshotComponent>(doc);
            Gh.Set(snap.Params.Input[0], new GH_String(a));
            var diff = Gh.Add<ModelDiffComponent>(doc);
            Gh.Wire(snap.Params.Output[0], diff.Params.Input[0]);
            Gh.Set<IGH_Goo>(diff.Params.Input[1], new GH_String(five.B));
            Gh.Set(diff.Params.Input[4], new GH_String("Structure::*"));
            Gh.Solve(doc);
            Assert.Equal(true, PassOf(diff));

            File.Copy(pair.B, a, overwrite: true); // the column where it was: another length and time
            Unrelated(doc);
            Assert.Equal(false, PassOf(diff));
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    });

    /// <summary>Overwrites a file while it solves, before Model Diff reads it, and passes the path on: a component writing a model.</summary>
    private sealed class FileWriter : GH_Component
    {
        public string? Target, Source;
        /// <summary>The last write time to give the written file (a restored timestamp), if any.</summary>
        public DateTime? WrittenUtc;
        public FileWriter() : base("File writer", "Write", "Test only.", "Test", "Test") { }
        public override Guid ComponentGuid => new("2a6c1f0e-8a4d-4c1b-9b7e-5d3f0a1c2e44");
        protected override void RegisterInputParams(GH_InputParamManager p) { }
        protected override void RegisterOutputParams(GH_OutputParamManager p) => p.AddTextParameter("Path", "Path", "Test only.", GH_ParamAccess.item);

        protected override void SolveInstance(IGH_DataAccess da)
        {
            if (Source is not null && Target is not null)
            {
                File.Copy(Source, Target, overwrite: true);
                if (WrittenUtc is { } t) File.SetLastWriteTimeUtc(Target, t);
                Source = null;
            }
            da.SetData(0, Target);
        }
    }

    /// <summary>
    /// Sol's repro (2, as scoped): a file that changes during the solution, after its start and before Model Diff reads
    /// it (here written by a component upstream). Its length and time differ from the start's, so what was read isn't
    /// the model as of the start: STALE, Pass False, and the follow-up solution reads it as the model it now is.
    /// </summary>
    [RhinoFact]
    public void AFileChangedBetweenTheSolutionStartAndItsReadIsStale() => host.Run(() =>
    {
        Gh.Load();
        var pair = FixturePair.Create("r5-file-mid", BuildModel, _ => { });
        var five = FixturePair.Create("r5-file-mid-5", BuildModel, b => Model.Transform(b, "column", Transform.Translation(0, 0, 5)));
        string folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "dittohopper-tests", Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            string a = Path.Combine(folder, "A.3dm");
            File.Copy(pair.B, a); // the column where it was: B has it moved 5 mm
            using var doc = new GH_Document { Enabled = true };
            var writer = new FileWriter { Target = a };
            writer.CreateAttributes();
            doc.AddObject(writer, false);
            var diff = Gh.Add<ModelDiffComponent>(doc);
            Gh.Wire(writer.Params.Output[0], diff.Params.Input[0]);
            Gh.Set<IGH_Goo>(diff.Params.Input[1], new GH_String(five.B));
            Gh.Set(diff.Params.Input[4], new GH_String("Structure::*"));
            Gh.Solve(doc);
            Assert.Equal(false, PassOf(diff));
            Assert.False(diff.Stale);

            writer.Source = five.B; // A becomes B's copy, during the next solution
            writer.ExpireSolution(false);
            Unrelated(doc);
            Assert.True(diff.Stale);
            Assert.Equal(false, PassOf(diff)); // not the PASS of a file the solution didn't start with

            Unrelated(doc); // the follow-up
            Assert.False(diff.Stale);
            Assert.Equal(true, PassOf(diff));
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    });

    /// <summary>
    /// Sol's should-fix (4): folder watchers are shared and counted. A folder's watcher lives while a loaded component
    /// reads a file there: it ends when the definition unloads and comes back when it loads; it stays while another
    /// reader remains and ends with the last one. An error retires it (the solution-start check still catches a change),
    /// and the next solve re-arms it.
    /// </summary>
    [RhinoFact]
    public void FolderWatchersEndWithTheirLastReaderAndAnErrorRetiresOne() => host.Run(() =>
    {
        Gh.Load();
        var pair = FixturePair.Create("r5-watchers", BuildModel, _ => { });
        var five = FixturePair.Create("r5-watchers-5", BuildModel, b => Model.Transform(b, "column", Transform.Translation(0, 0, 5)));
        string folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "dittohopper-tests", Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            string a = Path.Combine(folder, "A.3dm"), other = Path.Combine(folder, "Other.3dm");
            File.Copy(five.B, a);
            File.Copy(five.B, other);
            using var doc = new GH_Document { Enabled = true };
            var diff = Gh.Add<ModelDiffComponent>(doc);
            Gh.Set<IGH_Goo>(diff.Params.Input[0], new GH_String(a));
            Gh.Set<IGH_Goo>(diff.Params.Input[1], new GH_String(five.B));
            Gh.Set(diff.Params.Input[4], new GH_String("Structure::*"));
            var snap = Gh.Add<SnapshotComponent>(doc);
            Gh.Set(snap.Params.Input[0], new GH_String(other));
            Gh.Solve(doc);
            Assert.True(diff.Sources.WatchingFiles);
            Assert.NotNull(FileWatch.WatcherOf(folder));

            doc.Context = GH_DocumentContext.Unloaded;
            Assert.Null(FileWatch.WatcherOf(folder));
            Assert.False(diff.Sources.WatchingFiles);
            doc.Context = GH_DocumentContext.Loaded;
            Assert.NotNull(FileWatch.WatcherOf(folder));

            // An error retires the watcher; the solution-start check still catches a change; the next solve re-arms it.
            var watcher = FileWatch.WatcherOf(folder)!;
            typeof(FileSystemWatcher).GetMethod("OnError", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .Invoke(watcher, [new ErrorEventArgs(new InternalBufferOverflowException())]);
            Assert.Null(FileWatch.WatcherOf(folder));
            File.Copy(pair.B, a, overwrite: true);
            Unrelated(doc);
            Assert.Equal(false, PassOf(diff));
            Assert.NotNull(FileWatch.WatcherOf(folder));

            // Shared: removing one reader keeps the folder watched for the other; removing the last ends it.
            doc.RemoveObject(diff, false);
            Assert.NotNull(FileWatch.WatcherOf(folder));
            doc.RemoveObject(snap, false);
            Assert.Null(FileWatch.WatcherOf(folder));
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    });

    /// <summary>
    /// Sol's should-fix (5): B is the open document itself and the card shows PASS; another document becomes the open
    /// one. The card must turn STALE at once (Pass would not hold), not keep showing PASS until the next solve.
    /// </summary>
    [RhinoFact]
    public void TheCardTurnsStaleWhenAnotherDocumentBecomesTheOpenOne() => host.Run(() =>
    {
        Gh.Load();
        var pair = FixturePair.Create("r5-card-switch", BuildModel, _ => { });
        var rhino = RhinoDoc.OpenHeadless(pair.A);
        var other = RhinoDoc.CreateHeadless(null);
        var previous = RhinoDoc.ActiveDoc;
        RhinoDoc.ActiveDoc = rhino;
        try
        {
            var (doc, diff, _) = Minimal(pair.A, gate: "Structure::*");
            using var _doc = doc;
            Gh.Solve(doc);
            Assert.Equal(VerdictTone.Pass, diff.Verdict.Tone);

            int heard = diff.SwitchesHeard;
            RhinoDoc.ActiveDoc = other;
            // Headless, setting the active document raises nothing: raise ActiveDocumentChanged as Rhino's native
            // callback does, which reaches only the handlers subscribed to it.
            typeof(RhinoDoc).GetMethod("OnSetActiveDocument", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
                .Invoke(null, [other.RuntimeSerialNumber]);
            Assert.True(diff.Stale);
            Assert.Equal(VerdictTone.Stale, diff.Verdict.Tone);
            Assert.Equal(false, diff.Verdict.Pass);
            // The switch was heard (Rhino's ActiveDocumentChanged): the card is redrawn and the True Pass expired now.
            Assert.True(diff.SwitchesHeard > heard, "the active-document switch was not heard");
            Assert.Equal(GH_SolutionPhase.Blank, diff.Phase);
        }
        finally
        {
            RhinoDoc.ActiveDoc = previous;
            other.Dispose();
            rhino.Dispose();
        }
    });

    // ---- Sol round 6 ----

    /// <summary>
    /// Sol's repro (1): Model Diff (B empty) and an upstream editor, pasted into a definition the way Grasshopper pastes:
    /// built in a temporary definition, then moved with <see cref="GH_Document.MergeDocument(GH_Document)"/>. In the
    /// pasted components' first solution the editor moves the wall back to match A: as of that solution's start the wall
    /// was moved, so no PASS. The components must listen to their new definition: the follow-up solution, which has a
    /// start record, then passes.
    /// </summary>
    [RhinoFact]
    public void APastedModelDiffJudgesItsFirstSolutionAsOfItsStart() => host.Run(() =>
    {
        Gh.Load();
        var pair = FixturePair.Create("r6-paste", BuildModel, _ => { });
        var rhino = RhinoDoc.OpenHeadless(pair.A);
        var previous = RhinoDoc.ActiveDoc;
        RhinoDoc.ActiveDoc = rhino;
        try
        {
            Move(rhino, "wall", 500);
            var clipboard = new GH_Document();
            var (_, diff, _) = Minimal(pair.A, into: clipboard);
            var editor = Editor(clipboard, diff, rhino);
            editor.Truth = "wall";
            editor.Dx = -500;
            editor.Gate = "Walls";
            editor.Edits = 1;

            using var doc = new GH_Document { Enabled = true };
            Assert.True(doc.MergeDocument(clipboard));
            Assert.Same(doc, diff.OnPingDocument());
            Gh.Solve(doc); // the pasted components' first solution
            Assert.Equal(false, PassOf(diff));
            Assert.True(diff.Stale);

            editor.Edits = 0;
            Unrelated(doc); // the follow-up, with a start record in the new definition
            Assert.Equal(true, PassOf(diff));
            Assert.False(diff.Stale);
        }
        finally
        {
            RhinoDoc.ActiveDoc = previous;
            rhino.Dispose();
        }
    });

    /// <summary>
    /// The other ways into a definition keep the start record: a deleted Model Diff brought back (as undo does, by
    /// adding the same object again), and a definition saved and opened. With B empty, a solution without a record
    /// would fail closed (STALE); these pass.
    /// </summary>
    [RhinoFact]
    public void UndoOfADeleteAndOpeningAFileKeepTheStartRecord() => host.Run(() =>
    {
        Gh.Load();
        Gh.Register();
        var pair = FixturePair.Create("r6-lifecycle", BuildModel, _ => { });
        var rhino = RhinoDoc.OpenHeadless(pair.A);
        var previous = RhinoDoc.ActiveDoc;
        RhinoDoc.ActiveDoc = rhino;
        string folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "dittohopper-tests", Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var (doc, diff, _) = Minimal(pair.A, gate: "Structure::*");
            Gh.Solve(doc);
            Assert.Equal(true, PassOf(diff));

            // Delete, then undo: the same object added back.
            doc.RemoveObject(diff, false);
            doc.AddObject(diff, false);
            Gh.Wire(doc.Objects.OfType<global::Grasshopper.Kernel.Parameters.Param_String>().Single(), diff.Params.Input[0]);
            Gh.Solve(doc);
            Assert.Equal(true, PassOf(diff));
            Assert.False(diff.Stale);

            // Save and open.
            string path = Path.Combine(folder, "live.gh");
            var archive = new GH_Archive();
            Assert.True(archive.AppendObject(doc, "Definition"));
            Assert.True(archive.WriteToFile(path, true, false));
            doc.Dispose();
            var opened = new GH_Archive();
            Assert.True(opened.ReadFromFile(path));
            using var reopened = new GH_Document { Enabled = true };
            Assert.True(opened.ExtractObject(reopened, "Definition"));
            Gh.Solve(reopened);
            var again = reopened.Objects.OfType<ModelDiffComponent>().Single();
            Assert.Equal(true, PassOf(again));
            Assert.False(again.Stale);
        }
        finally
        {
            RhinoDoc.ActiveDoc = previous;
            rhino.Dispose();
            Directory.Delete(folder, true);
        }
    });

    /// <summary>
    /// A file that changes during the solution, before the Snapshot reads it (written by a component upstream): the
    /// Snapshot asks for one follow-up solution, which re-reads it, and that solution's verdict reflects the new file.
    /// The verdict of the solution in which it changed may already reflect it too (Grasshopper's file semantics).
    /// </summary>
    [RhinoFact]
    public void ASnapshotReReadsAFileChangedDuringItsSolution() => host.Run(() =>
    {
        Gh.Load();
        var pair = FixturePair.Create("r7-snap-reread", BuildModel, _ => { });
        // The folder watcher's refresh for the write waits for a quiet period: a clock the test moves past it.
        long now = 0;
        SnapshotSource.Clock = () => now;
        var five = FixturePair.Create("r7-snap-reread-5", BuildModel, b => Model.Transform(b, "column", Transform.Translation(0, 0, 5)));
        string folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "dittohopper-tests", Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            string a = Path.Combine(folder, "A.3dm");
            File.Copy(pair.B, a);
            using var doc = new GH_Document { Enabled = true };
            var writer = new FileWriter { Target = a };
            writer.CreateAttributes();
            doc.AddObject(writer, false);
            var snap = Gh.Add<SnapshotComponent>(doc);
            Gh.Wire(writer.Params.Output[0], snap.Params.Input[0]);
            var diff = Gh.Add<ModelDiffComponent>(doc);
            Gh.Wire(snap.Params.Output[0], diff.Params.Input[0]);
            Gh.Set<IGH_Goo>(diff.Params.Input[1], new GH_String(five.B));
            Gh.Set(diff.Params.Input[4], new GH_String("Structure::*"));
            Gh.Solve(doc);
            Assert.Equal(false, PassOf(diff)); // the column moved 5 mm in B
            Assert.Equal(0, snap.FollowUps);

            writer.Source = five.B; // A becomes B's copy, during the next solution, before the Snapshot reads it
            writer.ExpireSolution(false);
            Unrelated(doc);
            Assert.Equal(1, snap.FollowUps);
            Assert.True(Pending(doc) >= 1);
            int solves = snap.Solves;

            now = 10_000;
            Unrelated(doc); // the follow-up: the Snapshot solves again, and the verdict is the new file's
            Assert.Equal(solves + 1, snap.Solves);
            Assert.False(diff.Stale);
            Assert.Equal(true, PassOf(diff));
            Assert.Equal(1, snap.FollowUps);
            Unrelated(doc); // whatever the watcher's refresh expired, once
            Assert.Equal(0, Pending(doc));
        }
        finally
        {
            SnapshotSource.Clock = () => Environment.TickCount64;
            Directory.Delete(folder, true);
        }
    });

    /// <summary>Solutions scheduled and not yet run in <paramref name="doc"/>.</summary>
    private static int Pending(GH_Document doc) => ((System.Collections.IList)Field(doc, "m_scheduleDelegates")!).Count;

    /// <summary>
    /// Sol's round 7 setup (1), as it stands without the stale-read flag: Snapshot of a file → a Data Dam → Model Diff A,
    /// B live, with a Gate. The file is replaced during a solution before the Snapshot reads it; the Dam forwards that
    /// snapshot, then holds it ("Never"). Solutions after that must settle: no follow-up keeps rescheduling.
    /// </summary>
    [RhinoFact]
    public void TheDataDamSetupSettlesWithoutEndlessFollowUps() => host.Run(() =>
    {
        Gh.Load();
        var pair = FixturePair.Create("r7-dam", BuildModel, _ => { });
        long now = 0;
        SnapshotSource.Clock = () => now;
        var five = FixturePair.Create("r7-dam-5", BuildModel, b => Model.Transform(b, "column", Transform.Translation(0, 0, 5)));
        var rhino = RhinoDoc.OpenHeadless(five.B);
        var previous = RhinoDoc.ActiveDoc;
        RhinoDoc.ActiveDoc = rhino;
        string folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "dittohopper-tests", Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            string a = Path.Combine(folder, "A.3dm");
            File.Copy(pair.B, a);
            using var doc = new GH_Document { Enabled = true };
            var writer = new FileWriter { Target = a };
            writer.CreateAttributes();
            doc.AddObject(writer, false);
            var snap = Gh.Add<SnapshotComponent>(doc);
            Gh.Wire(writer.Params.Output[0], snap.Params.Input[0]);
            var dam = new global::Grasshopper.Kernel.Parameters.Param_GenericObject();
            dam.CreateAttributes();
            doc.AddObject(dam, false);
            Gh.Wire(snap.Params.Output[0], dam);
            var diff = Gh.Add<ModelDiffComponent>(doc);
            diff.SetCompareWithOpenDoc(true);
            Gh.Wire(dam, diff.Params.Input[0]);
            Gh.Set(diff.Params.Input[4], new GH_String("Structure::*"));
            Gh.Solve(doc);
            Assert.True(diff.Sources.Live);

            writer.Source = five.B; // replaced during the solution, before the Snapshot reads it
            writer.ExpireSolution(false);
            Unrelated(doc);
            var forwarded = Assert.Single(Gh.Out(snap, 0));

            // The Dam holds what it forwarded: "Never".
            dam.RemoveAllSources();
            dam.PersistentData.Clear();
            dam.PersistentData.Append(forwarded);
            dam.ExpireSolution(false);
            now = 10_000; // past any refresh's quiet period
            int diffFollowUps = diff.FollowUps;
            for (int i = 0; i < 6; i++) Unrelated(doc);
            Assert.Equal(0, Pending(doc));
            Assert.True(diff.FollowUps - diffFollowUps <= 1, $"{diff.FollowUps - diffFollowUps} follow-ups from Model Diff");
            Assert.True(snap.FollowUps <= 1, $"{snap.FollowUps} follow-ups from the Snapshot");
        }
        finally
        {
            SnapshotSource.Clock = () => Environment.TickCount64;
            RhinoDoc.ActiveDoc = previous;
            rhino.Dispose();
            Directory.Delete(folder, true);
        }
    });

    /// <summary>
    /// Follow-ups never chain. Sol's round 8 repro: a Model Diff (B live) that never hears its solutions start fails
    /// closed and asks for a follow-up; then the same A path comes in with its casing alternating on every solve. Its
    /// own follow-up's solve never asks for another, so follow-ups never come from two solves in a row, and once nothing
    /// changes outside it settles: nothing pending, and it stays STALE (no start record), as intended.
    /// </summary>
    [RhinoFact]
    public void FollowUpsNeverChain() => host.Run(() =>
    {
        Gh.Load();
        var pair = FixturePair.Create("r8-chain", BuildModel, _ => { });
        var rhino = RhinoDoc.OpenHeadless(pair.A);
        var previous = RhinoDoc.ActiveDoc;
        RhinoDoc.ActiveDoc = rhino;
        try
        {
            var (doc, diff, path) = Minimal(pair.A, gate: "Structure::*");
            using var _doc = doc;
            Gh.Solve(doc);
            Assert.Equal(true, PassOf(diff));
            Assert.Equal(0, diff.FollowUps);

            // Deaf to its solutions' starts from now on.
            typeof(DittoComponent).GetMethod("Bind", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .Invoke(diff, [null]);
            diff.ExpireSolution(false);
            Unrelated(doc);
            Assert.Equal(false, PassOf(diff)); // no start record: fails closed
            Assert.Equal(1, diff.FollowUps);

            // The same path, its casing alternating on every solve.
            var asked = new List<int>();
            for (int i = 0; i < 8; i++)
            {
                int before = diff.FollowUps;
                path.PersistentData.Clear();
                path.PersistentData.Append(new GH_String(i % 2 == 0 ? pair.A.ToUpperInvariant() : pair.A.ToLowerInvariant()));
                path.ExpireSolution(false);
                Unrelated(doc);
                asked.Add(diff.FollowUps - before);
            }
            output.WriteLine($"follow-ups per solve: {string.Join(" ", asked)}");
            for (int i = 1; i < asked.Count; i++)
                Assert.False(asked[i - 1] > 0 && asked[i] > 0, $"follow-ups from solves {i - 1} and {i} in a row");

            // Nothing changes outside any more: it settles.
            int settled = diff.FollowUps;
            for (int i = 0; i < 6; i++) Unrelated(doc);
            Assert.True(diff.FollowUps - settled <= 1, $"{diff.FollowUps - settled} follow-ups after the input stopped changing");
            Assert.Equal(0, Pending(doc));
            Assert.True(diff.Stale);
            Assert.Equal(false, PassOf(diff));
        }
        finally
        {
            RhinoDoc.ActiveDoc = previous;
            rhino.Dispose();
        }
    });

    /// <summary>Edits B's document when it solves: a component downstream of Model Diff that writes to the model.</summary>
    private sealed class DownstreamEditor : GH_Component
    {
        public RhinoDoc? Rhino;
        public int Edits;
        public DownstreamEditor() : base("Downstream editor", "Down", "Test only.", "Test", "Test") { }
        public override Guid ComponentGuid => new("8b1f2c3d-4e5f-4a6b-9c7d-0e1f2a3b4c5d");
        protected override void RegisterInputParams(GH_InputParamManager p)
        {
            p.AddBooleanParameter("Pass", "Pass", "Test only.", GH_ParamAccess.item);
            p[0].Optional = true;
        }
        protected override void RegisterOutputParams(GH_OutputParamManager p) { }

        protected override void SolveInstance(IGH_DataAccess da)
        {
            if (Rhino is not null) for (int i = 0; i < Edits; i++) Move(Rhino, "wall", 500);
            Edits = 0;
        }
    }

    /// <summary>
    /// A change made during the follow-up solution: the follow-up's solve asks for no further follow-up, and the
    /// document watch's refresh (once edits pause) brings the verdict up to date. No third solution is asked for.
    /// </summary>
    [RhinoFact]
    public void AnEditDuringTheFollowUpIsCaughtByTheDocumentWatch() => host.Run(() =>
    {
        Gh.Load();
        var pair = FixturePair.Create("r8-edit-in-follow-up", BuildModel, _ => { });
        var rhino = RhinoDoc.OpenHeadless(pair.A);
        var previous = RhinoDoc.ActiveDoc;
        RhinoDoc.ActiveDoc = rhino;
        long now = 0;
        SnapshotSource.Clock = () => now;
        try
        {
            Move(rhino, "wall", 500);
            var (doc, diff, _) = Minimal(pair.A);
            using var _doc = doc;
            var editor = Editor(doc, diff, rhino);
            editor.Truth = "wall";
            editor.Dx = -500;
            editor.Gate = "Walls";
            var downstream = new DownstreamEditor { Rhino = rhino };
            downstream.CreateAttributes();
            doc.AddObject(downstream, false);
            Gh.Wire(diff.Params.Output[3], downstream.Params.Input[0]);
            Gh.Solve(doc);
            Assert.Equal(false, PassOf(diff)); // the wall moved

            editor.Edits = 1;
            editor.ExpireSolution(false);
            Unrelated(doc); // the wall moved back during the solution, before B was read
            Assert.True(diff.Stale);
            Assert.Equal(1, diff.FollowUps);

            editor.Edits = 0;
            downstream.Edits = 1; // moves the wall again during the follow-up solution, after Model Diff
            now += 1000;
            Unrelated(doc); // the follow-up
            Assert.Equal(1, diff.FollowUps); // its solve asks for no further follow-up
            Assert.True(diff.Stale); // the panel sees the edit at once

            now += 1000;
            Unrelated(doc); // the document watch's refresh, once edits paused
            for (int i = 0; i < 3; i++) { now += 1000; Unrelated(doc); }
            Assert.False(diff.Stale);
            Assert.Equal(false, PassOf(diff)); // the wall is moved again: the right verdict
            Assert.Equal(1, diff.FollowUps);
            Assert.Equal(0, Pending(doc));
        }
        finally
        {
            SnapshotSource.Clock = () => Environment.TickCount64;
            RhinoDoc.ActiveDoc = previous;
            rhino.Dispose();
        }
    });

    /// <summary>
    /// Sol's round 8 nit: switching the open document away and back during solutions, so B's document and change count
    /// repeat. Each switch is a new change from outside: its follow-up is asked for, and every time, once nothing changes,
    /// the verdict is the right one and not STALE.
    /// </summary>
    [RhinoFact]
    public void SwitchingTheOpenDocumentAwayAndBackSettlesEachTime() => host.Run(() =>
    {
        Gh.Load();
        var pair = FixturePair.Create("r8-switch-back", BuildModel, _ => { });
        var rhino = RhinoDoc.OpenHeadless(pair.A);
        var other = RhinoDoc.CreateHeadless(null);
        var previous = RhinoDoc.ActiveDoc;
        RhinoDoc.ActiveDoc = rhino;
        try
        {
            var (doc, diff, _) = Minimal(pair.A);
            using var _doc = doc;
            var editor = Editor(doc, diff, rhino);
            Gh.Solve(doc);
            Assert.Equal(true, PassOf(diff));

            foreach (var target in new[] { other, rhino, other, rhino })
            {
                editor.SwitchTo = target; // during the solution, before Model Diff reads B
                editor.ExpireSolution(false);
                Unrelated(doc);
                Assert.True(diff.Stale);
                Unrelated(doc); // the follow-up
                Assert.False(diff.Stale);
                Assert.Equal(ReferenceEquals(target, rhino), PassOf(diff)); // the empty document fails Structure::*
            }
            Unrelated(doc);
            Assert.Equal(0, Pending(doc));
        }
        finally
        {
            RhinoDoc.ActiveDoc = previous;
            other.Dispose();
            rhino.Dispose();
        }
    });

    /// <summary>
    /// Sol's round 8 nit: a file in A rewritten during solutions, with a timestamp restored to one it had before, so a
    /// file version repeats. Each rewrite is a new change from outside: its follow-up is asked for, and every time the
    /// verdict ends right and not STALE.
    /// </summary>
    [RhinoFact]
    public void AFileRewrittenWithARestoredTimestampSettlesEachTime() => host.Run(() =>
    {
        Gh.Load();
        var pair = FixturePair.Create("r8-restored", BuildModel, _ => { });
        var five = FixturePair.Create("r8-restored-5", BuildModel, b => Model.Transform(b, "column", Transform.Translation(0, 0, 5)));
        string folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "dittohopper-tests", Guid.NewGuid().ToString("N"))).FullName;
        long now = 0;
        SnapshotSource.Clock = () => now;
        try
        {
            string a = Path.Combine(folder, "A.3dm");
            File.Copy(pair.B, a);
            var pairTime = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var fiveTime = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(a, pairTime);
            using var doc = new GH_Document { Enabled = true };
            var writer = new FileWriter { Target = a };
            writer.CreateAttributes();
            doc.AddObject(writer, false);
            var diff = Gh.Add<ModelDiffComponent>(doc);
            Gh.Wire(writer.Params.Output[0], diff.Params.Input[0]);
            Gh.Set<IGH_Goo>(diff.Params.Input[1], new GH_String(five.B));
            Gh.Set(diff.Params.Input[4], new GH_String("Structure::*"));
            Gh.Solve(doc);
            Assert.Equal(false, PassOf(diff));

            void Step() { now += 1000; Unrelated(doc); }
            foreach (var (source, time, pass) in new[] { (five.B, fiveTime, true), (pair.B, pairTime, false), (five.B, fiveTime, true), (pair.B, pairTime, false) })
            {
                writer.Source = source; // during the solution, before Model Diff reads it
                writer.WrittenUtc = time;
                writer.ExpireSolution(false);
                Step();
                Assert.True(diff.Stale);
                Step(); // the follow-up
                Step(); // and whatever the folder watcher's refresh expired
                Assert.False(diff.Stale);
                Assert.Equal(pass, PassOf(diff));
            }
            Step();
            Assert.Equal(0, Pending(doc));
        }
        finally
        {
            SnapshotSource.Clock = () => Environment.TickCount64;
            Directory.Delete(folder, true);
        }
    });

    /// <summary>With nothing changing, solutions schedule nothing: no follow-ups, no refreshes, nothing pending.</summary>
    [RhinoFact]
    public void UnrelatedSolutionsWithNothingChangingScheduleNothing() => host.Run(() =>
    {
        Gh.Load();
        var pair = FixturePair.Create("r7-quiet", BuildModel, _ => { });
        var rhino = RhinoDoc.OpenHeadless(pair.A);
        var previous = RhinoDoc.ActiveDoc;
        RhinoDoc.ActiveDoc = rhino;
        try
        {
            var (doc, diff, _) = Minimal(pair.A, gate: "Structure::*"); // a file in A, the live document in B
            using var _doc = doc;
            var snap = Gh.Add<SnapshotComponent>(doc);
            Gh.Set(snap.Params.Input[0], new GH_String(pair.A));
            Gh.Solve(doc);
            Gh.Solve(doc);
            int refreshes = diff.Sources.Refreshes, matches = diff.MatchRuns;
            for (int i = 0; i < 10; i++)
            {
                Unrelated(doc);
                Assert.Equal(0, Pending(doc));
            }
            Assert.Equal(0, diff.FollowUps);
            Assert.Equal(0, snap.FollowUps);
            Assert.Equal(refreshes, diff.Sources.Refreshes);
            Assert.Equal(matches, diff.MatchRuns);
        }
        finally
        {
            RhinoDoc.ActiveDoc = previous;
            rhino.Dispose();
        }
    });

    /// <summary>
    /// Sol's repro (3): A's file is deleted, so Model Diff errors; then the file comes back. The missing path is still
    /// watched and checked, so the next solution reads it again.
    /// </summary>
    [RhinoFact]
    public void ADeletedFileIsReadAgainWhenItComesBack() => host.Run(() =>
    {
        Gh.Load();
        var five = FixturePair.Create("r6-deleted", BuildModel, b => Model.Transform(b, "column", Transform.Translation(0, 0, 5)));
        string folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "dittohopper-tests", Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            string a = Path.Combine(folder, "A.3dm");
            File.Copy(five.B, a);
            using var doc = new GH_Document { Enabled = true };
            var diff = Gh.Add<ModelDiffComponent>(doc);
            Gh.Set<IGH_Goo>(diff.Params.Input[0], new GH_String(a));
            Gh.Set<IGH_Goo>(diff.Params.Input[1], new GH_String(five.B));
            Gh.Set(diff.Params.Input[4], new GH_String("Structure::*"));
            Gh.Solve(doc);
            Assert.Equal(true, PassOf(diff));

            File.Delete(a);
            Unrelated(doc);
            Assert.Null(diff.Run);
            Assert.Contains("File not found", string.Join(" ", diff.RuntimeMessages(GH_RuntimeMessageLevel.Error)));
            Assert.NotNull(FileWatch.WatcherOf(folder)); // still watched while missing

            File.Copy(five.B, a);
            Unrelated(doc);
            Assert.NotNull(diff.Run);
            Assert.Equal(true, PassOf(diff));
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    });

    /// <summary>
    /// Sol's repro (5): the live refresh waits for a quiet period after the last edit, not the first. Two edits 300 ms
    /// apart: 400 ms after the first, nothing is refreshed; 400 ms after the second, it is.
    /// </summary>
    [RhinoFact]
    public void EachEditRestartsTheLiveRefreshsQuietPeriod() => host.Run(() =>
    {
        Gh.Load();
        var pair = FixturePair.Create("r4-debounce", BuildModel, _ => { });
        var rhino = RhinoDoc.OpenHeadless(pair.A);
        var previous = RhinoDoc.ActiveDoc;
        RhinoDoc.ActiveDoc = rhino;
        long now = 0;
        SnapshotSource.Clock = () => now;
        try
        {
            var (doc, diff, _) = Minimal(pair.A); // no Gate: only the refresh can re-diff
            using var _doc = doc;
            Gh.Solve(doc);
            int refreshes = diff.Sources.Refreshes, taken = diff.Sources.Taken;

            Move(rhino, "wall", 10); // t = 0
            now = 300;
            Move(rhino, "wall", 10); // t = 300
            now = 400;
            Unrelated(doc); // 400 ms after the first edit, 100 ms after the last
            Assert.Equal(refreshes, diff.Sources.Refreshes);
            Assert.Equal(taken, diff.Sources.Taken);

            now = 700;
            Unrelated(doc); // the rescheduled check comes due
            Unrelated(doc); // and the solution it expired the component for
            Assert.Equal(refreshes + 1, diff.Sources.Refreshes);
            Assert.Equal(taken + 1, diff.Sources.Taken);
        }
        finally
        {
            SnapshotSource.Clock = () => Environment.TickCount64;
            RhinoDoc.ActiveDoc = previous;
            rhino.Dispose();
        }
    });

    /// <summary>Sol's repro (6): the Compact card's verdict has the gate's reasons as its tooltip.</summary>
    [RhinoFact]
    public void TheCompactVerdictShowsTheGatesReasons() => host.Run(() =>
    {
        Gh.Load();
        var pair = Pair("r4-compact-tip");
        var d = Solve(pair.A, pair.B, gate: "Structure::*");
        using var doc = d.Doc;
        d.Diff.SetCompact(true);
        var attributes = (ReviewAttributes)d.Diff.Attributes;
        attributes.ExpireLayout();
        attributes.PerformLayout();
        using (var bitmap = new Bitmap(800, 600))
        using (var g = Graphics.FromImage(bitmap))
        {
            float scroll = 0;
            attributes.Panel.Paint(g, attributes.Body, d.Diff.View, ref scroll, null, 1);
        }
        var verdict = attributes.Panel.Hits.Single(h => h.Part == ReviewPanel.Part.Verdict);
        var at = new PointF(verdict.Rect.X + verdict.Rect.Width / 2, verdict.Rect.Y + verdict.Rect.Height / 2);
        Assert.True(attributes.IsTooltipRegion(at));
        var tip = Tooltip();
        attributes.SetupTooltip(at, tip);
        Assert.StartsWith("FAIL", tip.Title);
        Assert.Contains(d.Diff.Review!.Gate!.Why[0], tip.Text);
    });

    [RhinoFact]
    public void LayersInputFiltersBeforeDiffingAndPanelLayersTabDrillsIntoALayer() => host.Run(() =>
    {
        Gh.Load();
        var pair = Pair("review-layers-drill");

        // 1. Full diff: clickable Layers tab lists changed layers first and clicking one drills into Changes.
        using var fullDoc = new GH_Document { Enabled = true };
        var fullDiff = Gh.Add<ModelDiffComponent>(fullDoc);
        Gh.Set<IGH_Goo>(fullDiff.Params.Input[0], new GH_String(pair.A));
        Gh.Set<IGH_Goo>(fullDiff.Params.Input[1], new GH_String(pair.B));
        Gh.Solve(fullDoc);
        Assert.True(Gh.Errors(fullDiff).Length == 0, Gh.Errors(fullDiff));
        Assert.Equal(3, fullDiff.Review!.Rows.Count); // W-01, C-01, L-01
        Assert.Contains(fullDiff.Review.Layers, l => l.Path == "Walls" && l.Touched);
        Assert.Contains(fullDiff.Review.Layers, l => l.Path == "Structure::Columns" && l.Touched);

        var attr = (ReviewAttributes)fullDiff.Attributes;
        attr.Pivot = new PointF(0, 0);
        attr.ExpireLayout();
        attr.PerformLayout();
        fullDiff.Isolate(fullDiff.Review.Rows.Single(r => r.Name == "C-01"));
        Assert.NotEmpty(fullDiff.FocusItems);
        fullDiff.SetTab(ReviewTab.Layers);
        List<ReviewPanel.Hit> PaintPanel()
        {
            using var bmp = new Bitmap(500, 600);
            using var g = Graphics.FromImage(bmp);
            float scroll = 0;
            attr.Panel.Paint(g, attr.Body, fullDiff.View, ref scroll, null, 1f);
            return [.. attr.Panel.Hits];
        }
        var layerHits = PaintPanel();
        var wallsHit = layerHits.Single(h => h.Part == ReviewPanel.Part.LayerRow && h.Key == "Walls");
        using var canvas = new GH_Canvas();
        PointF Mid(RectangleF r) => new(r.X + r.Width / 2, r.Y + r.Height / 2);
        GH_CanvasMouseEvent Click(PointF p) => new(System.Drawing.Point.Round(p), p, MouseButtons.Left, 1, 0);
        Assert.Equal(GH_ObjectResponse.Handled, attr.RespondToMouseDown(canvas, Click(Mid(wallsHit.Rect))));
        Assert.Equal(ReviewTab.Changes, fullDiff.State.Tab);
        Assert.Equal("Walls", fullDiff.State.LayerFilter);
        Assert.Empty(fullDiff.FocusItems);
        Assert.Empty(Gh.Out(fullDiff, 2));
        Assert.False(fullDiff.State.Isolating);
        Assert.False(fullDiff.ZoomToFocus());
        Assert.Equal(2, ((ResultGoo)Assert.Single(Gh.Out(fullDiff, 1))).Value.Result.ChangeSets.Count);
        Assert.All(fullDiff.State.Shown, r => Assert.Equal("Walls", r.Layer));
        Assert.Equal(2, fullDiff.State.Shown.Count); // W-01 and L-01; C-01 filtered out

        var filteredHits = PaintPanel();
        var clearHit = filteredHits.Single(h => h.Part == ReviewPanel.Part.ClearLayer);
        Assert.Equal(GH_ObjectResponse.Handled, attr.RespondToMouseDown(canvas, Click(Mid(clearHit.Rect))));
        Assert.Null(fullDiff.State.LayerFilter);
        Assert.Equal(3, fullDiff.State.Shown.Count);

        // 2. Layers input (param 5) on Model Diff filters BEFORE hashing & diffing (only Walls objects read).
        using var narrowDoc = new GH_Document { Enabled = true };
        var narrowDiff = Gh.Add<ModelDiffComponent>(narrowDoc);
        Gh.Set<IGH_Goo>(narrowDiff.Params.Input[0], new GH_String(pair.A));
        Gh.Set<IGH_Goo>(narrowDiff.Params.Input[1], new GH_String(pair.B));
        Gh.Set(narrowDiff.Params.Input[5], new GH_String("Walls"));
        Gh.Solve(narrowDoc);
        Assert.True(Gh.Errors(narrowDiff).Length == 0, Gh.Errors(narrowDiff));
        Assert.Single(narrowDiff.Run!.A.Model.Objects); // only wall in A
        Assert.Equal(2, narrowDiff.Run.B.Model.Objects.Count); // wall + new line in B
        Assert.Equal(2, narrowDiff.Review!.Rows.Count);
        Assert.DoesNotContain(narrowDiff.Review.Rows, r => r.Name == "C-01");

        using var rawA = RhinoSnapshot.FromFile(pair.A);
        using var rawB = RhinoSnapshot.FromFile(pair.B);
        var expected = narrowDiff.Run.Result.ChangeSets.Select(s => s.Id).ToList();
        Gh.Set<IGH_Goo>(narrowDiff.Params.Input[0], new GH_ObjectWrapper(rawA));
        Gh.Set<IGH_Goo>(narrowDiff.Params.Input[1], new GH_ObjectWrapper(rawB));
        Gh.Solve(narrowDoc);
        Assert.Equal(expected, narrowDiff.Run!.Result.ChangeSets.Select(s => s.Id));
        Assert.Single(narrowDiff.Run.A.Model.Objects);
        Assert.Equal(2, narrowDiff.Run.B.Model.Objects.Count);
    });

    [RhinoFact]
    public void AsyncBackgroundDiffCompletesWithoutBlockingAndSupportsCancel() => host.Run(() =>
    {
        Gh.Load();
        var pair = Pair("review-async");
        using var doc = new GH_Document { Enabled = true };
        var diff = Gh.Add<ModelDiffComponent>(doc);
        diff.AsyncOverride = true;
        var queue = new System.Collections.Concurrent.ConcurrentQueue<Action>();
        diff.DispatchOverride = queue.Enqueue;
        diff.ScheduleOverride = action => queue.Enqueue(() =>
        {
            action(doc);
            doc.NewSolution(false, GH_SolutionMode.Silent);
        });
        Gh.Set<IGH_Goo>(diff.Params.Input[0], new GH_String(pair.A));
        Gh.Set<IGH_Goo>(diff.Params.Input[1], new GH_String(pair.B));
        Gh.Solve(doc);

        // First solve returns immediately without blocking while the background task computes.
        var task = diff.ActiveTask;
        Assert.NotNull(task);
        Assert.Equal("Diffing…", diff.Message);
        Assert.True(task!.Wait(TimeSpan.FromSeconds(15)), "Background diff did not finish in time.");

        // Drain the headless UI and scheduled solution without manually expiring the component.
        while (queue.TryDequeue(out var callback)) callback();
        Assert.True(Gh.Errors(diff).Length == 0, Gh.Errors(diff));
        Assert.NotNull(diff.Run);
        Assert.Equal(3, diff.Review!.Rows.Count);
        Assert.Equal(1, diff.MatchRuns);
        Assert.False(diff.IsRunning);
        Assert.Null(diff.View.Progress);

        // Cancel cleanly resets any running state.
        diff.CancelDiff();
        Assert.False(diff.IsRunning);
    });

    [RhinoFact]
    public void CancelReplaceAndFaultBackgroundJobs() => host.Run(() =>
    {
        Gh.Load();
        var pair = Pair("job-races");
        using var doc = new GH_Document { Enabled = true };
        var diff = Gh.Add<ModelDiffComponent>(doc);
        diff.AsyncOverride = true;
        var queue = new System.Collections.Concurrent.ConcurrentQueue<Action>();
        diff.DispatchOverride = queue.Enqueue;
        Action<GH_Document>? publish = null;
        diff.ScheduleOverride = action => publish = action;
        Gh.Set<IGH_Goo>(diff.Params.Input[0], new GH_String(pair.A));
        Gh.Set<IGH_Goo>(diff.Params.Input[1], new GH_String(pair.B));
        foreach (string stage in new[] { "Reading", "Comparing" })
        {
            using var entered = new ManualResetEventSlim();
            diff.WorkerStage = (message, token) =>
            {
                if (!message.StartsWith(stage, StringComparison.Ordinal)) return;
                entered.Set();
                token.WaitHandle.WaitOne(TimeSpan.FromSeconds(10));
            };
            Gh.Solve(doc);
            var task = diff.ActiveTask!;
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
            if (stage == "Reading") diff.CancelDiff();
            else
            {
                diff.WorkerStage = (_, _) => throw new AggregateException(new Exception("worker failure"));
                Gh.Set<IGH_Goo>(diff.Params.Input[1], new GH_String(pair.A));
                Gh.Solve(doc);
                Assert.True(diff.ActiveTask!.Wait(TimeSpan.FromSeconds(10)));
            }
            Assert.True(task.Wait(TimeSpan.FromSeconds(10)));
            Assert.False(diff.IsRunning);
        }
        while (queue.TryDequeue(out var callback)) callback();
        publish!(doc);
        doc.NewSolution(false, GH_SolutionMode.Silent);
        Assert.Contains("worker failure", Gh.Errors(diff));
        diff.WorkerStage = null;
        Gh.Solve(doc);
        Assert.True(diff.ActiveTask!.Wait(TimeSpan.FromSeconds(10)));
        while (queue.TryDequeue(out var callback)) callback();
        diff.CancelDiff();
        publish!(doc);
        doc.NewSolution(false, GH_SolutionMode.Silent);
        Assert.Null(diff.ActiveTask);
        Assert.Null(diff.Run);
    });

    [RhinoFact]
    public void FiveInputArchivePreservesLiveBAndWires() => host.Run(() =>
    {
        Gh.Load();
        using var doc = new GH_Document();
        var source = Gh.Add<SnapshotComponent>(doc);
        var diff = Gh.Add<ModelDiffComponent>(doc);
        Assert.False(diff.CompareWithOpenDoc);
        Gh.Wire(source.Params.Output[0], diff.Params.Input[0]);
        diff.Params.UnregisterInputParameter(diff.Params.Input[5]);
        var archive = new GH_Archive();
        Assert.True(archive.AppendObject(doc, "Definition"));
        var xml = System.Xml.Linq.XDocument.Parse(archive.Serialize_Xml());
        var items = xml.Descendants("chunk").Single(c => (string?)c.Attribute("name") == "DittoReview").Element("items")!;
        items.Elements("item").Single(i => (string?)i.Attribute("name") == "LiveB").Remove();
        items.Elements("item").Single(i => (string?)i.Attribute("name") == "Version").Value = "4";
        items.SetAttributeValue("count", items.Elements("item").Count());
        var legacy = new GH_Archive();
        legacy.Deserialize_Xml(xml.ToString());
        for (int i = 0; i < 2; i++)
        {
            using var restored = new GH_Document();
            Assert.True(legacy.ExtractObject(restored, "Definition"));
            var loaded = restored.Objects.OfType<ModelDiffComponent>().Single();
            Assert.True(loaded.CompareWithOpenDoc);
            Assert.Equal(6, loaded.Params.Input.Count);
            Assert.Single(loaded.Params.Input[0].Sources);
            Assert.Empty(loaded.Params.Input[1].Sources);
            legacy = new GH_Archive();
            Assert.True(legacy.AppendObject(restored, "Definition"));
        }
    });

    private static void Move(RhinoDoc doc, string truth, double dx, bool asEvent = false)
    {
        foreach (var o in doc.Objects)
            if (o.Attributes.GetUserString(Model.TruthKey) == truth)
            {
                doc.Objects.Transform(o, Transform.Translation(dx, 0, 0), true);
                // A headless document raises no events: count the change as DocumentChanges' handlers do, or (asEvent)
                // exactly as a subscribed handler would, which counts nothing before tracking starts.
                if (asEvent) DocumentChanges.Heard(doc);
                else DocumentChanges.Note(doc);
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
