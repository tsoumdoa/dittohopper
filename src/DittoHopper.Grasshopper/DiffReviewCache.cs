using DittoHopper.Core;
using DittoHopper.Rhino;

namespace DittoHopper.Grasshopper;

/// <summary>One comparison for Model Diff or one Write Model target. Scope and Gate are lists, so
/// a single multiline pattern stays distinct from several patterns.</summary>
internal sealed class DiffReviewCache
{
    private (RhinoSnapshot A, RhinoSnapshot B, DiffSettings Settings, MatchedDiff Result)? matched;
    private (IReadOnlyList<string> Scope, DiffRun Run)? flagged;
    private (IReadOnlyList<string> Gate, Review Review)? built;

    public int MatchRuns { get; private set; }
    public int FlagRuns { get; private set; }
    public int ReviewBuilds { get; private set; }

    public void Clear()
    {
        matched = null;
        flagged = null;
        built = null;
    }

    public (DiffRun Run, Review Review) Get(RhinoSnapshot a, RhinoSnapshot b, DiffSettings settings,
        IReadOnlyList<string> scope, IReadOnlyList<string> gate)
    {
        var key = settings with { ScopeGlob = null, ScopeGlobs = null };
        if (matched is not { } m || !ReferenceEquals(m.A, a) || !ReferenceEquals(m.B, b) || m.Settings != key)
        {
            matched = m = (a, b, key, RhinoDiff.Match(a, b, key));
            MatchRuns++;
            flagged = null;
            built = null;
        }
        if (flagged is not { } f || !f.Scope.SequenceEqual(scope, StringComparer.Ordinal))
        {
            flagged = f = ([.. scope], new DiffRun(ModelDiff.Flag(m.Result, scope), a, b));
            FlagRuns++;
            built = null;
        }
        if (built is not { } entry || !entry.Gate.SequenceEqual(gate, StringComparer.Ordinal))
        {
            built = entry = ([.. gate], Review.Build(f.Run, gate));
            ReviewBuilds++;
        }
        return (f.Run, entry.Review);
    }
}
