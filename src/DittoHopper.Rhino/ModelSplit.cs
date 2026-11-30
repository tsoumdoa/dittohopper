using DittoHopper.Core;
using Rhino.DocObjects;
using Rhino.Geometry;

namespace DittoHopper.Rhino;

/// <summary>
/// What Split Model made. With leftovers (<see cref="Error"/> set) there are no Models and no Names: nothing goes out, so
/// a Write Model downstream has nothing to write.
/// </summary>
public sealed record SplitResult(IReadOnlyList<Model> Models, IReadOnlyList<string> Names)
{
    /// <summary>The leftover error, or null: every object matched a part.</summary>
    public string? Error { get; init; }

    /// <summary>Every leftover layer with its count, largest first: the Leftovers output.</summary>
    public IReadOnlyList<string> Leftovers { get; init; } = [];

    /// <summary>A part that matched nothing (an empty Model), a group split across parts.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];

    /// <summary>A definition no part uses.</summary>
    public IReadOnlyList<string> Remarks { get; init; } = [];
}

/// <summary>
/// Split Model: one Model per part, in memory (nothing touches disk; only Write Model writes). The rules are Core's
/// <see cref="SplitRules"/>; every object goes to exactly one part, or the split is an error that lists what matched
/// none. Each part shares its entries with the whole (copy-on-write), so objects, layers and every table entry keep their
/// ids: a part diffs against the previous issue of that part as modified, and a tally matches it by id.
/// <para>
/// What each part carries: its objects; every layer they use (the objects inside the definitions they use included) with
/// all their parents, so the tree keeps its shape, and no empty sibling; the block definitions its objects use, nested
/// ones at any depth (a definition is copied into every part that uses it); the materials and linetypes its objects,
/// layers and definitions reference; the groups its objects are in (a group split across parts is in each, with its
/// members there, and a warning names it); and, as in Filter Model, every dimension style and hatch pattern, the units,
/// tolerances, named views, document user text and carried tables.
/// </para>
/// </summary>
public static class ModelSplit
{
    public static SplitResult Split(Model whole, SplitRules rules)
    {
        var paths = ModelFilter.Paths(whole);
        var parts = new Dictionary<string, List<ObjectEntry>>(StringComparer.Ordinal);
        var leftovers = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var o in whole.Objects)
        {
            string path = paths.GetValueOrDefault(o.SharedAttributes.LayerIndex) ?? "";
            IReadOnlyDictionary<string, string>? text = null;
            if (rules.Rule == SplitRule.UserText)
            {
                var strings = o.SharedAttributes.GetUserStrings();
                text = strings.AllKeys.OfType<string>().ToDictionary(k => k, k => strings[k] ?? "", StringComparer.Ordinal);
            }
            if (rules.PartOf(path, text) is { } part)
            {
                if (!parts.TryGetValue(part, out var list)) parts[part] = list = [];
                list.Add(o);
            }
            else leftovers[path] = leftovers.GetValueOrDefault(path) + 1;
        }
        if (leftovers.Count > 0)
        {
            var list = leftovers.Select(kv => (kv.Key, kv.Value)).ToList();
            return new SplitResult([], [])
            {
                Error = rules.Leftovers(list, [.. paths.Values]),
                Leftovers = SplitRules.LeftoverLines(list),
            };
        }

        // Rule D's values become file names downstream ({Name}): Write Model checks them, so any value is a part here.
        var order = rules.Order(parts.Keys, [.. whole.Layers.Select(l => paths.GetValueOrDefault(l.Index) ?? "")]);
        var models = new List<Model>();
        var warnings = new List<string>();
        var groupsIn = new Dictionary<int, List<string>>();
        var usedBlocks = new HashSet<Guid>();
        foreach (string name in order)
        {
            var objects = parts.GetValueOrDefault(name) ?? [];
            if (objects.Count == 0) warnings.Add($"The part '{name}' matches no object: its Model is empty.");
            var model = ModelFilter.Keep(whole, objects, [], out var blocks);
            usedBlocks.UnionWith(blocks);
            foreach (int g in objects.SelectMany(o => o.SharedAttributes.GetGroupList() ?? []).Distinct())
            {
                if (!groupsIn.TryGetValue(g, out var inParts)) groupsIn[g] = inParts = [];
                inParts.Add(name);
            }
            var b = model.Edit();
            b.Name = name;
            b.Label = name;
            b.Lineage = new ModelLineage { SplitOf = whole }; // its ids are the whole's: a tally of the whole against it decides by that
            b.Report.Add($"Part '{name}' of {(whole.Label.Length > 0 ? whole.Label : "the model")}: {Describe.Plural(objects.Count, "object")}.");
            // A part can't keep a current layer it doesn't hold: it has none of its own, and the file written makes one current.
            if (whole.Settings.CurrentLayer is Guid current && !model.Layers.Any(l => l.Id == current))
            {
                b.Settings = b.Settings with { CurrentLayer = null };
                b.Report.Add($"The whole's current layer isn't in part '{name}', so the file written has its own current layer.");
            }
            models.Add(b.Build());
        }
        foreach (var (g, inParts) in groupsIn.Where(kv => kv.Value.Count > 1).OrderBy(kv => kv.Key))
        {
            string group = whole.Groups.FirstOrDefault(x => x.Index == g)?.Name is { Length: > 0 } n ? $"'{n}'" : $"#{g}";
            warnings.Add($"Group {group} has members in {string.Join(", ", inParts)}: it is in each, with its members there.");
        }
        var unused = whole.Blocks.Where(x => !usedBlocks.Contains(x.Id)).Select(x => x.Name).Order(StringComparer.OrdinalIgnoreCase).ToList();
        var remarks = unused.Count == 0 ? new List<string>()
            : [$"{Describe.Plural(unused.Count, "block definition")} {(unused.Count == 1 ? "is" : "are")} used by no part, so in none: {string.Join(", ", unused.Take(Review.Names))}{(unused.Count > Review.Names ? $" and {Describe.Count(unused.Count - Review.Names)} more" : "")}."];
        return new SplitResult(models, order) { Warnings = warnings, Remarks = remarks };
    }
}
