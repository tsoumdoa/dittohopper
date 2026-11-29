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
        return Review.Build(new DiffIndex(ModelDiff.Diff(ma, mb, settings ?? Scoped), ma, mb), gate);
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
        Assert.Equal(0, c.Attach(Build(new DiffSettings { ScopeGlob = "Facade::*, Grid, Default" })));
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
    public void AScopeOfSeveralPatternsMatchesAnyOfThem()
    {
        Assert.True(LayerGlob.IsMatch("Facade::*, Grid", "Grid"));
        Assert.True(LayerGlob.IsMatch("Facade::*; Grid", "facade::panels"));
        Assert.False(LayerGlob.IsMatch("Facade::*, Grid", "Default"));
        Assert.Equal(["A", "B::*"], new LayerPatterns(["A, B::*", " "]).Text);

        // Grid-C moved from Grid to Default: in scope only when both layers are.
        var review = Build(new DiffSettings { ScopeGlob = "Facade::*, Grid, Default" });
        Assert.DoesNotContain("Outside scope", review.Rows.Single(r => r.Name == "Grid-C").Flags);
        Assert.Contains("Outside scope", Build().Rows.Single(r => r.Name == "Grid-C").Flags);
    }
}
