using Xunit;

namespace DittoHopper.Core.Tests;

/// <summary>
/// The scope only flags and groups: <see cref="ModelDiff.Match"/> then <see cref="ModelDiff.Flag"/> gives what
/// <see cref="ModelDiff.Diff"/> gives, and one match takes any number of scopes without changing.
/// </summary>
public class MatchFlagTests
{
    /// <summary>Everything but the settings, which say the scope in their own words (one glob, or a list).</summary>
    private static string Json(DiffResult r) => DiffJson.Serialize(r with { Settings = new DiffSettings() });

    [Fact]
    public void FlaggingAMatchedDiffGivesTheDiffWithThatScope()
    {
        // One revision covers added, removed and modified objects, a table event and multiple layers.
        var (left, right) = ReviewModelTests.Revision();
        var (a, b) = (left.Build(), right.Build());
        var matched = ModelDiff.Match(a, b);
        foreach (var scope in new[] { "Facade::*", "Structure::Columns", "*" })
            Assert.Equal(Json(ModelDiff.Diff(a, b, new DiffSettings { ScopeGlob = scope })), Json(ModelDiff.Flag(matched, [scope])));
        string unscoped = DiffJson.Serialize(ModelDiff.Diff(a, b));
        Assert.Equal(unscoped, DiffJson.Serialize(ModelDiff.Flag(matched, [])));
        Assert.Equal(unscoped, DiffJson.Serialize(ModelDiff.Flag(matched)));
    }

    [Fact]
    public void AScopeListIsKeptInTheResultSettings()
    {
        var (a, b) = ReviewModelTests.Revision();
        var matched = ModelDiff.Match(a.Build(), b.Build());
        var r = ModelDiff.Flag(matched, ["Facade::*", "Grid"]);
        Assert.Equal(["Facade::*", "Grid"], r.Settings.ScopePatterns);
        Assert.Null(ModelDiff.Flag(matched, []).Settings.ScopeText);
    }
}
