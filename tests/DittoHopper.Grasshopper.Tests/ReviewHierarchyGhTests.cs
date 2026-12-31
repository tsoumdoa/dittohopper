using System.Drawing;
using System.Windows.Forms;
using DittoHopper.Core;
using DittoHopper.Rhino;
using DittoHopper.Rhino.Tests;
using Model = DittoHopper.Rhino.Tests.Model;
using GH_IO.Serialization;
using Grasshopper.GUI;
using Grasshopper.GUI.Canvas;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Types;
using Rhino.DocObjects;
using Rhino.FileIO;
using Rhino.Geometry;
using Xunit;
using Xunit.Abstractions;
using Status = DittoHopper.Rhino.DiffScene.Status;

namespace DittoHopper.Grasshopper.Tests;

/// <summary>
/// The review hierarchy in Model Diff, solved headless (docs/mocks/v3-review-hierarchy.html): the viewport drawing every
/// shown row, isolation by double-click and Esc, the Unchanged toggle, By change / By object, document user text and
/// notes read from files, and the panel's saved state with its older formats.
/// </summary>
[Collection("Rhino")]
[Trait("Category", "RhinoIntegration")]
public sealed class ReviewHierarchyGhTests(RhinoHost host, ITestOutputHelper output)
{
    /// <summary>
    /// The wall moved 500 mm, the column nudged 0.05 mm, a line added; an empty Furniture layer hidden; the document's
    /// user text (rev 3 → 4, + stage) and notes changed. The slab is unchanged.
    /// </summary>
    private static FixturePair Pair(string name) => FixturePair.Create(name, a =>
    {
        ModelDiffPanelTests.BuildModel(a);
        Model.Layer(a, "Furniture");
        a.Strings.SetString("rev", "3");
        a.Notes = new File3dmNotes { Notes = "Issued for coordination\nColumns as drawn" };
    }, b =>
    {
        Model.Transform(b, "wall", Transform.Translation(500, 0, 0));
        Model.Transform(b, "column", Transform.Translation(0.05, 0, 0));
        Model.Add(b, new LineCurve(new Point3d(0, 1000, 0), new Point3d(4000, 1000, 0)), ModelDiffPanelTests.LayerIndex(b, "Walls"), "new-line", "L-01");
        foreach (var l in b.AllLayers)
            if (l.Name == "Furniture") l.IsVisible = false;
        b.Strings.SetString("rev", "4");
        b.Strings.SetString("stage", "IFC");
        b.Notes = new File3dmNotes { Notes = "Issued for construction\nColumns as drawn\nColumns re-checked 30 Nov" };
    });

    private static void Paint(ReviewAttributes attributes, ModelDiffComponent diff)
    {
        using var bitmap = new Bitmap(1200, 1400);
        using var g = Graphics.FromImage(bitmap);
        float scroll = 0;
        attributes.Panel.Paint(g, attributes.Body, diff.View, ref scroll, null, 1);
    }

    private static GH_CanvasMouseEvent At(RectangleF rect)
    {
        var at = new PointF(rect.X + rect.Width / 2, rect.Y + rect.Height / 2);
        return new GH_CanvasMouseEvent(System.Drawing.Point.Round(at), at, MouseButtons.Left, 1, 0);
    }

    /// <summary>A left press at a point, as Grasshopper reports it: a double-click's second press has Clicks 2.</summary>
    private static GH_CanvasMouseEvent Press(PointF at, int clicks) =>
        new(System.Drawing.Point.Round(at), at, MouseButtons.Left, clicks, 0);

    /// <summary>A double-click's second press at a rectangle's centre.</summary>
    private static GH_CanvasMouseEvent Second(RectangleF rect) => Press(new PointF(rect.X + rect.Width / 2, rect.Y + rect.Height / 2), 2);

    /// <summary>
    /// Raises a canvas event (MouseUp, MouseCaptureChanged) for the panel's own handlers, as WinForms would: through the
    /// canvas's event list, so a panel that never subscribed gets nothing. Only the panel's handlers run.
    /// </summary>
    private static int RaiseCanvas(GH_Canvas canvas, ReviewAttributes panel, string name, EventArgs args)
    {
        const System.Reflection.BindingFlags Static = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
        var field = typeof(Control).GetFields(Static).Single(f =>
            string.Equals(f.Name, "s_" + name + "Event", StringComparison.OrdinalIgnoreCase) || string.Equals(f.Name, "Event" + name, StringComparison.OrdinalIgnoreCase));
        var events = (System.ComponentModel.EventHandlerList)typeof(System.ComponentModel.Component)
            .GetProperty("Events", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(canvas)!;
        int ran = 0;
        foreach (var handler in events[field.GetValue(null)!]?.GetInvocationList() ?? [])
            if (ReferenceEquals(handler.Target, panel))
            {
                handler.DynamicInvoke(canvas, args);
                ran++;
            }
        return ran;
    }

    private static void LeftUp(GH_Canvas canvas, ReviewAttributes panel) =>
        Assert.Equal(1, RaiseCanvas(canvas, panel, "MouseUp", new MouseEventArgs(MouseButtons.Left, 1, 0, 0, 0)));

    [RhinoFact]
    public void DocumentUserTextAndNotesFromFilesAreModelRowsThatNeverFailTheGate() => host.Run(() =>
    {
        Gh.Load();
        var pair = Pair("hierarchy-document");
        var d = ModelDiffPanelTests.Solve(pair.A, pair.B, gate: "Structure::Slabs");
        using var doc = d.Doc;
        var review = d.Diff.Review!;
        foreach (var row in review.Rows) output.WriteLine($"[{row.Section} › {row.Group}] {row.Name} · {row.Description} · {row.Layer}");

        Assert.Equal([ReviewGroupKind.Layers, ReviewGroupKind.Document], review.ModelGroups.Select(g => g.Kind));
        var furniture = Assert.Single(review.ModelGroups[0].Rows);
        Assert.True(furniture.Ignorable);
        var text = review.ModelGroups[1].Rows.Single(r => r.Name == "User text");
        Assert.Equal("rev 3 → 4 · + stage", text.Description);
        var notes = review.ModelGroups[1].Rows.Single(r => r.Name == "Notes");
        Assert.Equal(["- Issued for coordination", "+ Issued for construction", "+ Columns re-checked 30 Nov"], review.Card(notes).Diff.Select(l => l.ToString()));
        // On no layer, and visibility never counts: the gate on the slabs passes.
        Assert.Equal(true, d.Pass);

        // A gate on the whole model fails for the objects only.
        Gh.Set(d.Diff.Params.Input[4], new GH_String("*"));
        Gh.Solve(d.Doc);
        Assert.Equal(false, d.Pass);
        Assert.DoesNotContain(d.Diff.Review!.Gate!.Why, w => w.Contains("Document", StringComparison.Ordinal) || w.Contains("Furniture", StringComparison.Ordinal));
    });

    [RhinoFact]
    public void TheViewportDrawsEveryShownRowAndRebuildsOnlyWhenWhatIsShownChanges() => host.Run(() =>
    {
        Gh.Load();
        var pair = Pair("hierarchy-viewport");
        var d = ModelDiffPanelTests.Solve(pair.A, pair.B);
        using var doc = d.Doc;
        var diff = d.Diff;

        // Every row the chips and sections let through, in its colour; the unchanged slab not, by default.
        var scene = diff.CurrentScene;
        Assert.Equal([Status.Modified, Status.Modified, Status.Added], scene.Items.Select(i => i.Item.Status).OrderBy(s => s == Status.Added));
        Assert.All(scene.Items, i => Assert.False(i.Bold || i.Faded));
        Assert.Empty(scene.GhostLines);
        Assert.True(diff.ClippingBox.IsValid);
        int builds = diff.SceneBuilds;
        for (int frame = 0; frame < 5; frame++) _ = (diff.CurrentScene, diff.ClippingBox);
        Assert.Equal(builds, diff.SceneBuilds); // never per frame

        // The Unchanged chip: the slab joins, in slate, as context; Changes stays the same.
        var changes = d.Changes;
        diff.ToggleUnchanged();
        Assert.True(diff.State.ShowUnchanged);
        Assert.Contains(diff.CurrentScene.Items, i => i.Item.Status == Status.Unchanged);
        Assert.Same(changes, d.Changes);
        diff.ToggleUnchanged();

        // A collapsed Objects section draws nothing of it.
        diff.ToggleSection(PanelState.KeyOf(ReviewSection.Objects));
        Assert.Empty(diff.CurrentScene.Items);
        diff.ToggleSection(PanelState.KeyOf(ReviewSection.Objects));

        // The focused row bold, with A's version as a dashed ghost.
        diff.Focus(d.Row("W-01"));
        Gh.Solve(d.Doc);
        Assert.Contains(diff.CurrentScene.Items, i => i.Bold && i.Item.Status == Status.Modified);
        Assert.NotEmpty(diff.CurrentScene.GhostLines);

        // Isolated: bold, everything else faded (still drawn), and focused.
        diff.Isolate(d.Row("L-01"));
        Gh.Solve(d.Doc);
        Assert.Same(d.Row("L-01"), diff.State.Isolated);
        Assert.Same(d.Row("L-01"), diff.State.Focused);
        Assert.Single(d.Focus);
        var isolated = diff.CurrentScene;
        Assert.Equal(Status.Added, Assert.Single(isolated.Items, i => i.Bold).Item.Status);
        Assert.Equal(2, isolated.Items.Count(i => i.Faded));
        Assert.Empty(isolated.GhostLines); // an added object has no A version

        // A document row has no geometry: it isn't isolated (the isolation stays where it was) and the card says so.
        var notes = diff.Review!.Rows.Single(r => r.Name == "Notes");
        diff.Isolate(notes);
        Gh.Solve(d.Doc);
        Assert.Same(d.Row("L-01"), diff.State.Isolated);
        Assert.Contains("Nothing to isolate", diff.Status);
        diff.Isolate(null);
        Assert.Null(diff.State.Isolated);
        Assert.DoesNotContain(diff.CurrentScene.Items, i => i.Faded);
    });

    [RhinoFact]
    public void DoubleClickIsolatesAndAgainOrEscExitsAndZZooms() => host.Run(() =>
    {
        Gh.Load();
        var pair = Pair("hierarchy-isolate");
        var d = ModelDiffPanelTests.Solve(pair.A, pair.B);
        using var doc = d.Doc;
        var attributes = (ReviewAttributes)d.Diff.Attributes;
        attributes.PerformLayout();
        Paint(attributes, d.Diff);
        var hit = attributes.Panel.Hits.First(h => h.Part == ReviewPanel.Part.Row && h.Row!.Name == "W-01");
        using var canvas = new GH_Canvas();

        // The double-click's first click focuses; the second isolates the row it clicked, even before a repaint.
        Assert.Equal(GH_ObjectResponse.Handled, attributes.RespondToMouseDown(canvas, At(hit.Rect)));
        attributes.Release();
        Assert.Same(hit.Row, d.Diff.State.Focused);
        Assert.True(attributes.Armed);
        Assert.Equal(GH_ObjectResponse.Handled, attributes.RespondToMouseDown(canvas, Second(hit.Rect)));
        Assert.Equal(GH_ObjectResponse.Handled, attributes.RespondToMouseDoubleClick(canvas, At(hit.Rect)));
        attributes.Release();
        Assert.Same(hit.Row, d.Diff.State.Isolated);

        // Double-click again: out of isolation.
        Gh.Solve(d.Doc);
        Paint(attributes, d.Diff);
        // Its first press, then the double-click: on the row that was focused and isolated, it exits.
        attributes.RespondToMouseDown(canvas, At(hit.Rect));
        attributes.Release();
        attributes.RespondToMouseDown(canvas, Second(hit.Rect));
        Assert.Equal(GH_ObjectResponse.Handled, attributes.RespondToMouseDoubleClick(canvas, At(hit.Rect)));
        attributes.Release();
        Assert.Null(d.Diff.State.Isolated);

        // Esc exits; with nothing isolated, it does nothing (Grasshopper keeps the key).
        d.Diff.Isolate(hit.Row);
        Assert.True(attributes.Key(Keys.Escape));
        Assert.Null(d.Diff.State.Isolated);
        Assert.False(attributes.Key(Keys.Escape));
        // Z zooms to the focused row (no view here: it says so, rather than throw).
        Assert.True(attributes.Key(Keys.Z));
        Assert.False(attributes.Key(Keys.A));

        // The card's Isolate button does the same as a double-click (the Model section collapsed, so the card is in view).
        d.Diff.ToggleSection(PanelState.KeyOf(ReviewSection.Model));
        Gh.Solve(d.Doc);
        Paint(attributes, d.Diff);
        var button = attributes.Panel.Hits.Single(h => h.Part == ReviewPanel.Part.Isolate);
        attributes.RespondToMouseDown(canvas, At(button.Rect));
        attributes.Release();
        Assert.Same(hit.Row, d.Diff.State.Isolated);
    });

    [RhinoFact]
    public void TheSectionsSubGroupsSwitchAndUnchangedChipAreClickable() => host.Run(() =>
    {
        Gh.Load();
        var pair = Pair("hierarchy-clicks");
        var d = ModelDiffPanelTests.Solve(pair.A, pair.B);
        using var doc = d.Doc;
        var diff = d.Diff;
        var attributes = (ReviewAttributes)diff.Attributes;
        attributes.PerformLayout();
        using var canvas = new GH_Canvas();
        int matches = diff.MatchRuns;
        var changes = d.Changes;

        Paint(attributes, diff);
        var sections = attributes.Panel.Hits.Where(h => h.Part == ReviewPanel.Part.Section).Select(h => h.Key).ToList();
        output.WriteLine(string.Join(", ", sections));
        Assert.Equal(["Model", "Model:Layers", "Model:Document", "Objects", "Objects:Geometry"], sections);

        // By object, from the switch in the Objects header: view state, no new diff, Changes the same.
        var byObject = attributes.Panel.Hits.Single(h => h.Part == ReviewPanel.Part.Grouping && h.Index == (int)ObjectGrouping.ByObject);
        attributes.RespondToMouseDown(canvas, At(byObject.Rect));
        attributes.Release();
        Assert.Equal(ObjectGrouping.ByObject, diff.State.Grouping);
        Gh.Solve(d.Doc);
        Assert.Equal(matches, diff.MatchRuns);
        Assert.Equal(changes.Result.ChangeSets, d.Changes.Result.ChangeSets);

        // Collapse the Model section from its header.
        Paint(attributes, diff);
        attributes.RespondToMouseDown(canvas, At(attributes.Panel.Hits.First(h => h.Part == ReviewPanel.Part.Section && h.Key == "Model").Rect));
        attributes.Release();
        Assert.True(diff.State.IsCollapsed("Model"));
        Paint(attributes, diff);
        Assert.DoesNotContain(attributes.Panel.Hits, h => h.Key == "Model:Layers");

        // The dashed Unchanged chip toggles.
        var chip = attributes.Panel.Hits.Single(h => h.Part == ReviewPanel.Part.Unchanged);
        attributes.RespondToMouseDown(canvas, At(chip.Rect));
        attributes.Release();
        Assert.True(diff.State.ShowUnchanged);
    });

    [RhinoFact]
    public void GroupingAndTheUnchangedChipAreSavedAndOlderFormatsReadAsDefaults() => host.Run(() =>
    {
        Gh.Load();
        var diff = new ModelDiffComponent();
        diff.CreateAttributes();
        diff.SetGrouping(ObjectGrouping.ByObject);
        diff.ToggleUnchanged();
        diff.SetCompareWithOpenDoc(true);
        var chunk = new GH_LooseChunk("review");
        Assert.True(diff.Write(chunk));
        Assert.Equal(ModelDiffComponent.SavedVersion, chunk.FindChunk("DittoReview").GetInt32("Version"));
        var read = new GH_LooseChunk("review");
        read.Deserialize_Binary(chunk.Serialize_Binary());
        var copy = new ModelDiffComponent();
        copy.CreateAttributes();
        Assert.True(copy.Read(read));
        Assert.Equal(ObjectGrouping.ByObject, copy.State.Grouping);
        Assert.True(copy.State.ShowUnchanged);
        Assert.True(copy.CompareWithOpenDoc);
        Assert.Null(copy.State.Isolated);

        // Format 3 (0.3.0-beta.2): no grouping, no Unchanged chip. By change and off.
        var v3 = new GH_LooseChunk("v3");
        v3.SetInt32("Version", 3);
        v3.SetSingle("Width", 480);
        v3.SetSingle("Height", 560);
        v3.SetString("Hidden", "Events");
        var old = SavedState.Read(v3);
        Assert.Equal(ObjectGrouping.ByChange, old.Grouping);
        Assert.False(old.ShowUnchanged);
        Assert.Equal([RowFilter.Events], old.Hidden);
        var holder = new GH_LooseChunk("holder");
        Assert.True(copy.Write(holder));
        holder.RemoveChunk("DittoReview");
        var legacy = holder.CreateChunk("DittoReview");
        legacy.SetInt32("Version", 3);
        legacy.SetString("Hidden", "Events");
        Assert.True(copy.Read(holder));
        Assert.Equal(ObjectGrouping.ByChange, copy.State.Grouping);
        Assert.False(copy.State.ShowUnchanged);

        // Wrong types and unknown values: defaults, never a throw.
        var odd = new GH_LooseChunk("odd");
        odd.SetInt32("Grouping", 99);
        odd.SetString("Unchanged", "yes");
        Assert.Equal((ObjectGrouping.ByChange, false), (SavedState.Read(odd).Grouping, SavedState.Read(odd).ShowUnchanged));
        var typed = new GH_LooseChunk("typed");
        typed.SetString("Grouping", "ByObject");
        Assert.Equal(ObjectGrouping.ByChange, SavedState.Read(typed).Grouping);

        // Write Model keeps its grouping too.
        var write = new WriteModelComponent();
        write.CreateAttributes();
        write.SetGrouping(ObjectGrouping.ByObject);
        var w = new GH_LooseChunk("write");
        Assert.True(write.Write(w));
        var again = new WriteModelComponent();
        again.CreateAttributes();
        Assert.True(again.Read(w));
        Assert.Equal(ObjectGrouping.ByObject, again.State.Grouping);
    });

    // ---- Review round 1. ----

    /// <summary>A door block of two members (frame and leaf) placed once; B moves the door.</summary>
    private static FixturePair Door(string name) => FixturePair.Create(name, a =>
    {
        Model.Setup(a);
        int doors = Model.Layer(a, "Doors");
        var frame = new PolylineCurve([new Point3d(0, 0, 0), new Point3d(0, 0, 2100), new Point3d(900, 0, 2100), new Point3d(900, 0, 0)]);
        var leaf = new LineCurve(new Point3d(50, 0, 0), new Point3d(850, 0, 2050));
        int block = Model.Block(a, "Door", [frame, leaf], [new ObjectAttributes { LayerIndex = doors }, new ObjectAttributes { LayerIndex = doors }]);
        a.Objects.AddInstanceObject(block, Transform.Identity, Model.Attr(doors, "door", "D-01"));
    }, b => Model.Transform(b, "door", Transform.Translation(0, 300, 0)));

    [RhinoFact]
    public void EveryMemberOfABlockInstanceIsDrawnNotOnlyTheFirst() => host.Run(() =>
    {
        Gh.Load();
        var pair = Door("hierarchy-door");
        var d = ModelDiffPanelTests.Solve(pair.A, pair.B);
        using var doc = d.Doc;
        var door = d.Row("D-01");
        var id = door.Objects[0].B!.Value;

        // Drawn as a row: the frame and the leaf.
        Assert.Equal(2, d.Diff.CurrentScene.Items.Count(i => i.Item.Id == id));
        // Focused (bold, from the bold row's batch): still both, never once as bold and once again as a plain row.
        d.Diff.Focus(door);
        Gh.Solve(d.Doc);
        var items = d.Diff.CurrentScene.Items.Where(i => i.Item.Id == id).ToList();
        Assert.Equal(2, items.Count);
        Assert.All(items, i => Assert.True(i.Bold));
    });

    [RhinoFact]
    public void TheDrawingFollowsTheOutputUnitsOfTheDocumentItIsSolvedIn() => host.Run(() =>
    {
        Gh.Load();
        var pair = Pair("hierarchy-units");
        using var millimetres = global::Rhino.RhinoDoc.CreateHeadless(null);
        millimetres.ModelUnitSystem = global::Rhino.UnitSystem.Millimeters;
        using var metres = global::Rhino.RhinoDoc.CreateHeadless(null);
        metres.ModelUnitSystem = global::Rhino.UnitSystem.Meters;
        var active = global::Rhino.RhinoDoc.ActiveDoc;
        try
        {
            global::Rhino.RhinoDoc.ActiveDoc = millimetres;
            var d = ModelDiffPanelTests.Solve(pair.A, pair.B);
            using var doc = d.Doc;
            d.Diff.Focus(d.Row("W-01"));
            Gh.Solve(d.Doc);
            var run = d.Diff.Run;
            double inMillimetres = d.Diff.CurrentScene.Box.Max.X;

            // The same files solved again in a document in metres: the same result, drawn at the new scale.
            global::Rhino.RhinoDoc.ActiveDoc = metres;
            d.Diff.ExpireSolution(false);
            Gh.Solve(d.Doc);
            Assert.Same(run, d.Diff.Run);
            Assert.Equal(inMillimetres / 1000, d.Diff.CurrentScene.Box.Max.X, 6);
            Assert.Equal(inMillimetres / 1000, d.Diff.FocusItems.Select(i => i.Box.Max.X).Max(), 6);
        }
        finally { global::Rhino.RhinoDoc.ActiveDoc = active; }
    });

    [RhinoFact]
    public void AFocusedRowHiddenByAChipOrACollapseGetsNoOverlay() => host.Run(() =>
    {
        Gh.Load();
        var pair = Pair("hierarchy-hidden-focus");
        var d = ModelDiffPanelTests.Solve(pair.A, pair.B);
        using var doc = d.Doc;
        d.Diff.Focus(d.Row("W-01"));
        Gh.Solve(d.Doc);
        Assert.Contains(d.Diff.CurrentScene.Items, i => i.Bold);

        d.Diff.ToggleFilter(RowFilter.Modified);
        Gh.Solve(d.Doc);
        Assert.Same(d.Row("W-01"), d.Diff.State.Focused);
        Assert.DoesNotContain(d.Diff.CurrentScene.Items, i => i.Bold);
        Assert.Empty(d.Diff.CurrentScene.GhostLines);
        d.Diff.ToggleFilter(RowFilter.Modified);
        Gh.Solve(d.Doc);
        d.Diff.ToggleSection(PanelState.KeyOf(ReviewSection.Objects));
        Assert.DoesNotContain(d.Diff.CurrentScene.Items, i => i.Bold);
    });

    [RhinoFact]
    public void TheGroupingSwitchKeepsTheFocusOnTheSameObjectAndDoesntSolveWhenFocusIsTheSame() => host.Run(() =>
    {
        Gh.Load();
        var pair = Pair("hierarchy-grouping-focus");
        var d = ModelDiffPanelTests.Solve(pair.A, pair.B);
        using var doc = d.Doc;
        d.Diff.Focus(d.Row("W-01"));
        Gh.Solve(d.Doc);
        var focus = Assert.Single(d.Focus);

        d.Diff.SetGrouping(ObjectGrouping.ByObject);
        Assert.Equal("W-01", d.Diff.State.Focused!.Name);
        Assert.Equal(ObjectGrouping.ByObject, d.Diff.State.Grouping);
        // The same object, so the same Focus: the component didn't solve again (its output is the very same goo).
        Assert.Same(focus, Assert.Single(d.Focus));
    });

    // ---- Beside the other canvas plug-ins (DD, FF, GG) ----

    /// <summary>Answers HopperDraw's published query on a canvas, as its own window hook does.</summary>
    private sealed class DrawPeer : NativeWindow, IDisposable
    {
        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern int RegisterWindowMessage(string name);

        private readonly int query = RegisterWindowMessage("Hopper.Grasshopper.CanvasShortcut.DrawingActive.v1");
        public bool Drawing;

        public DrawPeer(Control canvas) => AssignHandle(canvas.Handle);

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == query && Drawing) m.Result = 1;
            else base.WndProc(ref m);
        }

        public void Dispose() => ReleaseHandle();
    }

    /// <summary>
    /// The armed panel takes only its own keys, and gives them up while HopperDraw has a tool active (between two points
    /// too, when Grasshopper reports no interaction) and when another plug-in already took the key (HopperGroup's Esc for
    /// a pending GG). D, F and G are never the panel's.
    /// </summary>
    [RhinoFact]
    public void AnArmedPanelLeavesKeysToADrawingToolAndToWhoeverTookThem() => host.Run(() =>
    {
        Gh.Load();
        var pair = Pair("hierarchy-peers");
        var d = ModelDiffPanelTests.Solve(pair.A, pair.B);
        using var doc = d.Doc;
        var attributes = (ReviewAttributes)d.Diff.Attributes;
        attributes.PerformLayout();
        Paint(attributes, d.Diff);
        var hit = attributes.Panel.Hits.First(h => h.Part == ReviewPanel.Part.Row && h.Row!.Name == "W-01");
        using var canvas = new GH_Canvas { Document = d.Doc };
        using var draw = new DrawPeer(canvas);
        attributes.RespondToMouseDown(canvas, At(hit.Rect));
        attributes.Release();
        d.Diff.Isolate(hit.Row);
        bool Press(Keys key, bool taken = false)
        {
            var e = new KeyEventArgs(key) { Handled = taken };
            Assert.Equal(1, RaiseCanvas(canvas, attributes, "KeyDown", e));
            return e.Handled;
        }

        foreach (var key in new[] { Keys.D, Keys.F, Keys.G, Keys.Control | Keys.F, Keys.Control | Keys.G, Keys.Control | Keys.Z, Keys.Delete })
            Assert.False(Press(key), $"{key} is not the panel's");

        draw.Drawing = true;
        Assert.False(Press(Keys.Z));
        Assert.False(Press(Keys.Escape));
        Assert.Same(hit.Row, d.Diff.State.Isolated);
        draw.Drawing = false;

        Press(Keys.Escape, taken: true);
        Assert.Same(hit.Row, d.Diff.State.Isolated);

        // Theirs again: nobody else wants them.
        Assert.True(Press(Keys.Z));
        Assert.True(Press(Keys.Escape));
        Assert.Null(d.Diff.State.Isolated);
        canvas.Document = null;
    });

    /// <summary>Another plug-in's card, drawn in the foreground as Conduit+'s are: says when Rhino draws it.</summary>
    private sealed class Card(string name, List<string> order) : global::Rhino.Display.DisplayConduit
    {
        protected override void DrawForeground(global::Rhino.Display.DrawEventArgs e) => order.Add(name);
    }

    /// <summary>
    /// Grasshopper's preview stage, which headless Grasshopper doesn't run. The scene is then marked changed, so that the
    /// wash builds it again when Rhino gets to it, which <see cref="ModelDiffComponent.ScenePreparation"/> reports.
    /// </summary>
    private sealed class PreviewStage(ModelDiffComponent diff) : global::Rhino.Display.DisplayConduit
    {
        protected override void PostDrawObjects(global::Rhino.Display.DrawEventArgs e)
        {
            Isolation.PreviewDrawn(diff, e.Viewport.Id);
            diff.State.ShowUnchanged = !diff.State.ShowUnchanged;
        }
    }

    /// <summary>
    /// In Rhino's own pipeline (a capture runs it headless, though it draws no pixels): the isolate wash goes under the
    /// cards other plug-ins show, those shown before the session's first isolation and those shown since.
    /// </summary>
    [RhinoFact]
    public void TheWashGoesUnderOtherPlugInsCardsWheneverTheyWereShown() => host.Run(() =>
    {
        Gh.Load();
        var pair = Pair("hierarchy-cards");
        WithOpenDocument(rhino =>
        {
            var view = rhino.Views.Add("Cards", global::Rhino.Display.DefinedViewportProjection.Top, new Rectangle(0, 0, 320, 240), true);
            var d = ModelDiffPanelTests.Solve(pair.A, pair.B);
            using var doc = d.Doc;
            var order = new List<string>();
            var preview = new PreviewStage(d.Diff) { Enabled = true };
            Card early = new("early", order) { Enabled = true }, late = new("late", order);
            try
            {
                d.Diff.Isolate(d.Row("W-01"));
                Gh.Solve(d.Doc);
                late.Enabled = true;
                d.Diff.Isolate(d.Row("L-01"));
                Gh.Solve(d.Doc);
                ModelDiffComponent.ScenePreparation = () => order.Add("wash");
                using var shot = global::Rhino.Display.ViewCapture.CaptureToBitmap(
                    new global::Rhino.Display.ViewCaptureSettings(view, new Size(320, 240), 72) { RasterMode = true });
                output.WriteLine(string.Join(", ", order));
                Assert.Contains("wash", order);
                Assert.Equal("wash", order[0]);
                Assert.All(order.Chunk(3), pass => Assert.Equal(["wash", "late", "early"], pass)); // a capture draws in passes
            }
            finally
            {
                ModelDiffComponent.ScenePreparation = null;
                preview.Enabled = early.Enabled = late.Enabled = false;
            }
        });
    });

    // ---- Review round 3: isolation is view state, the wash a pure function of it every frame. ----

    /// <summary>Runs <paramref name="test"/> with a headless Rhino document as the open one, the document results draw for.</summary>
    private static void WithOpenDocument(Action<global::Rhino.RhinoDoc> test)
    {
        var rhino = global::Rhino.RhinoDoc.CreateHeadless(null);
        var active = global::Rhino.RhinoDoc.ActiveDoc;
        global::Rhino.RhinoDoc.ActiveDoc = rhino;
        try { test(rhino); }
        finally
        {
            global::Rhino.RhinoDoc.ActiveDoc = active;
            rhino.Dispose();
        }
    }

    [RhinoFact]
    public void TheWashPaintsWhileItsConditionsHoldAndComesBackWhenTheyHoldAgain() => host.Run(() =>
    {
        Gh.Load();
        var pair = Pair("hierarchy-wash");
        WithOpenDocument(rhino =>
        {
            var d = ModelDiffPanelTests.Solve(pair.A, pair.B);
            using var doc = d.Doc;
            var diff = d.Diff;
            var wall = d.Row("W-01");
            diff.Isolate(wall);
            Gh.Solve(d.Doc);
            Assert.True(diff.State.Isolating);
            Assert.NotNull(Frame(diff, rhino));
            Assert.Same(wall, diff.View.Isolated);

            // Preview off: no wash, nothing cleared; on again: the wash is back.
            diff.Hidden = true;
            Assert.Null(Frame(diff, rhino));
            diff.Hidden = false;
            Assert.NotNull(Frame(diff, rhino));

            // ▲ onto Notes, a document change: still isolating, but nothing to wash, and no tag.
            while (diff.State.Focused!.Name != "Notes") diff.Move(-1);
            Gh.Solve(d.Doc);
            Assert.True(diff.State.Isolating);
            Assert.Null(Frame(diff, rhino));
            Assert.Null(diff.View.Isolated);
            // ▼ back onto a geometry row: the isolation follows the focus, and the wash is back.
            while (diff.State.Focused!.Section != ReviewSection.Objects) diff.Move(+1);
            Gh.Solve(d.Doc);
            Assert.NotNull(Frame(diff, rhino));

            // Only in the views of the scene's document, and only while it is alive: solved against another document,
            // the wash moves there; that one disposed, nowhere.
            var other = global::Rhino.RhinoDoc.CreateHeadless(null);
            global::Rhino.RhinoDoc.ActiveDoc = other;
            diff.ExpireSolution(false);
            Gh.Solve(d.Doc);
            Assert.Null(Frame(diff, rhino));
            Assert.NotNull(Frame(diff, other));
            other.Dispose();
            Assert.Null(Frame(diff, other));
            global::Rhino.RhinoDoc.ActiveDoc = rhino;
            diff.ExpireSolution(false);
            Gh.Solve(d.Doc);
            Assert.NotNull(Frame(diff, rhino));

            // Esc stops isolating.
            ((ReviewAttributes)diff.Attributes).Key(System.Windows.Forms.Keys.Escape);
            Assert.False(diff.State.Isolating);
            Assert.Null(Frame(diff, rhino));
        });
    });

    [RhinoFact]
    public void ANewIsolatorEndsTheOldOne() => host.Run(() =>
    {
        Gh.Load();
        var pair = Pair("hierarchy-one-isolation");
        WithOpenDocument(rhino =>
        {
            var first = ModelDiffPanelTests.Solve(pair.A, pair.B);
            var second = ModelDiffPanelTests.Solve(pair.A, pair.B);
            using var a = first.Doc;
            using var b = second.Doc;
            first.Diff.Isolate(first.Row("W-01"));
            Gh.Solve(first.Doc);
            Assert.NotNull(Frame(first.Diff, rhino));

            second.Diff.Isolate(second.Row("L-01"));
            Gh.Solve(second.Doc);
            Assert.Same(second.Diff, Isolation.Latest);
            Assert.NotNull(Frame(second.Diff, rhino));
            Assert.False(first.Diff.State.Isolating);
            Assert.Null(Frame(first.Diff, rhino));
            Assert.Null(first.Diff.View.Isolated);
        });
    });

    [RhinoFact]
    public void ASceneIsPublishedWithItsKeyOnlyOnceItIsBuilt() => host.Run(() =>
    {
        Gh.Load();
        var pair = Pair("hierarchy-scene-fault");
        var d = ModelDiffPanelTests.Solve(pair.A, pair.B);
        using var doc = d.Doc;
        var diff = d.Diff;
        // Warm the scene, then change the focus without solving: the next access must build a new scene.
        var warm = diff.CurrentScene;
        Assert.Empty(warm.Bold);
        diff.State.Focus(d.Row("W-01"));
        try
        {
            ModelDiffComponent.ScenePreparation = () => throw new InvalidOperationException("prepare");
            Assert.Throws<InvalidOperationException>(() => diff.CurrentScene);
            // The failed build published nothing: the old scene never comes back under the new key.
            Assert.Throws<InvalidOperationException>(() => diff.CurrentScene);
        }
        finally { ModelDiffComponent.ScenePreparation = null; }
        Assert.NotSame(warm, diff.CurrentScene);
        Assert.NotEmpty(diff.CurrentScene.Bold);

        // The conduit asks for its drawing through a guard: a failure paints nothing.
        Assert.Null(Isolation.Prepare(() => throw new InvalidOperationException("wash")));
    });

    [RhinoFact]
    public void CollapsingTheIsolatedChildStopsTheWashAndExpandingBringsItBack() => host.Run(() =>
    {
        Gh.Load();
        var pair = StatusPair("hierarchy-collapse");
        WithOpenDocument(rhino =>
        {
            var d = ModelDiffPanelTests.Solve(pair.A, pair.B, scope: "Doors");
            using var doc = d.Doc;
            var diff = d.Diff;
            var key = d.Row("User text · status");
            var door = key.Children.Single(c => !c.NeedsLook);
            diff.ToggleChildren(key);
            diff.Isolate(door);
            Gh.Solve(d.Doc);
            Assert.NotNull(Frame(diff, rhino));

            diff.ToggleSection("Objects:Attributes");
            Assert.True(diff.State.Isolating);
            Assert.Null(Frame(diff, rhino));
            diff.ToggleSection("Objects:Attributes");
            Assert.NotNull(Frame(diff, rhino));
        });
    });

    /// <summary>A door and a wall whose GUIDs swap between A and B (each matched by its stable key); status wip → issued.</summary>
    private static FixturePair Crossed(string name)
    {
        Guid g1 = Guid.Parse("11111111-1111-1111-1111-111111111111"), g2 = Guid.Parse("22222222-2222-2222-2222-222222222222");
        void Build(File3dm f, Guid door, Guid wall, string status)
        {
            Model.Setup(f);
            int doors = Model.Layer(f, "Doors");
            int walls = Model.Layer(f, "Walls");
            foreach (var (layer, truth, id, x) in new[] { (doors, "D-01", door, 0.0), (walls, "W-01", wall, 5000.0) })
            {
                var at = Model.Attr(layer, truth, truth);
                at.ObjectId = id;
                at.SetUserString(DiffSettings.DefaultStableKey, truth);
                at.SetUserString("status", status);
                f.Objects.AddBrep(Brep.CreateFromBox(new BoundingBox(new Point3d(x, 0, 0), new Point3d(x + 900, 100, 2100))), at);
            }
        }
        return FixturePair.CreateFromScratch(name, f => Build(f, g1, g2, "wip"), f => Build(f, g2, g1, "issued"));
    }

    [RhinoFact]
    public void WithGuidsCrossedBetweenAAndBAHiddenPairIsNeverDrawnNorZoomedTo() => host.Run(() =>
    {
        Gh.Load();
        var pair = Crossed("hierarchy-crossed");
        var d = ModelDiffPanelTests.Solve(pair.A, pair.B, scope: "Doors");
        using var doc = d.Doc;
        var diff = d.Diff;
        var key = d.Row("User text · status");
        Assert.Equal(2, key.Objects.Count);
        Assert.All(key.Objects, p => Assert.NotEqual(p.A, p.B)); // crossed
        diff.ToggleFilter(RowFilter.NeedsLook);
        diff.Focus(key);
        Gh.Solve(d.Doc);

        // Only the door is shown: one bold item, and Zoom's box is the door's (the wall sits 5 m away).
        var bold = Assert.Single(diff.CurrentScene.Bold);
        Assert.True(bold.Item.Box.Max.X < 1000 * MillimetresToDoc());
        Assert.True(diff.FocusItems.Select(i => i.Box.Max.X).Max() < 1000 * MillimetresToDoc());
        Assert.Single(d.Focus);
    });

    private static double MillimetresToDoc() => global::Rhino.RhinoDoc.ActiveDoc is { } doc
        ? global::Rhino.RhinoMath.UnitScale(global::Rhino.UnitSystem.Millimeters, doc.ModelUnitSystem) : 1;

    [RhinoFact]
    public void TheGroupingSwitchComparesWhatTheFocusShows() => host.Run(() =>
    {
        Gh.Load();
        var pair = StatusPair("hierarchy-grouping-shown");
        var d = ModelDiffPanelTests.Solve(pair.A, pair.B, scope: "Doors");
        using var doc = d.Doc;
        var diff = d.Diff;
        diff.ToggleFilter(RowFilter.NeedsLook);
        diff.Focus(d.Row("User text · status"));
        Gh.Solve(d.Doc);
        var focus = Assert.Single(d.Focus); // the door: the wall needs a look and is hidden

        // By object: the door's row. It shows the same object, so Focus is the same: no solve.
        diff.SetGrouping(ObjectGrouping.ByObject);
        Assert.Equal("D-01", diff.State.Focused!.Name);
        Assert.Same(focus, Assert.Single(d.Focus));
    });

    // ---- Review round 4: the wash paints only where Grasshopper drew the preview this frame. ----

    /// <summary>The preview args Grasshopper passes when it draws a component's preview in <see cref="View"/>.</summary>
    private sealed class FrameArgs(global::Rhino.Display.RhinoViewport viewport) : IGH_PreviewArgs
    {
        public GH_Document? Document => null;
        public global::Rhino.Display.RhinoViewport Viewport => viewport;
        public global::Rhino.Display.DisplayPipeline Display => null!;
        public int DefaultCurveThickness => 2;
        public System.Drawing.Color WireColour => System.Drawing.Color.Black;
        public System.Drawing.Color WireColour_Selected => System.Drawing.Color.Green;
        public global::Rhino.Display.DisplayMaterial ShadeMaterial => new();
        public global::Rhino.Display.DisplayMaterial ShadeMaterial_Selected => new();
        public MeshingParameters MeshingParameters => MeshingParameters.Default;
    }

    /// <summary>A viewport for the emulated frames (no Rhino view runs headless).</summary>
    private static readonly global::Rhino.Display.RhinoViewport View = new();

    /// <summary>
    /// One frame of <see cref="View"/>, as Rhino draws it: the conduit's PreDrawObjects, then Grasshopper's preview stage,
    /// which draws the component's wires unless Grasshopper doesn't preview it (headless Grasshopper runs no preview, so
    /// this stands in for GH_Document.PreviewDrawObjects: <paramref name="grasshopperDraws"/>, by default while the
    /// definition is enabled), then the conduit's DrawForeground, which asks for the wash.
    /// </summary>
    private static ModelDiffComponent.Scene? Frame(ModelDiffComponent diff, global::Rhino.RhinoDoc? doc, bool? grasshopperDraws = null)
    {
        Isolation.FrameStarted(View.Id);
        if (grasshopperDraws ?? diff.OnPingDocument()?.Enabled == true) diff.DrawViewportWires(new FrameArgs(View));
        return Isolation.For(doc, View.Id);
    }

    [RhinoFact]
    public void TheWashPaintsOnlyInAViewportWhereGrasshopperDrewThePreviewThisFrame() => host.Run(() =>
    {
        Gh.Load();
        var pair = Pair("hierarchy-drawn-flag");
        WithOpenDocument(rhino =>
        {
            var d = ModelDiffPanelTests.Solve(pair.A, pair.B);
            using var doc = d.Doc;
            var diff = d.Diff;
            diff.Isolate(d.Row("W-01"));
            Gh.Solve(d.Doc);
            Assert.NotNull(Frame(diff, rhino));

            // A frame where Grasshopper didn't draw it: no wash. The flag is per frame: the next drawn frame has it again.
            Assert.Null(Frame(diff, rhino, grasshopperDraws: false));
            Assert.NotNull(Frame(diff, rhino));
            // Drawn in one viewport only: another viewport gets no wash.
            Assert.False(Isolation.Previewed(Guid.NewGuid()));

            // The definition disabled: Grasshopper draws no preview, so no wash; enabled again, the wash is back.
            d.Doc.Enabled = false;
            Assert.Null(Frame(diff, rhino));
            d.Doc.Enabled = true;
            Assert.NotNull(Frame(diff, rhino));

            // The component hidden: its wires aren't drawn, so no wash, even if asked.
            diff.Hidden = true;
            Assert.Null(Frame(diff, rhino, grasshopperDraws: true));
            diff.Hidden = false;
            Assert.NotNull(Frame(diff, rhino));
        });
    });

    [RhinoFact]
    public void CollapsingTheParentOfTheIsolatedChildByItsTwistyStopsTheWashAndExpandingBringsItBack() => host.Run(() =>
    {
        Gh.Load();
        var pair = StatusPair("hierarchy-twisty");
        WithOpenDocument(rhino =>
        {
            var d = ModelDiffPanelTests.Solve(pair.A, pair.B, scope: "Doors");
            using var doc = d.Doc;
            var diff = d.Diff;
            var key = d.Row("User text · status");
            var door = key.Children.Single(c => !c.NeedsLook);
            var attributes = (ReviewAttributes)diff.Attributes;
            attributes.PerformLayout();
            using var canvas = new GH_Canvas();
            void ClickTwisty()
            {
                Paint(attributes, diff);
                var twisty = attributes.Panel.Hits.Single(h => h.Part == ReviewPanel.Part.Twisty && ReferenceEquals(h.Row, key));
                Assert.Equal(GH_ObjectResponse.Handled, attributes.RespondToMouseDown(canvas, At(twisty.Rect)));
                attributes.Release();
            }

            ClickTwisty();
            Assert.True(diff.State.IsExpanded(key));
            diff.Isolate(door);
            Gh.Solve(d.Doc);
            Assert.NotNull(Frame(diff, rhino));
            Assert.Same(door, diff.View.Isolated);

            // The key's twisty collapses it: the child isn't shown, so it isn't bold, there's no wash and no tag; the focus
            // and the isolation stay.
            ClickTwisty();
            Assert.False(diff.State.IsExpanded(key));
            Assert.Empty(diff.CurrentScene.Bold);
            Assert.Null(Frame(diff, rhino));
            Assert.Null(diff.View.Isolated);
            Assert.True(diff.State.Isolating);
            Assert.Same(door, diff.State.Focused);

            // Expanded again: the wash is back.
            ClickTwisty();
            Assert.NotNull(Frame(diff, rhino));
            Assert.Same(door, diff.View.Isolated);
        });
    });

    [RhinoFact]
    public void ADoubleClickOnAnotherRowWhileIsolatingIsolatesThatRow() => host.Run(() =>
    {
        Gh.Load();
        var pair = Pair("hierarchy-double-other");
        var d = ModelDiffPanelTests.Solve(pair.A, pair.B);
        using var doc = d.Doc;
        var diff = d.Diff;
        var attributes = (ReviewAttributes)diff.Attributes;
        attributes.PerformLayout();
        using var canvas = new GH_Canvas();
        diff.Isolate(d.Row("W-01"));
        diff.ToggleSection(PanelState.KeyOf(ReviewSection.Model)); // the rows in view
        Gh.Solve(d.Doc);
        Paint(attributes, diff);
        var line = attributes.Panel.Hits.First(h => h.Part == ReviewPanel.Part.Row && h.Row!.Name == "L-01");

        // The gesture's first press moves the focus to L-01; the double-click then isolates L-01, not exit.
        attributes.RespondToMouseDown(canvas, At(line.Rect));
        attributes.Release();
        Assert.Same(line.Row, diff.State.Focused);
        attributes.RespondToMouseDown(canvas, Second(line.Rect));
        attributes.RespondToMouseDoubleClick(canvas, At(line.Rect));
        attributes.Release();
        Assert.True(diff.State.Isolating);
        Assert.Same(line.Row, diff.State.Isolated);
    });

    // ---- Review round 5: a double-click completes against its first press's row. ----

    [RhinoFact]
    public void ADoubleClickCompletesOnItsFirstPressRowAfterARepaint() => host.Run(() =>
    {
        Gh.Load();
        var pair = Pair("hierarchy-double-repaint");
        var d = ModelDiffPanelTests.Solve(pair.A, pair.B);
        using var doc = d.Doc;
        var diff = d.Diff;
        var attributes = (ReviewAttributes)diff.Attributes;
        attributes.PerformLayout();
        using var canvas = new GH_Canvas();
        diff.ToggleSection(PanelState.KeyOf(ReviewSection.Model)); // the rows in view
        diff.Focus(d.Row("W-01"));
        Gh.Solve(d.Doc);
        Paint(attributes, diff);
        var line = attributes.Panel.Hits.First(h => h.Part == ReviewPanel.Part.Row && h.Row!.Name == "L-01");
        var at = new PointF(line.Rect.X + line.Rect.Width / 2, line.Rect.Y + line.Rect.Height / 2);

        attributes.RespondToMouseDown(canvas, Press(at, 1));
        attributes.Release();
        Assert.Same(line.Row, diff.State.Focused);
        // The first press moved W-01's card away, and a repaint before the second press moves the rows under the pointer.
        Gh.Solve(d.Doc);
        Paint(attributes, diff);
        Assert.NotEqual(line.Rect, attributes.Panel.Hits.First(h => h.Part == ReviewPanel.Part.Row && h.Row!.Name == "L-01").Rect);
        // Handling may take longer than the double-click time: Windows has already called it a double-click (Clicks 2).
        System.Threading.Thread.Sleep(System.Windows.Forms.SystemInformation.DoubleClickTime + 100);
        // The second press is consumed, and the double-click isolates the row the first press landed on.
        Assert.Equal(GH_ObjectResponse.Handled, attributes.RespondToMouseDown(canvas, Press(at, 2)));
        Assert.Same(line.Row, diff.State.Focused);
        Assert.Equal(GH_ObjectResponse.Handled, attributes.RespondToMouseDoubleClick(canvas, Press(at, 2)));
        attributes.Release();
        Assert.Same(line.Row, diff.State.Isolated);
    });

    [RhinoFact]
    public void AnEarlierSingleClickDoesNotLeakIntoTheNextDoubleClick() => host.Run(() =>
    {
        Gh.Load();
        var pair = Pair("hierarchy-double-stale");
        var d = ModelDiffPanelTests.Solve(pair.A, pair.B);
        using var doc = d.Doc;
        var diff = d.Diff;
        var attributes = (ReviewAttributes)diff.Attributes;
        attributes.PerformLayout();
        using var canvas = new GH_Canvas();
        diff.Isolate(d.Row("W-01"));
        diff.ToggleSection(PanelState.KeyOf(ReviewSection.Model));
        Gh.Solve(d.Doc);
        Paint(attributes, diff);
        var line = attributes.Panel.Hits.First(h => h.Part == ReviewPanel.Part.Row && h.Row!.Name == "L-01");

        // A single click on L-01: the focus, and the isolation with it, move there.
        attributes.RespondToMouseDown(canvas, At(line.Rect));
        attributes.Release();
        Assert.Same(line.Row, diff.State.Isolated);
        Gh.Solve(d.Doc);
        Paint(attributes, diff);
        line = attributes.Panel.Hits.First(h => h.Part == ReviewPanel.Part.Row && h.Row!.Name == "L-01");

        // Straight after, a double-click on L-01 at another spot: L-01 was focused and isolated when this gesture began,
        // so it exits (the earlier click's W-01 record must not carry over).
        var spot = new PointF(line.Rect.X + 8, line.Rect.Y + 6);
        attributes.RespondToMouseDown(canvas, Press(spot, 1));
        attributes.Release();
        attributes.RespondToMouseDown(canvas, Press(spot, 2));
        attributes.RespondToMouseDoubleClick(canvas, Press(spot, 2));
        attributes.Release();
        Assert.False(diff.State.Isolating);
        Assert.Same(line.Row, diff.State.Focused);
    });

    // ---- Review round 6: only a first press arms a double-click, and only its own second press completes it. ----

    [RhinoFact]
    public void ADoubleClickThatNeverCameLeavesNothingForALaterOne() => host.Run(() =>
    {
        Gh.Load();
        var pair = Pair("hierarchy-double-cancelled");
        var d = ModelDiffPanelTests.Solve(pair.A, pair.B);
        using var doc = d.Doc;
        var diff = d.Diff;
        var attributes = (ReviewAttributes)diff.Attributes;
        attributes.PerformLayout();
        using var canvas = new GH_Canvas();
        diff.ToggleSection(PanelState.KeyOf(ReviewSection.Model));
        ReviewPanel.Hit RowHit(string name)
        {
            Gh.Solve(d.Doc);
            Paint(attributes, diff);
            return attributes.Panel.Hits.First(h => h.Part == ReviewPanel.Part.Row && h.Row!.Name == name);
        }

        // Both presses of a double-click on L-01, the second released off the canvas: no double-click callback comes,
        // only its release.
        var line = RowHit("L-01");
        attributes.RespondToMouseDown(canvas, At(line.Rect));
        attributes.Release();
        attributes.RespondToMouseDown(canvas, Second(line.Rect));
        attributes.Release();
        // Later, a double-click whose presses both went to a neighbouring component (the canvas sees their releases); only
        // its callback reaches the panel.
        attributes.Release();
        attributes.Release();
        attributes.RespondToMouseDoubleClick(canvas, Second(RowHit("L-01").Rect));
        Assert.False(diff.State.Isolating);

        // A single click on L-01; later, a double-click begun on a neighbouring component that overlaps L-01, whose second
        // press lands on L-01 where the click was.
        line = RowHit("L-01");
        attributes.RespondToMouseDown(canvas, At(line.Rect));
        attributes.Release();
        attributes.Release(); // the neighbour's first press, released
        attributes.RespondToMouseDown(canvas, Second(line.Rect));
        attributes.RespondToMouseDoubleClick(canvas, Second(line.Rect));
        attributes.Release();
        Assert.False(diff.State.Isolating);

        // A real double-click on L-01 still isolates it, even released a few pixels from where it was pressed.
        line = RowHit("L-01");
        attributes.RespondToMouseDown(canvas, At(line.Rect));
        attributes.Release();
        attributes.RespondToMouseDown(canvas, Second(line.Rect));
        var moved = new PointF(line.Rect.X + line.Rect.Width / 2 + 3, line.Rect.Y + line.Rect.Height / 2);
        Assert.Equal(GH_ObjectResponse.Handled, attributes.RespondToMouseDoubleClick(canvas, Press(moved, 2)));
        attributes.Release();
        Assert.Same(line.Row, diff.State.Isolated);
    });

    // ---- Review round 9: the canvas's real events, a lost capture, the left button only, and removal. ----

    [RhinoFact]
    public void TheGestureFollowsTheCanvassOwnEvents() => host.Run(() =>
    {
        Gh.Load();
        var pair = Pair("hierarchy-double-wired");
        var d = ModelDiffPanelTests.Solve(pair.A, pair.B);
        using var doc = d.Doc;
        var diff = d.Diff;
        var attributes = (ReviewAttributes)diff.Attributes;
        attributes.PerformLayout();
        using var canvas = new GH_Canvas { Document = diff.OnPingDocument() };
        diff.ToggleSection(PanelState.KeyOf(ReviewSection.Model));
        ReviewPanel.Hit RowHit(string name)
        {
            Gh.Solve(d.Doc);
            Paint(attributes, diff);
            return attributes.Panel.Hits.First(h => h.Part == ReviewPanel.Part.Row && h.Row!.Name == name);
        }
        {
            // A real pair: press, the canvas's release, the second press, the callback, the release.
            var line = RowHit("L-01");
            attributes.RespondToMouseDown(canvas, At(line.Rect));
            LeftUp(canvas, attributes);
            attributes.RespondToMouseDown(canvas, Second(line.Rect));
            Assert.Equal(GH_ObjectResponse.Handled, attributes.RespondToMouseDoubleClick(canvas, Second(line.Rect)));
            LeftUp(canvas, attributes);
            Assert.Same(line.Row, diff.State.Isolated);
            diff.Isolate(null);

            // A press on L-01 whose capture is cancelled (WM_CANCELMODE) before the canvas sees its release, which happens
            // off the canvas unseen; then a double-click begun on a neighbour (its first release seen), its second press on
            // W-01.
            line = RowHit("L-01");
            attributes.RespondToMouseDown(canvas, At(line.Rect));
            Assert.Equal(1, RaiseCanvas(canvas, attributes, "MouseCaptureChanged", EventArgs.Empty));
            LeftUp(canvas, attributes);
            var wall = RowHit("W-01");
            attributes.RespondToMouseDown(canvas, Second(wall.Rect));
            attributes.RespondToMouseDoubleClick(canvas, Second(wall.Rect));
            LeftUp(canvas, attributes);
            Assert.False(diff.State.Isolating);

            // The same for the second press: its capture cancelled before any callback; a later lone callback does nothing.
            line = RowHit("L-01");
            attributes.RespondToMouseDown(canvas, At(line.Rect));
            LeftUp(canvas, attributes);
            RaiseCanvas(canvas, attributes, "MouseCaptureChanged", EventArgs.Empty);
            attributes.RespondToMouseDown(canvas, Second(line.Rect));
            RaiseCanvas(canvas, attributes, "MouseCaptureChanged", EventArgs.Empty);
            attributes.RespondToMouseDoubleClick(canvas, Second(line.Rect));
            Assert.False(diff.State.Isolating);

            // An ordinary pair in WinForms order: each release is MouseUp then the capture change, and the second release
            // raises the double-click first. It completes.
            line = RowHit("L-01");
            attributes.RespondToMouseDown(canvas, At(line.Rect));
            LeftUp(canvas, attributes);
            RaiseCanvas(canvas, attributes, "MouseCaptureChanged", EventArgs.Empty);
            attributes.RespondToMouseDown(canvas, Second(line.Rect));
            attributes.RespondToMouseDoubleClick(canvas, Second(line.Rect));
            LeftUp(canvas, attributes);
            RaiseCanvas(canvas, attributes, "MouseCaptureChanged", EventArgs.Empty);
            Assert.Same(line.Row, diff.State.Isolated);
            diff.Isolate(null);

            // A right press and release in time raise a right double-click: it doesn't complete a pending left one.
            line = RowHit("L-01");
            attributes.RespondToMouseDown(canvas, At(line.Rect));
            LeftUp(canvas, attributes);
            attributes.RespondToMouseDown(canvas, Second(line.Rect));
            var centre = new PointF(line.Rect.X + line.Rect.Width / 2, line.Rect.Y + line.Rect.Height / 2);
            attributes.RespondToMouseDoubleClick(canvas, new GH_CanvasMouseEvent(System.Drawing.Point.Round(centre), centre, MouseButtons.Right, 2, 0));
            Assert.False(diff.State.Isolating);
        }

        // A single click on L-01, then the canvas shows another definition and comes back, with no input between: the
        // panel stopped listening when it switched, so the double-click's second press arms nothing.
        var other = new GH_Document();
        var line2 = RowHit("L-01");
        attributes.RespondToMouseDown(canvas, At(line2.Rect));
        LeftUp(canvas, attributes);
        canvas.Document = other;
        Assert.False(attributes.Armed);
        canvas.Document = diff.OnPingDocument();
        attributes.RespondToMouseDown(canvas, Second(line2.Rect));
        attributes.RespondToMouseDoubleClick(canvas, Second(line2.Rect));
        Assert.False(diff.State.Isolating);
        // A click arms it again.
        attributes.RespondToMouseDown(canvas, At(RowHit("L-01").Rect));
        Assert.True(attributes.Armed);

        // A switch made inside another (a definition's solution end switching back): both events arrive with the canvas
        // already back on this definition. The event's new document decides, so the gesture still goes.
        attributes.Release();
        Assert.True(attributes.Armed);
        attributes.CanvasShows(other);
        Assert.False(attributes.Armed);
        attributes.CanvasShows(diff.OnPingDocument());
        attributes.RespondToMouseDown(canvas, Second(RowHit("L-01").Rect));
        attributes.RespondToMouseDoubleClick(canvas, Second(RowHit("L-01").Rect));
        Assert.False(diff.State.Isolating);
        attributes.RespondToMouseDown(canvas, At(RowHit("L-01").Rect));

        // Removed from its definition, the panel stops listening to the canvas.
        Assert.True(attributes.Armed);
        diff.OnPingDocument()!.RemoveObject(diff, false);
        Assert.False(attributes.Armed);
        Assert.Equal(0, RaiseCanvas(canvas, attributes, "MouseUp", new MouseEventArgs(MouseButtons.Left, 1, 0, 0, 0)));
    });

    [RhinoFact]
    public void ADoubleClickBegunOnATwistyDoesNotIsolateItsRow() => host.Run(() =>
    {
        Gh.Load();
        var pair = StatusPair("hierarchy-double-twisty");
        var d = ModelDiffPanelTests.Solve(pair.A, pair.B, scope: "Doors");
        using var doc = d.Doc;
        var diff = d.Diff;
        var key = d.Row("User text · status");
        var attributes = (ReviewAttributes)diff.Attributes;
        attributes.PerformLayout();
        using var canvas = new GH_Canvas();
        Paint(attributes, diff);
        var twisty = attributes.Panel.Hits.Single(h => h.Part == ReviewPanel.Part.Twisty && ReferenceEquals(h.Row, key));

        // The first press expands the key; after a repaint the second press lands on the key's row beside the twisty.
        attributes.RespondToMouseDown(canvas, At(twisty.Rect));
        attributes.Release();
        Assert.True(diff.State.IsExpanded(key));
        Paint(attributes, diff);
        var row = attributes.Panel.Hits.First(h => h.Part == ReviewPanel.Part.Row && ReferenceEquals(h.Row, key));
        attributes.RespondToMouseDown(canvas, Second(row.Rect));
        attributes.RespondToMouseDoubleClick(canvas, Second(row.Rect));
        attributes.Release();
        Assert.False(diff.State.Isolating);
    });

    // ---- Review round 2: one source of truth for what a row shows. ----

    /// <summary>A door and a wall go from status wip to issued; with Scope Doors, the wall's needs a look.</summary>
    private static FixturePair StatusPair(string name) => FixturePair.Create(name, a =>
    {
        Model.Setup(a);
        int doors = Model.Layer(a, "Doors");
        int walls = Model.Layer(a, "Walls");
        foreach (var (layer, truth, x) in new[] { (doors, "D-01", 0.0), (walls, "W-01", 2000.0) })
        {
            var at = Model.Attr(layer, truth, truth);
            at.SetUserString("status", "wip");
            a.Objects.AddBrep(Brep.CreateFromBox(new BoundingBox(new Point3d(x, 0, 0), new Point3d(x + 900, 100, 2100))), at);
        }
    }, b =>
    {
        foreach (var truth in new[] { "D-01", "W-01" }) Model.Find(b, truth).Attributes.SetUserString("status", "issued");
    });

    [RhinoFact]
    public void ARowsHiddenObjectsAreNeitherLaidOutNorClickedNorIsolatedNorDrawn() => host.Run(() =>
    {
        Gh.Load();
        var pair = StatusPair("hierarchy-shown");
        var d = ModelDiffPanelTests.Solve(pair.A, pair.B, scope: "Doors");
        using var doc = d.Doc;
        var diff = d.Diff;
        var key = d.Row("User text · status");
        var wall = key.Children.Single(c => c.NeedsLook);
        var door = key.Children.Single(c => !c.NeedsLook);
        Guid wallId = wall.Objects[0].B!.Value, doorId = door.Objects[0].B!.Value;
        diff.ToggleChildren(key);
        diff.ToggleFilter(RowFilter.NeedsLook);
        Gh.Solve(d.Doc);

        // (a) The flagged wall child isn't laid out, so it has no hit region, and it can't be isolated.
        var attributes = (ReviewAttributes)diff.Attributes;
        attributes.PerformLayout();
        Paint(attributes, diff);
        var rows = attributes.Panel.Hits.Where(h => h.Part == ReviewPanel.Part.Row).Select(h => h.Row).ToList();
        Assert.Contains(door, rows);
        Assert.DoesNotContain(wall, rows);
        diff.Isolate(wall);
        Assert.Null(diff.State.Isolated);
        Assert.False(diff.State.Isolating);

        // (b) The key focused: bold is the door only; the wall is neither bold nor drawn, and Focus is the door.
        diff.Focus(key);
        Gh.Solve(d.Doc);
        var scene = diff.CurrentScene;
        Assert.Contains(scene.Bold, i => i.Item.Id == doorId);
        Assert.DoesNotContain(scene.Items, i => i.Item.Id == wallId);
        Assert.Single(d.Focus);
        // Isolated: the same door only.
        diff.Isolate(key);
        Gh.Solve(d.Doc);
        Assert.DoesNotContain(diff.CurrentScene.Bold, i => i.Item.Id == wallId);
        diff.Isolate(null);
    });
}
