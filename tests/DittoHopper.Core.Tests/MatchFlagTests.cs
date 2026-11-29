using Xunit;

namespace DittoHopper.Core.Tests;

/// <summary>
/// The scope only flags and groups: <see cref="ModelDiff.Match"/> then <see cref="ModelDiff.Flag"/> gives what
/// <see cref="ModelDiff.Diff"/> gives, and one match takes any number of scopes without changing.
/// </summary>
public class MatchFlagTests
{
    public static TheoryData<string> Cases => ["revision", "nested-block", "layer-split", "default-layer", "copy-in-place"];

    private static (ModelSnapshot A, ModelSnapshot B) Build(string name)
    {
        var (a, b) = name switch
        {
            "revision" => ReviewModelTests.Revision(),
            "nested-block" => Pair(Fixtures.NestedBlock()),
            "layer-split" => Fixtures.LayerSplit(),
            "default-layer" => Fixtures.DefaultLayer(),
            _ => Fixtures.CopyInPlace(),
        };
        return (a.Build(), b.Build());
        static (SnapshotBuilder, SnapshotBuilder) Pair((SnapshotBuilder A, SnapshotBuilder B, Guid, List<Guid>) t) => (t.A, t.B);
    }

    /// <summary>Everything but the settings, which say the scope in their own words (one glob, or a list).</summary>
    private static string Json(DiffResult r) => DiffJson.Serialize(r with { Settings = new DiffSettings() });

    [Theory]
    [MemberData(nameof(Cases))]
    public void FlaggingAMatchedDiffGivesTheDiffWithThatScope(string name)
    {
        var (a, b) = Build(name);
        var matched = ModelDiff.Match(a, b);
        // A first scope, to show the match isn't changed by flagging it.
        _ = ModelDiff.Flag(matched, ["Nothing::*"]);
        foreach (var scope in new[] { "Facade::*", "Columns", "*" })
            Assert.Equal(Json(ModelDiff.Diff(a, b, new DiffSettings { ScopeGlob = scope })), Json(ModelDiff.Flag(matched, [scope])));
        Assert.Equal(Json(ModelDiff.Diff(a, b)), Json(ModelDiff.Flag(matched, [])));
        Assert.Equal(DiffJson.Serialize(ModelDiff.Diff(a, b)), DiffJson.Serialize(ModelDiff.Flag(matched)));
    }

    [Fact]
    public void AScopeListIsKeptInTheResultSettings()
    {
        var (a, b) = Build("revision");
        var r = ModelDiff.Flag(ModelDiff.Match(a, b), ["Facade::*", "Grid"]);
        Assert.Equal(["Facade::*", "Grid"], r.Settings.ScopePatterns);
        Assert.Null(ModelDiff.Flag(ModelDiff.Match(a, b), []).Settings.ScopeText);
    }
}
