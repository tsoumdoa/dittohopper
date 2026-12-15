using System.Text.RegularExpressions;

namespace DittoHopper.Core;

/// <summary>
/// Accidental-change detector ids, as they appear in <see cref="ChangeSet.Flags"/>. A flagged set that isn't
/// marked intended needs a look (<see cref="ChangeSet.NeedsLook"/>).
/// </summary>
public static class Detectors
{
    /// <summary>A change on a layer outside <see cref="DiffSettings.ScopeGlob"/>: the object's A or B layer doesn't match.</summary>
    public const string OutsideScope = "outside-scope";
    /// <summary>Objects moved to the top-level Default layer, or to B's current layer (known for documents only).</summary>
    public const string DefaultLayer = "default-layer";
    /// <summary>
    /// Moved more than the absolute tolerance but less than the nudge threshold: <see cref="DiffSettings.NudgeFactor"/>
    /// × the absolute tolerance, whatever <see cref="DiffSettings.ShapeTolerance"/> says.
    /// </summary>
    public const string TinyNudge = "tiny-nudge";
    /// <summary>Color, material or linetype source changed from ByLayer to ByObject.</summary>
    public const string ByLayerOverride = "bylayer-override";
    /// <summary>An added object with the same kind and geometry hash as a matched (surviving) object in B.</summary>
    public const string Duplicate = "duplicate";
    /// <summary>A change to an object whose layer, or a parent of it, was locked or hidden in A.</summary>
    public const string LockedOrHiddenLayer = "locked-or-hidden-layer";
    /// <summary>At most <see cref="LoneDeletionMax"/> objects removed from a layer where nothing else changed.</summary>
    public const string LoneDeletion = "lone-deletion";
    /// <summary>
    /// The same change on objects under at least <see cref="MassChangeLayers"/> unrelated layers: layers are related
    /// when they share a top-level ancestor. Judged before per-object flags split the change. Shape changes, fuzzy
    /// pairings and changes with a root cause don't count.
    /// </summary>
    public const string MassChange = "mass-change";
    /// <summary>Objects paired by fuzzy score (matching pass 5): the pairing itself needs review.</summary>
    public const string FuzzyMatch = "fuzzy-match";

    /// <summary>Starting value from the design doc.</summary>
    public const int LoneDeletionMax = 3;
    /// <summary>Starting value from the design doc.</summary>
    public const int MassChangeLayers = 3;

    /// <summary>A short reason for a detector id, for a "flag reason" column. Unknown ids come back as given.</summary>
    public static string Describe(string id) => id switch
    {
        OutsideScope => "Outside the declared scope",
        DefaultLayer => "Moved to the Default or current layer",
        TinyNudge => "Tiny nudge: a gumball or arrow-key slip?",
        ByLayerOverride => "ByLayer overridden on the object",
        Duplicate => "Duplicate: copy in place?",
        LockedOrHiddenLayer => "Changed on a layer that was locked or hidden",
        LoneDeletion => "Lone deletion: a stray Delete key?",
        MassChange => "Same change across unrelated layers: select-all?",
        FuzzyMatch => "Fuzzy match: the pairing needs review",
        _ => id,
    };

    /// <summary>A detector id as a short chip label: "Tiny nudge", "Outside scope". Unknown ids come back as given.</summary>
    public static string Label(string id) => id switch
    {
        OutsideScope => "Outside scope",
        DefaultLayer => "Default layer",
        TinyNudge => "Tiny nudge",
        ByLayerOverride => "ByLayer overridden",
        Duplicate => "Duplicate",
        LockedOrHiddenLayer => "Locked or hidden layer",
        LoneDeletion => "Lone deletion",
        MassChange => "Mass change",
        FuzzyMatch => "Fuzzy match",
        _ => id,
    };
}

/// <summary>Layer path globs, as in <see cref="DiffSettings.ScopeGlob"/>.</summary>
public static class LayerGlob
{
    /// <summary>
    /// True when the full layer path (e.g. <c>Facade::Panels</c>) matches the glob: <c>*</c> is any text, including
    /// <c>::</c>, <c>?</c> is one character, and case is ignored.
    /// </summary>
    public static bool IsMatch(string glob, string path) => Compile(glob)(path);

    internal static Func<string, bool> Compile(string glob)
    {
        string pattern = "^" + string.Concat(glob.Trim().Select(c => c switch
        {
            '*' => ".*",
            '?' => ".",
            _ => Regex.Escape(c.ToString()),
        })) + "$";
        return new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline).IsMatch;
    }
}

/// <summary>
/// Runs the detectors. Per-object flags, and mass change for a whole identical change, are part of a change set's
/// signature (<see cref="ChangeSets"/>); lone deletion is judged on whole sets once the layer rows exist. Scope also
/// flags layer table events.
/// </summary>
internal sealed class Flagger
{
    private readonly DiffContext ctx;
    private readonly Dictionary<Guid, double> displacement;
    private readonly HashSet<Guid> fuzzy;
    private readonly HashSet<Guid> duplicates;
    private readonly Dictionary<Guid, Guid> layerBToA = [];
    private readonly Func<string, bool>? inScope;

    /// <param name="scope">The "I meant to change" patterns; changes outside them are flagged. Empty: no scope.</param>
    public Flagger(DiffContext ctx, IReadOnlyList<Pair> pairs, Dictionary<Guid, double> displacement, IReadOnlyList<string> scope)
    {
        this.ctx = ctx;
        this.displacement = displacement;
        fuzzy = [.. pairs.Where(p => p.By == MatchedBy.Fuzzy).Select(p => p.A.Id)];
        var matchedB = pairs.Select(p => p.B.Id).ToHashSet();
        duplicates = FindDuplicates(ctx, pairs, matchedB);
        foreach (var e in ctx.Layers.Entries) layerBToA[e.B] = e.A;
        foreach (var (a, split) in ctx.Splits)
            foreach (var (b, _) in split.Targets) layerBToA.TryAdd(b, a);
        if (scope.Count > 0)
        {
            var globs = scope.Select(LayerGlob.Compile).ToList();
            inScope = path => globs.Any(g => g(path));
        }
    }

    public IEnumerable<string> ForRow(ChangeRow row)
    {
        var a = ctx.A.ObjectById[row.Pair.A!.Value];
        var b = ctx.B.ObjectById[row.Pair.B!.Value];
        var c = row.Change;
        // A Pairing row is review of the pairing itself, not an object change: it gets only its fuzzy-match flag.
        if (c.Property == PropertyKind.Pairing)
        {
            yield return Detectors.FuzzyMatch;
            yield break;
        }
        if (OutsideA(a.LayerId) || OutsideB(b.LayerId))
            yield return Detectors.OutsideScope;
        if (c.Property == PropertyKind.Layer && IsDefaultOrCurrent(b.LayerId))
            yield return Detectors.DefaultLayer;
        double tol = ctx.Tolerance;
        if (c.Property == PropertyKind.Transform && displacement.TryGetValue(a.Id, out double d)
            && d > tol && d < ctx.Settings.NudgeFactor * tol)
            yield return Detectors.TinyNudge;
        if (c.Property is PropertyKind.Color or PropertyKind.Material or PropertyKind.Linetype
            && c.FromSource == ValueSource.ByLayer && c.ToSource == ValueSource.ByObject)
            yield return Detectors.ByLayerOverride;
        if (LockedOrHidden(a.LayerId))
            yield return Detectors.LockedOrHiddenLayer;
        if (fuzzy.Contains(a.Id))
            yield return Detectors.FuzzyMatch;
    }

    public IEnumerable<string> ForRemoved(ObjectRecord a)
    {
        if (OutsideA(a.LayerId))
            yield return Detectors.OutsideScope;
        if (LockedOrHidden(a.LayerId))
            yield return Detectors.LockedOrHiddenLayer;
    }

    public IEnumerable<string> ForAdded(ObjectRecord b)
    {
        if (OutsideB(b.LayerId))
            yield return Detectors.OutsideScope;
        if (duplicates.Contains(b.Id))
            yield return Detectors.Duplicate;
        if (layerBToA.TryGetValue(b.LayerId, out var a) && LockedOrHidden(a))
            yield return Detectors.LockedOrHiddenLayer;
    }

    /// <summary>
    /// Mass change: the same modification, with no root cause, on confirmed pairs (not fuzzy ones) under at least
    /// <see cref="Detectors.MassChangeLayers"/> different top-level layers.
    /// </summary>
    public bool IsMassChange(PropertyChange change, string? cause, IEnumerable<ObjectPair> objects) =>
        cause is null && change.Property is not (PropertyKind.Geometry or PropertyKind.BlockContent or PropertyKind.Pairing)
        && objects.Where(p => !fuzzy.Contains(p.A!.Value)).Select(p => TopLevel(ctx.A.ObjectById[p.A!.Value].LayerId))
            .Distinct().Count() >= Detectors.MassChangeLayers;

    /// <summary>
    /// Flags table events outside the declared scope: a layer event when any layer it touches, in A or B, misses the
    /// glob; a block event when any layer of its affected top-level instances does. A layer shown, hidden, locked or unlocked
    /// is ignorable (<see cref="Gate.Ignorable"/>), so it is never flagged: it never needs a look, as it never fails a gate.
    /// </summary>
    public List<TableEvent> ForEvents(IEnumerable<TableEvent> events) => [.. events.Select(e =>
    {
        bool outside = e.Table switch
        {
            TableKind.Layer when !Gate.Ignorable(e) => (e.A is Guid a && OutsideA(a)) || (e.B is Guid b && OutsideB(b)) || e.Shares.Any(x => OutsideB(x.B)),
            TableKind.Block => LayerRows.InstanceLayers(ctx, e) is var (la, lb) && (la.Any(OutsideA) || lb.Any(OutsideB)),
            _ => false,
        };
        return outside ? e with { Flags = [Detectors.OutsideScope] } : e;
    })];

    /// <summary>Adds the set-level flag: lone deletion.</summary>
    public List<ChangeSet> ForSets(List<ChangeSet> sets, IReadOnlyList<LayerRow> layers)
    {
        var byId = sets.ToDictionary(s => s.Id);
        var rowOfA = layers.Where(r => r.A is not null).ToDictionary(r => r.A!.Value);
        return [.. sets.Select(s =>
        {
            var extra = new List<string>();
            if (s.Kind == ChangeKind.Removed && s.RootCauseEventId is null
                && rowOfA.TryGetValue(ctx.A.ObjectById[s.Objects[0].A!.Value].LayerId, out var row)
                && row.Events.Count == 0 && row.ChangeSets.All(id => byId[id].Kind == ChangeKind.Removed)
                && row.ChangeSets.Sum(id => byId[id].Objects.Count) <= Detectors.LoneDeletionMax)
                extra.Add(Detectors.LoneDeletion);
            return extra.Count == 0 ? s : s with { Flags = [.. s.Flags.Concat(extra).Order(StringComparer.Ordinal)] };
        })];
    }

    private bool OutsideA(Guid layer) => inScope is not null && !inScope(ctx.A.LayerLabel(layer));
    private bool OutsideB(Guid layer) => inScope is not null && !inScope(ctx.B.LayerLabel(layer));

    private bool IsDefaultOrCurrent(Guid layer) =>
        layer == ctx.B.CurrentLayerId
        || (ctx.B.LayerById.TryGetValue(layer, out var l) && l.ParentId is null && string.Equals(l.Name, "Default", StringComparison.OrdinalIgnoreCase));

    /// <summary>The A layer or one of its parents was locked or hidden in A.</summary>
    private bool LockedOrHidden(Guid layer)
    {
        for (var l = ctx.A.LayerById.GetValueOrDefault(layer); l is not null; l = l.ParentId is Guid p ? ctx.A.LayerById.GetValueOrDefault(p) : null)
            if (l.Locked || !l.Visible)
                return true;
        return false;
    }

    /// <summary>The layer's top-level ancestor in A (itself when it has no parent). Parent cycles were rejected on reading.</summary>
    private Guid TopLevel(Guid layer)
    {
        while (ctx.A.LayerById.TryGetValue(layer, out var l) && l.ParentId is Guid p)
            layer = p;
        return layer;
    }

    /// <summary>
    /// Added B objects whose (Kind, Geometry.Hash) matches a surviving (matched) B object.
    /// Avoids computing lazy canonical hashes for every survivor by checking only when additions exist and
    /// pre-filtering survivors by Kind and overlapping loose bounding box (within 2 * tolerance) when available.
    /// </summary>
    private static HashSet<Guid> FindDuplicates(DiffContext ctx, IReadOnlyList<Pair> pairs, HashSet<Guid> matchedB)
    {
        var added = new List<ObjectRecord>();
        for (int i = 0; i < ctx.B.Objects.Count; i++)
        {
            var o = ctx.B.Objects[i];
            if (!matchedB.Contains(o.Id)) added.Add(o);
        }
        if (added.Count == 0 || pairs.Count == 0) return [];

        // Group added objects by kind; keep track of whether all added objects of a kind carry a valid loose box.
        var addedByKind = new Dictionary<ObjectKind, List<ObjectRecord>>();
        for (int i = 0; i < added.Count; i++)
        {
            var o = added[i];
            if (!addedByKind.TryGetValue(o.Kind, out var list)) addedByKind[o.Kind] = list = [];
            list.Add(o);
        }

        double pad = Math.Max(ctx.Tolerance, 1e-6) * 2.0 + 1e-6;
        // Collect only surviving candidates of matching kinds whose loose box (if present on both sides) overlaps any added box.
        var candidateSurvivors = new List<ObjectRecord>();
        for (int i = 0; i < pairs.Count; i++)
        {
            var sb = pairs[i].B;
            if (!addedByKind.TryGetValue(sb.Kind, out var sameKindAdded)) continue;
            if (sb.Geometry.FastKey is { HasBox: true } sfk)
            {
                bool overlapsAny = false;
                for (int j = 0; j < sameKindAdded.Count; j++)
                {
                    if (sameKindAdded[j].Geometry.FastKey is not { HasBox: true } afk
                        || BoxesOverlap(sfk.LooseBox, afk.LooseBox, pad))
                    {
                        overlapsAny = true;
                        break;
                    }
                }
                if (!overlapsAny) continue;
            }
            candidateSurvivors.Add(sb);
        }
        if (candidateSurvivors.Count == 0) return [];

        if (candidateSurvivors.Count >= 8)
            Parallel.For(0, candidateSurvivors.Count, i => candidateSurvivors[i].Geometry.EnsureHash());
        if (added.Count >= 8)
            Parallel.For(0, added.Count, i => added[i].Geometry.EnsureHash());

        var survivors = new HashSet<(ObjectKind, ulong)>(candidateSurvivors.Count);
        for (int i = 0; i < candidateSurvivors.Count; i++)
            survivors.Add((candidateSurvivors[i].Kind, candidateSurvivors[i].Geometry.Hash));

        var dups = new HashSet<Guid>();
        for (int i = 0; i < added.Count; i++)
            if (survivors.Contains((added[i].Kind, added[i].Geometry.Hash)))
                dups.Add(added[i].Id);
        return dups;
    }

    private static bool BoxesOverlap(BBox a, BBox b, double pad) =>
        a.Min.X <= b.Max.X + pad && a.Max.X + pad >= b.Min.X &&
        a.Min.Y <= b.Max.Y + pad && a.Max.Y + pad >= b.Min.Y &&
        a.Min.Z <= b.Max.Z + pad && a.Max.Z + pad >= b.Min.Z;
}
