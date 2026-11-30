namespace DittoHopper.Core;

/// <summary>One part of a tally: its name (the Split part's, or the model's) and its snapshot.</summary>
public sealed record TallyInput(string Name, ModelSnapshot Snapshot);

/// <summary>What a tally found for one object, or one object of a part.</summary>
public enum TallyKind { Missing, Doubled, Extra, Changed }

/// <summary>
/// One finding: <see cref="Whole"/> is the whole's object (null for an extra one), <see cref="Parts"/> the parts it was
/// found in (indices into <see cref="TallyResult.Parts"/>: none when missing, two or more when doubled, the part for an
/// extra or changed object), <see cref="PartObject"/> the part's object for an extra or changed one, and
/// <see cref="Change"/> the change set a changed pair is in.
/// </summary>
public sealed record TallyItem(TallyKind Kind, Guid? Whole, IReadOnlyList<int> Parts, Guid? PartObject, string Layer)
{
    public ChangeSet? Change { get; init; }
}

/// <summary>A part's table event (a rename from a prefix or a clash, say): listed, never a failure.</summary>
public sealed record TallyEvent(int Part, TableEvent Event);

/// <summary>One part's numbers: its objects, and how many of them account for an object of the whole.</summary>
public sealed record TallyPart(string Name, string Source, int Objects, int Matched, int Extra);

/// <summary>
/// A tally of a whole against its parts (<see cref="Tally.Run"/>): every object of the whole must be in exactly one
/// part, unchanged, and no part may hold an object the whole doesn't. Plain data; each part's diff against the whole is
/// kept for lookups.
/// </summary>
public sealed record TallyResult
{
    public required SnapshotInfo Whole { get; init; }
    public required IReadOnlyList<TallyPart> Parts { get; init; }
    /// <summary>Each part's diff: the whole (A) against the part (B), matched with the certain passes only.</summary>
    public required IReadOnlyList<DiffIndex> Diffs { get; init; }
    public IReadOnlyList<TallyItem> Missing { get; init; } = [];
    public IReadOnlyList<TallyItem> Doubled { get; init; } = [];
    public IReadOnlyList<TallyItem> Extra { get; init; } = [];
    public IReadOnlyList<TallyItem> Changed { get; init; } = [];
    public IReadOnlyList<TallyEvent> Events { get; init; } = [];
    /// <summary>Unit conversions, tolerances, skipped data, definitions in no part: said once each.</summary>
    public IReadOnlyList<string> Notes { get; init; } = [];
    /// <summary>Objects of the whole the tally checks (those on the Gate's layers, with a Gate).</summary>
    public int Checked { get; init; }
    /// <summary>Objects of the whole in exactly one part, unchanged.</summary>
    public int Accounted { get; init; }
    /// <summary>The Gate's patterns, when the tally is limited to them; empty otherwise.</summary>
    public IReadOnlyList<string> Gate { get; init; } = [];
    /// <summary>Gate patterns that match no layer of the whole or any part.</summary>
    public IReadOnlyList<string> GateUnmatched { get; init; } = [];

    /// <summary>Every object of the whole is in exactly one part, no part has an extra object, no matched object changed.</summary>
    public bool Pass => Missing.Count == 0 && Doubled.Count == 0 && Extra.Count == 0 && Changed.Count == 0 && GateUnmatched.Count == 0;

    /// <summary>Why it fails, first reason first; empty when it passes.</summary>
    public IReadOnlyList<string> Why
    {
        get
        {
            var why = new List<string>();
            if (Missing.Count > 0) why.Add($"{Describe.Plural(Missing.Count, "object")} of the whole {(Missing.Count == 1 ? "is" : "are")} in no part");
            if (Doubled.Count > 0) why.Add($"{Describe.Plural(Doubled.Count, "object")} {(Doubled.Count == 1 ? "is" : "are")} in two or more parts");
            if (Extra.Count > 0) why.Add($"{Describe.Plural(Extra.Count, "object")} in the parts {(Extra.Count == 1 ? "isn't" : "aren't")} in the whole");
            if (Changed.Count > 0) why.Add($"{Describe.Plural(Changed.Count, "object")} changed between the whole and {(Changed.Count == 1 ? "its part" : "their parts")}");
            if (GateUnmatched.Count > 0) why.Add($"No layer matches {string.Join(", ", GateUnmatched)}");
            return why;
        }
    }
}

/// <summary>
/// The tally: a whole (A) against a list of parts (B), whichever was made first: a merged model against the files merged
/// into it, or a model against the parts it was split into. The whole is matched against each part separately with the
/// certain passes only (stable key, GUID, geometry hash): splitting and merging never move geometry, and a fuzzy pass
/// against a part that lacks most of the whole would pair the wrong objects.
/// <para>
/// Two stages, so a GUID that two parts share (they started from one template, and the merge gave the later object a new
/// id) never claims the wrong object: first every part pairs by stable key, by GUID where the geometry hash also agrees,
/// and by geometry hash; then the GUID pass runs for the whole's objects that no part paired yet (a changed object keeps
/// its id). Table maps work as in a diff, so a layer renamed by a prefix or a block renamed on a clash is a table event
/// and no object row. Table events never fail a tally.
/// </para>
/// </summary>
public static class Tally
{
    /// <param name="geometry">Each part's geometry service (the geometry ladder for pairs whose hashes differ); null without one.</param>
    /// <param name="gate">Layer patterns: the tally checks only objects on matching layers (the whole's for missing, doubled
    /// and changed objects; the part's for extra ones). Empty: every object.</param>
    public static TallyResult Run(ModelSnapshot whole, IReadOnlyList<TallyInput> parts, DiffSettings? settings = null,
        Func<int, IGeometryService?>? geometry = null, IReadOnlyList<string>? gate = null)
    {
        if (parts.Count == 0) throw new ArgumentException("A tally needs at least one part.", nameof(parts));
        settings ??= new DiffSettings();
        // The tally's own diffs have no scope: Scope is about intent, and a tally checks accounting.
        settings = settings with { ScopeGlob = null, ScopeGlobs = null };
        var services = parts.Select((_, k) => geometry?.Invoke(k)).ToList();
        var stage = new List<(DiffContext Ctx, ObjectMatcher Matcher)>();
        for (int k = 0; k < parts.Count; k++)
        {
            var ctx = new DiffContext(whole, parts[k].Snapshot, settings, services[k] is not null);
            TableDiff.MatchTables(ctx);
            stage.Add((ctx, ObjectMatcher.TallyFirst(ctx)));
        }
        var pairedFirst = stage.SelectMany(s => s.Matcher.ClaimedA).ToHashSet();
        var diffs = new List<DiffIndex>();
        for (int k = 0; k < parts.Count; k++)
        {
            var (ctx, matcher) = stage[k];
            var pairs = matcher.TallyFinish(id => !pairedFirst.Contains(id));
            var matched = ModelDiff.Finish(ctx, whole, parts[k].Snapshot, pairs, services[k]);
            diffs.Add(new DiffIndex(ModelDiff.Flag(matched, []), whole, parts[k].Snapshot));
        }

        var patterns = new LayerPatterns(gate ?? []);
        var wholePaths = diffs[0].LayerPathsA;
        bool InGate(IReadOnlyDictionary<Guid, string> paths, ObjectRecord? o) =>
            patterns.MatchesAll || (o is not null && patterns.Matches(paths.GetValueOrDefault(o.LayerId)));

        // Where each object of the whole was found.
        var foundIn = new Dictionary<Guid, List<int>>();
        for (int k = 0; k < diffs.Count; k++)
            foreach (var m in diffs[k].Result.Matches)
            {
                if (!foundIn.TryGetValue(m.A, out var list)) foundIn[m.A] = list = [];
                list.Add(k);
            }
        var changed = new List<TallyItem>();
        var changedWhole = new HashSet<Guid>();
        for (int k = 0; k < diffs.Count; k++)
        {
            var d = diffs[k];
            var seen = new HashSet<ObjectPair>();
            foreach (var set in d.Result.ChangeSets.Where(s => s.Kind == ChangeKind.Modified && !Describe.IsPairing(s)))
                foreach (var pair in set.Objects)
                {
                    if (pair.A is not Guid a || pair.B is not Guid b || !seen.Add(pair)) continue;
                    if (!InGate(wholePaths, d.ObjectA(a)) && !InGate(d.LayerPathsB, d.ObjectB(b))) continue;
                    changed.Add(new TallyItem(TallyKind.Changed, a, [k], b, wholePaths.GetValueOrDefault(d.ObjectA(a)?.LayerId ?? Guid.Empty) ?? "?") { Change = set });
                    changedWhole.Add(a);
                }
        }
        var missing = new List<TallyItem>();
        var doubled = new List<TallyItem>();
        int checkedCount = 0, accounted = 0;
        foreach (var o in whole.Objects.OrderBy(o => o.Id))
        {
            if (!InGate(wholePaths, o)) continue;
            checkedCount++;
            string layer = wholePaths.GetValueOrDefault(o.LayerId) ?? "?";
            var found = foundIn.GetValueOrDefault(o.Id) ?? [];
            if (found.Count == 0) missing.Add(new TallyItem(TallyKind.Missing, o.Id, [], null, layer));
            else if (found.Count > 1) doubled.Add(new TallyItem(TallyKind.Doubled, o.Id, [.. found.Order()], null, layer));
            else if (!changedWhole.Contains(o.Id)) accounted++;
        }
        var extra = new List<TallyItem>();
        var partInfo = new List<TallyPart>();
        for (int k = 0; k < diffs.Count; k++)
        {
            var d = diffs[k];
            var matchedB = d.Result.Matches.Select(m => m.B).ToHashSet();
            int n = 0;
            foreach (var o in parts[k].Snapshot.Objects.OrderBy(o => o.Id))
            {
                if (matchedB.Contains(o.Id) || !InGate(d.LayerPathsB, o)) continue;
                extra.Add(new TallyItem(TallyKind.Extra, null, [k], o.Id, d.LayerPathsB.GetValueOrDefault(o.LayerId) ?? "?"));
                n++;
            }
            partInfo.Add(new TallyPart(parts[k].Name, parts[k].Snapshot.Info.Source, parts[k].Snapshot.Objects.Count, matchedB.Count, n));
        }

        // Table events, part by part: an entry of the whole that a part lacks is what a part is (never listed); what a
        // part has that the whole doesn't, renames and edits are listed. None fails the tally.
        var events = new List<TallyEvent>();
        for (int k = 0; k < diffs.Count; k++)
            foreach (var e in diffs[k].Result.TableEvents.Where(e => e.Kind != TableEventKind.Removed && e.Kind != TableEventKind.Split))
                if (patterns.MatchesAll || Core.Gate.Touches(diffs[k], e, patterns))
                    events.Add(new TallyEvent(k, e));

        var notes = new List<string>();
        for (int k = 0; k < diffs.Count; k++)
            foreach (string note in diffs[k].Result.Header.Notes)
            {
                // (Whether B records a current layer matters to the default-layer detector only, which a tally doesn't use.)
                if (note.StartsWith("B doesn't record a current layer", StringComparison.Ordinal)) continue;
                string line = $"{parts[k].Name} (B): {note}";
                if (!notes.Contains(line)) notes.Add(line);
            }
        // Definitions of the whole that no part holds: the parts don't need them (no part uses them), and it is said.
        var blocksInParts = diffs.SelectMany(d => d.Result.TableMatches.Where(m => m.Table == TableKind.Block).Select(m => m.A)).ToHashSet();
        var unused = whole.Blocks.Where(b => !blocksInParts.Contains(b.Id)).Select(b => b.Name).Order(StringComparer.OrdinalIgnoreCase).ToList();
        if (unused.Count > 0)
            notes.Add($"{Describe.Plural(unused.Count, "block definition")} of the whole {(unused.Count == 1 ? "is" : "are")} in no part: {string.Join(", ", unused.Take(Review.Names))}{(unused.Count > Review.Names ? $" and {Describe.Count(unused.Count - Review.Names)} more" : "")}.");

        var allPaths = wholePaths.Values.Concat(diffs.SelectMany(d => d.LayerPathsB.Values));
        return new TallyResult
        {
            Whole = whole.Info,
            Parts = partInfo,
            Diffs = diffs,
            Missing = missing,
            Doubled = doubled,
            Extra = extra,
            Changed = changed,
            Events = events,
            Notes = notes,
            Checked = checkedCount,
            Accounted = accounted,
            Gate = patterns.Text,
            GateUnmatched = patterns.MatchesAll ? [] : patterns.Unmatched(allPaths),
        };
    }
}
