using System.Drawing;
using System.Drawing.Imaging;
using DittoHopper.Core;
using DittoHopper.Rhino.Tests;
using Grasshopper.GUI.Canvas;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Types;
using Rhino;
using Rhino.Display;
using Rhino.DocObjects;
using Rhino.FileIO;
using Rhino.Geometry;
using Xunit;
using Xunit.Abstractions;

namespace DittoHopper.Grasshopper.Tests;

/// <summary>Runs only with DITTOHOPPER_RHINO_TESTS=1 and DITTOHOPPER_SCREENSHOTS set to an output folder.</summary>
public sealed class ScreenshotFactAttribute : FactAttribute
{
    public ScreenshotFactAttribute()
    {
        if (!RhinoHost.Enabled || RhinoHost.ScreenshotFolder is null)
            Skip = "Screenshots: set DITTOHOPPER_RHINO_TESTS=1 and DITTOHOPPER_SCREENSHOTS to a folder (see README.md).";
    }
}

/// <summary>
/// Evidence, not a gate: the mock's revision reviewed in a hidden-window Rhino. The Review component is drawn on a
/// Grasshopper canvas into PNGs (<see cref="GH_Canvas.GenerateHiResImageTile"/>): a focused row with its card, chips
/// filtered, the Unchanged tab, a stale review and the zoomed-out summary. Then the Perspective view is captured once
/// with the component's own preview (the focused row bold, A's version dashed) over Diff Preview's colours: a second
/// view capture in one process crashes Rhino natively. The PNGs go to DITTOHOPPER_SCREENSHOTS, outside the repository.
/// </summary>
[Collection("Rhino")]
[Trait("Category", "Screenshots")]
public sealed class ScreenshotTests(RhinoHost host, ITestOutputHelper output)
{
    [ScreenshotFact]
    public void CaptureTheReviewPanelOnTheCanvas() => host.Run(() =>
    {
        Gh.Load();
        string folder = Directory.CreateDirectory(RhinoHost.ScreenshotFolder!).FullName;

        // A is the saved revision; B is the open document, edited in place.
        var pair = FixturePair.Create("screenshot", Revision, _ => { });
        var rhino = RhinoDoc.Open(pair.A, out _) ?? throw new InvalidOperationException("Could not open A.");
        Edit(rhino);

        var d = ReviewComponentTests.Solve(pair.A, null, scope: "Facade::*", gate: "Structure::*");
        using var doc = d.Doc;
        var review = d.Review;
        var preview = Gh.Add<DiffPreviewComponent>(doc);
        Gh.Wire(d.Diff.Params.Output[4], preview.Params.Input[0]);
        Gh.Solve(doc);
        Assert.True(Gh.Errors(review).Length == 0, Gh.Errors(review));
        foreach (var row in review.Review!.Rows) output.WriteLine($"[{row.Group}] {row.Name} · {row.Description} · {string.Join(", ", row.Flags)}");

        // As in the mock: two rows ticked, the first row that needs a look focused.
        review.ToggleTick(d.Row("FP-S04"));
        review.ToggleTick(review.Review!.Rows.First(r => r.Status == ReviewStatus.Event));
        review.Focus(review.Review.Groups[0].Rows.First(r => r.Name == "Grid-C"));
        Place(doc, d);

        Save(folder, "review-focused", doc, review, 1.5f);
        review.Focus(d.Row("FP-S07"));
        Save(folder, "review-focused-shape", doc, review, 1.5f);
        review.ToggleFilter(RowFilter.Modified);
        review.ToggleFilter(RowFilter.NeedsLook);
        Save(folder, "review-chips-filtered", doc, review, 1.5f);
        review.ToggleFilter(RowFilter.Modified);
        review.ToggleFilter(RowFilter.NeedsLook);
        review.SetTab(ReviewTab.Unchanged);
        Save(folder, "review-unchanged", doc, review, 1.5f);
        review.SetTab(ReviewTab.Changes);
        review.PanelSize = ReviewComponent.MinimumSize;
        review.Attributes.ExpireLayout();
        Save(folder, "review-minimum-size", doc, review, 1.5f);
        review.PanelSize = ReviewComponent.DefaultSize;
        review.Attributes.ExpireLayout();
        Save(folder, "review-zoomed-out", doc, review, 0.5f);

        // The viewport: Diff Preview's colours (its own ghost off), and the Review's focused row on top: B bold, A dashed.
        review.Focus(d.Row("FP-S07"));
        Gh.Set(preview.Params.Input[1], new GH_Boolean(false));
        Gh.Solve(doc);
        CaptureViewport(folder, rhino, preview, review);

        // Selected: the card's border in GH's selection green.
        review.Attributes.Selected = true;
        Save(folder, "review-selected", doc, review, 1.5f);
        review.Attributes.Selected = false;

        // The names sit outside the card: they still draw when only they are on screen (the card scrolled off).
        var attributes = (ReviewAttributes)review.Attributes;
        var names = new RectangleF(attributes.Extent.Left - 4, attributes.Body.Top + 30, attributes.Body.Left - attributes.Extent.Left + 2, 90);
        // Without the wire into Result (no solve in between), so only the names can be dark there.
        var wired = review.Params.Input[0].Sources.ToList();
        review.Params.Input[0].RemoveAllSources();
        using (var tile = Tile(doc, review, names, 3f, out _))
        {
            int dark = 0;
            for (int x = 0; x < tile.Width; x++)
                for (int y = 0; y < tile.Height; y++)
                    if (tile.GetPixel(x, y).GetBrightness() < 0.35f) dark++;
            string path = Path.Combine(folder, "review-names-only.png");
            tile.Save(path, ImageFormat.Png);
            output.WriteLine($"{path}: {dark} dark pixels");
            Assert.True(dark > 50, "The input names should draw even when the card is off screen.");
        }
        foreach (var source in wired) review.Params.Input[0].AddSource(source);

        // A warning: two results on Result. The card's border turns warning orange and the message shows in it.
        var twice = new global::Grasshopper.Kernel.Parameters.Param_GenericObject();
        twice.CreateAttributes();
        twice.Attributes.Pivot = new PointF(200, 40);
        doc.AddObject(twice, false);
        twice.PersistentData.Append(d.DiffOutput);
        twice.PersistentData.Append(d.DiffOutput);
        review.Params.Input[0].RemoveAllSources();
        Gh.Wire(twice, review.Params.Input[0]);
        Gh.Solve(doc);
        Assert.Equal(GH_RuntimeMessageLevel.Warning, review.RuntimeMessageLevel);
        Save(folder, "review-warning", doc, review, 1.5f);
        doc.RemoveObject(twice, false);
        review.Params.Input[0].RemoveAllSources();
        Gh.Wire(d.Diff.Params.Output[4], review.Params.Input[0]);
        Gh.Solve(doc);

        // Stale: the result is held back (as a Data Dam would hold it), then the open document changes. Rhino's own
        // events count the change here, in a real window.
        var held = new global::Grasshopper.Kernel.Parameters.Param_GenericObject();
        held.CreateAttributes();
        doc.AddObject(held, false);
        held.PersistentData.Append(d.DiffOutput);
        review.Params.Input[0].RemoveAllSources();
        Gh.Wire(held, review.Params.Input[0]);
        Gh.Solve(doc);
        var column = rhino.Objects.First(o => o.Attributes.GetUserString(Model.TruthKey) == "C-03");
        rhino.Objects.Transform(column, Transform.Translation(0, 900, 0), true);
        Assert.True(review.Stale, "Moving a column in the open document should make its review stale.");
        review.ExpireSolution(false);
        Gh.Solve(doc);
        Assert.False(d.Ok);
        Save(folder, "review-stale", doc, review, 1.5f);
        Assert.True(review.Stale);
    });

    /// <summary>Moves the components apart, left to right, so the canvas reads like the mock.</summary>
    private static void Place(GH_Document doc, ReviewComponentTests.Definition d)
    {
        void At(IGH_DocumentObject o, float x, float y)
        {
            o.Attributes.Pivot = new PointF(x, y);
            o.Attributes.ExpireLayout();
            o.Attributes.PerformLayout();
        }
        At(d.A, 60, 80);
        At(d.B, 60, 200);
        At(d.Diff, 200, 140);
        At(d.Review, 420, 40);
        foreach (var o in doc.Objects.Where(o => o is DiffPreviewComponent)) At(o, 200, 320);
    }

    /// <summary>The Review component and a margin around it, drawn by Grasshopper's own canvas at <paramref name="zoom"/>.</summary>
    private void Save(string folder, string name, GH_Document doc, ReviewComponent review, float zoom)
    {
        // Each change solves the Review; lay out again for the size. Show the names outside the card, and the wires in.
        review.Attributes.ExpireLayout();
        review.Attributes.PerformLayout();
        var extent = ((ReviewAttributes)review.Attributes).Extent;
        var bounds = RectangleF.FromLTRB(extent.Left - 70, extent.Top - 24, extent.Right + 24, extent.Bottom + 24);
        using var tile = Tile(doc, review, bounds, zoom, out var size);
        string path = Path.Combine(folder, name + ".png");
        tile.Save(path, ImageFormat.Png);
        output.WriteLine($"{path} ({tile.Width}×{tile.Height}, zoom {zoom})");
        Assert.True(tile.Width > 50 && tile.Height > 50);
    }

    /// <summary>A canvas region drawn by Grasshopper's own canvas at <paramref name="zoom"/>.</summary>
    private static Bitmap Tile(GH_Document doc, ReviewComponent review, RectangleF bounds, float zoom, out Size size)
    {
        review.Attributes.ExpireLayout();
        review.Attributes.PerformLayout();
        using var canvas = new GH_Canvas();
        canvas.Document = doc;
        var vp = new GH_Viewport { Zoom = zoom };
        vp.Size = new Size((int)Math.Ceiling(bounds.Width * zoom), (int)Math.Ceiling(bounds.Height * zoom));
        // Pan until the bounds' corner lands at the tile's origin.
        for (int i = 0; i < 3; i++)
        {
            vp.ComputeProjection();
            var at = vp.ProjectPoint(bounds.Location);
            vp.Tx -= (int)Math.Round(at.X);
            vp.Ty -= (int)Math.Round(at.Y);
        }
        vp.ComputeProjection();
        size = vp.Size;
        return canvas.GenerateHiResImageTile(vp, GH_Skin.canvas_back);
    }

    private void CaptureViewport(string folder, RhinoDoc rhino, DiffPreviewComponent preview, ReviewComponent review)
    {
        var view = rhino.Views.Find("Perspective", false) ?? rhino.Views.ActiveView ?? throw new InvalidOperationException("No view.");
        rhino.Views.ActiveView = view;
        view.Maximized = true;
        view.ActiveViewport.DisplayMode = DisplayModeDescription.FindByName("Shaded") ?? view.ActiveViewport.DisplayMode;
        var conduit = new PreviewConduit(preview, review) { Enabled = true };
        try
        {
            // The rest of the model is hidden, so what's drawn is the components' preview.
            foreach (var o in rhino.Objects) rhino.Objects.Hide(o, true);
            var box = preview.ClippingBox;
            view.ActiveViewport.ZoomBoundingBox(box);
            view.Redraw();
            var capture = new ViewCapture { Width = 1400, Height = 860, ScaleScreenItems = false, DrawAxes = false, DrawGrid = true, TransparentBackground = false };
            using var shot = capture.CaptureToBitmap(view) ?? throw new InvalidOperationException("View capture returned nothing.");
            string path = Path.Combine(folder, "review-viewport.png");
            shot.Save(path, ImageFormat.Png);
            output.WriteLine(path);
        }
        finally
        {
            conduit.Enabled = false;
            foreach (var o in rhino.Objects.GetObjectList(new ObjectEnumeratorSettings { HiddenObjects = true })) rhino.Objects.Show(o, true);
        }
    }

    /// <summary>Draws the components' preview as Grasshopper's preview would, which a headless Grasshopper doesn't run.</summary>
    private sealed class PreviewConduit(DiffPreviewComponent preview, ReviewComponent review) : DisplayConduit
    {
        protected override void CalculateBoundingBox(CalculateBoundingBoxEventArgs e)
        {
            e.IncludeBoundingBox(preview.ClippingBox);
            e.IncludeBoundingBox(review.ClippingBox);
        }

        protected override void PostDrawObjects(DrawEventArgs e)
        {
            var args = new Args(e.Display, e.Viewport);
            preview.DrawViewportMeshes(args);
            preview.DrawViewportWires(args);
            review.DrawViewportMeshes(args);
            review.DrawViewportWires(args);
        }
    }

    private sealed class Args(DisplayPipeline display, RhinoViewport viewport) : IGH_PreviewArgs
    {
        public GH_Document? Document => null;
        public RhinoViewport Viewport => viewport;
        public DisplayPipeline Display => display;
        public int DefaultCurveThickness => 2;
        public Color WireColour => Color.FromArgb(150, 0, 0);
        public Color WireColour_Selected => Color.FromArgb(0, 150, 0);
        public DisplayMaterial ShadeMaterial => new(Color.FromArgb(150, 0, 0));
        public DisplayMaterial ShadeMaterial_Selected => new(Color.FromArgb(0, 150, 0));
        public MeshingParameters MeshingParameters => MeshingParameters.Default;
    }

    /// <summary>The mock's 42-object model: slab, 15 columns, 16 facade panels, 5 grid lines.</summary>
    private static void Revision(File3dm f)
    {
        Model.Setup(f);
        int structure = Model.Layer(f, "Structure");
        int columns = Model.Layer(f, "Columns", parent: structure);
        int slabs = Model.Layer(f, "Slabs", parent: structure);
        int panels = Model.Layer(f, "Panels", parent: Model.Layer(f, "Facade"));
        int grid = Model.Layer(f, "Grid", Color.FromArgb(43, 48, 56));
        Model.Layer(f, "Default");
        Model.Add(f, Box(-400, -400, -250, 24400, 12400, 0), slabs, "slab", "Slab L1");
        int n = 0;
        for (int j = 0; j < 3; j++)
            for (int i = 0; i < 5; i++)
            {
                double x = i * 6000, y = j * 6000;
                string id = $"C-{++n:00}";
                Model.Add(f, Box(x - 200, y - 200, 0, x + 200, y + 200, 3500), columns, id, id);
            }
        for (int k = 0; k < 8; k++)
        {
            Model.Add(f, Box(k * 3000, -300, 0, k * 3000 + 3000, -100, 3500), panels, $"FP-S{k + 1:00}", $"FP-S{k + 1:00}");
            Model.Add(f, Box(k * 3000, 12100, 0, k * 3000 + 3000, 12300, 3500), panels, $"FP-N{k + 1:00}", $"FP-N{k + 1:00}");
        }
        for (int i = 0; i < 5; i++)
            Model.Add(f, new LineCurve(new Point3d(i * 6000, -600, 0), new Point3d(i * 6000, 12600, 0)), grid, $"Grid-{"ABCDE"[i]}", $"Grid-{"ABCDE"[i]}");
    }

    /// <summary>The mock's edits, made in the open document.</summary>
    private static void Edit(RhinoDoc doc)
    {
        RhinoObject Find(string truth) => doc.Objects.First(o => o.Attributes.GetUserString(Model.TruthKey) == truth);
        var panels = doc.Layers.FindByFullPath("Facade::Panels", -1);
        var layer = doc.Layers[panels];
        layer.Color = Color.SteelBlue;
        doc.Layers.Modify(layer, panels, true);
        doc.Objects.Transform(Find("FP-S04"), Transform.Translation(0, -150, 0), true);
        doc.Objects.Replace(Find("FP-S07").Id, Box(18000, -300, 0, 21000, -100, 4200));
        var n06 = Find("FP-N06");
        var attributes = n06.Attributes;
        doc.Objects.Delete(n06, true);
        foreach (var (label, x0, x1) in new[] { ("FP-N06a", 15000, 16500), ("FP-N06b", 16500, 18000) })
        {
            var a = attributes.Duplicate();
            a.ObjectId = Guid.Empty;
            a.Name = label;
            a.SetUserString(Model.TruthKey, label);
            doc.Objects.AddBrep(Box(x0, 12100, 0, x1, 12300, 3500), a);
        }
        var gridC = Find("Grid-C");
        var moved = gridC.Attributes.Duplicate();
        moved.LayerIndex = doc.Layers.FindByFullPath("Default", -1);
        doc.Objects.ModifyAttributes(gridC, moved, true);
        doc.Objects.Transform(Find("C-08"), Transform.Translation(0.04, 0, 0), true);
    }

    private static Brep Box(double x0, double y0, double z0, double x1, double y1, double z1) =>
        Brep.CreateFromBox(new BoundingBox(new Point3d(x0, y0, z0), new Point3d(x1, y1, z1)));
}
