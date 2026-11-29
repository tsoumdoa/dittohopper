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
        Assert.DoesNotContain(c.Visible, r => r.Group == ReviewGroupKind.NeedsLook);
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
        c.Focus(c.Review!.Rows.First(r => r.Status == ReviewStatus.Event));
        int at = c.Review.Rows.ToList().IndexOf(c.Focused!);
        c.ToggleFilter(RowFilter.Events);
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
        Assert.Equal("In scope · Facade::*, Grid, Default", review.Groups.Last().Label);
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
}
