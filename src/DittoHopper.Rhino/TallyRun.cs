using DittoHopper.Core;
using Rhino.Geometry;
using RhinoDoc = Rhino.RhinoDoc;

namespace DittoHopper.Rhino;

/// <summary>
/// A tally with the Rhino snapshots it came from (<see cref="Tally"/>): Core's result, the whole and each part, so the
/// Grasshopper outputs, Diff Filter and Diff Preview can draw a row's objects. Immutable.
/// </summary>
public sealed class TallyRun
{
    private TallyRun(TallyResult result, RhinoSnapshot whole, IReadOnlyList<RhinoSnapshot> parts, IReadOnlyList<string> names)
    {
        Result = result;
        Whole = whole;
        Parts = parts;
        Names = names;
    }

    public TallyResult Result { get; }
    public RhinoSnapshot Whole { get; }
    public IReadOnlyList<RhinoSnapshot> Parts { get; }
    public IReadOnlyList<string> Names { get; }

    /// <summary>
    /// Tallies <paramref name="whole"/> against <paramref name="parts"/> with Rhino answering the geometry ladder for pairs
    /// whose hashes differ. Part names repeat? Each later one gets "#2", "#3", so the rows can tell them apart.
    /// </summary>
    public static TallyRun Run(RhinoSnapshot whole, IReadOnlyList<(string Name, RhinoSnapshot Part)> parts, DiffSettings? settings = null, IReadOnlyList<string>? gate = null) =>
        Run(whole, [.. parts.Select(p => (p.Name, p.Part, (Model?)null))], null, settings, gate);

    /// <summary>
    /// The tally, with the Models where there are some: a part Split Model cut from this whole, or the whole a Merge Models
    /// made from this part, carries provenance, and it decides (v3b review). Parts without it are matched (the fallback).
    /// </summary>
    public static TallyRun Run(RhinoSnapshot whole, IReadOnlyList<(string Name, RhinoSnapshot Part, Model? Model)> parts, Model? wholeModel,
        DiffSettings? settings = null, IReadOnlyList<string>? gate = null)
    {
        var names = new List<string>();
        foreach (var (name, _, _) in parts)
        {
            string n = name.Length > 0 ? name : $"part {names.Count}";
            string unique = n;
            for (int k = 2; names.Contains(unique, StringComparer.OrdinalIgnoreCase); k++) unique = $"{n} #{k}";
            names.Add(unique);
        }
        // A Model listed twice is two inputs (round 2, item 7): its n-th occurrence among the parts is the merge's n-th input of
        // it. Only wired Models count: a path's snapshot can be the same one, from the file cache (Sol's review of PR #16, item 3).
        var inputs = parts.Select((p, k) =>
        {
            int occurrence = p.Model is null ? 0 : parts.Take(k).Count(q => ReferenceEquals(q.Model, p.Model));
            return new TallyInput(names[k], p.Part.Model) { Provenance = ProvenanceOf(whole, wholeModel, p.Part, p.Model, occurrence) };
        }).ToList();
        // One diff or tally at a time, process-wide (RhinoDiff.OneAtATime): the ladder reads cached geometry Models share.
        var result = RhinoDiff.OneAtATime(() => Tally.Run(whole.Model, inputs, settings, k => new RhinoGeometryService(whole, parts[k].Part), gate,
            (k, id) => (k is int part ? parts[part].Part : whole).DefinitionKey(id)));
        return new TallyRun(result, whole, [.. parts.Select(p => p.Part)], names);
    }

    /// <summary>
    /// What decides a part's identities, when anything does: the part is a Split part (or filtered from one) of this very
    /// whole, so its ids are the whole's; or the whole is a Merge (or filtered from one) of this very part, which recorded
    /// the id each of the part's entries has in it. "This very" is the same snapshot, so a whole or a part read again from
    /// a file has no provenance and is matched instead. Only a wired Model carries provenance: a .3dm path on B can share
    /// the snapshot of a Model the file cache read for an Open Model, but it was never an input of anything. Models are
    /// matched by reference once each wire and its snapshot agree, so an input nobody wired never has its snapshot built
    /// (Sol's third review of PR #16).
    /// </summary>
    internal static TallyProvenance? ProvenanceOf(RhinoSnapshot whole, Model? wholeModel, RhinoSnapshot part, Model? partModel, int occurrence = 0)
    {
        if (partModel?.Lineage?.SplitOf is { } splitOf && (wholeModel is null || ReferenceEquals(splitOf, wholeModel)) && ReferenceEquals(splitOf.Snapshot, whole))
        {
            static Dictionary<Guid, Guid> Same(IEnumerable<Guid> ids) => ids.Distinct().ToDictionary(id => id, id => id);
            return new TallyProvenance($"a part Split Model cut from {(splitOf.Label.Length > 0 ? splitOf.Label : "the whole")}")
            {
                Objects = Same(partModel.Objects.Select(o => o.Id)),
                Layers = Same(partModel.Layers.Select(l => l.Id)),
                Blocks = Same(partModel.Blocks.Select(b => b.Id)),
                Materials = Same(partModel.Materials.Select(x => x.Id)),
                Linetypes = Same(partModel.Linetypes.Select(x => x.Id)),
                Groups = Same(partModel.Groups.Select(x => x.Id)),
            };
        }
        if (partModel is not null && ReferenceEquals(partModel.Snapshot, part) && wholeModel is not null && ReferenceEquals(wholeModel.Snapshot, whole)
            && wholeModel.Lineage?.MergedFrom.Where(i => ReferenceEquals(i.Input, partModel)).ElementAtOrDefault(occurrence) is { } input)
        {
            var map = input.Map;
            return new TallyProvenance(input.How)
            {
                WholeMadeFromPart = true,
                Objects = map.Objects, Layers = map.Layers, Blocks = map.Blocks,
                Materials = map.Materials, Linetypes = map.Linetypes, Groups = map.Groups,
            };
        }
        return null;
    }

    /// <summary>The geometry of an object of the whole (<paramref name="part"/> null) or of a part, a copy the caller owns.</summary>
    public GeometryBase? GeometryOf(int? part, Guid id) => (part is int k ? Parts[k] : Whole).GeometryOf(id);

    /// <summary>The snapshot an object of a row is in: the whole, or a part.</summary>
    public RhinoSnapshot SnapshotOf(int? part) => part is int k ? Parts[k] : Whole;

    /// <summary>A live document the whole or a part was copied from has changed or closed since: the tally is stale.</summary>
    public bool OutOfDate => Parts.Prepend(Whole).Any(s => s.LiveOutOfDate);

    /// <summary>Every live document the whole and the parts were copied from, each with its count then (round 2, item 1).</summary>
    public IReadOnlyList<LiveOrigin> LiveOrigins => [.. Parts.Prepend(Whole).SelectMany(s => s.LiveOrigins).Distinct()];

    /// <summary>The factor into a Rhino document's units of a snapshot's lengths (the whole's units without a document).</summary>
    public double Scale(int? part, RhinoDoc? doc)
    {
        var s = SnapshotOf(part);
        if (doc is not null) return DiffRun.Scale(s.Model.Info.Units, doc);
        return Units.MetersPer(s.Model.Info.Units) is double f && Units.MetersPer(Whole.Model.Info.Units) is double w && w > 0 ? f / w : 1;
    }

    /// <summary>A run that draws the whole's objects as B (<see cref="DiffScene.Of"/> draws B in the status asked for).</summary>
    private DiffRun WholeRun => wholeRun ??= new DiffRun(Result.Diffs[0].Result, Whole, Whole);
    private DiffRun? wholeRun;

    /// <summary>A part's run: the whole (A) against the part (B).</summary>
    private DiffRun PartRun(int k) => partRuns[k] ??= new DiffRun(Result.Diffs[k].Result, Whole, Parts[k]);
    private DiffRun?[] partRuns => runs ??= new DiffRun?[Parts.Count];
    private DiffRun?[]? runs;

    /// <summary>
    /// The tally to draw, in the document's units: the whole's objects grey when accounted for, missing red, doubled amber;
    /// each part's extra objects green and changed ones amber, with the whole's version as the ghost (<paramref name="ghost"/>).
    /// </summary>
    public List<DiffScene.Item> Scene(bool ghost, RhinoDoc? doc)
    {
        var r = Result;
        var missing = r.Missing.Select(i => i.Whole!.Value).ToHashSet();
        var doubled = r.Doubled.Select(i => i.Whole!.Value).ToHashSet();
        var changed = r.Changed.Concat(r.Ambiguous).Select(i => i.Whole!.Value).ToHashSet();
        var list = new List<DiffScene.Item>();
        var accounted = Whole.Model.Objects.Select(o => o.Id).Where(id => !missing.Contains(id) && !doubled.Contains(id) && !changed.Contains(id));
        list.AddRange(DiffScene.Of(WholeRun, accounted.Select(id => new ObjectPair(null, id)), DiffScene.Status.Unchanged, false, doc));
        list.AddRange(DiffScene.Of(WholeRun, missing.Select(id => new ObjectPair(null, id)), DiffScene.Status.Removed, false, doc));
        list.AddRange(DiffScene.Of(WholeRun, doubled.Select(id => new ObjectPair(null, id)), DiffScene.Status.Modified, false, doc));
        for (int k = 0; k < Parts.Count; k++)
        {
            int part = k;
            list.AddRange(DiffScene.Of(PartRun(k), r.Extra.Where(i => i.Parts[0] == part).Select(i => new ObjectPair(null, i.PartObject)), DiffScene.Status.Added, false, doc));
            list.AddRange(DiffScene.Of(PartRun(k), r.Changed.Concat(r.Ambiguous).Where(i => i.Parts[0] == part).Select(i => new ObjectPair(i.Whole, i.PartObject)).Distinct(), DiffScene.Status.Modified, ghost, doc));
        }
        return list;
    }

    /// <summary>A tally row's objects to draw: the whole's (missing red, doubled amber) or its part's (extra green, changed amber, the whole's as the ghost).</summary>
    public List<DiffScene.Item> Of(ReviewRow row, RhinoDoc? doc)
    {
        if (row.Part is int k)
        {
            var status = row.Filter == RowFilter.Extra ? DiffScene.Status.Added : row.Filter == RowFilter.Events ? DiffScene.Status.Event : DiffScene.Status.Modified;
            return DiffScene.Of(PartRun(k), row.Objects, status, ghost: row.Filter is RowFilter.Changed or RowFilter.Ambiguous, doc);
        }
        var whole = row.Filter == RowFilter.Missing ? DiffScene.Status.Removed : DiffScene.Status.Modified;
        return DiffScene.Of(WholeRun, row.Objects.Select(p => new ObjectPair(null, p.A ?? p.B)), whole, false, doc);
    }

    /// <summary>A row's objects as geometry, a copy the caller owns, in the units of <paramref name="doc"/>: the part's for extra and changed, else the whole's.</summary>
    public IEnumerable<GeometryBase?> GeometryOf(ReviewRow row, RhinoDoc? doc)
    {
        foreach (var p in row.Objects)
        {
            int? part = p.B is not null ? row.Part : null;
            var g = GeometryOf(part, (p.B ?? p.A)!.Value);
            double s = Scale(part, doc);
            if (g is not null && s != 1) g.Transform(Transform.Scale(Point3d.Origin, s));
            yield return g;
        }
    }

    /// <summary>The same tally with only the findings of <paramref name="rows"/> (the rows a panel's chips show).</summary>
    public TallyRun Subset(IReadOnlyList<ReviewRow> rows)
    {
        var whole = rows.SelectMany(r => r.Objects.Select(p => p.A)).OfType<Guid>().ToHashSet();
        var parts = rows.SelectMany(r => r.Objects.Select(p => (r.Part, p.B))).Where(x => x.B is not null).ToHashSet();
        var events = rows.Where(r => r.Event is not null).Select(r => (r.Part, r.Event!.Id)).ToHashSet();
        var x = Result;
        var subset = x with
        {
            Missing = [.. x.Missing.Where(i => whole.Contains(i.Whole!.Value))],
            Doubled = [.. x.Doubled.Where(i => whole.Contains(i.Whole!.Value))],
            Extra = [.. x.Extra.Where(i => parts.Contains(((int?)i.Parts[0], i.PartObject)))],
            Changed = [.. x.Changed.Where(i => parts.Contains(((int?)i.Parts[0], i.PartObject)))],
            Ambiguous = [.. x.Ambiguous.Where(i => parts.Contains(((int?)i.Parts[0], i.PartObject)))],
            Events = [.. x.Events.Where(e => events.Contains(((int?)e.Part, e.Event.Id)))],
        };
        return new TallyRun(subset, Whole, Parts, Names) { wholeRun = wholeRun, runs = runs };
    }

    public override string ToString() =>
        $"Tally {(Result.Pass ? "PASS" : "FAIL")}: {Whole.Model.Info.Source} vs {Describe.Plural(Parts.Count, "part")} · {Describe.Count(Result.Accounted)} accounted · " +
        $"{Describe.Count(Result.Missing.Count)} missing · {Describe.Count(Result.Doubled.Count)} in two parts · {Describe.Count(Result.Extra.Count)} extra · {Describe.Count(Result.Changed.Count)} changed" +
        (Result.Ambiguous.Count > 0 ? $" · {Describe.Count(Result.Ambiguous.Count)} ambiguous" : "");
}
