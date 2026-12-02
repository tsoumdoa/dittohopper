namespace DittoHopper.Core;

/// <summary>
/// One part of a tally: its name (the Split part's, or the model's), its snapshot and, when the part came from a Split or
/// a Merge of this very whole, the provenance that decides identity (<see cref="TallyProvenance"/>).
/// </summary>
public sealed record TallyInput(string Name, ModelSnapshot Snapshot)
{
    public TallyProvenance? Provenance { get; init; }
}

/// <summary>
/// What a Split or Merge recorded about a part and its whole: for every object and table entry of the part, the id it has
/// in the whole (every reassignment included). When a tally has it, it alone decides which object is which; the
/// matching heuristics are only for parts without it.
/// </summary>
/// <param name="How">"split of tower.3dm", "merge input 1 (facade.3dm)": said in the tally's notes.</param>
public sealed record TallyProvenance(string How)
{
    /// <summary>
    /// The whole was made from this part (a Merge): the part is the older side, so its renames and moves read part → whole,
    /// old → new ("Layer renamed: Annotation → Annotation (facade)"), as the rest of the panel does. Every other event (a
    /// document user text the base's value won, a setting) keeps whole → part: a merge keeps the base's, it doesn't edit them.
    /// </summary>
    public bool WholeMadeFromPart { get; init; }

    /// <summary>Part object id → whole object id.</summary>
    public IReadOnlyDictionary<Guid, Guid> Objects { get; init; } = new Dictionary<Guid, Guid>();
    public IReadOnlyDictionary<Guid, Guid> Layers { get; init; } = new Dictionary<Guid, Guid>();
    public IReadOnlyDictionary<Guid, Guid> Blocks { get; init; } = new Dictionary<Guid, Guid>();
    public IReadOnlyDictionary<Guid, Guid> Materials { get; init; } = new Dictionary<Guid, Guid>();
    public IReadOnlyDictionary<Guid, Guid> Linetypes { get; init; } = new Dictionary<Guid, Guid>();
    public IReadOnlyDictionary<Guid, Guid> Groups { get; init; } = new Dictionary<Guid, Guid>();
}

/// <summary>What a tally found for one object, or one object of a part.</summary>
public enum TallyKind { Missing, Doubled, Extra, Changed, Ambiguous }

/// <summary>
/// One finding: <see cref="Whole"/> is the whole's object (null for an extra one), <see cref="Parts"/> the parts it was
/// found in (indices into <see cref="TallyResult.Parts"/>: none when missing, two or more when doubled, the part for an
/// extra, changed or ambiguous object), <see cref="PartObject"/> the part's object for an extra, changed or ambiguous
/// one, <see cref="Change"/> the change set a changed pair is in, and <see cref="Detail"/> why a pairing is ambiguous.
/// </summary>
public sealed record TallyItem(TallyKind Kind, Guid? Whole, IReadOnlyList<int> Parts, Guid? PartObject, string Layer)
{
    public ChangeSet? Change { get; init; }
    public string? Detail { get; init; }
}

/// <summary>A part's table event (a rename from a prefix or a clash, say): listed, never a failure.</summary>
public sealed record TallyEvent(int Part, TableEvent Event);

/// <summary>One part's numbers: its objects, and how many of them account for an object of the whole; whether its provenance decided.</summary>
public sealed record TallyPart(string Name, string Source, int Objects, int Matched, int Extra)
{
    /// <summary>The part came from a Split or Merge of this whole, and its recorded provenance decided identity.</summary>
    public bool ByProvenance { get; init; }
}

/// <summary>
/// A tally of a whole against its parts (<see cref="Tally.Run"/>): every object of the whole must be in exactly one
/// part, unchanged, and no part may hold an object the whole doesn't. Plain data; each part's diff against the whole is
/// kept for lookups.
/// </summary>
public sealed record TallyResult
{
    public required SnapshotInfo Whole { get; init; }
    public required IReadOnlyList<TallyPart> Parts { get; init; }
    /// <summary>Each part's diff: the whole (A) against the part (B), matched by provenance or with the certain passes only.</summary>
    public required IReadOnlyList<DiffIndex> Diffs { get; init; }
    public IReadOnlyList<TallyItem> Missing { get; init; } = [];
    public IReadOnlyList<TallyItem> Doubled { get; init; } = [];
    public IReadOnlyList<TallyItem> Extra { get; init; } = [];
    public IReadOnlyList<TallyItem> Changed { get; init; } = [];
    /// <summary>Pairings the evidence disagrees about (a GUID one way, the geometry another): never a pass.</summary>
    public IReadOnlyList<TallyItem> Ambiguous { get; init; } = [];
    public IReadOnlyList<TallyEvent> Events { get; init; } = [];
    /// <summary>Unit conversions, tolerances, skipped data, definitions in no part: said once each.</summary>
    public IReadOnlyList<string> Notes { get; init; } = [];
    /// <summary>Objects of the whole the tally checks (those on the Gate's layers, with a Gate).</summary>
    public int Checked { get; init; }
    /// <summary>Objects of the whole in exactly one part, unchanged and unambiguous.</summary>
    public int Accounted { get; init; }
    /// <summary>The Gate's patterns, when the tally is limited to them; empty otherwise.</summary>
    public IReadOnlyList<string> Gate { get; init; } = [];
    /// <summary>Gate patterns that match no layer of the whole or any part.</summary>
    public IReadOnlyList<string> GateUnmatched { get; init; } = [];

    /// <summary>
    /// Every object of the whole is in exactly one part, no part has an extra object, no matched object changed, and no
    /// pairing is ambiguous.
    /// </summary>
    public bool Pass => Missing.Count == 0 && Doubled.Count == 0 && Extra.Count == 0 && Changed.Count == 0 && Ambiguous.Count == 0 && GateUnmatched.Count == 0;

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
            if (Ambiguous.Count > 0) why.Add($"{Describe.Plural(Ambiguous.Count, "pairing")} {(Ambiguous.Count == 1 ? "is" : "are")} ambiguous: the GUID and the geometry disagree");
            if (GateUnmatched.Count > 0) why.Add($"No layer matches {string.Join(", ", GateUnmatched)}");
            return why;
        }
    }
}

/// <summary>
/// The tally: a whole (A) against a list of parts (B): a merged model against the models merged into it, or a model
/// against the parts it was split into.
/// <para>
/// <b>Provenance first (coordinator decision, v3b review).</b> A part that came from a Split or a Merge of this whole
/// carries the ids it has in the whole, every reassignment included (<see cref="TallyProvenance"/>): that alone decides
/// which object, layer, block, material, linetype and group is which. An object of the part with no recorded whole id is
/// extra; an object of the whole no part records is missing.
/// </para>
/// <para>
/// <b>The fallback</b>, for a part without provenance (files read back from disk, say), matches with the certain passes
/// only (stable key, GUID, geometry hash), in two stages: every part first pairs by stable key, by GUID where the geometry
/// hash also agrees, and by hash; then the GUID pass runs for the whole's objects no part paired (a changed object keeps
/// its id). Tables match as in a diff (id, path, name), never by a vote that could hide a move. Any pairing the evidence
/// disagrees about is ambiguous and fails the tally: a hash pairing of two objects whose GUIDs each name another object
/// on the other side, or a GUID pairing whose geometry matches another object better. When in doubt, it fails.
/// </para>
/// <para>
/// An instance counts as changed when any definition it uses changed, its own or a nested one. Table events are listed
/// and never fail a tally.
/// </para>
/// </summary>
public static class Tally
{
    /// <param name="geometry">Each part's geometry service (the geometry ladder for pairs whose hashes differ); null without one.</param>
    /// <param name="gate">Layer patterns: the tally checks only objects on matching layers (the whole's for missing, doubled,
    /// changed and ambiguous objects; the part's for extra ones). Empty: every object.</param>
    /// <param name="definitions">
    /// A block definition's members, each its full normalised content and its resolved references (<c>null</c> part: the
    /// whole's; else the part's), or null when they can't be read. Where the whole and a part hash on different grids or
    /// units, a definition an instance uses is verified only when they are the same (rounds 3 and 4).
    /// </param>
    public static TallyResult Run(ModelSnapshot whole, IReadOnlyList<TallyInput> parts, DiffSettings? settings = null,
        Func<int, IGeometryService?>? geometry = null, IReadOnlyList<string>? gate = null,
        Func<int?, Guid, IReadOnlyList<DefinitionMember>?>? definitions = null)
    {
        if (parts.Count == 0) throw new ArgumentException("A tally needs at least one part.", nameof(parts));
        settings ??= new DiffSettings();
        // The tally's own diffs have no scope: Scope is about intent, and a tally checks accounting.
        settings = settings with { ScopeGlob = null, ScopeGlobs = null };
        var services = parts.Select((_, k) => geometry?.Invoke(k)).ToList();
        var contexts = new List<DiffContext>();
        var firstStage = new List<ObjectMatcher?>();
        var provenancePairs = new List<List<Pair>?>();
        for (int k = 0; k < parts.Count; k++)
        {
            var ctx = new DiffContext(whole, parts[k].Snapshot, settings, services[k] is not null);
            TableDiff.MatchTables(ctx);
            contexts.Add(ctx);
            if (parts[k].Provenance is { } p)
            {
                ApplyTables(ctx, p);
                provenancePairs.Add(Paired(ctx, p));
                firstStage.Add(null);
            }
            else
            {
                provenancePairs.Add(null);
                firstStage.Add(ObjectMatcher.TallyFirst(ctx));
            }
        }
        var pairedFirst = new HashSet<Guid>();
        for (int k = 0; k < parts.Count; k++)
        {
            if (provenancePairs[k] is { } pp) pairedFirst.UnionWith(pp.Select(x => x.A.Id));
            else pairedFirst.UnionWith(firstStage[k]!.ClaimedA);
        }
        var diffs = new List<DiffIndex>();
        var ambiguous = new List<TallyItem>();
        var partPairs = new List<List<Pair>>();
        for (int k = 0; k < parts.Count; k++)
        {
            var ctx = contexts[k];
            var pairs = provenancePairs[k] ?? firstStage[k]!.TallyFinish(id => !pairedFirst.Contains(id));
            partPairs.Add(pairs);
            if (provenancePairs[k] is null)
                foreach (var (pair, why) in Conflicts(ctx, pairs))
                    ambiguous.Add(new TallyItem(TallyKind.Ambiguous, pair.A.Id, [k], pair.B.Id, "?") { Detail = why });
            var matched = ModelDiff.Finish(ctx, whole, parts[k].Snapshot, pairs, services[k]);
            diffs.Add(new DiffIndex(ModelDiff.Flag(matched, []), whole, parts[k].Snapshot));
            int part = k;
            foreach (var (pair, name) in VerifyDefinitions(ctx, pairs, id => definitions?.Invoke(null, id), id => definitions?.Invoke(part, id)))
                ambiguous.Add(new TallyItem(TallyKind.Ambiguous, pair.A.Id, [k], pair.B.Id, "?")
                {
                    Detail = $"can't verify block {name} (different tolerance or units): the whole and {parts[k].Name} hash on different grids, and its members aren't byte for byte the same",
                });
        }

        var patterns = new LayerPatterns(gate ?? []);
        var wholePaths = diffs[0].LayerPathsA;
        bool InGate(IReadOnlyDictionary<Guid, string> paths, ObjectRecord? o) =>
            patterns.MatchesAll || (o is not null && patterns.Matches(paths.GetValueOrDefault(o.LayerId)));
        string LayerOf(Guid id) => whole.Objects.FirstOrDefault(o => o.Id == id) is { } o ? wholePaths.GetValueOrDefault(o.LayerId) ?? "?" : "?";
        ambiguous = [.. ambiguous.Where(i => InGate(wholePaths, diffs[i.Parts[0]].ObjectA(i.Whole!.Value)) || InGate(diffs[i.Parts[0]].LayerPathsB, diffs[i.Parts[0]].ObjectB(i.PartObject!.Value)))
            .Select(i => i with { Layer = LayerOf(i.Whole!.Value) })];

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
            var seen = new HashSet<(ObjectPair, PropertyKind?, string?)>();
            void Add(ObjectPair pair, ChangeSet set)
            {
                if (pair.A is not Guid a || pair.B is not Guid b || !seen.Add((pair, set.Change?.Property, set.Change?.Key))) return;
                if (!InGate(wholePaths, d.ObjectA(a)) && !InGate(d.LayerPathsB, d.ObjectB(b))) return;
                changed.Add(new TallyItem(TallyKind.Changed, a, [k], b, wholePaths.GetValueOrDefault(d.ObjectA(a)?.LayerId ?? Guid.Empty) ?? "?") { Change = set });
                changedWhole.Add(a);
            }
            foreach (var set in d.Result.ChangeSets.Where(s => s.Kind == ChangeKind.Modified && !Describe.IsPairing(s)))
                foreach (var pair in set.Objects) Add(pair, set);
            // An instance is changed when any definition it uses changed: its own (a diff reports that as a table event
            // only) or a nested one, whatever the comparer said.
            foreach (var (pair, set) in DefinitionEdits(d, partPairs[k])) Add(pair, set);
        }
        var ambiguousWhole = ambiguous.Select(i => i.Whole!.Value).ToHashSet();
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
            else if (!changedWhole.Contains(o.Id) && !ambiguousWhole.Contains(o.Id)) accounted++;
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
            partInfo.Add(new TallyPart(parts[k].Name, parts[k].Snapshot.Info.Source, parts[k].Snapshot.Objects.Count, matchedB.Count, n)
            {
                ByProvenance = parts[k].Provenance is not null,
            });
        }

        // Table events, part by part: an entry of the whole that a part lacks is what a part is (never listed); what a
        // part has that the whole doesn't, renames and edits are listed. None fails the tally.
        var events = new List<TallyEvent>();
        for (int k = 0; k < diffs.Count; k++)
            foreach (var e in diffs[k].Result.TableEvents.Where(e => e.Kind != TableEventKind.Removed && e.Kind != TableEventKind.Split))
                if (patterns.MatchesAll || Core.Gate.Touches(diffs[k], e, patterns))
                    events.Add(new TallyEvent(k, parts[k].Provenance is { WholeMadeFromPart: true } && e.Kind is TableEventKind.Renamed or TableEventKind.Reparented
                        ? e with { From = e.To, To = e.From } : e));

        var notes = new List<string>();
        for (int k = 0; k < diffs.Count; k++)
        {
            if (parts[k].Provenance is { } p) notes.Add($"{parts[k].Name}: matched by its provenance ({p.How}).");
            foreach (string note in diffs[k].Result.Header.Notes)
            {
                // (Whether B records a current layer matters to the default-layer detector only, which a tally doesn't use.)
                if (note.StartsWith("B doesn't record a current layer", StringComparison.Ordinal)) continue;
                string line = $"{parts[k].Name} (B): {note}";
                if (!notes.Contains(line)) notes.Add(line);
            }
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
            Ambiguous = ambiguous,
            Events = events,
            Notes = notes,
            Checked = checkedCount,
            Accounted = accounted,
            Gate = patterns.Text,
            GateUnmatched = patterns.MatchesAll ? [] : patterns.Unmatched(allPaths),
        };
    }

    /// <summary>The part's tables matched as its provenance says, overruling id, path and name: every recorded pair whose two entries exist.</summary>
    private static void ApplyTables(DiffContext ctx, TallyProvenance p)
    {
        void Apply(TableMap map, IReadOnlyDictionary<Guid, Guid> recorded, Func<Guid, bool> inA, Func<Guid, bool> inB)
        {
            foreach (var (part, w) in recorded.OrderBy(kv => kv.Key))
                if (inA(w) && inB(part) && map.Map(w) != part) map.Reassign(w, part, TableMatchedBy.Provenance, 1);
        }
        Apply(ctx.Layers, p.Layers, ctx.A.LayerById.ContainsKey, ctx.B.LayerById.ContainsKey);
        Apply(ctx.Blocks, p.Blocks, ctx.A.BlockById.ContainsKey, ctx.B.BlockById.ContainsKey);
        Apply(ctx.Materials, p.Materials, ctx.A.MaterialById.ContainsKey, ctx.B.MaterialById.ContainsKey);
        Apply(ctx.Linetypes, p.Linetypes, ctx.A.LinetypeById.ContainsKey, ctx.B.LinetypeById.ContainsKey);
        Apply(ctx.Groups, p.Groups, ctx.A.GroupById.ContainsKey, ctx.B.GroupById.ContainsKey);
    }

    /// <summary>The part's objects paired with the whole's as its provenance records; nothing else is paired.</summary>
    private static List<Pair> Paired(DiffContext ctx, TallyProvenance p)
    {
        var pairs = new List<Pair>();
        var claimed = new HashSet<Guid>();
        foreach (var b in ctx.B.Objects)
            if (p.Objects.TryGetValue(b.Id, out var w) && ctx.A.ObjectById.TryGetValue(w, out var a) && claimed.Add(w))
                pairs.Add(new Pair(a, b, MatchedBy.Provenance, 1));
        return [.. pairs.OrderBy(x => x.A.Id)];
    }

    /// <summary>
    /// Pairings the evidence disagrees about, in a part without provenance. Each heuristic pass is weighed against the other
    /// evidence (Sol's review round 2, item 2: the audit):
    /// <list type="bullet">
    /// <item>a name pairing (a name unique in both models) whose GUIDs name another object on the other side, or whose
    /// geometry differs while another object on the other side has its partner's exact geometry: a template's id after a
    /// round trip through disk, or two names swapped;</item>
    /// <item>a hash pairing whose GUIDs name another object on the other side (a duplicate moved into a missing object's
    /// place, a template id), or whose names are each another object's;</item>
    /// <item>a GUID pairing whose geometry is exactly another object's, or whose names are each another object's.</item>
    /// </list>
    /// A stable key (<c>diff:uid</c>) is an explicit identity the user stamped, not a heuristic: it decides, as provenance
    /// does, and a difference in geometry is then a change.
    /// </summary>
    private static IEnumerable<(Pair Pair, string Why)> Conflicts(DiffContext ctx, List<Pair> pairs)
    {
        bool grids = ctx.Header.HashGridsMatch;
        var hashA = ctx.A.Objects.ToLookup(o => (o.Kind, o.Geometry.Hash));
        var hashB = ctx.B.Objects.ToLookup(o => (o.Kind, o.Geometry.Hash));
        static Dictionary<string, Guid> Unique(IEnumerable<ObjectRecord> objects) =>
            objects.Where(o => o.Name is { Length: > 0 }).GroupBy(o => o.Name!, StringComparer.Ordinal).Where(g => g.Count() == 1)
                .ToDictionary(g => g.Key, g => g.Single().Id, StringComparer.Ordinal);
        var namesA = Unique(ctx.A.Objects);
        var namesB = Unique(ctx.B.Objects);
        foreach (var pair in pairs)
        {
            var (a, b) = (pair.A, pair.B);
            bool guidElsewhere = a.Id != b.Id && (ctx.A.ObjectById.ContainsKey(b.Id) || ctx.B.ObjectById.ContainsKey(a.Id));
            bool geometryElsewhere = grids && (a.Kind != b.Kind || a.Geometry.Hash != b.Geometry.Hash)
                && (hashA[(b.Kind, b.Geometry.Hash)].Any(o => o.Id != a.Id) || hashB[(a.Kind, a.Geometry.Hash)].Any(o => o.Id != b.Id));
            bool nameElsewhere = !string.Equals(a.Name ?? "", b.Name ?? "", StringComparison.Ordinal)
                && (a.Name is { Length: > 0 } na && namesB.TryGetValue(na, out var ob) && ob != b.Id
                    || b.Name is { Length: > 0 } nb && namesA.TryGetValue(nb, out var oa) && oa != a.Id);
            string? why = pair.By switch
            {
                MatchedBy.Name when guidElsewhere => "paired by name, but the part's object has the GUID of another object of the whole, or the whole's object's GUID is another object in the part",
                MatchedBy.Name when geometryElsewhere => "paired by name, but its geometry is exactly another object's",
                MatchedBy.GeometryHash when guidElsewhere => "paired by geometry, but the part's object has the GUID of another object of the whole, or the whole's object's GUID is another object in the part",
                MatchedBy.GeometryHash when nameElsewhere => "paired by geometry, but its name is another object's",
                MatchedBy.Guid when geometryElsewhere => "paired by GUID, but its geometry is exactly another object's",
                MatchedBy.Guid when nameElsewhere => "paired by GUID, but its name is another object's",
                _ => null,
            };
            if (why is not null) yield return (pair, why);
        }
    }

    /// <summary>
    /// Instances whose definitions changed: for every paired instance, each definition it uses in the part (its own and the
    /// nested ones, at any depth) that the part's diff reports as edited. Each is a change set of its own, caused by the
    /// definition's event.
    /// </summary>
    private static IEnumerable<(ObjectPair Pair, ChangeSet Set)> DefinitionEdits(DiffIndex d, List<Pair> pairs)
    {
        var edited = d.Result.TableEvents
            .Where(e => e is { Table: TableKind.Block, Kind: TableEventKind.PropertyChanged, Property: PropertyKind.Content } && e.B is not null)
            .GroupBy(e => e.B!.Value).ToDictionary(g => g.Key, g => g.First().Id);
        if (edited.Count == 0) yield break;
        var blocks = d.ModelB.Blocks.ToDictionary(b => b.Id);
        foreach (var p in pairs.Where(p => p.A.BlockDefinitionId is not null && p.B.BlockDefinitionId is Guid))
            foreach (var def in Closure(blocks, p.B.BlockDefinitionId!.Value).Where(edited.ContainsKey).Order())
            {
                string name = blocks.TryGetValue(def, out var b) ? b.Name : def.ToString();
                var set = new ChangeSet
                {
                    Id = StableId.From("tally-definition", def.ToString("N")),
                    Kind = ChangeKind.Modified,
                    Change = new PropertyChange(PropertyKind.BlockContent, name, null, null),
                    Objects = [],
                    RootCauseEventId = edited[def],
                };
                yield return (new ObjectPair(p.A.Id, p.B.Id), set);
            }
    }

    /// <summary>
    /// Whether two definitions' members are the same (round 4): as multisets, each member's full content equal, and each
    /// reference the whole's member makes mapped through the tally's table maps to the part's member's. A reference that
    /// doesn't map can't be verified, so they aren't. Index-valued fields are references here, never content: a layer
    /// table reordered in the part leaves the bytes alike while the layers differ.
    /// </summary>
    internal static bool SameMembers(DiffContext ctx, IReadOnlyList<DefinitionMember> a, IReadOnlyList<DefinitionMember> b)
    {
        if (a.Count != b.Count) return false;
        // Each reference as a token (round 5): an entry by its id through the map (the whole's side) or as itself (the
        // part's), or by its key; a special index as itself; unresolved, or an entry the map doesn't carry: null, never alike.
        static string? Token(MemberRef? r, TableMap? map) => r switch
        {
            null => "-",
            { Kind: MemberRefKind.Special } s => $"special:{s.Index}",
            { Kind: MemberRefKind.Entry, Key: { } key } => "key:" + key,
            { Kind: MemberRefKind.Entry } e when map is null => "entry:" + e.Id,
            { Kind: MemberRefKind.Entry } e => map.Map(e.Id) is Guid mapped ? "entry:" + mapped : null,
            _ => null,
        };
        static string? Key(DiffContext ctx, DefinitionMember m, bool whole)
        {
            TableMap? Map(TableMap map) => whole ? map : null;
            var tokens = new List<string?>
            {
                Token(m.Layer, Map(ctx.Layers)), Token(m.Material, Map(ctx.Materials)), Token(m.Linetype, Map(ctx.Linetypes)),
                Token(m.Style, null), Token(m.Pattern, null), Token(m.Font, null),
            };
            var groups = m.Groups.Select(g => Token(g, Map(ctx.Groups))).ToList();
            string? nested = m.Nested is not Guid n ? "-" : whole ? ctx.Blocks.Map(n)?.ToString() : n.ToString();
            if (tokens.Any(t => t is null) || groups.Any(g => g is null) || nested is null) return null;
            return string.Join("\u001f", [m.Content, .. tokens!, string.Join(",", groups.Order(StringComparer.Ordinal)), nested]);
        }
        var keysA = new List<string>(a.Count);
        foreach (var m in a)
        {
            if (Key(ctx, m, whole: true) is not { } key) return false;
            keysA.Add(key);
        }
        var keysB = new List<string>(b.Count);
        foreach (var m in b)
        {
            if (Key(ctx, m, whole: false) is not { } key) return false;
            keysB.Add(key);
        }
        keysA.Sort(StringComparer.Ordinal);
        keysB.Sort(StringComparer.Ordinal);
        return keysA.SequenceEqual(keysB, StringComparer.Ordinal);
    }

    /// <summary>A definition and every definition nested in it, at any depth.</summary>
    private static HashSet<Guid> Closure(IReadOnlyDictionary<Guid, BlockRecord> blocks, Guid def)
    {
        var set = new HashSet<Guid>();
        var stack = new Stack<Guid>([def]);
        while (stack.Count > 0)
        {
            var x = stack.Pop();
            if (set.Add(x) && blocks.TryGetValue(x, out var b))
                foreach (var n in b.Nested) stack.Push(n.DefinitionId);
        }
        return set;
    }

    /// <summary>
    /// Where the whole and a part hash on different grids or units, a definition's member hashes can't be compared, and the
    /// diff compares only its nested definitions and member layers. The tally passes only on positive verification (round
    /// 3, coordinator decision: no geometric verifier): every definition a paired instance uses (its own and the nested
    /// ones) is verified only when its exact content key, its members' normalised serialization, is the same on both sides.
    /// Any other case, a difference or a key that can't be read, makes the instance ambiguous: "can't verify block X
    /// (different tolerance or units)".
    /// </summary>
    private static List<(Pair Pair, string Name)> VerifyDefinitions(DiffContext ctx, List<Pair> pairs,
        Func<Guid, IReadOnlyList<DefinitionMember>?> keyA, Func<Guid, IReadOnlyList<DefinitionMember>?> keyB)
    {
        var unverified = new List<(Pair, string)>();
        if (ctx.Header.HashGridsMatch) return unverified;
        var blocksB = ctx.B.Blocks.ToDictionary(b => b.Id);
        var wholeOf = new Dictionary<Guid, Guid>();
        foreach (var da in ctx.A.Blocks)
            if (ctx.Blocks.Map(da.Id) is Guid b) wholeOf[b] = da.Id;
        var verdicts = new Dictionary<Guid, bool>();
        bool Verified(Guid db)
        {
            if (verdicts.TryGetValue(db, out bool v)) return v;
            // A definition with no partner in the whole is a table event (added) the diff reports, and its instances' block differs.
            v = !wholeOf.TryGetValue(db, out var da) || keyA(da) is { } a && keyB(db) is { } b && SameMembers(ctx, a, b);
            return verdicts[db] = v;
        }
        foreach (var p in pairs.Where(p => p.A.BlockDefinitionId is not null && p.B.BlockDefinitionId is Guid))
            if (Closure(blocksB, p.B.BlockDefinitionId!.Value).Order().FirstOrDefault(db => !Verified(db)) is var bad && bad != Guid.Empty)
                unverified.Add((p, blocksB.TryGetValue(bad, out var b) ? b.Name : bad.ToString()));
        return unverified;
    }
}
