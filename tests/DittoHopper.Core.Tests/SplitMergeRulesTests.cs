using Xunit;

namespace DittoHopper.Core.Tests;

/// <summary>
/// Split Model's assignment and leftover message, and Merge Models' prefixes and renames, without Rhino (v3b): first
/// match wins, <c>Structure</c> against <c>Structure::*</c>, commas in names, the leftover error, names and branches
/// checked, and the rename counters.
/// </summary>
public sealed class SplitMergeRulesTests
{
    private static SplitRules Patterns(params (string Name, string[] Patterns)[] parts) =>
        SplitRules.ByPatterns([.. parts.Select(p => p.Name)], [.. parts.Select(p => (IReadOnlyList<string?>)p.Patterns)]);

    [Fact]
    public void TheFirstMatchingPartWins()
    {
        var rules = Patterns(("structure", ["Structure::*"]), ("rest", ["*"]));
        Assert.Equal("structure", rules.PartOf("Structure::Columns"));
        Assert.Equal("rest", rules.PartOf("Facade"));
        // A catch-all first takes everything.
        Assert.Equal("rest", Patterns(("rest", ["*"]), ("structure", ["Structure::*"])).PartOf("Structure::Columns"));
    }

    [Fact]
    public void AParentLayerIsNotMatchedByItsChildrensPattern()
    {
        var rules = Patterns(("structure", ["Structure::*"]));
        Assert.Null(rules.PartOf("Structure"));
        Assert.Equal("structure", rules.PartOf("Structure::Columns::Steel"));
        Assert.Equal("structure", Patterns(("structure", ["Structure", "Structure::*"])).PartOf("Structure"));
    }

    [Fact]
    public void CommasArePartOfLayerNames()
    {
        var rules = Patterns(("a", ["Walls, internal"]), ("b", ["Walls"]));
        Assert.Equal("a", rules.PartOf("Walls, internal"));
        Assert.Equal("b", rules.PartOf("Walls"));
        Assert.Null(rules.PartOf("internal"));
        Assert.Equal("a", Patterns(("a", ["A;B"])).PartOf("a;b")); // nor semicolons, and case is ignored
    }

    [Fact]
    public void NamesAndBranchesAreChecked()
    {
        Assert.Contains("given twice", Assert.Throws<SplitException>(() => Patterns(("a", ["x"]), ("A", ["y"]))).Message);
        Assert.Contains("empty", Assert.Throws<SplitException>(() => Patterns((" ", ["x"]))).Message);
        Assert.Contains("1 branch", Assert.Throws<SplitException>(() => SplitRules.ByPatterns(["a", "b"], [["x"]])).Message);
        Assert.Contains("no pattern", Assert.Throws<SplitException>(() => Patterns(("a", [" "]))).Message);
        Assert.Throws<SplitException>(() => SplitRules.ByPatterns([], []));
        Assert.Throws<SplitException>(() => SplitRules.ByDepth(0));
        Assert.Throws<SplitException>(() => SplitRules.ByUserText(" "));
    }

    [Fact]
    public void TopLevelDepthAndUserTextRules()
    {
        Assert.Equal("Structure", SplitRules.ByTopLevel().PartOf("Structure::Columns::Steel"));
        Assert.Equal("Structure::Columns", SplitRules.ByDepth(2).PartOf("Structure::Columns::Steel"));
        Assert.Equal("Site", SplitRules.ByDepth(2).PartOf("Site")); // a shallower layer is its own part
        var key = SplitRules.ByUserText("Discipline");
        Assert.Equal("MEP", key.PartOf("x", new Dictionary<string, string> { ["Discipline"] = "MEP" }));
        Assert.Null(key.PartOf("x", new Dictionary<string, string> { ["Discipline"] = "" }));
        Assert.Null(key.PartOf("x", new Dictionary<string, string> { ["discipline"] = "MEP" })); // exact, case-sensitive
        Assert.Null(key.PartOf("x"));
    }

    [Fact]
    public void PartsAreInADeterministicOrder()
    {
        string[] layers = ["Structure", "Structure::Columns", "Facade", "Site"];
        Assert.Equal(["Structure", "Facade", "Site"], SplitRules.ByTopLevel().Order(["Site", "Facade", "Structure", "Site"], layers));
        Assert.Equal(["a", "b"], SplitRules.ByUserText("k").Order(["b", "a", "b"], layers));
        Assert.Equal(["x", "y"], Patterns(("x", ["*"]), ("y", ["*"])).Order([], layers)); // rule C: every name, even an empty part
    }

    /// <summary>The test plan's split-patterns case: the error lists Default 17 and suggests rest ← *.</summary>
    [Fact]
    public void TheLeftoverErrorListsLayersLargestFirstAndSuggestsACatchAll()
    {
        var rules = Patterns(("structure", ["Structure::*"]), ("facade", ["Facade::*"]), ("mep", ["MEP::*"]));
        string message = rules.Leftovers([("Default", 17)], ["Default", "Structure", "Structure::Columns"]);
        Assert.Equal("""
            17 objects match no part, so nothing was split:
              Default  17
            Add a catch-all part as the last branch, e.g. Names "rest", Patterns "*".
            """.ReplaceLineEndings("\n"), message);
        Assert.Equal(["Default (17)"], SplitRules.LeftoverLines([("Default", 17)]));
        Assert.Equal(["B (3)", "a (1)", "c (1)"], SplitRules.LeftoverLines([("c", 1), ("B", 3), ("a", 1)]));
    }

    [Fact]
    public void ALeftoverParentOfAMatchedLayerIsNamed()
    {
        var rules = Patterns(("structure", ["Structure::*"]));
        string message = rules.Leftovers([("Structure", 3)], ["Structure", "Structure::Columns"]);
        Assert.Contains("Structure holds objects, and only layers under it match 'structure' (Structure::*): add Structure to that part's patterns", message);
    }

    [Fact]
    public void TheErrorShowsTwelveLayersAndCountsTheRest()
    {
        var leftovers = Enumerable.Range(1, 15).Select(i => ($"L{i:00}", i)).ToList();
        string message = Patterns(("a", ["X"])).Leftovers(leftovers, []);
        Assert.StartsWith("120 objects match no part", message);
        Assert.Contains("  L15  15", message);
        Assert.DoesNotContain("L03", message);
        Assert.Contains("and 3 more layers", message);
        Assert.Equal(15, SplitRules.LeftoverLines(leftovers).Count);
        Assert.Contains("no value for Zone", SplitRules.ByUserText("Zone").Leftovers([("Default", 2)], []));
    }

    [Fact]
    public void APrefixNestsOrRenamesTopLevelLayers()
    {
        var v = new TemplateValues("facade", "facade", 1);
        Assert.Equal(["Walls"], MergeNames.Prefixed("", v, "Walls"));
        Assert.Equal(["facade", "Walls"], MergeNames.Prefixed("{File}::", v, "Walls"));
        Assert.Equal(["facade-Walls"], MergeNames.Prefixed("{file}-", v, "Walls")); // tokens ignore case
        Assert.Equal(["issue", "1", "Walls"], MergeNames.Prefixed("issue::{Index}::", v, "Walls"));
        Assert.Equal(["{x} Walls"], MergeNames.Prefixed("{{x}} ", v, "Walls"));
        Assert.Contains("empty level", Assert.Throws<TemplateException>(() => MergeNames.Prefixed("::", v, "Walls")).Message);
        Assert.Contains("Unknown token {Nope}", Assert.Throws<TemplateException>(() => MergeNames.Prefixed("{Nope}", v, "Walls")).Message);
        Assert.Contains("{File} has no value", Assert.Throws<TemplateException>(() => MergeNames.Prefixed("{File}::", new TemplateValues(null, "n", 2), "Walls")).Message);
    }

    [Fact]
    public void ARenameUsesTheFileThenACounter()
    {
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Door-A" };
        Assert.Equal("Door-A (facade)", MergeNames.Rename("Door-A", "facade", taken.Contains));
        taken.Add("Door-A (facade)");
        Assert.Equal("Door-A (facade 2)", MergeNames.Rename("Door-A", "facade", taken.Contains));
        Assert.Equal("Door-A (2)", MergeNames.Rename("Door-A", null, taken.Contains));
        taken.Add("door-a (2)");
        Assert.Equal("Door-A (3)", MergeNames.Rename("Door-A", "", taken.Contains));
    }
}
