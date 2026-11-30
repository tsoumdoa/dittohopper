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
    public static TallyRun Run(RhinoSnapshot whole, IReadOnlyList<(string Name, RhinoSnapshot Part)> parts, DiffSettings? settings = null, IReadOnlyList<string>? gate = null)
    {
        var names = new List<string>();
        foreach (var (name, _) in parts)
        {
            string n = name.Length > 0 ? name : $"part {names.Count}";
            string unique = n;
            for (int k = 2; names.Contains(unique, StringComparer.OrdinalIgnoreCase); k++) unique = $"{n} #{k}";
            names.Add(unique);
        }
        var inputs = parts.Select((p, k) => new TallyInput(names[k], p.Part.Model)).ToList();
        var result = Tally.Run(whole.Model, inputs, settings, k => new RhinoGeometryService(whole, parts[k].Part), gate);
        return new TallyRun(result, whole, [.. parts.Select(p => p.Part)], names);
    }

    /// <summary>The geometry of an object of the whole (<paramref name="part"/> null) or of a part, a copy the caller owns.</summary>
    public GeometryBase? GeometryOf(int? part, Guid id) => (part is int k ? Parts[k] : Whole).GeometryOf(id);

    /// <summary>The snapshot an object of a row is in: the whole, or a part.</summary>
    public RhinoSnapshot SnapshotOf(int? part) => part is int k ? Parts[k] : Whole;

    /// <summary>A live document the whole or a part was copied from has changed or closed since: the tally is stale.</summary>
    public bool OutOfDate => Parts.Prepend(Whole).Any(s => s.DocumentSerialNumber is uint sn
        && (DocumentChanges.IsClosed(sn) || RhinoDoc.FromRuntimeSerialNumber(sn) is not { } doc || s.DocumentVersion is long v && DocumentChanges.Count(doc) != v));

    /// <summary>The factor into a Rhino document's units of a snapshot's lengths (the whole's units without a document).</summary>
    public double Scale(int? part, RhinoDoc? doc)
    {
        var s = SnapshotOf(part);
        if (doc is not null) return DiffRun.Scale(s.Model.Info.Units, doc);
        return Units.MetersPer(s.Model.Info.Units) is double f && Units.MetersPer(Whole.Model.Info.Units) is double w && w > 0 ? f / w : 1;
    }

    public override string ToString() =>
        $"Tally {(Result.Pass ? "PASS" : "FAIL")}: {Whole.Model.Info.Source} vs {Describe.Plural(Parts.Count, "part")} · {Describe.Count(Result.Accounted)} accounted · " +
        $"{Describe.Count(Result.Missing.Count)} missing · {Describe.Count(Result.Doubled.Count)} in two parts · {Describe.Count(Result.Extra.Count)} extra · {Describe.Count(Result.Changed.Count)} changed";
}
