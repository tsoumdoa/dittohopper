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
/// Evidence, not a gate: the mock's revision reviewed in a hidden-window Rhino. Model Diff is drawn on a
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
    public void CaptureModelDiffOnTheCanvas() => host.Run(() =>
    {
        Gh.Load();
        string folder = Directory.CreateDirectory(RhinoHost.ScreenshotFolder!).FullName;

        // A is the saved revision; B is the open document, edited in place.
        var pair = FixturePair.Create("screenshot", Revision, _ => { });
        var rhino = RhinoDoc.Open(pair.A, out _) ?? throw new InvalidOperationException("Could not open A.");
        Edit(rhino);

        // The minimal setup: a Panel holding the revision's path, into Model Diff's A; B empty, the open document.
        using var doc = new GH_Document { Enabled = true };
        var path = new global::Grasshopper.Kernel.Special.GH_Panel();
        path.CreateAttributes();
        path.UserText = pair.A;
        doc.AddObject(path, false);
        var diff = Gh.Add<ModelDiffComponent>(doc);
        Gh.Wire(path, diff.Params.Input[0]);
        Gh.Set(diff.Params.Input[3], new GH_String("Facade::*"));
        Gh.Set(diff.Params.Input[4], new GH_String("Structure::*"));
        var preview = Gh.Add<DiffPreviewComponent>(doc);
        Gh.Wire(diff.Params.Output[0], preview.Params.Input[0]);
        Gh.Solve(doc);
        Assert.True(Gh.Errors(diff).Length == 0, Gh.Errors(diff));
        Assert.Equal("Live", diff.Run!.B.DocumentSerialNumber is null ? "file" : "Live");
        foreach (var row in diff.Review!.Rows) output.WriteLine($"[{row.Group}] {row.Name} · {row.Description} · {string.Join(", ", row.Flags)}");
        ReviewRow Row(string name) => diff.Review!.Rows.Single(r => r.Name == name);

        // As in the mock: the first row that needs a look focused.
        diff.Focus(diff.Review.Rows.First(r => r.Name == "Grid-C"));
        Place(path, 40, 70);
        Place(diff, 330, 40);
        Place(preview, 900, 60);

        // The minimal setup, whole: the Panel, its wire into A, and the panel with a focused row and its card.
        var attributes = (ReviewAttributes)diff.Attributes;
        Save(folder, "diff-minimal-setup", doc, diff, 1.25f, RectangleF.Union(path.Attributes.Bounds, attributes.Extent));
        Save(folder, "diff-focused", doc, diff, 1.5f);
        diff.Focus(Row("FP-S07"));
        Save(folder, "diff-focused-shape", doc, diff, 1.5f);
        diff.ToggleFilter(RowFilter.Modified);
        diff.ToggleFilter(RowFilter.NeedsLook);
        Save(folder, "diff-chips-filtered", doc, diff, 1.5f);
        diff.ToggleFilter(RowFilter.Modified);
        diff.ToggleFilter(RowFilter.NeedsLook);
        diff.SetTab(ReviewTab.Unchanged);
        Save(folder, "diff-unchanged", doc, diff, 1.5f);
        diff.SetTab(ReviewTab.Changes);
        diff.PanelSize = ModelDiffComponent.MinimumSize;
        Save(folder, "diff-minimum-size", doc, diff, 1.5f);
        diff.PanelSize = ModelDiffComponent.DefaultSize;
        Save(folder, "diff-zoomed-out", doc, diff, 0.5f);
        diff.SetCompact(true);
        Save(folder, "diff-compact", doc, diff, 1.5f);
        diff.SetCompact(false);

        // The review hierarchy (docs/mocks/v3-review-hierarchy.html): Model above Objects, a user-text key expanded to its
        // values, the notes' line diff, a row isolated, By object, the Unchanged chip on. Sections above the focused row
        // are collapsed so it is in view (the panel scrolls to a row only on ▲ ▼).
        void Collapse(string key) => diff.ToggleSection(key);
        var key = Row("User text · status");
        diff.ToggleChildren(key);
        diff.Focus(key.Children[0]);
        Collapse("Model");
        Collapse("Objects:Geometry");
        Save(folder, "diff-user-text-key", doc, diff, 1.5f);
        Collapse("Model");
        Collapse("Objects");
        diff.Focus(Row("Notes"));
        Save(folder, "diff-notes", doc, diff, 1.5f);
        Collapse("Objects");
        Collapse("Model");
        Collapse("Objects:Geometry");
        Collapse("Objects:Attributes");
        diff.Isolate(Row("FP-S07"));
        diff.ToggleUnchanged();
        Gh.Solve(doc);
        Save(folder, "diff-isolated", doc, diff, 1.5f);
        diff.Isolate(null);
        Collapse("Objects:Attributes");
        diff.SetGrouping(ObjectGrouping.ByObject);
        diff.Focus(diff.Review!.RowsOf(ObjectGrouping.ByObject).First(r => r.Name == "FP-S05b"));
        Collapse("Objects:Geometry");
        Gh.Solve(doc);
        Save(folder, "diff-by-object", doc, diff, 1.5f);
        Collapse("Objects:Geometry");
        Collapse("Model");
        diff.SetGrouping(ObjectGrouping.ByChange);
        diff.ToggleUnchanged();

        // The viewport: Model Diff's own preview, every shown row in its colour, FP-S07 isolated (bold, A dashed) and the
        // rest faded: Rhino's own objects too, under the isolate wash (review round 1, item 8). (Diff Preview isn't drawn.)
        diff.Focus(Row("FP-S07"));
        Gh.Set(preview.Params.Input[1], new GH_Boolean(false));
        Gh.Solve(doc);
        diff.Isolate(Row("FP-S07"));
        diff.ToggleUnchanged();
        Gh.Solve(doc);
        CaptureViewport(folder, rhino, null, diff);
        diff.Isolate(null);
        diff.ToggleUnchanged();

        // Selected: the card's border in GH's selection green.
        diff.Attributes.Selected = true;
        Save(folder, "diff-selected", doc, diff, 1.5f);
        diff.Attributes.Selected = false;

        // The names sit outside the card: they still draw when only they are on screen (the card scrolled off).
        var names = new RectangleF(attributes.Extent.Left - 4, attributes.Body.Top + 30, attributes.Body.Left - attributes.Extent.Left + 2, 130);
        // Without the wire into A (no solve in between), so only the names can be dark there.
        var wired = diff.Params.Input[0].Sources.ToList();
        diff.Params.Input[0].RemoveAllSources();
        using (var tile = Tile(doc, diff, names, 3f, out _))
        {
            int dark = 0;
            for (int x = 0; x < tile.Width; x++)
                for (int y = 0; y < tile.Height; y++)
                    if (tile.GetPixel(x, y).GetBrightness() < 0.35f) dark++;
            string file = Path.Combine(folder, "diff-names-only.png");
            tile.Save(file, ImageFormat.Png);
            output.WriteLine($"{file}: {dark} dark pixels");
            Assert.True(dark > 50, "The input names should draw even when the card is off screen.");
        }
        foreach (var source in wired) diff.Params.Input[0].AddSource(source);

        // A warning: two paths on A. The card's border turns warning orange and the message shows in it.
        var twice = new global::Grasshopper.Kernel.Parameters.Param_String();
        twice.CreateAttributes();
        twice.Attributes.Pivot = new PointF(200, 60);
        doc.AddObject(twice, false);
        twice.PersistentData.Append(new GH_String(pair.A));
        twice.PersistentData.Append(new GH_String(pair.A));
        diff.Params.Input[0].RemoveAllSources();
        Gh.Wire(twice, diff.Params.Input[0]);
        Gh.Solve(doc);
        Assert.Equal(GH_RuntimeMessageLevel.Warning, diff.RuntimeMessageLevel);
        Save(folder, "diff-warning", doc, diff, 1.5f);
        doc.RemoveObject(twice, false);
        diff.Params.Input[0].RemoveAllSources();
        Gh.Wire(path, diff.Params.Input[0]);
        Gh.Solve(doc);

        // Stale: B from a live Snapshot held back (as a Data Dam would hold it), then the open document changes. Rhino's
        // own events count the change here, in a real window.
        var live = Gh.Add<SnapshotComponent>(doc);
        Gh.Solve(doc);
        var held = new global::Grasshopper.Kernel.Parameters.Param_GenericObject();
        held.CreateAttributes();
        doc.AddObject(held, false);
        held.PersistentData.Append(Assert.Single(Gh.Out(live, 0)));
        Gh.Wire(held, diff.Params.Input[1]);
        Gh.Solve(doc);
        var column = rhino.Objects.First(o => o.Attributes.GetUserString(Model.TruthKey) == "C-03");
        rhino.Objects.Transform(column, Transform.Translation(0, 900, 0), true);
        Assert.True(diff.Stale, "Moving a column in the open document should make its diff stale.");
        diff.ExpireSolution(false);
        Gh.Solve(doc);
        Assert.False(((GH_Boolean)Assert.Single(Gh.Out(diff, 3))).Value);
        Save(folder, "diff-stale", doc, diff, 1.5f);
        Assert.True(diff.Stale);
    });

    /// <summary>
    /// Write Model's body on the canvas, in the four states a write can be in: a new file, a file with changes (and its
    /// review, expanded), an unchanged file (skipped), and a refused overwrite (the file changed on disk after the review);
    /// and three files at once from a {Name} template. Files are generated into a temp folder; the .gh is never saved.
    /// </summary>
    [ScreenshotFact]
    public void CaptureWriteModelOnTheCanvas() => host.Run(() =>
    {
        Gh.Load();
        string shots = Directory.CreateDirectory(RhinoHost.ScreenshotFolder!).FullName;
        var pair = FixturePair.Create("screenshot-write", Revision, b =>
        {
            Model.Transform(b, "FP-S04", Transform.Translation(0, -150, 0));
            Model.Transform(b, "C-08", Transform.Translation(0, 0, 400));
            Model.Add(b, Box(30000, 0, 0, 30400, 400, 3500), Model.Find(b, "C-01").Attributes.LayerIndex, "C-16", "C-16");
        });
        string folder = Path.GetDirectoryName(pair.A)!;
        string issue = Path.Combine(folder, "issue");
        if (Directory.Exists(issue)) Directory.Delete(issue, true);

        using var doc = new GH_Document { Enabled = true, FilePath = Path.Combine(folder, "tower.gh") };
        var open = Gh.Add<OpenModelComponent>(doc);
        Gh.Set(open.Params.Input[0], new GH_String(pair.B));
        var write = Gh.Add<WriteModelComponent>(doc);
        Gh.Wire(open.Params.Output[0], write.Params.Input[0]);
        Gh.Set(write.Params.Input[1], new GH_String("issue/tower.3dm"));
        Gh.Set(write.Params.Input[5], new GH_Boolean(true));
        Place(open, 40, 90);
        Place(write, 300, 40);
        Gh.Solve(doc);
        Assert.Equal(FileStatus.New, write.Files[0].Plan.Status);
        Save(shots, "write-new-file", doc, write, 1.5f);

        // The file on disk is the previous issue (A); the Model is the revision: the counts against it.
        Directory.CreateDirectory(issue);
        string target = Path.Combine(issue, "tower.3dm");
        File.Copy(pair.A, target);
        Gh.Solve(doc);
        Assert.Equal(FileStatus.Changed, write.Files[0].Plan.Status);
        Save(shots, "write-changes", doc, write, 1.5f);
        write.OpenFile(0);
        write.Focus(write.Review!.Rows.First(r => r.Name == "C-08"));
        Save(shots, "write-changes-review", doc, write, 1.5f);
        write.OpenFile(null);

        // Refused: the target changes on disk after the review, then Write is pressed.
        File.SetLastWriteTimeUtc(target, DateTime.UtcNow.AddMinutes(1));
        write.ClickWrite(); Gh.Idle();
        Assert.Contains("changed on disk", write.View.Files!.Rows[0].Outcome);
        Save(shots, "write-refused", doc, write, 1.5f);

        // Reviewed again and written; then unchanged: the next review skips it.
        Gh.Solve(doc);
        write.ClickWrite(); Gh.Idle();
        Gh.Solve(doc);
        Assert.Equal(FileStatus.NoChange, write.Files[0].Plan.Status);
        Save(shots, "write-unchanged", doc, write, 1.5f);

        // Interrupted: a write stopped just after moving the original aside (as a crash would leave it). The row says where
        // the original is, the write waits, and Clean up puts it back.
        File.Move(target, DittoHopper.Rhino.ModelWrite.OriginalPath(target));
        File.WriteAllText(DittoHopper.Rhino.ModelWrite.StagingPath(target), "its unfinished new file");
        Gh.Solve(doc);
        Assert.True(write.Files[0].Leftover?.CanCleanUp);
        Save(shots, "write-interrupted", doc, write, 1.5f);
        // Clean up deletes nothing: the staging file goes into .dittohopper-recovered, and the row says where.
        write.CleanUp(0);
        Assert.True(File.Exists(target));
        Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(target)!, DittoHopper.Rhino.ModelWrite.RecoveredFolder, Path.GetFileName(DittoHopper.Rhino.ModelWrite.StagingPath(target)))));
        Gh.Solve(doc);
        Save(shots, "write-cleaned-up", doc, write, 1.5f);

        // Three Models through one template: changed, unchanged and new.
        var second = Gh.Add<OpenModelComponent>(doc);
        Gh.Set(second.Params.Input[0], new GH_String(pair.A));
        var third = Gh.Add<OpenModelComponent>(doc);
        string site = Path.Combine(folder, "site.3dm");
        File.Copy(pair.A, site, overwrite: true);
        Gh.Set(third.Params.Input[0], new GH_String(site));
        Gh.Wire(second.Params.Output[0], write.Params.Input[0]);
        Gh.Wire(third.Params.Output[0], write.Params.Input[0]);
        Gh.Set(write.Params.Input[1], new GH_String("issue/{Name}.3dm"));
        Gh.Set(write.Params.Input[5], new GH_Boolean(false));
        File.Copy(pair.B, Path.Combine(issue, "A.3dm"), overwrite: true);
        Place(second, 40, 150);
        Place(third, 40, 210);
        Gh.Solve(doc);
        foreach (var f in write.Files) output.WriteLine($"{Path.GetFileName(f.Path)}: {f.Plan.Status} · {f.Plan.Summary}");
        Save(shots, "write-three-files", doc, write, 1.5f);
        Save(shots, "write-zoomed-out", doc, write, 0.5f);
    });

    /// <summary>
    /// v3b on the canvas: Merge Models with its clash report in a Panel; Split Model with leftovers (the error, red, and the
    /// Leftovers in a Panel, Write Model with nothing to write) and then with a catch-all (its parts' names, Write Model's four
    /// new files); and Model Diff's tally, passing against the split parts and failing against two overlapping filters, with a
    /// focused row and the Accounted tab. Files are generated into a temp folder; the .gh is never saved.
    /// </summary>
    [ScreenshotFact]
    public void CaptureSplitMergeAndTallyOnTheCanvas() => host.Run(() =>
    {
        Gh.Load();
        string shots = Directory.CreateDirectory(RhinoHost.ScreenshotFolder!).FullName;
        string folder = Directory.CreateDirectory(Path.Combine(FixturePair.RunDirectory, "screenshot-v3b")).FullName;
        string whole = AuthoringGhTests.Consultant(folder);
        RectangleF Around(params IGH_DocumentObject[] objects) =>
            objects.Select(o => o is GH_Component { Attributes: ReviewAttributes r } ? r.Extent : o.Attributes.Bounds).Aggregate(RectangleF.Union);
        global::Grasshopper.Kernel.Special.GH_Panel Panel(GH_Document doc, IGH_Param from, float x, float y, float w, float h)
        {
            var panel = new global::Grasshopper.Kernel.Special.GH_Panel();
            panel.CreateAttributes();
            doc.AddObject(panel, false);
            panel.AddSource(from);
            panel.Attributes.Bounds = new RectangleF(x, y, w, h);
            panel.Attributes.Pivot = new PointF(x, y);
            return panel;
        }

        // Merge Models: two parts with a differing layer, renamed and reported.
        string structure = AuthoringGhTests.Consultant(folder, "structure.3dm", loose: 1);
        string facade = Path.Combine(folder, "facade.3dm");
        using (var f = File3dm.Read(AuthoringGhTests.Consultant(folder, "facade-source.3dm", loose: 2)))
        {
            foreach (var l in f.AllLayers) if (l.Name == "Columns") l.Color = Color.SteelBlue;
            Assert.True(f.Write(facade, 8));
        }
        using (var doc = new GH_Document { Enabled = true, FilePath = Path.Combine(folder, "merge.gh") })
        {
            var a = Gh.Add<OpenModelComponent>(doc);
            Gh.Set(a.Params.Input[0], new GH_String(structure));
            var b = Gh.Add<OpenModelComponent>(doc);
            Gh.Set(b.Params.Input[0], new GH_String(facade));
            var merge = Gh.Add<MergeModelsComponent>(doc);
            Gh.Wire(a.Params.Output[0], merge.Params.Input[0]);
            Gh.Wire(b.Params.Output[0], merge.Params.Input[0]);
            Place(a, 40, 60);
            Place(b, 40, 120);
            Place(merge, 230, 90);
            var report = Panel(doc, merge.Params.Output[1], 400, 40, 430, 190);
            Gh.Solve(doc);
            Save(shots, "merge-clash-report", doc, merge, 1.5f, Around(a, b, merge, report));
        }

        // Split Model with leftovers, then with a catch-all; Write Model and the tally downstream.
        using (var doc = new GH_Document { Enabled = true, FilePath = Path.Combine(folder, "split.gh") })
        {
            var open = Gh.Add<OpenModelComponent>(doc);
            Gh.Set(open.Params.Input[0], new GH_String(whole));
            var names = new global::Grasshopper.Kernel.Parameters.Param_String { NickName = "Names" };
            names.CreateAttributes();
            doc.AddObject(names, false);
            foreach (var n in new[] { "structure", "facade", "mep" }) names.PersistentData.Append(new GH_String(n));
            var split = Gh.Add<SplitModelComponent>(doc);
            Gh.Wire(open.Params.Output[0], split.Params.Input[0]);
            Gh.Wire(names, split.Params.Input[1]);
            var tree = new global::Grasshopper.Kernel.Data.GH_Structure<GH_String>();
            string[][] patterns = [["Structure", "Structure::*"], ["Facade", "Facade::*"], ["MEP", "MEP::*"]];
            for (int i = 0; i < patterns.Length; i++) foreach (var x in patterns[i]) tree.Append(new GH_String(x), new global::Grasshopper.Kernel.Data.GH_Path(i));
            ((GH_PersistentParam<GH_String>)split.Params.Input[2]).SetPersistentData(tree);
            var write = Gh.Add<WriteModelComponent>(doc);
            Gh.Wire(split.Params.Output[0], write.Params.Input[0]);
            Gh.Set(write.Params.Input[1], new GH_String("out/{Name}.3dm"));
            Place(open, 40, 60);
            Place(names, 40, 120);
            Place(split, 230, 90);
            Place(write, 470, 40);
            var leftovers = Panel(doc, split.Params.Output[2], 230, 170, 200, 60);
            Gh.Solve(doc);
            Assert.NotEmpty(split.RuntimeMessages(GH_RuntimeMessageLevel.Error));
            Save(shots, "split-leftovers-error", doc, write, 1.25f, Around(open, names, split, leftovers, write));

            names.PersistentData.Append(new GH_String("rest"));
            names.ExpireSolution(false);
            tree.Append(new GH_String("*"), new global::Grasshopper.Kernel.Data.GH_Path(3));
            ((GH_PersistentParam<GH_String>)split.Params.Input[2]).SetPersistentData(tree);
            split.Params.Input[2].ExpireSolution(false);
            var partNames = Panel(doc, split.Params.Output[1], 230, 170, 200, 80);
            doc.RemoveObject(leftovers, false);
            Gh.Solve(doc);
            Assert.Empty(split.RuntimeMessages(GH_RuntimeMessageLevel.Error));
            Assert.Equal(4, write.Files.Count);
            Save(shots, "split-catch-all", doc, write, 1.25f, Around(open, names, split, partNames, write));

            // The tally: the whole on A, the parts on B.
            var tally = Gh.Add<ModelDiffComponent>(doc);
            Gh.Wire(open.Params.Output[0], tally.Params.Input[0]);
            Gh.Wire(split.Params.Output[0], tally.Params.Input[1]);
            Place(tally, 470, 520);
            Gh.Solve(doc);
            Assert.Equal("TALLY PASS", tally.Verdict.Badge);
            Save(shots, "tally-pass", doc, tally, 1.5f);
            tally.SetTab(ReviewTab.Unchanged);
            Save(shots, "tally-pass-accounted", doc, tally, 1.5f);
        }

        // A failing tally: two overlapping filters as the parts (Facade in both, Default in neither).
        using (var doc = new GH_Document { Enabled = true, FilePath = Path.Combine(folder, "tally.gh") })
        {
            var open = Gh.Add<OpenModelComponent>(doc);
            Gh.Set(open.Params.Input[0], new GH_String(whole));
            FilterModelComponent Part(string[] layers, float y)
            {
                var f = Gh.Add<FilterModelComponent>(doc);
                Gh.Wire(open.Params.Output[0], f.Params.Input[0]);
                Gh.Set(f.Params.Input[1], [.. layers.Select(l => new GH_String(l))]);
                Place(f, 230, y);
                return f;
            }
            var one = Part(["Structure::*", "Facade::*"], 60);
            var two = Part(["Facade::*", "MEP::*"], 130);
            var tally = Gh.Add<ModelDiffComponent>(doc);
            Gh.Wire(open.Params.Output[0], tally.Params.Input[0]);
            Gh.Wire(one.Params.Output[0], tally.Params.Input[1]);
            Gh.Wire(two.Params.Output[0], tally.Params.Input[1]);
            Place(open, 40, 90);
            Place(tally, 470, 40);
            Gh.Solve(doc);
            Assert.Equal("TALLY FAIL", tally.Verdict.Badge);
            Save(shots, "tally-fail", doc, tally, 1.5f, Around(open, one, two, tally));
            tally.Focus(tally.State.Review!.Rows.First(r => r.Filter == RowFilter.Doubled));
            Gh.Solve(doc);
            Save(shots, "tally-fail-focused", doc, tally, 1.5f);
            Save(shots, "tally-fail-zoomed-out", doc, tally, 0.5f);
        }
    });

    private static void Place(IGH_DocumentObject o, float x, float y)
    {
        o.Attributes.Pivot = new PointF(x, y);
        o.Attributes.ExpireLayout();
        o.Attributes.PerformLayout();
    }

    /// <summary>Model Diff and a margin around it (or <paramref name="region"/>), drawn by Grasshopper's own canvas at <paramref name="zoom"/>.</summary>
    private void Save(string folder, string name, GH_Document doc, GH_Component review, float zoom, RectangleF? region = null)
    {
        // Each change solves Model Diff; lay out again for the size. Show the names outside the card, and the wires in.
        review.Attributes.ExpireLayout();
        review.Attributes.PerformLayout();
        var extent = region ?? ((ReviewAttributes)review.Attributes).Extent;
        var bounds = RectangleF.FromLTRB(extent.Left - (region is null ? 70 : 24), extent.Top - 24, extent.Right + 24, extent.Bottom + 24);
        using var tile = Tile(doc, review, bounds, zoom, out var size);
        string path = Path.Combine(folder, name + ".png");
        tile.Save(path, ImageFormat.Png);
        output.WriteLine($"{path} ({tile.Width}×{tile.Height}, zoom {zoom})");
        Assert.True(tile.Width > 50 && tile.Height > 50);
    }

    /// <summary>A canvas region drawn by Grasshopper's own canvas at <paramref name="zoom"/>.</summary>
    private static Bitmap Tile(GH_Document doc, GH_Component review, RectangleF bounds, float zoom, out Size size)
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

    private void CaptureViewport(string folder, RhinoDoc rhino, DiffPreviewComponent? preview, ModelDiffComponent review)
    {
        var view = rhino.Views.Find("Perspective", false) ?? rhino.Views.ActiveView ?? throw new InvalidOperationException("No view.");
        rhino.Views.ActiveView = view;
        view.Maximized = true;
        view.ActiveViewport.DisplayMode = DisplayModeDescription.FindByName("Shaded") ?? view.ActiveViewport.DisplayMode;
        var conduit = new PreviewConduit(preview, review) { Enabled = true };
        try
        {
            // Isolating: Rhino's own objects stay, faded by the isolate wash (Model Diff's conduit) with the row on top.
            // Otherwise the rest of the model is hidden, so what's drawn is the components' preview.
            if (review.State.Isolated is null)
                foreach (var o in rhino.Objects) rhino.Objects.Hide(o, true);
            var box = preview?.ClippingBox ?? review.ClippingBox;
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
    private sealed class PreviewConduit(DiffPreviewComponent? preview, ModelDiffComponent review) : DisplayConduit
    {
        protected override void CalculateBoundingBox(CalculateBoundingBoxEventArgs e)
        {
            if (preview is not null) e.IncludeBoundingBox(preview.ClippingBox);
            e.IncludeBoundingBox(review.ClippingBox);
        }

        protected override void PostDrawObjects(DrawEventArgs e)
        {
            var args = new Args(e.Display, e.Viewport);
            preview?.DrawViewportMeshes(args);
            preview?.DrawViewportWires(args);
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
        Model.Layer(f, "Furniture");
        f.Strings.SetString("rev", "3");
        f.Notes = new File3dmNotes { Notes = "Issued for coordination\nColumns as drawn" };
        Model.Add(f, Box(-400, -400, -250, 24400, 12400, 0), slabs, "slab", "Slab L1");
        int n = 0;
        for (int j = 0; j < 3; j++)
            for (int i = 0; i < 5; i++)
            {
                double x = i * 6000, y = j * 6000;
                string id = $"C-{++n:00}";
                var column = Model.Attr(columns, id, id);
                if (n == 1) column.SetUserString("status", "wip");
                Model.Add(f, Box(x - 200, y - 200, 0, x + 200, y + 200, 3500), column);
            }
        for (int k = 0; k < 8; k++)
        {
            var south = Model.Attr(panels, $"FP-S{k + 1:00}", $"FP-S{k + 1:00}");
            if (k < 3) south.SetUserString("status", "wip");
            Model.Add(f, Box(k * 3000, -300, 0, k * 3000 + 3000, -100, 3500), south);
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
        // The hierarchy's: user text by key (wip → issued ×3, wip → hold ×1), a rename, a hidden layer, the document's
        // user text and notes.
        foreach (var (truth, status, name) in new (string Truth, string? Status, string? Name)[] { ("FP-S01", "issued", null), ("FP-S02", "issued", null), ("FP-S03", "issued", null), ("C-01", "hold", null), ("FP-S05", null, "FP-S05b") })
        {
            var o = Find(truth);
            var a = o.Attributes.Duplicate();
            if (status is not null) a.SetUserString("status", status);
            if (name is not null) a.Name = name;
            doc.Objects.ModifyAttributes(o, a, true);
        }
        int furniture = doc.Layers.FindByFullPath("Furniture", -1);
        var hidden = doc.Layers[furniture];
        hidden.IsVisible = false;
        doc.Layers.Modify(hidden, furniture, true);
        doc.Strings.SetString("rev", "4");
        doc.Strings.SetString("stage", "IFC");
        doc.Notes = "Issued for construction\nColumns as drawn\nColumns re-checked 30 Nov";
    }

    private static Brep Box(double x0, double y0, double z0, double x1, double y1, double z1) =>
        Brep.CreateFromBox(new BoundingBox(new Point3d(x0, y0, z0), new Point3d(x1, y1, z1)));
}
