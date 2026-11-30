namespace DittoHopper.Core;

/// <summary>What a review row is about, and so the colour it is drawn in.</summary>
public enum ReviewStatus { Modified, Added, Removed, Event, Pairing }

/// <summary>The Changes tab's groups, in display order; a tally's are Missing, Doubled, Extra, Changed, then table events.</summary>
public enum ReviewGroupKind { NeedsLook, TableEvents, InScope, Changes, Missing, Doubled, Extra, Changed, Ambiguous }

public enum ChipKind { NeedsLook, Modified, Added, Removed, Events, Unchanged, Missing, Doubled, Extra, Changed, Accounted, Ambiguous }

/// <summary>One count on the panel's filter chips and in its one-line summary: "2 need a look", "4 modified".</summary>
public sealed record ReviewChip(ChipKind Kind, int Count, string Text);

/// <summary>
/// One row of the Changes tab: a change set or a table event. Objects are the pairs to focus, zoom to and select: a
/// set's own objects; for a table event, the objects it changed (through the layer, block, material or linetype they
/// use, or as the root cause of their own change).
/// </summary>
public sealed record ReviewRow
{
    public required string Id { get; init; }
    public required ReviewGroupKind Group { get; init; }
    public required ReviewStatus Status { get; init; }
    /// <summary>The object's name, a few names, "212 objects", or the table entry's label.</summary>
    public required string Name { get; init; }
    /// <summary>What changed, without the layer: that is <see cref="Layer"/>, shown beside it.</summary>
    public required string Description { get; init; }
    /// <summary>Where the row's objects are: their layers ("Facade::Panels", "A, B and 2 more layers"), or "layer table" for an event.</summary>
    public string Layer { get; init; } = "";
    /// <summary>Detector flags as short chip labels.</summary>
    public IReadOnlyList<string> Flags { get; init; } = [];
    /// <summary>How the objects were matched: "key", "fuzzy 0.81 · needs review", "id"; "—" when only one side has them.</summary>
    public required string Badge { get; init; }
    public IReadOnlyList<ObjectPair> Objects { get; init; } = [];
    public ChangeSet? Set { get; init; }
    public TableEvent? Event { get; init; }

    /// <summary>A tally's row: the chip it belongs to, which its status alone doesn't say (doubled and changed are both amber).</summary>
    public RowFilter? Filter { get; init; }

    /// <summary>A tally's row: the part its objects' B side is in (an extra or changed object, a part's table event); null for the whole's.</summary>
    public int? Part { get; init; }

    /// <summary>A tally's row: its card, made with the row (a diff's card is made from the change set when asked).</summary>
    public ReviewCard? Card { get; init; }
}

public sealed record ReviewGroup(ReviewGroupKind Kind, string Label, IReadOnlyList<ReviewRow> Rows);

/// <summary>
/// One line of an object card: a property, from → to (null is "none" or "not there"), or, when the change has no two
/// values to set side by side (a move, a shape edit, an added object), <see cref="Text"/>, which says what happened.
/// </summary>
public sealed record CardChange(string Property, string? From, string? To)
{
    public string? Text { get; init; }

    /// <summary>A change described in words, with no from → to.</summary>
    public static CardChange Described(string property, string text) => new(property, null, null) { Text = text };
}

/// <summary>
/// The object card for a row: status, title, badge and where it sits; <c>Changed · N</c> with from → to; why it is
/// flagged and any side effect; <c>Unchanged · M</c>, the compared properties that stayed the same.
/// </summary>
public sealed record ReviewCard(
    string Status, string Title, string Badge, string Meta,
    IReadOnlyList<CardChange> Changed, IReadOnlyList<string> Why, IReadOnlyList<string> Unchanged);

/// <summary>
/// One A layer on the Unchanged tab: of its <see cref="Objects"/>, how many came through identical, how many of those
/// look different only through a table entry they use, and the first few names.
/// </summary>
public sealed record UnchangedLayer(string Path, int Identical, int Objects, int ThroughTables, string Names);

/// <summary>
/// The one presentation of a diff that Model Diff's panel and the Grasshopper text share: the summary,
/// the count chips, the Changes tab's groups and rows, each row's object card, the Unchanged tab and an optional gate.
/// Plain data, built once per result; every text comes from <see cref="Describe"/>, <see cref="DiffSummary"/> and
/// <see cref="Detectors"/>.
/// </summary>
public sealed class Review
{
    /// <summary>Most names listed for one row or one layer; the rest are counted.</summary>
    public const int Names = 3;
    /// <summary>Most lines in a card's <c>Changed</c> list.</summary>
    public const int CardChanges = 12;

    private Review(DiffIndex run) => Run = run;

    public DiffIndex Run { get; }
    /// <summary>Where A and B came from, the units and the tolerance.</summary>
    public string Header { get; private init; } = "";
    public string Sentence { get; private init; } = "";
    public IReadOnlyList<ReviewChip> Chips { get; private init; } = [];
    public IReadOnlyList<ReviewGroup> Groups { get; private init; } = [];
    /// <summary>Every row in group order: the order J and K walk.</summary>
    public IReadOnlyList<ReviewRow> Rows { get; private init; } = [];
    /// <summary>The Unchanged tab's opening line: what was checked and found identical.</summary>
    public string UnchangedSummary { get; private init; } = "";
    public IReadOnlyList<UnchangedLayer> Unchanged { get; private init; } = [];
    /// <summary>The gate on the layers given to <see cref="Build"/>, or null without one.</summary>
    public GateResult? Gate { get; private init; }

    /// <summary>The tally this review presents (<see cref="Tally"/>), or null for a diff.</summary>
    public TallyResult? TallyResult { get; private init; }

    /// <summary>The chips, in order: a diff's (needs a look, modified, added, removed, events) or a tally's.</summary>
    public IReadOnlyList<RowFilter> Filters { get; private init; } = DiffFilters;

    public static readonly IReadOnlyList<RowFilter> DiffFilters = [RowFilter.NeedsLook, RowFilter.Modified, RowFilter.Added, RowFilter.Removed, RowFilter.Events];
    public static readonly IReadOnlyList<RowFilter> TallyFilters = [RowFilter.Missing, RowFilter.Doubled, RowFilter.Extra, RowFilter.Changed, RowFilter.Ambiguous, RowFilter.Events];

    /// <summary>The second tab and the dashed chip: a diff's unchanged objects, or a tally's accounted ones.</summary>
    public int UnchangedCount => TallyResult is { } t ? t.Accounted : Run.Result.UnchangedObjects;

    /// <summary>"Unchanged", or "Accounted" for a tally.</summary>
    public string UnchangedLabel => TallyResult is null ? "Unchanged" : "Accounted";

    /// <summary>The review in one line: the chips, then the gate.</summary>
    public string Strip =>
        string.Join(" · ", Chips.Select(c => c.Text)) + (Gate is { } g ? $" · Gate {g.Layers} {(g.Pass ? "passes" : "fails")}" : "");

    /// <summary>
    /// Builds the review of one diff. <paramref name="gate"/> is a QA gate (Model Diff's Gate): layer patterns, one
    /// per item; none means no gate (not the whole model, which every change would fail).
    /// </summary>
    public static Review Build(DiffIndex run, IEnumerable<string>? gate = null)
    {
        var r = run.Result;
        var rows = new List<ReviewRow>();
        foreach (var e in r.TableEvents) rows.Add(EventRow(run, e));
        foreach (var s in r.ChangeSets) rows.Add(SetRow(run, s));
        // Causes first, objects second: within a group, table events come before change sets (the sort is stable).
        var groups = rows.GroupBy(x => x.Group).OrderBy(g => g.Key)
            .Select(g => new ReviewGroup(g.Key, GroupLabel(r, g.Key), [.. g])).ToList();
        int needs = groups.FirstOrDefault(g => g.Kind == ReviewGroupKind.NeedsLook)?.Rows.Count ?? 0;
        var patterns = new LayerPatterns(gate ?? []);
        return new Review(run)
        {
            Header = Describe.Sides(r),
            Sentence = DiffSummary.Sentence(r),
            Chips =
            [
                new(ChipKind.NeedsLook, needs, needs == 1 ? "1 needs a look" : $"{Describe.Count(needs)} need a look"),
                new(ChipKind.Modified, run.Modified.Count, $"{Describe.Count(run.Modified.Count)} modified"),
                new(ChipKind.Added, run.Added.Count, $"{Describe.Count(run.Added.Count)} added"),
                new(ChipKind.Removed, run.Removed.Count, $"{Describe.Count(run.Removed.Count)} removed"),
                new(ChipKind.Events, r.TableEvents.Count, Describe.Plural(r.TableEvents.Count, "table event")),
                new(ChipKind.Unchanged, r.UnchangedObjects, $"{Describe.Count(r.UnchangedObjects)} unchanged"),
            ],
            Groups = groups,
            Rows = [.. groups.SelectMany(g => g.Rows)],
            UnchangedSummary = UnchangedLine(run),
            Unchanged = UnchangedLayers(run),
            Gate = patterns.MatchesAll ? null : Core.Gate.Check(run, patterns),
        };
    }

    public static string GroupLabel(DiffResult r, ReviewGroupKind kind) => kind switch
    {
        ReviewGroupKind.NeedsLook => "Needs a look",
        ReviewGroupKind.TableEvents => "Table events",
        ReviewGroupKind.InScope => $"In scope · {r.Settings.ScopeText}",
        ReviewGroupKind.Missing => "Missing: in no part",
        ReviewGroupKind.Doubled => "In two parts",
        ReviewGroupKind.Extra => "Extra: not in the whole",
        ReviewGroupKind.Changed => "Changed",
        ReviewGroupKind.Ambiguous => "Ambiguous: the GUID and the geometry disagree",
        _ => "Changes",
    };

    private static bool HasScope(DiffResult r) => r.Settings.ScopeText is not null;

    private static ReviewRow EventRow(DiffIndex run, TableEvent e)
    {
        var objects = run.ObjectsOf(e);
        string description = Describe.Event(e);
        return new ReviewRow
        {
            Id = e.Id,
            Group = e.NeedsLook ? ReviewGroupKind.NeedsLook : ReviewGroupKind.TableEvents,
            Status = ReviewStatus.Event,
            Name = e.Label,
            Description = description,
            Layer = e.Table.ToString().ToLowerInvariant() + " table",
            Flags = [.. e.Flags.Select(Detectors.Label)],
            Badge = EventBadge(run.Result, e),
            Objects = objects,
            Event = e,
        };
    }

    private static ReviewRow SetRow(DiffIndex run, ChangeSet s)
    {
        var r = run.Result;
        var group = s.NeedsLook ? ReviewGroupKind.NeedsLook : HasScope(r) ? ReviewGroupKind.InScope : ReviewGroupKind.Changes;
        var status = s.Kind switch
        {
            ChangeKind.Added => ReviewStatus.Added,
            ChangeKind.Removed => ReviewStatus.Removed,
            _ => Describe.IsPairing(s) ? ReviewStatus.Pairing : ReviewStatus.Modified,
        };
        var single = s.Objects.Count == 1 ? s.Objects[0] : (ObjectPair?)null;
        // The layer is the row's Layer, shown beside the description, so the description leaves it out.
        string change = s.Kind switch
        {
            ChangeKind.Modified => s.Change is { } c ? Describe.Change(c, single is { } p ? run.GeometryOf(p) : null) : "changed",
            ChangeKind.Added => $"{Describe.Plural(s.Objects.Count, "object")} added",
            _ => $"{Describe.Plural(s.Objects.Count, "object")} removed",
        };
        string description = Capital(change);
        if (s.RootCauseEventId is { } id && r.TableEvents.FirstOrDefault(e => e.Id == id) is { } cause)
            description += " · cause: " + Describe.Cause(cause);
        // A pairing's only flag is fuzzy-match, which its description already says.
        var flags = Describe.IsPairing(s) ? [] : s.Flags.Select(Detectors.Label).ToList();
        string name = RowName(run, s);
        return new ReviewRow
        {
            Id = s.Id,
            Group = group,
            Status = status,
            Name = name,
            Description = description,
            Layer = s.Layer ?? Describe.Layers(run.LayersOf(s)),
            Flags = flags,
            Badge = SetBadge(run, s),
            Objects = s.Objects,
            Set = s,
        };
    }

    private static string RowName(DiffIndex run, ChangeSet s)
    {
        if (s.Objects.Count > Names) return Describe.Plural(s.Objects.Count, "object");
        return string.Join(", ", s.Objects
            .Select(p => p.B is Guid b ? Describe.Object(run.ObjectB(b), b) : Describe.Object(run.ObjectA(p.A!.Value), p.A.Value))
            .Order(StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>The weakest evidence among a set's pairs, so a fuzzy pairing never hides behind a certain one.</summary>
    private static string SetBadge(DiffIndex run, ChangeSet s)
    {
        var weakest = s.Objects.Select(p => p.A is Guid a ? run.MatchOfA(a) : null).OfType<Match>()
            .OrderByDescending(m => m.By).ThenBy(m => m.Confidence).FirstOrDefault();
        return weakest is null ? "—" : Describe.Evidence(weakest);
    }

    private static string EventBadge(DiffResult r, TableEvent e)
    {
        var m = e.A is Guid a ? r.TableMatches.FirstOrDefault(t => t.Table == e.Table && t.A == a) : null;
        return m?.By switch
        {
            null => "—",
            TableMatchedBy.Id => "id",
            TableMatchedBy.Path => "path",
            TableMatchedBy.Name => "name",
            var by => $"{by.ToString()!.ToLowerInvariant()} {m.Confidence.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)}",
        };
    }

    /// <summary>The object card for a row of this review.</summary>
    public ReviewCard Card(ReviewRow row)
    {
        if (row.Card is { } made) return made;
        var r = Run.Result;
        string status = row.Status switch
        {
            ReviewStatus.Event => "Table event",
            var s => s.ToString(),
        };
        int count = row.Event is { } e && e.AffectedObjects > 0 ? e.AffectedObjects : row.Objects.Count;
        string noun = row.Event is { } ev ? Describe.Affected(ev) : "object";
        string meta = $"{GroupLabel(r, row.Group)} · {Describe.Plural(count, noun)}";

        var why = new List<string>();
        var flags = row.Set?.Flags ?? row.Event?.Flags ?? [];
        why.AddRange(flags.Where(f => !(row.Status == ReviewStatus.Pairing && f == Detectors.FuzzyMatch)).Select(Detectors.Describe));
        if (row.Set?.RootCauseEventId is { } id && r.TableEvents.FirstOrDefault(x => x.Id == id) is { } cause)
            why.Add("Cause: " + Describe.Cause(cause) + ".");
        if (row.Event is { } t)
        {
            if (t is { Table: TableKind.Layer, Kind: TableEventKind.PropertyChanged, AffectedObjects: > 0 }
                && t.Property is PropertyKind.Color or PropertyKind.Material or PropertyKind.Linetype or PropertyKind.PrintWidth)
                why.Add($"{Describe.Plural(t.AffectedObjects, "object")} take their {Describe.Name(t.Property)} from the layer, so they look " +
                    "different though their own settings did not change.");
            if (t.Inferred)
                why.Add($"Matched by the objects on it, not by id, path or name: confidence {t.Confidence.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)}.");
        }

        List<CardChange> changed;
        if (row.Event is { } te) changed = EventChanges(te);
        else
        {
            // The row's own change first, then anything else that changed on the same objects.
            var sets = new List<ChangeSet> { row.Set! };
            sets.AddRange(row.Objects.SelectMany(Run.SetsOf).Where(s => s.Id != row.Set!.Id).DistinctBy(s => s.Id));
            var single = row.Objects.Count == 1 ? row.Objects[0] : (ObjectPair?)null;
            changed = [.. sets.Select(s => SetChange(s, single)).Distinct().Take(CardChanges)];
        }

        IReadOnlyList<string> unchanged = [];
        var pairs = row.Objects.Where(p => p.A is not null && p.B is not null).ToList();
        if (row.Event is null && pairs.Count > 0)
            unchanged = pairs.Select(UnchangedOf).Aggregate((x, y) => [.. x.Intersect(y)]);
        return new ReviewCard(status, row.Name, row.Badge, meta, changed, why, unchanged);
    }

    private CardChange SetChange(ChangeSet s, ObjectPair? single)
    {
        string layer = Describe.Layers(Run.LayersOf(s));
        return s.Kind switch
        {
            ChangeKind.Added => CardChange.Described("object", $"added on {layer}"),
            ChangeKind.Removed => CardChange.Described("object", $"removed from {layer}"),
            _ => s.Change is not { } c ? CardChange.Described("object", "changed") : c.Property switch
            {
                PropertyKind.Transform or PropertyKind.Geometry =>
                    CardChange.Described(Describe.Name(c.Property), Describe.Change(c, single is { } p ? Run.GeometryOf(p) : null, full: true)),
                PropertyKind.UserText => new($"user text {c.Key}", c.From, c.To),
                PropertyKind.BlockContent => CardChange.Described($"nested block {c.Key}", "edited"),
                PropertyKind.Pairing => CardChange.Described("pairing", "needs review"),
                _ => new(Describe.Name(c.Property), Describe.Value(c.From, c.FromSource), Describe.Value(c.To, c.ToSource)),
            },
        };
    }

    private static List<CardChange> EventChanges(TableEvent e) => e.Kind switch
    {
        TableEventKind.Renamed => [new("name", e.From, e.To)],
        TableEventKind.Reparented => [new("parent", e.From ?? "top level", e.To ?? "top level")],
        TableEventKind.Added => [CardChange.Described(e.Table.ToString().ToLowerInvariant(), "added")],
        TableEventKind.Removed => [CardChange.Described(e.Table.ToString().ToLowerInvariant(), "deleted")],
        TableEventKind.Split => [.. e.Shares.Select(s => CardChange.Described("→ " + s.Label,
            $"{Describe.Plural(s.Objects, "object")} ({s.Share.ToString("P0", System.Globalization.CultureInfo.InvariantCulture)})"))],
        TableEventKind.PropertyChanged when e.Property == PropertyKind.Content => [CardChange.Described(e.Table == TableKind.Block ? "definition" : "settings", "edited")],
        _ => [new($"{e.Table.ToString().ToLowerInvariant()} {Describe.Name(e.Property)}", e.From, e.To)],
    };

    /// <summary>
    /// The compared properties that came through unchanged on a matched pair: every property switched on that applies
    /// to it, less those any of its change sets changed. (Grasshopper's Diff Filter counts per user-text key instead:
    /// <see cref="Match.UnchangedProperties"/>.)
    /// </summary>
    public IReadOnlyList<string> UnchangedOf(ObjectPair pair)
    {
        var run = Run;
        bool instance = pair.B is Guid b && run.ObjectB(b)?.Kind == ObjectKind.InstanceReference;
        var changed = run.SetsOf(pair).Where(s => s.Kind == ChangeKind.Modified && s.Change is not null).Select(s => s.Change!.Property);
        return Vocabulary.Unchanged(run.Result.Settings.Toggles, instance, changed);
    }

    private static string UnchangedLine(DiffIndex run)
    {
        var r = run.Result;
        // Everything switched on: what an ordinary object is compared on, then block, for block instances.
        var compared = Vocabulary.Unchanged(r.Settings.Toggles, instance: false, []).Union(Vocabulary.Unchanged(r.Settings.Toggles, instance: true, []));
        int through = Identical(run).Count(m => run.ChangedThroughTables.Contains(m.B));
        string text = $"{Describe.Count(r.UnchangedObjects)} of {Describe.Plural(run.ObjectsInA, "object")} " +
            $"{(r.UnchangedObjects == 1 ? "is" : "are")} identical in every property compared: {string.Join(", ", compared)}.";
        if (through > 0)
            text += $" {Describe.Count(through)} of them look different only because a layer, block, material or linetype they use changed.";
        return text;
    }

    /// <summary>Matched pairs in no change set: the identical objects.</summary>
    private static IEnumerable<Match> Identical(DiffIndex run) =>
        run.Result.Matches.Where(m => run.SetsOf(new ObjectPair(m.A, m.B)).Count == 0);

    private static List<UnchangedLayer> UnchangedLayers(DiffIndex run)
    {
        var onLayer = run.ModelA.Objects.GroupBy(o => o.LayerId).ToDictionary(g => g.Key, g => g.Count());
        return [.. Identical(run)
            .Select(m => (Match: m, Record: run.ObjectA(m.A)))
            .Where(x => x.Record is not null)
            .GroupBy(x => x.Record!.LayerId)
            .Select(g =>
            {
                var items = g.ToList();
                var names = items.Select(x => Describe.Object(x.Record, x.Match.A)).Order(StringComparer.OrdinalIgnoreCase).Take(Names).ToList();
                if (items.Count > Names) names.Add($"and {Describe.Count(items.Count - Names)} more");
                return new UnchangedLayer(
                    run.LayerPathsA.GetValueOrDefault(g.Key) ?? "?",
                    items.Count,
                    onLayer.GetValueOrDefault(g.Key),
                    items.Count(x => run.ChangedThroughTables.Contains(x.Match.B)),
                    string.Join(", ", names));
            })
            .OrderBy(l => l.Path, StringComparer.OrdinalIgnoreCase)];
    }

    private static string Capital(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    // ---- The tally: a whole against its parts. ----

    /// <summary>
    /// The review of a tally (<see cref="Core.Tally"/>): rows for objects missing from every part, in two or more parts,
    /// extra in a part, and changed, each grouped by layer (and by part); then the parts' table events, which never fail
    /// it. The chips are Missing, In two parts, Extra, Changed and Events; the second tab is Accounted, one line per part.
    /// The verdict is TALLY PASS or TALLY FAIL with the first reason (<see cref="PanelState.Verdict"/>).
    /// </summary>
    public static Review Tally(TallyResult t, string wholeLabel)
    {
        var rows = new List<ReviewRow>();
        string Part(int k) => t.Parts[k].Name;
        string Parts(IReadOnlyList<int> ks) => ks.Count switch
        {
            0 => "no part",
            1 => Part(ks[0]),
            2 => $"{Part(ks[0])} and {Part(ks[1])}",
            _ => string.Join(", ", ks.Take(ks.Count - 1).Select(Part)) + " and " + Part(ks[^1]),
        };
        var whole = t.Diffs[0];
        string NamesOf(IEnumerable<(ObjectRecord? Record, Guid Id)> objects, int count) => count > Names
            ? Describe.Plural(count, "object")
            : string.Join(", ", objects.Select(o => Describe.Object(o.Record, o.Id)).Order(StringComparer.OrdinalIgnoreCase));

        foreach (var g in t.Missing.GroupBy(i => i.Layer).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
        {
            var items = g.ToList();
            string name = NamesOf(items.Select(i => (whole.ObjectA(i.Whole!.Value), i.Whole!.Value)), items.Count);
            string text = $"{Describe.Plural(items.Count, "object")} of the whole in none of the {Describe.Plural(t.Parts.Count, "part")}";
            rows.Add(TallyRow("missing:" + g.Key, ReviewGroupKind.Missing, ReviewStatus.Removed, RowFilter.Missing, name, text, g.Key,
                [.. items.Select(i => new ObjectPair(i.Whole, null))], null,
                new ReviewCard("Missing", name, "—", $"{GroupLabel(whole.Result, ReviewGroupKind.Missing)} · {Describe.Plural(items.Count, "object")}",
                    [CardChange.Described("parts", $"in none of the {Describe.Plural(t.Parts.Count, "part")}"), CardChange.Described("layer", g.Key)], [], [])));
        }
        foreach (var g in t.Doubled.GroupBy(i => (i.Layer, Where: Parts(i.Parts))).OrderBy(g => g.Key.Layer, StringComparer.OrdinalIgnoreCase).ThenBy(g => g.Key.Where, StringComparer.Ordinal))
        {
            var items = g.ToList();
            string name = NamesOf(items.Select(i => (whole.ObjectA(i.Whole!.Value), i.Whole!.Value)), items.Count);
            rows.Add(TallyRow($"doubled:{g.Key.Layer}:{g.Key.Where}", ReviewGroupKind.Doubled, ReviewStatus.Modified, RowFilter.Doubled, name, $"In {g.Key.Where}", g.Key.Layer,
                [.. items.Select(i => new ObjectPair(i.Whole, null))], null,
                new ReviewCard("In two parts", name, "—", $"{GroupLabel(whole.Result, ReviewGroupKind.Doubled)} · {Describe.Plural(items.Count, "object")}",
                    [CardChange.Described("parts", g.Key.Where), CardChange.Described("layer", g.Key.Layer)],
                    ["Each object of the whole must be in exactly one part."], [])));
        }
        foreach (var g in t.Extra.GroupBy(i => (Part: i.Parts[0], i.Layer)).OrderBy(g => g.Key.Part).ThenBy(g => g.Key.Layer, StringComparer.OrdinalIgnoreCase))
        {
            var items = g.ToList();
            var d = t.Diffs[g.Key.Part];
            string name = NamesOf(items.Select(i => (d.ObjectB(i.PartObject!.Value), i.PartObject!.Value)), items.Count);
            rows.Add(TallyRow($"extra:{g.Key.Part}:{g.Key.Layer}", ReviewGroupKind.Extra, ReviewStatus.Added, RowFilter.Extra, name,
                $"In {Part(g.Key.Part)}, not in the whole", g.Key.Layer,
                [.. items.Select(i => new ObjectPair(null, i.PartObject))], g.Key.Part,
                new ReviewCard("Extra", name, "—", $"{GroupLabel(whole.Result, ReviewGroupKind.Extra)} · {Describe.Plural(items.Count, "object")}",
                    [CardChange.Described("part", Part(g.Key.Part)), CardChange.Described("whole", $"not in {wholeLabel}")], [], [])));
        }
        foreach (var g in t.Changed.GroupBy(i => (Part: i.Parts[0], Set: i.Change!.Id)).OrderBy(g => g.Key.Part))
        {
            var items = g.ToList();
            var d = t.Diffs[g.Key.Part];
            var set = items[0].Change!;
            var pairs = items.Select(i => new ObjectPair(i.Whole, i.PartObject)).ToList();
            string name = NamesOf(items.Select(i => (d.ObjectA(i.Whole!.Value), i.Whole!.Value)), items.Count);
            var single = pairs.Count == 1 ? pairs[0] : (ObjectPair?)null;
            var geometry = single is { } p ? d.GeometryOf(p) : null;
            string change = set.Change is { Property: PropertyKind.BlockContent } bc ? $"block definition {bc.Key} changed"
                : set.Change is { } c ? Describe.Change(c, geometry) : "changed";
            string layers = Describe.Layers(items.Select(i => i.Layer).Distinct());
            var line = set.Change is not { } cc ? CardChange.Described("object", "changed")
                : cc.Property is PropertyKind.Transform or PropertyKind.Geometry ? CardChange.Described(Describe.Name(cc.Property), Describe.Change(cc, geometry, full: true))
                : cc.Property == PropertyKind.UserText ? new CardChange($"user text {cc.Key}", cc.From, cc.To)
                : cc.Property == PropertyKind.BlockContent ? CardChange.Described("block", $"definition {cc.Key} changed (the instance's own or one nested in it)")
                : new CardChange(Describe.Name(cc.Property), Describe.Value(cc.From, cc.FromSource), Describe.Value(cc.To, cc.ToSource));
            var weakest = items.Select(i => d.MatchOfA(i.Whole!.Value)).OfType<Match>().OrderByDescending(m => m.By).FirstOrDefault();
            rows.Add(TallyRow($"changed:{g.Key.Part}:{g.Key.Set}", ReviewGroupKind.Changed, ReviewStatus.Modified, RowFilter.Changed, name,
                $"{Capital(change)} · in {Part(g.Key.Part)}", layers, pairs, g.Key.Part,
                new ReviewCard("Changed", name, weakest is null ? "—" : Describe.Evidence(weakest),
                    $"{GroupLabel(whole.Result, ReviewGroupKind.Changed)} · {Describe.Plural(items.Count, "object")} · {Part(g.Key.Part)}",
                    [line], ["Splitting and merging never change an object: the whole and its part should hold it alike."], [])));
        }
        foreach (var g in t.Ambiguous.GroupBy(i => (Part: i.Parts[0], i.Layer)).OrderBy(g => g.Key.Part).ThenBy(g => g.Key.Layer, StringComparer.OrdinalIgnoreCase))
        {
            var items = g.ToList();
            var d = t.Diffs[g.Key.Part];
            string name = NamesOf(items.Select(i => (d.ObjectA(i.Whole!.Value), i.Whole!.Value)), items.Count);
            rows.Add(TallyRow($"ambiguous:{g.Key.Part}:{g.Key.Layer}", ReviewGroupKind.Ambiguous, ReviewStatus.Modified, RowFilter.Ambiguous, name,
                $"In {Part(g.Key.Part)}: {items[0].Detail}", g.Key.Layer,
                [.. items.Select(i => new ObjectPair(i.Whole, i.PartObject))], g.Key.Part,
                new ReviewCard("Ambiguous", name, "—", $"{GroupLabel(whole.Result, ReviewGroupKind.Ambiguous)} · {Describe.Plural(items.Count, "object")} · {Part(g.Key.Part)}",
                    [CardChange.Described("evidence", items[0].Detail ?? "the GUID and the geometry disagree")],
                    ["A tally never guesses: when the evidence disagrees, it fails. Tally the parts Split Model or Merge Models made in this definition, whose provenance decides."], [])));
        }
        foreach (var e in t.Events)
        {
            var ev = e.Event;
            rows.Add(new ReviewRow
            {
                Id = StableId.From("tally", "event", e.Part.ToString(System.Globalization.CultureInfo.InvariantCulture), ev.Id),
                Group = ReviewGroupKind.TableEvents,
                Status = ReviewStatus.Event,
                Filter = RowFilter.Events,
                Name = ev.Label,
                Description = $"{Describe.Event(ev)} · in {Part(e.Part)}",
                Layer = ev.Table.ToString().ToLowerInvariant() + " table",
                Badge = "—",
                Objects = [],
                Event = ev,
                Part = e.Part,
                Card = new ReviewCard("Table event", ev.Label, "—", $"Table events · {Part(e.Part)}", EventChanges(ev),
                    ["A table event never fails a tally: a rename from a prefix or a clash, say."], []),
            });
        }
        var order = new[] { ReviewGroupKind.Missing, ReviewGroupKind.Doubled, ReviewGroupKind.Extra, ReviewGroupKind.Changed, ReviewGroupKind.Ambiguous, ReviewGroupKind.TableEvents };
        var groups = order.Select(k => new ReviewGroup(k, k == ReviewGroupKind.TableEvents ? "Table events · never fail a tally" : GroupLabel(whole.Result, k),
            [.. rows.Where(r => r.Group == k)])).Where(g => g.Rows.Count > 0).ToList();
        string parts = Describe.Plural(t.Parts.Count, "part");
        string sentence = t.Pass
            ? $"{wholeLabel} vs its {parts}: {(t.Checked == 1 ? "its object is" : $"each of its {Describe.Plural(t.Checked, "object")} is")} in exactly one part, nothing lost, nothing doubled, nothing changed."
            : $"{wholeLabel} vs its {parts}: {string.Join("; ", t.Why)}.";
        if (t.Gate.Count > 0) sentence += $" Limited to the Gate's layers ({string.Join(", ", t.Gate)}).";
        string Accounted(TallyPart p) => string.Join(" · ", new[]
        {
            p.Source.Length > 0 && p.Source != p.Name ? p.Source : null,
            p.Extra > 0 ? $"{Describe.Count(p.Extra)} extra" : null,
        }.OfType<string>());
        return new Review(whole)
        {
            Header = $"{wholeLabel} → {parts}",
            Sentence = sentence,
            Chips =
            [
                new(ChipKind.Missing, t.Missing.Count, $"{Describe.Count(t.Missing.Count)} missing"),
                new(ChipKind.Doubled, t.Doubled.Count, $"{Describe.Count(t.Doubled.Count)} in two parts"),
                new(ChipKind.Extra, t.Extra.Count, $"{Describe.Count(t.Extra.Count)} extra"),
                new(ChipKind.Changed, t.Changed.Count, $"{Describe.Count(t.Changed.Count)} changed"),
                new(ChipKind.Ambiguous, t.Ambiguous.Count, $"{Describe.Count(t.Ambiguous.Count)} ambiguous"),
                new(ChipKind.Events, t.Events.Count, Describe.Plural(t.Events.Count, "table event")),
                new(ChipKind.Accounted, t.Accounted, $"{Describe.Count(t.Accounted)} accounted"),
            ],
            Groups = groups,
            Rows = [.. groups.SelectMany(g => g.Rows)],
            UnchangedSummary = $"{Describe.Count(t.Accounted)} of {Describe.Plural(t.Checked, "object")} of the whole {(t.Accounted == 1 ? "is" : "are")} each in exactly one part, unchanged." +
                (t.Notes.Count > 0 ? " " + string.Join(" ", t.Notes) : ""),
            Unchanged = [.. t.Parts.Select(p => new UnchangedLayer(p.Name, p.Matched, p.Objects, 0, Accounted(p)))],
            TallyResult = t,
            Filters = TallyFilters,
        };
    }

    private static ReviewRow TallyRow(string key, ReviewGroupKind group, ReviewStatus status, RowFilter filter, string name, string description,
        string layer, IReadOnlyList<ObjectPair> objects, int? part, ReviewCard card) => new()
        {
            Id = StableId.From("tally", key),
            Group = group,
            Status = status,
            Filter = filter,
            Name = name,
            Description = description,
            Layer = layer,
            Badge = card.Badge,
            Objects = objects,
            Part = part,
            Card = card,
        };
}
