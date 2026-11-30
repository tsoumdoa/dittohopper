using System.Globalization;

namespace DittoHopper.Core;

/// <summary>Split Model's rules (decided for v3): which part an object goes to.</summary>
public enum SplitRule
{
    /// <summary>C, the default: a Names list and one branch of layer patterns per name; the first matching part wins.</summary>
    Patterns,
    /// <summary>A: one part per top-level layer, named after it.</summary>
    TopLevel,
    /// <summary>B: one part per layer path cut to N levels; an object on a shallower layer goes to that layer's part.</summary>
    Depth,
    /// <summary>D: one part per distinct value of a user-text key (exact, case-sensitive).</summary>
    UserText,
}

/// <summary>A split's input that can't be used: names, branches, depth or key.</summary>
public sealed class SplitException(string message) : Exception(message);

/// <summary>
/// Split Model's assignment, without Rhino: each object's layer path (and, for rule D, its value of the key) gives its
/// part's name, or null when it matches no part (a leftover). Deterministic: the same inputs give the same parts in the
/// same order.
/// </summary>
public sealed class SplitRules
{
    private readonly SplitRule rule;
    private readonly IReadOnlyList<string> names;
    private readonly IReadOnlyList<LayerPatterns> patterns;
    private readonly int depth;
    private readonly string key;

    private SplitRules(SplitRule rule, IReadOnlyList<string> names, IReadOnlyList<LayerPatterns> patterns, int depth, string key)
    {
        this.rule = rule;
        this.names = names;
        this.patterns = patterns;
        this.depth = depth;
        this.key = key;
    }

    public SplitRule Rule => rule;

    /// <summary>
    /// Rule C. <paramref name="names"/> must be unique (ignoring case, since parts become files) and not empty, and there
    /// must be one branch of patterns per name. Each pattern is one list item: commas and semicolons are part of layer
    /// names, never separators.
    /// </summary>
    public static SplitRules ByPatterns(IReadOnlyList<string?> names, IReadOnlyList<IReadOnlyList<string?>> patterns)
    {
        if (names.Count == 0) throw new SplitException("Names is empty: give one name per part, such as structure, facade, rest.");
        var clean = new List<string>();
        for (int i = 0; i < names.Count; i++)
        {
            string n = names[i]?.Trim() ?? "";
            if (n.Length == 0) throw new SplitException($"Name {i} is empty: every part needs a name.");
            if (clean.Contains(n, StringComparer.OrdinalIgnoreCase)) throw new SplitException($"The name '{n}' is given twice: part names must be unique.");
            clean.Add(n);
        }
        if (patterns.Count != clean.Count)
            throw new SplitException($"Patterns has {Describe.Plural(patterns.Count, "branch", "branches")} and Names has {Describe.Plural(clean.Count, "name")}: give one branch of patterns per name, in the same order.");
        var compiled = patterns.Select(p => new LayerPatterns(p)).ToList();
        for (int i = 0; i < compiled.Count; i++)
            if (compiled[i].MatchesAll)
                throw new SplitException($"The part '{clean[i]}' has no pattern: give it at least one, or * for a catch-all.");
        return new SplitRules(SplitRule.Patterns, clean, compiled, 0, "");
    }

    public static SplitRules ByTopLevel() => new(SplitRule.TopLevel, [], [], 1, "");

    public static SplitRules ByDepth(int depth) =>
        depth >= 1 ? new(SplitRule.Depth, [], [], depth, "") : throw new SplitException($"Depth must be 1 or more, not {depth}.");

    public static SplitRules ByUserText(string? key) =>
        key?.Trim() is { Length: > 0 } k ? new(SplitRule.UserText, [], [], 0, k) : throw new SplitException("Key is empty: give the user-text key to split by, such as Discipline.");

    /// <summary>The key rule D splits by.</summary>
    public string Key => key;

    /// <summary>Rule C's names, in order: the parts, whether they get objects or not.</summary>
    public IReadOnlyList<string> Names => names;

    /// <summary>The part an object goes to, by its layer path and (rule D) its user text; null: it matches no part.</summary>
    public string? PartOf(string layerPath, IReadOnlyDictionary<string, string>? userText = null)
    {
        switch (rule)
        {
            case SplitRule.Patterns:
                for (int i = 0; i < patterns.Count; i++)
                    if (patterns[i].Matches(layerPath)) return names[i];
                return null;
            case SplitRule.TopLevel:
            case SplitRule.Depth:
                return Cut(layerPath, depth);
            default:
                return userText is not null && userText.TryGetValue(key, out var v) && v.Length > 0 ? v : null;
        }
    }

    /// <summary>A layer path cut to <paramref name="levels"/> levels; a shallower path is itself.</summary>
    public static string Cut(string layerPath, int levels)
    {
        var segments = layerPath.Split("::");
        return segments.Length <= levels ? layerPath : string.Join("::", segments.Take(levels));
    }

    /// <summary>
    /// The parts in order. Rule C: its names, in the order given. Rules A and B: in the layer table order of each part's
    /// layer (<paramref name="layerOrder"/>, full paths), then by name for a part whose layer isn't listed. Rule D: the values
    /// in ordinal order.
    /// </summary>
    public IReadOnlyList<string> Order(IEnumerable<string> parts, IReadOnlyList<string> layerOrder)
    {
        var distinct = parts.Distinct(StringComparer.Ordinal).ToList();
        if (rule == SplitRule.Patterns) return names;
        if (rule == SplitRule.UserText) return [.. distinct.Order(StringComparer.Ordinal)];
        var position = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < layerOrder.Count; i++) position.TryAdd(layerOrder[i], i);
        return [.. distinct.OrderBy(p => position.GetValueOrDefault(p, int.MaxValue)).ThenBy(p => p, StringComparer.Ordinal)];
    }

    /// <summary>How many leftover layers the error lists; the Leftovers output has them all.</summary>
    public const int ShownLayers = 12;

    /// <summary>
    /// The error for objects that match no part: how many, grouped by layer with counts, largest first (the first
    /// <see cref="ShownLayers"/>, then "and N more"), a note for each leftover layer that is the parent of a layer some
    /// pattern matches (<c>Structure</c> when only <c>Structure::*</c> is given), and what to do.
    /// </summary>
    public string Leftovers(IReadOnlyList<(string Layer, int Count)> leftovers, IReadOnlyList<string> allLayers)
    {
        var sorted = Sorted(leftovers);
        int total = sorted.Sum(l => l.Count);
        var lines = new List<string> { $"{Describe.Plural(total, "object")} {(total == 1 ? "matches" : "match")} no part, so nothing was split:" };
        int width = sorted.Take(ShownLayers).Select(l => l.Layer.Length).DefaultIfEmpty(0).Max();
        foreach (var (layer, count) in sorted.Take(ShownLayers))
            lines.Add($"  {layer.PadRight(width)}  {count.ToString("N0", CultureInfo.InvariantCulture)}");
        if (sorted.Count > ShownLayers) lines.Add($"  and {Describe.Plural(sorted.Count - ShownLayers, "more layer")}");
        if (rule == SplitRule.Patterns)
        {
            foreach (var (layer, _) in sorted)
            {
                string prefix = layer + "::";
                int part = patterns.FindIndex(p => allLayers.Any(l => l.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && p.Matches(l)));
                if (part >= 0)
                    lines.Add($"{layer} holds objects, and only layers under it match '{names[part]}' ({string.Join(", ", patterns[part].Text)}): add {layer} to that part's patterns to include it.");
            }
            lines.Add("Add a catch-all part as the last branch, e.g. Names \"rest\", Patterns \"*\".");
        }
        else if (rule == SplitRule.UserText)
            lines.Add($"These objects have no value for {key}: give each one, or split by another rule.");
        return string.Join("\n", lines);
    }

    /// <summary>The Leftovers output: one "layer (count)" line per leftover layer, largest first.</summary>
    public static IReadOnlyList<string> LeftoverLines(IReadOnlyList<(string Layer, int Count)> leftovers) =>
        [.. Sorted(leftovers).Select(l => $"{l.Layer} ({l.Count.ToString("N0", CultureInfo.InvariantCulture)})")];

    private static List<(string Layer, int Count)> Sorted(IReadOnlyList<(string Layer, int Count)> leftovers) =>
        [.. leftovers.OrderByDescending(l => l.Count).ThenBy(l => l.Layer, StringComparer.OrdinalIgnoreCase)];
}

internal static class ListExtensions
{
    public static int FindIndex<T>(this IReadOnlyList<T> list, Func<T, bool> match)
    {
        for (int i = 0; i < list.Count; i++) if (match(list[i])) return i;
        return -1;
    }
}

/// <summary>
/// Merge Models' names: the Prefix put in front of each top-level layer, and the name a differing clash is renamed to.
/// </summary>
public static class MergeNames
{
    /// <summary>
    /// A top-level layer's new full path under <paramref name="prefix"/> (with the tokens resolved): the prefix's text then
    /// the layer's name, split at <c>::</c>. <c>{File}::</c> nests the layer under a parent named after the file;
    /// <c>{File}-</c> renames it. Empty prefix: the name as it is. A path with an empty level (<c>::Walls</c>) is an error.
    /// </summary>
    public static IReadOnlyList<string> Prefixed(string prefix, TemplateValues values, string topLevel)
    {
        if (prefix.Length == 0) return [topLevel];
        string text = PathTemplate.Resolve(prefix, values, safe: false) + topLevel;
        var segments = text.Split("::");
        if (segments.Any(s => s.Trim().Length == 0))
            throw new TemplateException($"The prefix '{prefix}' gives the layer path '{text}' for model {values.Index}, which has an empty level: a layer name can't be empty.");
        return segments;
    }

    /// <summary>
    /// The name a later entry that differs from an earlier one of the same name is renamed to: <c>Walls (facade)</c>, after
    /// its model's file; <c>Walls (2)</c> when it has none; and on a further clash a counter, <c>Walls (facade 2)</c>,
    /// <c>Walls (3)</c>. <paramref name="taken"/> says whether a name is used (compared as the table compares names).
    /// </summary>
    public static string Rename(string name, string? file, Func<string, bool> taken)
    {
        if (file is { Length: > 0 })
        {
            string first = $"{name} ({file})";
            if (!taken(first)) return first;
            for (int n = 2; ; n++)
                if ($"{name} ({file} {n.ToString(CultureInfo.InvariantCulture)})" is var next && !taken(next)) return next;
        }
        for (int n = 2; ; n++)
            if ($"{name} ({n.ToString(CultureInfo.InvariantCulture)})" is var next && !taken(next)) return next;
    }
}
