namespace DittoHopper.Core;

/// <summary>What a review row is about, and so the colour it is drawn in.</summary>
public enum ReviewStatus { Modified, Added, Removed, Event, Pairing }

/// <summary>The Changes tab's two sections: the model's tables and document, then its objects.</summary>
public enum ReviewSection { Model, Objects }

/// <summary>How the Objects section lists its rows: one per change set, or one per object with its changes joined.</summary>
public enum ObjectGrouping { ByChange, ByObject }

/// <summary>
/// The sub-groups of the Changes tab, in display order. Model: one per table, then the document. Objects: Geometry and
/// Attributes (By object: Geometry and Attributes only); a tally's Missing, Doubled, Extra, Changed and Ambiguous.
/// </summary>
public enum ReviewGroupKind { Layers, Blocks, Materials, Linetypes, Groups, Document, Geometry, Attributes, AttributesOnly, Missing, Doubled, Extra, Changed, Ambiguous }

public enum ChipKind { NeedsLook, Modified, Added, Removed, Events, Unchanged, Missing, Doubled, Extra, Changed, Accounted, Ambiguous }

/// <summary>One count on the panel's filter chips and in its one-line summary: "2 need a look", "4 modified".</summary>
public sealed record ReviewChip(ChipKind Kind, int Count, string Text);

/// <summary>
/// One row of the Changes tab: a change set or a table event; a user-text key or the document's user text (several);
/// one object with all its changes (By object); or a child row (a value of a user-text key, an instance of an edited
/// block). Objects are the pairs to focus, isolate, zoom to and select: a set's own objects; for a table event, the
/// objects it changed (through the layer, block, material or linetype they use, or as the root cause of their own change).
/// </summary>
public sealed record ReviewRow
{
    public required string Id { get; init; }
    public required ReviewGroupKind Group { get; init; }

    /// <summary>Model or Objects, from the sub-group.</summary>
    public ReviewSection Section => Review.SectionOf(Group);

    /// <summary>Not yet intended, and flagged: sorted first in its sub-group, and what the Needs a look chip hides.</summary>
    public bool NeedsLook { get; init; }

    /// <summary>A layer shown, hidden, locked or unlocked: listed, but never failing a gate (<see cref="Core.Gate.Ignorable"/>).</summary>
    public bool Ignorable { get; init; }

    /// <summary>Rows under this one, shown when it is expanded: a user-text key's value changes, an edited block's instances.</summary>
    public IReadOnlyList<ReviewRow> Children { get; init; } = [];

    /// <summary>What the row is focused by, when its <see cref="Set"/> or <see cref="Event"/> doesn't say (<see cref="PanelState.Identity"/>).</summary>
    public string? Key { get; init; }

    /// <summary>Every change set the row stands for: its own set; a key's or an object's sets; the instance changes an edited block causes.</summary>
    public IReadOnlyList<ChangeSet> Sets { get; init; } = [];

    /// <summary>Every table event the row stands for: its event; the document's user-text keys.</summary>
    public IReadOnlyList<TableEvent> Events { get; init; } = [];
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

public sealed record ReviewGroup(ReviewGroupKind Kind, string Label, IReadOnlyList<ReviewRow> Rows)
{
    public ReviewSection Section => Review.SectionOf(Kind);
}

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
    IReadOnlyList<CardChange> Changed, IReadOnlyList<string> Why, IReadOnlyList<string> Unchanged)
{
    /// <summary>The notes' changed lines ("- old", "+ new"), at most <see cref="Review.DiffLines"/> of them.</summary>
    public IReadOnlyList<DiffLine> Diff { get; init; } = [];
}

/// <summary>
/// One A layer on the Unchanged tab: of its <see cref="Objects"/>, how many came through identical, how many of those
/// look different only through a table entry they use, and the first few names.
/// </summary>
public sealed record UnchangedLayer(string Path, int Identical, int Objects, int ThroughTables, string Names);

/// <summary>
/// One layer's high-level change summary for the clickable Layers tab: counts of modified, added and removed objects
/// plus layer/block events on that layer, sorted with changed layers first so reviewers can drill straight into a layer.
/// </summary>
public sealed record LayerOverview(
    string Path, int Objects, int Modified, int Added, int Removed, int Events, int NeedsLook, bool Touched);

/// <summary>
/// The one presentation of a diff that Model Diff's panel and the Grasshopper text share: the summary, the count chips,
/// the Changes tab's two sections (Model: the tables and the document; Objects: Geometry and Attributes, by change or by
/// object), each row's card, the Unchanged tab and an optional gate. Plain data, built once per result; every text comes
/// from <see cref="Describe"/>, <see cref="DiffSummary"/> and <see cref="Detectors"/>.
/// </summary>
public sealed class Review
{
    /// <summary>Most names listed for one row or one layer; the rest are counted.</summary>
    public const int Names = 3;
    /// <summary>Most lines in a card's <c>Changed</c> list.</summary>
    public const int CardChanges = 12;
    /// <summary>Most changed lines a notes card shows.</summary>
    public const int DiffLines = 12;

    private Review(DiffIndex run) => Run = run;

    public DiffIndex Run { get; }
    /// <summary>Where A and B came from, the units and the tolerance.</summary>
    public string Header { get; private init; } = "";
    public string Sentence { get; private init; } = "";
    public IReadOnlyList<ReviewChip> Chips { get; private init; } = [];

    /// <summary>The Model section's sub-groups: one per table with events, then the document.</summary>
    public IReadOnlyList<ReviewGroup> ModelGroups { get; private init; } = [];

    private IReadOnlyList<ReviewGroup> byChange = [];
    private Lazy<IReadOnlyList<ReviewGroup>> byObject = new(() => []);
    private IReadOnlyList<ReviewRow>? rowsByChange, rowsByObject;
    private IReadOnlyDictionary<string, TableEvent>? eventsById;

    /// <summary>The Objects section's sub-groups, by change (Geometry, Attributes) or by object (Geometry, Attributes only).</summary>
    public IReadOnlyList<ReviewGroup> ObjectGroups(ObjectGrouping grouping) => grouping == ObjectGrouping.ByObject ? byObject.Value : byChange;

    /// <summary>Every sub-group in display order: Model's, then Objects' in <paramref name="grouping"/>.</summary>
    public IReadOnlyList<ReviewGroup> GroupsOf(ObjectGrouping grouping) => [.. ModelGroups, .. ObjectGroups(grouping)];

    /// <summary>The sub-groups by change.</summary>
    public IReadOnlyList<ReviewGroup> Groups => GroupsOf(ObjectGrouping.ByChange);

    /// <summary>Every top-level row in display order (children are under their rows), in <paramref name="grouping"/>.</summary>
    public IReadOnlyList<ReviewRow> RowsOf(ObjectGrouping grouping) => grouping == ObjectGrouping.ByObject
        ? rowsByObject ??= [.. GroupsOf(grouping).SelectMany(g => g.Rows)]
        : rowsByChange ??= [.. GroupsOf(grouping).SelectMany(g => g.Rows)];

    /// <summary>Every top-level row by change: what Changes passes on (through the chips).</summary>
    public IReadOnlyList<ReviewRow> Rows => RowsOf(ObjectGrouping.ByChange);

    /// <summary>The By change / By object switch applies: a diff's; a tally has one grouping.</summary>
    public bool Groupable => TallyResult is null;

    /// <summary>The Unchanged tab's opening line: what was checked and found identical.</summary>
    public string UnchangedSummary { get; private init; } = "";
    public IReadOnlyList<UnchangedLayer> Unchanged { get; private init; } = [];
    /// <summary>High-level per-layer summary for the clickable Layers drill-down tab (changed layers first).</summary>
    public IReadOnlyList<LayerOverview> Layers { get; private init; } = [];
    /// <summary>The gate on the layers given to <see cref="Build"/>, or null without one.</summary>
    public GateResult? Gate { get; private init; }

    /// <summary>True when <paramref name="row"/> touches <paramref name="layerPath"/> or any of its sublayers.</summary>
    public bool RowTouchesLayer(ReviewRow row, string layerPath)
    {
        if (string.IsNullOrEmpty(layerPath)) return true;
        for (int i = 0; i < row.Objects.Count; i++)
            if (PairTouchesLayer(row.Objects[i], layerPath)) return true;
        for (int i = 0; i < row.Events.Count; i++)
            if (EventTouchesLayer(row.Events[i], layerPath)) return true;
        if (row.Set?.Layer is { } setLayer && DiffIndex.IsUnder(setLayer, layerPath)) return true;
        return false;
    }

    /// <summary>True when either side of <paramref name="pair"/> sits on <paramref name="layerPath"/> or a sublayer.</summary>
    public bool PairTouchesLayer(ObjectPair pair, string layerPath)
    {
        if (string.IsNullOrEmpty(layerPath)) return true;
        if (pair.B is Guid b && DiffIndex.IsUnder(Run.LayerOfB(b), layerPath)) return true;
        if (pair.A is Guid a && DiffIndex.IsUnder(Run.LayerOfA(a), layerPath)) return true;
        return false;
    }

    private bool EventTouchesLayer(TableEvent e, string layerPath)
    {
        if (e.Table != TableKind.Layer) return false;
        if (DiffIndex.IsUnder(e.Label, layerPath)) return true;
        if (e.A is Guid a && Run.LayerPathsA.TryGetValue(a, out var pa) && DiffIndex.IsUnder(pa, layerPath)) return true;
        if (e.B is Guid b && Run.LayerPathsB.TryGetValue(b, out var pb) && DiffIndex.IsUnder(pb, layerPath)) return true;
        for (int i = 0; i < e.Shares.Count; i++)
            if (DiffIndex.IsUnder(e.Shares[i].Label, layerPath)) return true;
        return false;
    }

    /// <summary>The tally this review presents (<see cref="Tally"/>), or null for a diff.</summary>
    public TallyResult? TallyResult { get; private init; }

    /// <summary>The chips, in order: a diff's (needs a look, modified, added, removed, model) or a tally's.</summary>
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

    /// <summary>Model for the tables and the document, Objects for the rest.</summary>
    public static ReviewSection SectionOf(ReviewGroupKind kind) => kind <= ReviewGroupKind.Document ? ReviewSection.Model : ReviewSection.Objects;

    /// <summary>
    /// Builds the review of one diff. <paramref name="gate"/> is a QA gate (Model Diff's Gate): layer patterns, one
    /// per item; none means no gate (not the whole model, which every change would fail).
    /// </summary>
    public static Review Build(DiffIndex run, IEnumerable<string>? gate = null)
    {
        var r = run.Result;
        // An instance whose only change comes through an edited definition (nested in its own) is listed under that
        // definition's Model row, as its child, never under Objects.
        var caused = new Dictionary<string, List<ChangeSet>>(StringComparer.Ordinal);
        var objectSets = new List<ChangeSet>(r.ChangeSets.Count);
        for (int i = 0; i < r.ChangeSets.Count; i++)
        {
            var s = r.ChangeSets[i];
            if (s.Change?.Property == PropertyKind.BlockContent && s.RootCauseEventId is { } causeId)
            {
                if (!caused.TryGetValue(causeId, out var list)) caused[causeId] = list = [];
                list.Add(s);
            }
            else objectSets.Add(s);
        }

        var eventsById = new Dictionary<string, TableEvent>(r.TableEvents.Count, StringComparer.Ordinal);
        for (int i = 0; i < r.TableEvents.Count; i++) eventsById.TryAdd(r.TableEvents[i].Id, r.TableEvents[i]);
        var tableMatches = new Dictionary<(TableKind, Guid), TableMatch>(r.TableMatches.Count);
        for (int i = 0; i < r.TableMatches.Count; i++)
        {
            var m = r.TableMatches[i];
            tableMatches.TryAdd((m.Table, m.A), m);
        }

        var model = new List<ReviewRow>(r.TableEvents.Count);
        List<TableEvent>? docText = null;
        for (int i = 0; i < r.TableEvents.Count; i++)
        {
            var e = r.TableEvents[i];
            if (IsDocumentText(e)) (docText ??= []).Add(e);
            else model.Add(EventRow(run, e, caused.GetValueOrDefault(e.Id) ?? (IReadOnlyList<ChangeSet>)[], tableMatches));
        }
        if (docText is not null) model.Add(DocumentTextRow(docText));

        var userTextByKey = new Dictionary<string, List<ChangeSet>>(StringComparer.Ordinal);
        for (int i = 0; i < objectSets.Count; i++)
        {
            var s = objectSets[i];
            if (s.Change is { Property: PropertyKind.UserText, Key: { } key })
            {
                if (!userTextByKey.TryGetValue(key, out var list)) userTextByKey[key] = list = [];
                list.Add(s);
            }
        }
        var byChange = new List<ReviewRow>(objectSets.Count);
        var keys = new HashSet<string>(userTextByKey.Count, StringComparer.Ordinal);
        for (int i = 0; i < objectSets.Count; i++)
        {
            var s = objectSets[i];
            // User text: one row per key, where its first set was, with a child per value change.
            if (s.Change is { Property: PropertyKind.UserText, Key: { } key })
            {
                if (keys.Add(key)) byChange.Add(UserTextRow(run, key, userTextByKey[key]));
            }
            else byChange.Add(SetRow(run, s, eventsById));
        }

        var modelGroups = Grouped(r, model);
        var changeGroups = Grouped(r, byChange);
        int needs = 0;
        for (int i = 0; i < modelGroups.Count; i++)
        {
            var rows = modelGroups[i].Rows;
            for (int j = 0; j < rows.Count; j++) if (rows[j].NeedsLook) needs++;
        }
        for (int i = 0; i < changeGroups.Count; i++)
        {
            var rows = changeGroups[i].Rows;
            for (int j = 0; j < rows.Count; j++) if (rows[j].NeedsLook) needs++;
        }
        var patterns = new LayerPatterns(gate ?? []);
        var (unchangedSummary, unchangedLayers) = BuildUnchanged(run);
        var layerOverview = BuildLayerOverview(run, eventsById);
        return new Review(run)
        {
            eventsById = eventsById,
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
            ModelGroups = modelGroups,
            byChange = changeGroups,
            byObject = new Lazy<IReadOnlyList<ReviewGroup>>(() => Grouped(r, ObjectRows(run, objectSets))),
            UnchangedSummary = unchangedSummary,
            Unchanged = unchangedLayers,
            Layers = layerOverview,
            Gate = patterns.MatchesAll ? null : Core.Gate.Check(run, patterns),
        };
    }

    private static List<LayerOverview> BuildLayerOverview(DiffIndex run, Dictionary<string, TableEvent> eventsById)
    {
        var r = run.Result;
        if (r.Layers.Count == 0) return [];
        var setsById = new Dictionary<string, ChangeSet>(r.ChangeSets.Count, StringComparer.Ordinal);
        for (int i = 0; i < r.ChangeSets.Count; i++) setsById.TryAdd(r.ChangeSets[i].Id, r.ChangeSets[i]);

        var list = new List<LayerOverview>(r.Layers.Count);
        for (int i = 0; i < r.Layers.Count; i++)
        {
            var lr = r.Layers[i];
            var modObjs = new HashSet<ObjectPair>();
            int added = 0, removed = 0, needsLook = 0;
            for (int si = 0; si < lr.ChangeSets.Count; si++)
            {
                if (!setsById.TryGetValue(lr.ChangeSets[si], out var cs)) continue;
                if (cs.NeedsLook) needsLook++;
                for (int oi = 0; oi < cs.Objects.Count; oi++)
                {
                    var p = cs.Objects[oi];
                    bool onThis = (lr.A is Guid la && p.A is Guid oa && run.ObjectA(oa)?.LayerId == la)
                        || (lr.B is Guid lb && p.B is Guid ob && run.ObjectB(ob)?.LayerId == lb);
                    if (!onThis) continue;
                    if (cs.Kind == ChangeKind.Added) added++;
                    else if (cs.Kind == ChangeKind.Removed) removed++;
                    else if (!Describe.IsPairing(cs)) modObjs.Add(p);
                }
            }
            for (int ei = 0; ei < lr.Events.Count; ei++)
                if (eventsById.TryGetValue(lr.Events[ei], out var ev) && ev.NeedsLook) needsLook++;
            bool touched = lr.ChangeSets.Count > 0 || lr.Events.Count > 0;
            list.Add(new LayerOverview(lr.Path, lr.Objects, modObjs.Count, added, removed, lr.Events.Count, needsLook, touched));
        }
        return [.. list
            .OrderByDescending(l => l.NeedsLook > 0)
            .ThenByDescending(l => l.Touched)
            .ThenByDescending(l => l.Modified + l.Added + l.Removed + l.Events)
            .ThenBy(l => l.Path, StringComparer.OrdinalIgnoreCase)];
    }

    private static bool IsDocumentText(TableEvent e) => e is { Table: TableKind.Document, Property: PropertyKind.UserText };

    /// <summary>Rows into their sub-groups, in the sub-groups' order; within one, rows that need a look first (a stable sort).</summary>
    private static List<ReviewGroup> Grouped(DiffResult r, IEnumerable<ReviewRow> rows) => [.. rows
        .GroupBy(x => x.Group).OrderBy(g => g.Key)
        .Select(g => new ReviewGroup(g.Key, GroupLabel(r, g.Key), [.. g.OrderByDescending(x => x.NeedsLook)]))];

    public static string GroupLabel(DiffResult r, ReviewGroupKind kind) => kind switch
    {
        ReviewGroupKind.AttributesOnly => "Attributes only",
        ReviewGroupKind.Missing => "Missing: in no part",
        ReviewGroupKind.Doubled => "In two parts",
        ReviewGroupKind.Extra => "Extra: not in the whole",
        ReviewGroupKind.Ambiguous => "Ambiguous: the GUID and the geometry disagree",
        _ => kind.ToString(),
    };

    private static ReviewGroupKind GroupOf(TableKind table) => table switch
    {
        TableKind.Layer => ReviewGroupKind.Layers,
        TableKind.Block => ReviewGroupKind.Blocks,
        TableKind.Material => ReviewGroupKind.Materials,
        TableKind.Linetype => ReviewGroupKind.Linetypes,
        TableKind.Group => ReviewGroupKind.Groups,
        _ => ReviewGroupKind.Document,
    };

    /// <summary>
    /// What changed the object itself: added, removed, placed, reshaped (text content included), swapped for another
    /// block, a nested block edited, or paired by a fuzzy match. Everything else (layer, name, colour, material, linetype,
    /// print width, display order, user text, groups) is an attribute.
    /// </summary>
    public static bool IsGeometry(ChangeSet s) => s.Kind != ChangeKind.Modified
        || s.Change?.Property is null or PropertyKind.Transform or PropertyKind.Geometry or PropertyKind.Block or PropertyKind.BlockContent or PropertyKind.Pairing;

    private static ReviewRow EventRow(DiffIndex run, TableEvent e, IReadOnlyList<ChangeSet> caused,
        Dictionary<(TableKind, Guid), TableMatch> tableMatches)
    {
        var objects = run.ObjectsOf(e);
        int count = e.AffectedObjects > 0 ? e.AffectedObjects : objects.Count;
        // An edited definition lists its instances as children: the objects it changes, B's when they are there.
        IReadOnlyList<ReviewRow> children = [];
        if (e is { Table: TableKind.Block, Property: PropertyKind.Content })
        {
            var byPair = new Dictionary<ObjectPair, List<ChangeSet>>();
            for (int i = 0; i < caused.Count; i++)
            {
                var cs = caused[i];
                for (int j = 0; j < cs.Objects.Count; j++)
                {
                    var p = cs.Objects[j];
                    if (!byPair.TryGetValue(p, out var list)) byPair[p] = list = [];
                    list.Add(cs);
                }
            }
            var kids = new List<ReviewRow>(objects.Count);
            for (int i = 0; i < objects.Count; i++)
            {
                var p = objects[i];
                kids.Add(InstanceRow(run, e, p, byPair.GetValueOrDefault(p) ?? (IReadOnlyList<ChangeSet>)[]));
            }
            children = [.. kids.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase)];
        }
        IReadOnlyList<string> flags;
        if (e.Flags.Count == 0 && caused.All(s => s.Flags.Count == 0)) flags = [];
        else flags = [.. e.Flags.Concat(caused.SelectMany(s => s.Flags)).Distinct().Select(Detectors.Label)];
        return new ReviewRow
        {
            Id = e.Id,
            Group = GroupOf(e.Table),
            Status = ReviewStatus.Event,
            Name = e is { Table: TableKind.Document, Property: PropertyKind.Notes } ? "Notes" : e.Label,
            Description = Describe.Event(e, count: false),
            Layer = count > 0 ? Describe.Plural(count, Describe.Affected(e)) : "",
            // The instance changes the definition causes carry their own flags (on a locked layer, say): the row needs a look
            // when the definition or any instance does (review round 1, item 3).
            Flags = flags,
            NeedsLook = e.NeedsLook || caused.Any(s => s.NeedsLook),
            Ignorable = Core.Gate.Ignorable(e),
            Badge = EventBadge(tableMatches, e),
            Objects = objects,
            Event = e,
            Events = [e],
            Sets = caused,
            Children = children,
        };
    }

    private static ReviewRow InstanceRow(DiffIndex run, TableEvent e, ObjectPair p, IReadOnlyList<ChangeSet> sets) => new()
    {
        Id = PairId("instance", p, e.Id),
        Key = $"instance:{e.Id}:{p.A:N}:{p.B:N}",
        Group = ReviewGroupKind.Blocks,
        Status = ReviewStatus.Event,
        Name = NamesOf(run, p),
        Description = (p.B is Guid b ? run.LayerOfB(b) : run.LayerOfA(p.A!.Value)) ?? "",
        Badge = Badge(run, p),
        Objects = [p],
        Events = [e],
        Sets = sets,
        Flags = FlagsOf(sets),
        NeedsLook = sets.Any(s => s.NeedsLook),
    };

    /// <summary>The document's user text: one row, a card line per key.</summary>
    private static ReviewRow DocumentTextRow(IReadOnlyList<TableEvent> events)
    {
        var parts = events.Select(e => e.Kind switch
        {
            TableEventKind.Added => $"+ {e.Label}",
            TableEventKind.Removed => $"− {e.Label}",
            _ => $"{e.Label} {e.From} → {e.To}",
        }).ToList();
        return new ReviewRow
        {
            Id = StableId.From("document", "usertext"),
            Key = "document:usertext",
            Group = ReviewGroupKind.Document,
            Status = ReviewStatus.Event,
            Name = "User text",
            Description = string.Join(" · ", parts.Take(Names)) + (parts.Count > Names ? $" and {Describe.Count(parts.Count - Names)} more" : ""),
            Layer = Describe.Plural(events.Count, "key"),
            Badge = "—",
            Events = events,
        };
    }

    private static ReviewRow SetRow(DiffIndex run, ChangeSet s, IReadOnlyDictionary<string, TableEvent> eventsById)
    {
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
        if (s.RootCauseEventId is { } id && eventsById.TryGetValue(id, out var cause))
            description += " · cause: " + Describe.Cause(cause);
        return new ReviewRow
        {
            Id = s.Id,
            Group = IsGeometry(s) ? ReviewGroupKind.Geometry : ReviewGroupKind.Attributes,
            Status = status,
            Name = NamesOf(run, s.Objects),
            Description = description,
            Layer = s.Layer ?? Describe.Layers(run.LayersOf(s)),
            Flags = FlagsOf(s),
            NeedsLook = s.NeedsLook,
            Badge = Badge(run, s.Objects),
            Objects = s.Objects,
            Set = s,
            Sets = [s],
        };
    }

    /// <summary>
    /// One user-text key on objects (By change): "User text · status", changed on 5 objects, with a child row per value
    /// change ("wip → issued", ×4), each with its own objects.
    /// </summary>
    private static ReviewRow UserTextRow(DiffIndex run, string key, IReadOnlyList<ChangeSet> sets)
    {
        // A child per value change, and apart for the sets that need a look: the Needs a look chip then hides exactly those.
        var children = sets.GroupBy(s => (s.Change!.From, s.Change.To, s.NeedsLook)).Select(g =>
        {
            var objects = g.SelectMany(s => s.Objects).Distinct().ToList();
            var (from, to, look) = g.Key;
            string id = StableId.From("usertext", key, from, to, look ? "look" : null);
            return new ReviewRow
            {
                // The id is length-prefixed, so keys and values with separators in them can't collide (review round 1, item 7).
                Id = id,
                Key = id,
                Group = ReviewGroupKind.Attributes,
                Status = ReviewStatus.Modified,
                Name = $"{from ?? "—"} → {to ?? "—"}",
                Description = NamesOf(run, objects, list: true),
                Layer = "×" + Describe.Count(objects.Count),
                Flags = FlagsOf(g),
                NeedsLook = look,
                Badge = Badge(run, objects),
                Objects = objects,
                Sets = [.. g],
            };
        }).OrderByDescending(c => c.NeedsLook).ThenByDescending(c => c.Objects.Count).ThenBy(c => c.Name, StringComparer.Ordinal).ToList();
        var all = sets.SelectMany(s => s.Objects).Distinct().ToList();
        string verb = sets.All(s => s.Change!.From is null) ? "added on" : sets.All(s => s.Change!.To is null) ? "removed from" : "changed on";
        return new ReviewRow
        {
            Id = StableId.From("usertext", key),
            Key = "usertext:" + key,
            Group = ReviewGroupKind.Attributes,
            Status = ReviewStatus.Modified,
            Name = "User text · " + key,
            Description = $"{Capital(verb)} {Describe.Plural(all.Count, "object")}",
            Layer = Describe.Plural(sets.Select(s => (s.Change!.From, s.Change.To)).Distinct().Count(), "value"),
            Flags = FlagsOf(sets),
            NeedsLook = sets.Any(s => s.NeedsLook),
            Badge = Badge(run, all),
            Objects = all,
            Sets = sets,
            Children = children,
        };
    }

    /// <summary>
    /// By object: one row per object (pair), its changes joined in the description. Under Geometry when any of its changes
    /// is (<see cref="IsGeometry"/>), else under Attributes only.
    /// </summary>
    private static IEnumerable<ReviewRow> ObjectRows(DiffIndex run, IReadOnlyList<ChangeSet> sets)
    {
        var order = new List<ObjectPair>();
        var of = new Dictionary<ObjectPair, List<ChangeSet>>();
        for (int i = 0; i < sets.Count; i++)
        {
            var s = sets[i];
            var objs = s.Objects;
            for (int j = 0; j < objs.Count; j++)
            {
                var p = objs[j];
                if (!of.TryGetValue(p, out var list)) { of[p] = list = []; order.Add(p); }
                list.Add(s);
            }
        }
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < order.Count; i++)
        {
            var p = order[i];
            var list = of[p];
            var geometry = run.GeometryOf(p);
            bool hasAdded = false, hasRemoved = false, allPairing = true, anyGeometry = false, anyLook = false;
            sb.Clear();
            for (int j = 0; j < list.Count; j++)
            {
                var s = list[j];
                if (s.Kind == ChangeKind.Added) hasAdded = true;
                else if (s.Kind == ChangeKind.Removed) hasRemoved = true;
                if (!Describe.IsPairing(s)) allPairing = false;
                if (IsGeometry(s)) anyGeometry = true;
                if (s.NeedsLook) anyLook = true;
                if (j > 0) sb.Append(" · ");
                sb.Append(s.Kind switch
                {
                    ChangeKind.Added => "added",
                    ChangeKind.Removed => "removed",
                    _ => s.Change is { } c ? Describe.Change(c, geometry) : "changed",
                });
            }
            var status = hasAdded ? ReviewStatus.Added
                : hasRemoved ? ReviewStatus.Removed
                : allPairing ? ReviewStatus.Pairing : ReviewStatus.Modified;
            yield return new ReviewRow
            {
                Id = PairId("object", p),
                Key = $"object:{p.A:N}:{p.B:N}",
                Group = anyGeometry ? ReviewGroupKind.Geometry : ReviewGroupKind.AttributesOnly,
                Status = status,
                Name = NamesOf(run, p),
                Description = Capital(sb.ToString()),
                Layer = (p.B is Guid b ? run.LayerOfB(b) : run.LayerOfA(p.A!.Value)) ?? "",
                Flags = FlagsOf(list),
                NeedsLook = anyLook,
                Badge = Badge(run, p),
                Objects = [p],
                Set = list.Count == 1 ? list[0] : null,
                Sets = list,
            };
        }
    }

    private static string PairId(string prefix, ObjectPair p, string? first = null)
    {
        var hash = new System.IO.Hashing.XxHash64();
        if (first is not null) StableId.AppendPart(hash, first);
        StableId.AppendGuidN(hash, p.A);
        StableId.AppendGuidN(hash, p.B);
        return StableId.Finish(prefix, hash);
    }

    /// <summary>Detector flags as labels, once each; a pairing's fuzzy-match flag is left out (its description says it).</summary>
    private static IReadOnlyList<string> FlagsOf(ChangeSet s)
    {
        if (s.Flags.Count == 0 || Describe.IsPairing(s)) return [];
        if (s.Flags.Count == 1) return [Detectors.Label(s.Flags[0])];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>(s.Flags.Count);
        for (int i = 0; i < s.Flags.Count; i++)
            if (seen.Add(s.Flags[i])) result.Add(Detectors.Label(s.Flags[i]));
        return result;
    }

    private static IReadOnlyList<string> FlagsOf(IEnumerable<ChangeSet> sets)
    {
        if (sets is IReadOnlyList<ChangeSet> list)
        {
            bool any = false;
            for (int i = 0; i < list.Count; i++)
                if (list[i].Flags.Count > 0 && !Describe.IsPairing(list[i])) { any = true; break; }
            if (!any) return [];
        }
        HashSet<string>? seen = null;
        List<string>? result = null;
        foreach (var s in sets)
        {
            if (s.Flags.Count == 0 || Describe.IsPairing(s)) continue;
            for (int i = 0; i < s.Flags.Count; i++)
            {
                string f = s.Flags[i];
                if ((seen ??= new HashSet<string>(StringComparer.Ordinal)).Add(f))
                    (result ??= []).Add(Detectors.Label(f));
            }
        }
        return result ?? (IReadOnlyList<string>)[];
    }

    private static string NamesOf(DiffIndex run, ObjectPair p) =>
        p.B is Guid b ? Describe.Object(run.ObjectB(b), b) : Describe.Object(run.ObjectA(p.A!.Value), p.A.Value);

    /// <summary>The objects' names, sorted, or "212 objects" past <see cref="Names"/>; with <paramref name="list"/>, "A, B, C and 2 more".</summary>
    private static string NamesOf(DiffIndex run, IReadOnlyList<ObjectPair> objects, bool list = false)
    {
        int count = objects.Count;
        if (count == 0) return "";
        if (count == 1) return NamesOf(run, objects[0]);
        if (count > Names && !list) return Describe.Plural(count, "object");
        var cmp = StringComparer.OrdinalIgnoreCase;
        string? n0 = null, n1 = null, n2 = null;
        for (int i = 0; i < count; i++)
        {
            string s = NamesOf(run, objects[i]);
            if (n0 is null || cmp.Compare(s, n0) < 0) { n2 = n1; n1 = n0; n0 = s; }
            else if (n1 is null || cmp.Compare(s, n1) < 0) { n2 = n1; n1 = s; }
            else if (n2 is null || cmp.Compare(s, n2) < 0) { n2 = s; }
        }
        return count switch
        {
            2 => $"{n0}, {n1}",
            3 => $"{n0}, {n1}, {n2}",
            _ => $"{n0}, {n1}, {n2} and {Describe.Count(count - Names)} more",
        };
    }

    private static string Badge(DiffIndex run, ObjectPair p)
    {
        var m = p.A is Guid a ? run.MatchOfA(a) : null;
        return m is null ? "—" : Describe.Evidence(m);
    }

    /// <summary>The weakest evidence among the pairs, so a fuzzy pairing never hides behind a certain one.</summary>
    private static string Badge(DiffIndex run, IReadOnlyList<ObjectPair> objects)
    {
        Match? weakest = null;
        for (int i = 0; i < objects.Count; i++)
        {
            if (objects[i].A is not Guid a) continue;
            var m = run.MatchOfA(a);
            if (m is null) continue;
            if (weakest is null || m.By > weakest.By || (m.By == weakest.By && m.Confidence < weakest.Confidence))
                weakest = m;
        }
        return weakest is null ? "—" : Describe.Evidence(weakest);
    }

    private static string EventBadge(Dictionary<(TableKind, Guid), TableMatch> tableMatches, TableEvent e)
    {
        var m = e.A is Guid a && tableMatches.TryGetValue((e.Table, a), out var found) ? found : null;
        return m?.By switch
        {
            null => "—",
            TableMatchedBy.Id => "id",
            TableMatchedBy.Path => "path",
            TableMatchedBy.Name => "name",
            var by => $"{by.ToString()!.ToLowerInvariant()} {m.Confidence.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)}",
        };
    }

    /// <summary>The card for a row of this review.</summary>
    public ReviewCard Card(ReviewRow row)
    {
        if (row.Card is { } made) return made;
        var r = Run.Result;
        string status = row.Status switch
        {
            ReviewStatus.Event => row.Event is null && row.Objects.Count > 0 ? "Instance" : "Model",
            var s => s.ToString(),
        };
        int count = row.Event is { } e && e.AffectedObjects > 0 ? e.AffectedObjects : row.Objects.Count;
        string noun = row.Event is { } ev ? Describe.Affected(ev) : "object";
        string meta = $"{GroupLabel(r, row.Group)} · {Describe.Plural(count, noun)}";

        var why = new List<string>();
        var flags = row.Sets.SelectMany(s => s.Flags.Where(f => !(Describe.IsPairing(s) && f == Detectors.FuzzyMatch)))
            .Concat(row.Events.SelectMany(x => x.Flags)).Distinct();
        why.AddRange(flags.Select(Detectors.Describe));
        if (row.Event is null)
            foreach (var id in row.Sets.Select(s => s.RootCauseEventId).OfType<string>().Distinct())
            {
                var cause = eventsById is not null ? eventsById.GetValueOrDefault(id) : r.TableEvents.FirstOrDefault(x => x.Id == id);
                if (cause is not null) why.Add("Cause: " + Describe.Cause(cause) + ".");
            }
        if (row.Event is { } t)
        {
            if (t is { Table: TableKind.Layer, Kind: TableEventKind.PropertyChanged, AffectedObjects: > 0 }
                && t.Property is PropertyKind.Color or PropertyKind.Material or PropertyKind.Linetype or PropertyKind.PrintWidth)
                why.Add($"{Describe.Plural(t.AffectedObjects, "object")} take their {Describe.Name(t.Property)} from the layer, so they look " +
                    "different though their own settings did not change.");
            if (t.Inferred)
                why.Add($"Matched by the objects on it, not by id, path or name: confidence {t.Confidence.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)}.");
            if (row.Children.Count > 0)
                why.Add("Its instances are listed here; one with a change of its own is under Objects too.");
        }
        if (row.Ignorable)
            why.Add("Visibility and lock changes are listed but never fail a gate. Add \"visibility\" or \"lock\" to Diff Settings' Ignore to hide them.");
        if (row.Events.Any(x => x.Table == TableKind.Document))
            why.Add("The document's user text and notes are on no layer, so they never fail a gate.");

        List<CardChange> changed;
        // Every event line: the document's user text lists every key, however many (review round 1, item 9).
        if (row.Events.Count > 0) changed = [.. row.Events.SelectMany(EventChanges)];
        else
        {
            // The row's own changes first, then anything else that changed on the same objects.
            var seenIds = new HashSet<string>(StringComparer.Ordinal);
            var seenChanges = new HashSet<CardChange>();
            changed = new List<CardChange>(Math.Min(CardChanges, row.Sets.Count + 4));
            var single = row.Objects.Count == 1 ? row.Objects[0] : (ObjectPair?)null;
            bool AddSet(ChangeSet s)
            {
                if (!seenIds.Add(s.Id)) return false;
                var cc = SetChange(s, single);
                if (seenChanges.Add(cc))
                {
                    changed.Add(cc);
                    if (changed.Count >= CardChanges) return true;
                }
                return false;
            }
            bool full = false;
            for (int i = 0; i < row.Sets.Count && !full; i++) full = AddSet(row.Sets[i]);
            for (int i = 0; i < row.Objects.Count && !full; i++)
            {
                var setsOf = Run.SetsOf(row.Objects[i]);
                for (int j = 0; j < setsOf.Count && !full; j++) full = AddSet(setsOf[j]);
            }
        }

        IReadOnlyList<string> unchanged = [];
        if (row.Events.Count == 0 && row.Objects.Count > 0)
        {
            bool anyInstance = false, anyNonInstance = false;
            uint changedMask = 0;
            for (int i = 0; i < row.Objects.Count; i++)
            {
                var p = row.Objects[i];
                if (p.A is null || p.B is null) continue;
                if (Run.ObjectB(p.B.Value)?.Kind == ObjectKind.InstanceReference) anyInstance = true;
                else anyNonInstance = true;
                var pairSets = Run.SetsOf(p);
                for (int j = 0; j < pairSets.Count; j++)
                {
                    var s = pairSets[j];
                    if (s.Kind == ChangeKind.Modified && s.Change is { } c)
                        changedMask |= 1u << (int)c.Property;
                }
            }
            if (anyInstance || anyNonInstance)
                unchanged = Vocabulary.UnchangedIntersection(r.Settings.Toggles, anyInstance, anyNonInstance, changedMask);
        }
        List<DiffLine> notes = row.Event is { Property: PropertyKind.Notes } n ? [.. TextDiff.Lines(n.From, n.To).Where(l => l.Kind != 0)] : [];
        IReadOnlyList<DiffLine> diff = notes.Count > DiffLines
            ? [.. notes.Take(DiffLines - 1), new DiffLine(0, $"… and {Describe.Count(notes.Count - DiffLines + 1)} more lines")]
            : notes;
        return new ReviewCard(status, row.Name, row.Badge, meta, changed, why, unchanged) { Diff = diff };
    }

    private CardChange SetChange(ChangeSet s, ObjectPair? single) => s.Kind switch
    {
        ChangeKind.Added => CardChange.Described("object", $"added on {s.Layer ?? Describe.Layers(Run.LayersOf(s))}"),
        ChangeKind.Removed => CardChange.Described("object", $"removed from {s.Layer ?? Describe.Layers(Run.LayersOf(s))}"),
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

    private static List<CardChange> EventChanges(TableEvent e) => e switch
    {
        { Table: TableKind.Document, Property: PropertyKind.Notes } => [CardChange.Described("notes", e.Kind switch
        {
            TableEventKind.Added => "added",
            TableEventKind.Removed => "removed",
            _ => Describe.NotesSummary(e.From, e.To),
        })],
        { Table: TableKind.Document } => [new(e.Label, e.From, e.To)],
        _ => e.Kind switch
        {
            TableEventKind.Renamed => [new("name", e.From, e.To)],
            TableEventKind.Reparented => [new("parent", e.From ?? "top level", e.To ?? "top level")],
            TableEventKind.Added => [CardChange.Described(e.Table.ToString().ToLowerInvariant(), "added")],
            TableEventKind.Removed => [CardChange.Described(e.Table.ToString().ToLowerInvariant(), "deleted")],
            TableEventKind.Split => [.. e.Shares.Select(s => CardChange.Described("→ " + s.Label,
                $"{Describe.Plural(s.Objects, "object")} ({s.Share.ToString("P0", System.Globalization.CultureInfo.InvariantCulture)})"))],
            TableEventKind.PropertyChanged when e.Property == PropertyKind.Content => [CardChange.Described(e.Table == TableKind.Block ? "definition" : "settings", "edited")],
            _ => [new($"{e.Table.ToString().ToLowerInvariant()} {Describe.Name(e.Property)}", e.From, e.To)],
        },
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

    private static (string Summary, List<UnchangedLayer> Layers) BuildUnchanged(DiffIndex run)
    {
        var r = run.Result;
        // Everything switched on: what an ordinary object is compared on, then block, for block instances.
        var compared = Vocabulary.Unchanged(r.Settings.Toggles, instance: false, []).Union(Vocabulary.Unchanged(r.Settings.Toggles, instance: true, []));

        var onLayer = new Dictionary<Guid, int>(run.ModelA.Layers.Count);
        for (int i = 0; i < run.ModelA.Objects.Count; i++)
        {
            var lid = run.ModelA.Objects[i].LayerId;
            onLayer[lid] = onLayer.GetValueOrDefault(lid) + 1;
        }

        int throughTotal = 0;
        var byLayer = new Dictionary<Guid, List<(Match Match, ObjectRecord Record)>>();
        var matches = r.Matches;
        var throughTables = run.ChangedThroughTables;
        for (int i = 0; i < matches.Count; i++)
        {
            var m = matches[i];
            if (run.SetsOf(new ObjectPair(m.A, m.B)).Count != 0) continue;
            if (throughTables.Contains(m.B)) throughTotal++;
            var rec = run.ObjectA(m.A);
            if (rec is null) continue;
            if (!byLayer.TryGetValue(rec.LayerId, out var list)) byLayer[rec.LayerId] = list = [];
            list.Add((m, rec));
        }

        string summary = $"{Describe.Count(r.UnchangedObjects)} of {Describe.Plural(run.ObjectsInA, "object")} " +
            $"{(r.UnchangedObjects == 1 ? "is" : "are")} identical in every property compared: {string.Join(", ", compared)}.";
        if (throughTotal > 0)
            summary += $" {Describe.Count(throughTotal)} of them look different only because a layer, block, material or linetype they use changed.";

        var layers = new List<UnchangedLayer>(byLayer.Count);
        var layerPathsA = run.LayerPathsA;
        foreach (var (layerId, items) in byLayer)
        {
            int through = 0;
            for (int i = 0; i < items.Count; i++)
                if (throughTables.Contains(items[i].Match.B)) through++;
            layers.Add(new UnchangedLayer(
                layerPathsA.GetValueOrDefault(layerId) ?? "?",
                items.Count,
                onLayer.GetValueOrDefault(layerId),
                through,
                TopUnchangedNames(items)));
        }
        layers.Sort((x, y) => StringComparer.OrdinalIgnoreCase.Compare(x.Path, y.Path));
        return (summary, layers);
    }

    private static string TopUnchangedNames(List<(Match Match, ObjectRecord Record)> items)
    {
        int count = items.Count;
        if (count == 0) return "";
        if (count == 1) return Describe.Object(items[0].Record, items[0].Match.A);
        var cmp = StringComparer.OrdinalIgnoreCase;
        string? n0 = null, n1 = null, n2 = null;
        for (int i = 0; i < count; i++)
        {
            string s = Describe.Object(items[i].Record, items[i].Match.A);
            if (n0 is null || cmp.Compare(s, n0) < 0) { n2 = n1; n1 = n0; n0 = s; }
            else if (n1 is null || cmp.Compare(s, n1) < 0) { n2 = n1; n1 = s; }
            else if (n2 is null || cmp.Compare(s, n2) < 0) { n2 = s; }
        }
        return count switch
        {
            2 => $"{n0}, {n1}",
            3 => $"{n0}, {n1}, {n2}",
            _ => $"{n0}, {n1}, {n2}, and {Describe.Count(count - Names)} more",
        };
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
                Group = GroupOf(ev.Table),
                Status = ReviewStatus.Event,
                Filter = RowFilter.Events,
                Name = ev.Label,
                Description = Describe.Event(ev),
                Layer = Part(e.Part),
                Badge = "—",
                Objects = [],
                Event = ev,
                Events = [ev],
                Part = e.Part,
                Card = new ReviewCard("Model", ev.Label, "—", $"{GroupLabel(whole.Result, GroupOf(ev.Table))} · {Part(e.Part)}", EventChanges(ev),
                    ["A table event never fails a tally: a rename from a prefix or a clash, say."], []),
            });
        }
        // The parts' table events under Model, by table; the tally's own rows under Objects, in one grouping.
        var modelGroups = Grouped(whole.Result, rows.Where(r => r.Section == ReviewSection.Model));
        var order = new[] { ReviewGroupKind.Missing, ReviewGroupKind.Doubled, ReviewGroupKind.Extra, ReviewGroupKind.Changed, ReviewGroupKind.Ambiguous };
        var groups = order.Select(k => new ReviewGroup(k, GroupLabel(whole.Result, k),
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
            ModelGroups = modelGroups,
            byChange = groups,
            byObject = new Lazy<IReadOnlyList<ReviewGroup>>(() => groups),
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
