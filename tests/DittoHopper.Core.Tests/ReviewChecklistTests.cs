using Xunit;

namespace DittoHopper.Core.Tests;

/// <summary>The Review component's ticks, chips, focus and Ok verdict, without Rhino.</summary>
public class ReviewChecklistTests
{
    private static readonly DiffSettings Scoped = new() { ScopeGlob = "Facade::*" };

    /// <summary>ReviewModelTests' revision of the mock: six rows; two need a look (Grid-C, C-08), one is a table event.</summary>
    private static Review Build(DiffSettings? settings = null, string? gate = null, double nudge = 0.05, bool removePanel = true)
    {
        var (a, b) = ReviewModelTests.Revision(nudge, removePanel);
        var (ma, mb) = (a.Build(), b.Build());
        return Review.Build(new DiffIndex(ModelDiff.Diff(ma, mb, settings ?? Scoped), ma, mb), gate is null ? null : [gate]);
    }

    private static ReviewRow Row(ReviewChecklist c, string name) => c.Review!.Rows.Single(r => r.Name == name);

    [Fact]
    public void ATickSurvivesASolveOfTheSameChangeAndANewScope()
    {
        var c = new ReviewChecklist();
        c.Attach(Build());
        c.SetTicked(Row(c, "Grid-C"), true);
        c.SetTicked(c.Review!.Rows.Single(r => r.Status == ReviewStatus.Event), true);
        Assert.Equal(2, c.Ticked);

        // The same inputs solved again: new objects, the same rows.
        Assert.Equal(0, c.Attach(Build()));
        Assert.True(c.IsTicked(Row(c, "Grid-C")));
        Assert.Equal(2, c.Ticked);

        // A scope that takes Grid in: Grid-C's flags and group change, but not its change.
        Assert.Equal(0, c.Attach(Build(new DiffSettings { ScopeGlobs = ["Facade::*", "Grid", "Default"] })));
        var grid = Row(c, "Grid-C");
        Assert.DoesNotContain("Outside scope", grid.Flags);
        Assert.True(c.IsTicked(grid));
    }

    [Fact]
    public void ATickClearsWhenItsChangeBecomesADifferentOneAndDropsWhenTheRowIsGone()
    {
        var c = new ReviewChecklist();
        c.Attach(Build());
        foreach (var row in c.Review!.Rows) c.SetTicked(row, true);
        Assert.Equal(c.Total, c.Ticked);
        string nudgeKey = c.KeyOf(Row(c, "C-08"))!;

        // C-08 now moved 0.07 mm, not 0.05, and FP-N06 was not removed after all.
        int cleared = c.Attach(Build(nudge: 0.07, removePanel: false));
        Assert.True(cleared >= 2, $"{cleared} ticks cleared");
        var nudge = Row(c, "C-08");
        Assert.Equal(nudgeKey, c.KeyOf(nudge)); // the same row...
        Assert.False(c.IsTicked(nudge)); // ...with a different change: checked again
        Assert.DoesNotContain(c.Review!.Rows, r => r.Status == ReviewStatus.Removed);
        Assert.DoesNotContain(nudgeKey, c.Ticks.Keys);
        Assert.True(c.IsTicked(Row(c, "Grid-C")));
        Assert.Equal(c.Ticked, c.Ticks.Count); // no ticks are kept for rows that are gone
    }

    [Fact]
    public void OkNeedsThePassingGateEveryNeedsALookRowTickedAndAFreshReview()
    {
        var c = new ReviewChecklist();
        Assert.False(c.Verdict(false).Ok);
        c.Attach(Build(gate: "Structure::Slabs"));
        Assert.Equal(2, c.ToCheck);

        var v = c.Verdict(false);
        Assert.Equal(VerdictTone.Pass, v.Tone);
        Assert.Equal("PASS", v.Badge);
        Assert.StartsWith("Gate Structure::Slabs: Nothing on Structure::Slabs changed", v.Text);
        Assert.False(v.Ok);
        Assert.Equal("Ok = false · 2 to check", v.OkText);

        foreach (var row in c.Review!.Rows.Where(r => r.Group == ReviewGroupKind.NeedsLook)) c.SetTicked(row, true);
        Assert.True(c.Verdict(false).Ok);
        Assert.Equal("Ok = true", c.Verdict(false).OkText);

        // Stale: never a PASS, and never Ok.
        var stale = c.Verdict(true);
        Assert.Equal(VerdictTone.Stale, stale.Tone);
        Assert.Equal("STALE", stale.Badge);
        Assert.Equal(ReviewChecklist.StaleText, stale.Text);
        Assert.False(stale.Ok);
        Assert.Equal("Ok = false · stale", stale.OkText);

        // A failing gate: Ok is false however many rows are ticked.
        c.Attach(Build(gate: "Structure::*"));
        foreach (var row in c.Review!.Rows) c.SetTicked(row, true);
        var fail = c.Verdict(false);
        Assert.Equal(VerdictTone.Fail, fail.Tone);
        Assert.StartsWith("Gate Structure::*: 1 object on Structure::Columns: moved 0.05 mm in X", fail.Text);
        Assert.Equal("Ok = false · gate", fail.OkText);

        // No gate: the needs-a-look rows decide.
        c.Attach(Build());
        Assert.Equal(VerdictTone.NoGate, c.Verdict(false).Tone);
        Assert.True(c.Verdict(false).Ok);
        Assert.False(c.Verdict(true).Ok);
    }

    [Fact]
    public void ChipsHideRowsAndChangesFallsBackToTheVisibleRowsWhenNothingIsTicked()
    {
        var c = new ReviewChecklist();
        c.Attach(Build());
        Assert.Equal(2, c.Count(RowFilter.NeedsLook));
        Assert.Equal(1, c.Count(RowFilter.Events));
        Assert.Equal(1, c.Count(RowFilter.Removed));
        Assert.Equal(c.Total, c.Count(RowFilter.Modified) + c.Count(RowFilter.Added) + c.Count(RowFilter.Removed) + c.Count(RowFilter.Events));
        Assert.Equal("6 changes · 2 need a look", c.Counts);
        Assert.Equal(c.Review!.Rows, c.Picked);

        c.ToggleFilter(RowFilter.NeedsLook);
        Assert.True(c.IsHidden(RowFilter.NeedsLook));
        Assert.DoesNotContain(c.Visible, r => r.Group == ReviewGroupKind.NeedsLook);
        c.ToggleFilter(RowFilter.Modified);
        Assert.DoesNotContain(c.Visible, r => r.Status == ReviewStatus.Modified);
        Assert.Equal(c.Visible, c.Picked);
        Assert.Equal(["Added", "Event", "Removed"], c.Picked.Select(r => r.Status.ToString()).Order());

        // A tick is an explicit pick: it is passed on even when a chip hides it.
        c.SetTicked(Row(c, "Grid-C"), true);
        Assert.Equal(["Grid-C"], c.Picked.Select(r => r.Name));
        Assert.Equal("1 of 6 ticked", c.Progress);
        c.ToggleFilter(RowFilter.NeedsLook);
        Assert.False(c.IsHidden(RowFilter.NeedsLook));
    }

    [Fact]
    public void PreviousAndNextWalkTheVisibleRows()
    {
        var c = new ReviewChecklist();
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

        // Hidden by a chip, the focus stays; ▲ moves to the nearest visible row before it.
        c.Focus(c.Review!.Rows.First(r => r.Status == ReviewStatus.Event));
        int at = c.Review.Rows.ToList().IndexOf(c.Focused!);
        c.ToggleFilter(RowFilter.Events);
        Assert.NotNull(c.Focused);
        var before = c.Move(-1)!;
        Assert.True(c.IsVisible(before));
        Assert.True(c.Review.Rows.ToList().IndexOf(before) < at);
    }

    [Fact]
    public void SavedStateRestoresIntoANewChecklist()
    {
        var c = new ReviewChecklist();
        c.Attach(Build());
        c.SetTicked(Row(c, "C-08"), true);
        c.ToggleFilter(RowFilter.Added);
        c.Tab = ReviewTab.Unchanged;
        c.Focus(Row(c, "Grid-C"));

        var copy = new ReviewChecklist();
        copy.Restore(c.Ticks.ToList(), c.Hidden.ToList(), c.Tab, c.FocusKey);
        copy.Attach(Build());
        Assert.True(copy.IsTicked(Row(copy, "C-08")));
        Assert.Equal(1, copy.Ticked);
        Assert.True(copy.IsHidden(RowFilter.Added));
        Assert.Equal(ReviewTab.Unchanged, copy.Tab);
        Assert.Equal("Grid-C", copy.Focused!.Name);

        // Saved ticks of a different revision are dropped on the first attach.
        var other = new ReviewChecklist();
        other.Restore(c.Ticks.ToList(), [], ReviewTab.Changes, c.FocusKey);
        other.Attach(Build(nudge: 0.07));
        Assert.Equal(0, other.Ticked);
        Assert.Empty(other.Ticks);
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
        Assert.Equal("In scope · Facade::*, Grid, Default", review.Groups.Last().Label);
    }

    /// <summary>
    /// An object added outside the scope, ticked, then edited in place (same GUID, same layer, new geometry): the tick
    /// was for the object as it was, so it clears, and Ok with it.
    /// </summary>
    [Fact]
    public void ATickOnAnAddedObjectClearsWhenItsGeometryChangesInPlace()
    {
        static Review Revision(ulong hash)
        {
            var a = new SnapshotBuilder();
            var grid = a.Layer("Grid");
            a.Layer("Facade");
            a.Object(grid, o => o with { Name = "Grid-A" });
            var b = a.Clone();
            b.Object(grid, o => o with { Name = "Grid-X" }, hash: hash);
            var (ma, mb) = (a.Build(), b.Build());
            return Review.Build(new DiffIndex(ModelDiff.Diff(ma, mb, Scoped), ma, mb));
        }
        var c = new ReviewChecklist();
        c.Attach(Revision(0x111));
        var added = Row(c, "Grid-X");
        Assert.Equal(ReviewStatus.Added, added.Status);
        Assert.Equal(ReviewGroupKind.NeedsLook, added.Group);
        c.SetTicked(added, true);
        Assert.True(c.Verdict(false).Ok);

        Assert.Equal(0, c.Attach(Revision(0x111)));
        Assert.True(c.IsTicked(Row(c, "Grid-X")));

        Assert.Equal(1, c.Attach(Revision(0x222)));
        Assert.False(c.IsTicked(Row(c, "Grid-X")));
        Assert.False(c.Verdict(false).Ok);
    }

    /// <summary>
    /// Two objects on two layers got the same edit: one row. A scope that takes only one layer in splits it into two
    /// rows by their flags; both stay ticked, since each object's change was acknowledged.
    /// </summary>
    [Fact]
    public void ATickSurvivesAScopeThatSplitsItsRow()
    {
        var a = new SnapshotBuilder();
        var east = a.Layer("East");
        var west = a.Layer("West");
        var e = a.Object(east, o => o with { Name = "Door" });
        var w = a.Object(west, o => o with { Name = "Door" });
        var b = a.Clone();
        b.Edit(e, o => o with { Color = new Sourced<int>(Fixtures.Red, ValueSource.ByObject) });
        b.Edit(w, o => o with { Color = new Sourced<int>(Fixtures.Red, ValueSource.ByObject) });
        var (ma, mb) = (a.Build(), b.Build());
        Review Diff(DiffSettings s) => Review.Build(new DiffIndex(ModelDiff.Diff(ma, mb, s), ma, mb));

        var c = new ReviewChecklist();
        c.Attach(Diff(new DiffSettings()));
        var row = Assert.Single(c.Review!.Rows);
        Assert.Equal(2, row.Objects.Count);
        c.SetTicked(row, true);

        Assert.Equal(0, c.Attach(Diff(new DiffSettings { ScopeGlob = "East" })));
        Assert.Equal(2, c.Review!.Rows.Count);
        Assert.All(c.Review.Rows, r => Assert.True(c.IsTicked(r), r.Description));

        // Unticking one of the two withdraws only its object: back on one row, it reads unticked.
        c.SetTicked(c.Review.Rows.Single(r => r.Layer == "West"), false);
        c.Attach(Diff(new DiffSettings()));
        Assert.False(c.IsTicked(Assert.Single(c.Review!.Rows)));
    }

    [Fact]
    public void EveryChangeToWhatIsShownMovesTheRevision()
    {
        var c = new ReviewChecklist();
        int r0 = c.Revision;
        c.Attach(Build());
        int r1 = c.Revision;
        c.SetTicked(c.Review!.Rows[0], true);
        int r2 = c.Revision;
        c.ToggleFilter(RowFilter.Added);
        int r3 = c.Revision;
        c.Focus(c.Review.Rows[1]);
        int r4 = c.Revision;
        c.Tab = ReviewTab.Unchanged;
        int r5 = c.Revision;
        c.Detach();
        Assert.True(r0 < r1 && r1 < r2 && r2 < r3 && r3 < r4 && r4 < r5 && r5 < c.Revision);
        Assert.Null(c.Review);
        Assert.Single(c.Ticks); // kept for when the result comes back
    }

    /// <summary>
    /// Sol's repro: user text {a: "b,c=d"} and {a: "b", c: "d"} must fingerprint apart. A ticked out-of-scope addition
    /// whose user text changes that way is a different object now: its tick clears and Ok goes with it.
    /// </summary>
    [Fact]
    public void FingerprintsKeepFieldBoundaries_UserTextThatJoinsTheSameStillDiffers()
    {
        static Review Revision(Dictionary<string, string> text)
        {
            var a = new SnapshotBuilder();
            var grid = a.Layer("Grid");
            a.Layer("Facade");
            a.Object(grid, o => o with { Name = "Grid-A" });
            var b = a.Clone();
            b.Object(grid, o => o with { Name = "Grid-X", UserText = text }, hash: 0x77);
            var (ma, mb) = (a.Build(), b.Build());
            return Review.Build(new DiffIndex(ModelDiff.Diff(ma, mb, Scoped), ma, mb));
        }
        var c = new ReviewChecklist();
        c.Attach(Revision(new() { ["a"] = "b,c=d" }));
        c.SetTicked(Row(c, "Grid-X"), true);
        Assert.True(c.Verdict(false).Ok);

        Assert.Equal(1, c.Attach(Revision(new() { ["a"] = "b", ["c"] = "d" })));
        Assert.False(c.IsTicked(Row(c, "Grid-X")));
        Assert.False(c.Verdict(false).Ok);
    }

    /// <summary>
    /// A nested block edited inside: each outer instance has a nested-block change whose root cause is the inner
    /// definition's event. Edited again (another content), the instances' change is a different one: their ticks clear,
    /// though the outer definition's own content didn't change.
    /// </summary>
    [Fact]
    public void ANestedBlockEditedAgainClearsTheOuterInstancesTicks()
    {
        static Review Revision(ulong innerContent)
        {
            var (a, b, inner, _) = Fixtures.NestedBlock();
            b.EditBlock(inner, d => d with { ContentHash = innerContent });
            var (ma, mb) = (a.Build(), b.Build());
            return Review.Build(new DiffIndex(ModelDiff.Diff(ma, mb), ma, mb));
        }
        var c = new ReviewChecklist();
        c.Attach(Revision(11));
        var nested = c.Review!.Rows.Where(r => r.Set?.Change?.Property == PropertyKind.BlockContent).ToList();
        Assert.NotEmpty(nested);
        Assert.All(nested, r => Assert.NotNull(r.Set!.RootCauseEventId));
        foreach (var row in c.Review.Rows) c.SetTicked(row, true);

        Assert.Equal(0, c.Attach(Revision(11)));
        Assert.All(c.Review!.Rows, r => Assert.True(c.IsTicked(r), r.Description));

        c.Attach(Revision(12));
        var again = c.Review!.Rows.Where(r => r.Set?.Change?.Property == PropertyKind.BlockContent).ToList();
        Assert.NotEmpty(again);
        Assert.All(again, r => Assert.False(c.IsTicked(r), r.Description));
    }

    /// <summary>
    /// Sol's repro: a leaf definition 17 levels down under an added outer instance changes. The added object is a
    /// different one now, whatever the depth: its tick clears.
    /// </summary>
    [Fact]
    public void ALeafEditDeepInsideAnAddedBlockInstanceClearsItsTick()
    {
        static Review Revision(ulong leaf)
        {
            var a = new SnapshotBuilder();
            var grid = a.Layer("Grid");
            a.Layer("Facade");
            a.Object(grid, o => o with { Name = "Grid-A" });
            var definition = a.Block("L0", content: leaf);
            for (int i = 1; i <= 17; i++) definition = a.Block($"L{i}", content: 100 + (ulong)i, definition);
            var b = a.Clone();
            b.Edit(b.Instance(grid, definition), o => o with { Name = "Deep" });
            var (ma, mb) = (a.Build(), b.Build());
            return Review.Build(new DiffIndex(ModelDiff.Diff(ma, mb, Scoped), ma, mb));
        }
        var c = new ReviewChecklist();
        c.Attach(Revision(1));
        var added = Row(c, "Deep");
        Assert.Equal(ReviewStatus.Added, added.Status);
        c.SetTicked(added, true);
        Assert.Equal(0, c.Attach(Revision(1)));
        Assert.True(c.IsTicked(Row(c, "Deep")));

        c.Attach(Revision(2));
        Assert.False(c.IsTicked(Row(c, "Deep")));
    }

    /// <summary>A definition that reaches itself is marked, not followed: the fingerprint is finite and the same every time.</summary>
    [Fact]
    public void ACycleOfBlockDefinitionsFingerprintsTheSameEveryTime()
    {
        static Review Revision()
        {
            var a = new SnapshotBuilder();
            var grid = a.Layer("Grid");
            a.Layer("Facade");
            var x = a.Block("X", content: 1);
            var y = a.Block("Y", content: 2, x);
            a.EditBlock(x, d => d with { Nested = [new NestedBlock(y, 7)] });
            var b = a.Clone();
            b.Edit(b.Instance(grid, x), o => o with { Name = "Loop" });
            var (ma, mb) = (a.Build(), b.Build());
            return Review.Build(new DiffIndex(ModelDiff.Diff(ma, mb, Scoped), ma, mb));
        }
        var first = ReviewChecklist.Members(Revision(), Revision().Rows.Single(r => r.Name == "Loop")).Single();
        var review = Revision();
        var second = ReviewChecklist.Members(review, review.Rows.Single(r => r.Name == "Loop")).Single();
        Assert.Equal(first.Print, second.Print);
    }
}
