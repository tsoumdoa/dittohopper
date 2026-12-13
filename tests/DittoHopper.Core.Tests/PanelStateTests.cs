using Xunit;

namespace DittoHopper.Core.Tests;

/// <summary>Model Diff's panel state: chips, focus, tab and the verdict, without Rhino.</summary>
public class PanelStateTests
{
    private static readonly DiffSettings Scoped = new() { ScopeGlob = "Facade::*" };

    /// <summary>ReviewModelTests' revision of the mock: six rows; two need a look (Grid-C, C-08), one is a table event.</summary>
    private static Review Build(DiffSettings? settings = null, string? gate = null, double nudge = 0.05, bool removePanel = true)
    {
        var (a, b) = ReviewModelTests.Revision(nudge, removePanel);
        var (ma, mb) = (a.Build(), b.Build());
        return Review.Build(new DiffIndex(ModelDiff.Diff(ma, mb, settings ?? Scoped), ma, mb), gate is null ? null : [gate]);
    }

    private static ReviewRow Row(PanelState c, string name) => c.Review!.Rows.Single(r => r.Name == name);

    [Fact]
    public void PassIsTheGateWhileCurrentNeverWhenStaleAndNothingWithoutAGate()
    {
        var c = new PanelState();
        Assert.Null(c.Verdict(false).Pass);
        Assert.Equal("No result", c.Verdict(false).Text);
        c.Attach(Build(gate: "Structure::Slabs"));

        var v = c.Verdict(false);
        Assert.Equal(VerdictTone.Pass, v.Tone);
        Assert.Equal("PASS", v.Badge);
        Assert.StartsWith("Gate Structure::Slabs: Nothing on Structure::Slabs changed", v.Text);
        Assert.True(v.Pass);
        Assert.Equal("2 need a look", v.Note);

        // Stale: never a PASS, and Pass is False.
        var stale = c.Verdict(true);
        Assert.Equal(VerdictTone.Stale, stale.Tone);
        Assert.Equal("STALE", stale.Badge);
        Assert.Equal(PanelState.StaleText, stale.Text);
        Assert.False(stale.Pass);

        // A failing gate.
        c.Attach(Build(gate: "Structure::*"));
        var fail = c.Verdict(false);
        Assert.Equal(VerdictTone.Fail, fail.Tone);
        Assert.StartsWith("Gate Structure::*: 1 object on Structure::Columns: moved 0.05 mm in X", fail.Text);
        Assert.False(fail.Pass);

        // No gate: NO GATE, and no Pass, stale or not.
        c.Attach(Build());
        Assert.Equal(VerdictTone.NoGate, c.Verdict(false).Tone);
        Assert.Equal("NO GATE", c.Verdict(false).Badge);
        Assert.Null(c.Verdict(false).Pass);
        Assert.Equal(VerdictTone.Stale, c.Verdict(true).Tone);
        Assert.Null(c.Verdict(true).Pass);
    }

    [Fact]
    public void ChipsHideRowsAndChangesIsTheVisibleRows()
    {
        var c = new PanelState();
        c.Attach(Build());
        Assert.Equal(2, c.Count(RowFilter.NeedsLook));
        Assert.Equal(1, c.Count(RowFilter.Events));
        Assert.Equal(1, c.Count(RowFilter.Removed));
        Assert.Equal(c.Total, c.Count(RowFilter.Modified) + c.Count(RowFilter.Added) + c.Count(RowFilter.Removed) + c.Count(RowFilter.Events));
        Assert.Equal("6 changes · 2 need a look", c.Counts);
        Assert.Equal(c.Review!.Rows, c.Visible);

        c.ToggleFilter(RowFilter.NeedsLook);
        Assert.True(c.IsHidden(RowFilter.NeedsLook));
        Assert.DoesNotContain(c.Visible, r => r.NeedsLook);
        c.ToggleFilter(RowFilter.Modified);
        Assert.DoesNotContain(c.Visible, r => r.Status == ReviewStatus.Modified);
        Assert.Equal(["Added", "Event", "Removed"], c.Visible.Select(r => r.Status.ToString()).Order());
        c.ToggleFilter(RowFilter.NeedsLook);
        Assert.False(c.IsHidden(RowFilter.NeedsLook));
    }

    [Fact]
    public void TheNeedsALookNoteCountsAndIsEmptyWhenNothingNeedsOne()
    {
        var c = new PanelState();
        c.Attach(Build(new DiffSettings { ScopeGlobs = ["*"] }, nudge: 0));
        Assert.Equal(c.Count(RowFilter.NeedsLook) switch { 0 => "", 1 => "1 needs a look", int n => $"{n} need a look" }, c.NeedsLookText);
        Assert.Equal(c.NeedsLookText, c.Verdict(false).Note);
        Assert.Equal(Describe.Plural(c.Total, "change") + (c.NeedsLookText.Length > 0 ? " · " + c.NeedsLookText : ""), c.Counts);
    }

    [Fact]
    public void PreviousAndNextWalkTheVisibleRowsAndTheFocusSurvivesANewScope()
    {
        var c = new PanelState();
        c.Attach(Build());
        var rows = c.Review!.Rows;
        Assert.Null(c.Focused);
        Assert.Same(rows[0], c.Move(+1));
        Assert.Same(rows[1], c.Move(+1));
        Assert.Same(rows[0], c.Move(-1));
        Assert.Same(rows[0], c.Move(-1)); // stays at the top

        c.Focus(rows[^1]);
        Assert.Same(rows[^1], c.Move(+1));

        // The focus survives a solve of the same change.
        c.Attach(Build());
        Assert.Equal(rows[^1].Name, c.Focused!.Name);

        // And a scope that regroups the row: its identity has no flags or groups.
        c.Focus(Row(c, "Grid-C"));
        c.Attach(Build(new DiffSettings { ScopeGlobs = ["Facade::*", "Grid", "Default"] }));
        Assert.DoesNotContain("Outside scope", c.Focused!.Flags);
        Assert.Equal("Grid-C", c.Focused.Name);

        // Hidden by a chip, the focus stays; ▲ moves to the nearest visible row before it.
        c.Focus(Row(c, "FP-S04b"));
        int at = c.Review.Rows.ToList().IndexOf(c.Focused!);
        c.ToggleFilter(RowFilter.Modified);
        Assert.NotNull(c.Focused);
        var before = c.Move(-1)!;
        Assert.True(c.IsVisible(before));
        Assert.True(c.Review.Rows.ToList().IndexOf(before) < at);

        // A row that is gone takes the focus with it.
        c.Focus(c.Review.Rows.Single(r => r.Status == ReviewStatus.Removed));
        c.Attach(Build(removePanel: false));
        Assert.Null(c.Focused);
    }

    [Fact]
    public void SavedStateRestoresIntoANewPanelState()
    {
        var c = new PanelState();
        c.Attach(Build());
        c.ToggleFilter(RowFilter.Added);
        c.Tab = ReviewTab.Unchanged;
        c.Focus(Row(c, "Grid-C"));

        var copy = new PanelState();
        copy.Restore(c.Hidden.ToList(), c.Tab, c.FocusKey);
        copy.Attach(Build());
        Assert.True(copy.IsHidden(RowFilter.Added));
        Assert.Equal(ReviewTab.Unchanged, copy.Tab);
        Assert.Equal("Grid-C", copy.Focused!.Name);
    }

    [Fact]
    public void AScopeOfSeveralPatternsMatchesAnyOfThemAndACommaIsPartOfAName()
    {
        // One pattern per item: a comma is a character of a layer name, never a separator.
        Assert.True(LayerGlob.IsMatch("Facade, East", "Facade, East"));
        Assert.False(LayerGlob.IsMatch("Facade, East", "Facade"));
        Assert.Equal(["Facade, East", "B::*"], new LayerPatterns(["Facade, East", " ", "B::*"]).Text);

        // Grid-C moved from Grid to Default: in scope only when both layers are.
        var settings = new DiffSettings { ScopeGlobs = ["Facade::*", "Grid", "Default"] };
        Assert.Equal("Facade::*, Grid, Default", settings.ScopeText);
        var review = Build(settings);
        Assert.DoesNotContain("Outside scope", review.Rows.Single(r => r.Name == "Grid-C").Flags);
        Assert.Contains("Outside scope", Build().Rows.Single(r => r.Name == "Grid-C").Flags);
        Assert.Equal("Facade::*, Grid, Default", review.Run.Result.Settings.ScopeText);
    }

    [Fact]
    public void EveryChangeToWhatIsShownMovesTheRevision()
    {
        var c = new PanelState();
        int r0 = c.Revision;
        c.Attach(Build());
        int r1 = c.Revision;
        c.ToggleFilter(RowFilter.Added);
        int r2 = c.Revision;
        c.Focus(c.Review!.Rows[1]);
        int r3 = c.Revision;
        c.Tab = ReviewTab.Unchanged;
        int r4 = c.Revision;
        c.Detach();
        Assert.True(r0 < r1 && r1 < r2 && r2 < r3 && r3 < r4 && r4 < c.Revision);
        Assert.Null(c.Review);
        Assert.NotNull(c.FocusKey); // kept for when the result comes back
    }

    [Fact]
    public void IdentityMatchesStableIdAcrossRowKinds()
    {
        var g1 = Guid.Parse("11111111-2222-3333-4444-555555555555");
        var g2 = Guid.Parse("66666666-7777-8888-9999-aaaaaaaaaaaa");
        var g3 = Guid.Parse("bbbbbbbb-cccc-dddd-eeee-ffffffffffff");
        var rows = new[]
        {
            new ReviewRow
            {
                Id = "1", Group = ReviewGroupKind.Attributes, Status = ReviewStatus.Modified,
                Name = "N1", Description = "D1", Badge = "id",
                Objects = [new ObjectPair(g1, g2)],
                Set = new ChangeSet { Id = "cs1", Kind = ChangeKind.Modified, Change = new PropertyChange(PropertyKind.Name, null, "a", "b"), Objects = [new ObjectPair(g1, g2)] },
            },
            new ReviewRow
            {
                Id = "2", Group = ReviewGroupKind.Attributes, Status = ReviewStatus.Modified,
                Name = "N2", Description = "D2", Badge = "id",
                Objects = [new ObjectPair(g1, g2), new ObjectPair(g3, null)],
                Set = new ChangeSet { Id = "cs2", Kind = ChangeKind.Modified, Change = new PropertyChange(PropertyKind.UserText, "status", "wip", "done"), Objects = [new ObjectPair(g1, g2), new ObjectPair(g3, null)] },
            },
            new ReviewRow
            {
                Id = "3", Group = ReviewGroupKind.Geometry, Status = ReviewStatus.Added,
                Name = "N3", Description = "D3", Badge = "—",
                Objects = [new ObjectPair(null, g2)],
                Set = new ChangeSet { Id = "cs3", Kind = ChangeKind.Added, Objects = [new ObjectPair(null, g2)] },
            },
            new ReviewRow
            {
                Id = "4", Group = ReviewGroupKind.Geometry, Status = ReviewStatus.Removed,
                Name = "N4", Description = "D4", Badge = "—",
                Objects = [new ObjectPair(g1, null), new ObjectPair(g2, null), new ObjectPair(g3, null)],
                Set = new ChangeSet { Id = "cs4", Kind = ChangeKind.Removed, Objects = [new ObjectPair(g1, null), new ObjectPair(g2, null), new ObjectPair(g3, null)] },
            },
            new ReviewRow
            {
                Id = "5", Group = ReviewGroupKind.Attributes, Status = ReviewStatus.Modified,
                Name = "N5", Description = "D5", Badge = "—", Objects = [], Set = null,
            },
        };
        foreach (var row in rows)
        {
            var s = row.Set;
            var expected = StableId.From("row", [
                s?.Kind.ToString(), s?.Change?.Property.ToString(), s?.Change?.Key,
                row.Objects.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
                .. row.Objects.SelectMany(p => new[] { p.A?.ToString("N"), p.B?.ToString("N") })
            ]);
            Assert.Equal(expected, PanelState.Identity(row));
        }
    }

    [Fact]
    public void CountsMatchBruteForceAcrossGroupingsAndTally()
    {
        var c = new PanelState();
        c.Attach(Build());
        void CheckCounts()
        {
            foreach (RowFilter f in Enum.GetValues<RowFilter>())
            {
                int expected = c.Review is null ? 0 : c.Review.RowsOf(c.Grouping).Count(r => f == RowFilter.NeedsLook ? r.NeedsLook : PanelState.KindOf(r) == f);
                Assert.Equal(expected, c.Count(f));
            }
        }
        CheckCounts();
        c.Grouping = ObjectGrouping.ByObject;
        CheckCounts();

        // Tally review with missing, doubled, extra, changed, and event rows.
        var w = new SnapshotBuilder();
        var sLayer = w.Layer("Structure");
        var fLayer = w.Layer("Facade");
        var objs = w.Many(sLayer, 4);
        w.Many(fLayer, 2);
        var p1 = w.Clone();
        p1.RemoveObject(objs[0]); // missing
        p1.Edit(objs[1], o => o with { Name = "changed-in-p1" }); // changed
        foreach (var id in p1.On(fLayer)) p1.RemoveObject(id);
        p1.RemoveLayer(fLayer);
        var p2 = w.Clone(0x2000);
        foreach (var id in p2.On(sLayer)) p2.RemoveObject(id);
        p2.RemoveLayer(sLayer);
        p2.Layers.Add(w.Layers.Single(l => l.Id == sLayer));
        p2.Objects.Add(w.Objects.Single(o => o.Id == objs[2])); // doubled
        p2.Object(fLayer); // extra
        p2.EditLayer(fLayer, l => l with { Name = "Facade-renamed" }); // table event
        var tally = Tally.Run(w.Build(), [new("p1", p1.Build()), new("p2", p2.Build())]);
        c.Attach(Review.Tally(tally, "whole"));
        CheckCounts();

        c.Detach();
        CheckCounts();

        c.Restore([RowFilter.Modified], ReviewTab.Changes, null, ObjectGrouping.ByObject);
        c.Attach(Build());
        CheckCounts();
    }

    [Fact]
    public void CardUnchangedIntersectionMatchesPerPairUnchangedOf()
    {
        var a = new SnapshotBuilder();
        var layer = a.Layer("Walls");
        var def = a.Block("Door");
        var c1 = a.Object(layer, o => o with { Name = "C1" });
        var c2 = a.Object(layer, o => o with { Name = "C2" });
        var c3 = a.Object(layer, o => o with { Name = "C3" });
        var inst1 = a.Instance(layer, def, Xform.Identity);
        var removed = a.Object(layer, o => o with { Name = "Removed" });
        var b = a.Clone();
        b.Edit(c1, o => o with { Name = "C1-new" });
        b.Edit(c2, o => o with { Color = new Sourced<int>(unchecked((int)0xFFFF0000), ValueSource.ByObject) });
        b.Edit(inst1, o => o with { InstanceXform = Xform.Translation(10, 0, 0) });
        b.RemoveObject(removed);

        var (ma, mb) = (a.Build(), b.Build());
        var review = Review.Build(new DiffIndex(ModelDiff.Diff(ma, mb), ma, mb));
        var p1 = new ObjectPair(c1, c1);
        var p2 = new ObjectPair(c2, c2);
        var p3 = new ObjectPair(c3, c3);
        var pi = new ObjectPair(inst1, inst1);
        var prem = new ObjectPair(removed, null);

        foreach (var objs in new ObjectPair[][] { [prem], [p1], [p1, p2], [p1, p2, p3], [pi], [p1, pi], [prem, p1] })
        {
            var row = new ReviewRow
            {
                Id = "test", Group = ReviewGroupKind.Attributes, Status = ReviewStatus.Modified,
                Name = "Test", Description = "Desc", Badge = "id", Objects = objs,
            };
            var matched = objs.Where(p => p.A is not null && p.B is not null).ToList();
            IReadOnlyList<string> expected = matched.Count == 0 ? [] : matched.Select(review.UnchangedOf).Aggregate((x, y) => [.. x.Intersect(y)]);
            Assert.Equal(expected, review.Card(row).Unchanged);
        }

        // Disabled toggles omit unchecked properties from Card.Unchanged identically to UnchangedOf.
        var disabledSettings = new DiffSettings { Toggles = new PropertyToggles { Color = false, Name = false } };
        var reviewDisabled = Review.Build(new DiffIndex(ModelDiff.Diff(ma, mb, disabledSettings), ma, mb));
        var rowDisabled = new ReviewRow
        {
            Id = "test-disabled", Group = ReviewGroupKind.Attributes, Status = ReviewStatus.Modified,
            Name = "Test", Description = "Desc", Badge = "id", Objects = [p1, pi],
        };
        IReadOnlyList<string> expectedDisabled = new[] { p1, pi }.Select(reviewDisabled.UnchangedOf).Aggregate((x, y) => [.. x.Intersect(y)]);
        Assert.Equal(expectedDisabled, reviewDisabled.Card(rowDisabled).Unchanged);
        Assert.DoesNotContain("color", reviewDisabled.Card(rowDisabled).Unchanged);
        Assert.DoesNotContain("name", reviewDisabled.Card(rowDisabled).Unchanged);

        // BlockContent change on nested block excludes both "block" and "shape" from unchanged properties.
        var (nba, nbb, _, outerInsts) = Fixtures.NestedBlock();
        var (nma, nmb) = (nba.Build(), nbb.Build());
        var nbReview = Review.Build(new DiffIndex(ModelDiff.Diff(nma, nmb), nma, nmb));
        var instPair = new ObjectPair(outerInsts[0], outerInsts[0]);
        var nbRow = new ReviewRow
        {
            Id = "test-block-content", Group = ReviewGroupKind.Blocks, Status = ReviewStatus.Modified,
            Name = "Block", Description = "Desc", Badge = "id", Objects = [instPair],
        };
        Assert.Equal(nbReview.UnchangedOf(instPair), nbReview.Card(nbRow).Unchanged);
        Assert.DoesNotContain("block", nbReview.Card(nbRow).Unchanged);
        Assert.DoesNotContain("shape", nbReview.Card(nbRow).Unchanged);
    }

    [Fact]
    public void LazyIndexingSupportsFocusMoveGroupingDetachContainsAndExpanded()
    {
        var a = new SnapshotBuilder();
        var layer = a.Layer("Walls");
        var id1 = a.Object(layer, o => o with { Name = "Obj1" });
        var id2 = a.Object(layer, o => o with { Name = "Obj2" });
        var b = a.Clone();
        b.Edit(id1, o => o with
        {
            Name = "Obj1-new",
            UserText = new Dictionary<string, string>(o.UserText) { ["tag"] = "A" },
        });
        b.Edit(id2, o => o with
        {
            Name = "Obj2-new",
            UserText = new Dictionary<string, string>(o.UserText) { ["tag"] = "B" },
        });
        var (ma, mb) = (a.Build(), b.Build());
        var review = Review.Build(new DiffIndex(ModelDiff.Diff(ma, mb), ma, mb));

        var state = new PanelState();
        state.Attach(review);
        Assert.Null(state.Focused);
        Assert.Null(state.FocusKey);

        var row0 = state.Shown[0];
        var orphan = new ReviewRow
        {
            Id = "orphan",
            Group = ReviewGroupKind.Attributes,
            Status = ReviewStatus.Modified,
            Name = "Orphan",
            Description = "None",
            Badge = "—",
            Objects = [],
        };
        Assert.True(state.Contains(row0));
        Assert.False(state.Contains(orphan));
        Assert.False(state.IsExpanded(row0));

        // Focus via Move(+1) -> focuses row0 without building full key index until FocusKey is asked.
        var moved = state.Move(+1);
        Assert.Same(row0, moved);
        Assert.Same(row0, state.Focused);
        Assert.NotNull(state.FocusKey);

        // Expand parent row with children.
        var parentWithKids = review.Rows.FirstOrDefault(r => r.Children.Count > 0);
        Assert.NotNull(parentWithKids);
        state.ToggleExpanded(parentWithKids);
        Assert.True(state.IsExpanded(parentWithKids));
        Assert.True(state.Contains(parentWithKids.Children[0]));

        // Grouping switch maps focus smoothly across ByChange / ByObject.
        state.Focus(row0);
        state.Grouping = ObjectGrouping.ByObject;
        Assert.NotNull(state.Focused);

        // Detach preserves key and restores Focused cleanly on re-Attach.
        string? savedKey = state.FocusKey;
        Assert.NotNull(savedKey);
        state.Detach();
        Assert.Null(state.Focused);
        Assert.Equal(savedKey, state.FocusKey);
        state.Attach(review);
        Assert.NotNull(state.Focused);
    }
}
