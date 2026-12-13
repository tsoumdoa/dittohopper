namespace DittoHopper.Core;

/// <summary>The outcome of a QA gate: whether it passed, and each change that failed it (or what was checked).</summary>
public sealed record GateResult(string Layers, bool Pass, IReadOnlyList<string> Why);

/// <summary>
/// The QA gate behind Model Diff's Gate input and its Pass output: it passes when nothing on the given layers
/// changed. Every pattern must match a layer in A or B, so a typo fails it.
/// </summary>
public static class Gate
{
    /// <summary>The patterns that match no layer in A or B.</summary>
    public static IReadOnlyList<string> Unmatched(DiffIndex run, LayerPatterns glob) =>
        glob.Unmatched(run.LayerPathsA.Values.Concat(run.LayerPathsB.Values));

    /// <summary>
    /// Every change set and table event that touches a matching layer fails the gate, one line each; except the events that
    /// <see cref="NeverFails"/> (a layer's visibility or lock, the document's user text and notes).
    /// </summary>
    public static GateResult Check(DiffIndex run, LayerPatterns glob)
    {
        // Every pattern must match a layer: a typo beside a valid pattern would otherwise check less than asked.
        if (Unmatched(run, glob) is { Count: > 0 } unmatched)
            return new(glob.ToString(), false, [$"No layer in A or B matches {string.Join(", ", unmatched)}, so the gate can't check it. Check the spelling."]);

        var why = new List<string>();
        foreach (var e in run.Result.TableEvents.Where(e => !NeverFails(e) && Touches(run, e, glob)))
            why.Add(Describe.Event(e));
        foreach (var set in run.Result.ChangeSets)
        {
            // Count only the objects in scope: a set can span many layers.
            var inScope = set.Objects
                .Select(p => (A: p.A is Guid a ? run.LayerOfA(a) : null, B: p.B is Guid b ? run.LayerOfB(b) : null))
                .Where(l => glob.Matches(l.A) || glob.Matches(l.B))
                .ToList();
            if (inScope.Count > 0)
                why.Add(Describe.Set(set, inScope.Count, inScope.Select(l => (l.B is not null && glob.Matches(l.B) ? l.B : l.A) ?? l.B ?? "?")));
        }
        if (why.Count > 0) return new(glob.ToString(), false, why);

        int checkedObjects = run.ModelA.Objects.Count(o => glob.Matches(run.LayerPathsA.GetValueOrDefault(o.LayerId)));
        return new(glob.ToString(), true, [$"Nothing on {glob} changed: {Describe.Plural(checkedObjects, "object")} checked."]);
    }

    /// <summary>
    /// Events no gate fails on: a layer shown, hidden, locked or unlocked (<see cref="Ignorable"/>), and the document's
    /// user text and notes, which sit on no layer.
    /// </summary>
    public static bool NeverFails(TableEvent e) => Ignorable(e) || e.Table == TableKind.Document;

    /// <summary>A layer's visibility or lock changed: listed, tagged "ignorable", and never a gate failure.</summary>
    public static bool Ignorable(TableEvent e) => e.Property is PropertyKind.Visible or PropertyKind.Locked;

    /// <summary>True when a table event touches a layer the patterns match, as the gate counts it.</summary>
    public static bool Touches(DiffIndex run, TableEvent e, LayerPatterns glob)
    {
        if (glob.MatchesAll) return true;
        bool OnA(IReadOnlyList<ObjectRecord> objs)
        {
            for (int i = 0; i < objs.Count; i++)
                if (glob.Matches(run.LayerPathsA.GetValueOrDefault(objs[i].LayerId))) return true;
            return false;
        }
        bool OnB(IReadOnlyList<ObjectRecord> objs)
        {
            for (int i = 0; i < objs.Count; i++)
                if (glob.Matches(run.LayerPathsB.GetValueOrDefault(objs[i].LayerId))) return true;
            return false;
        }
        Guid? ea = e.A, eb = e.B;
        switch (e.Table)
        {
            case TableKind.Layer:
                string? pathA = ea is Guid la ? run.LayerPathsA.GetValueOrDefault(la) : null;
                string? pathB = eb is Guid lb ? run.LayerPathsB.GetValueOrDefault(lb) : null;
                // A rename or reparent changes the path of every sublayer too, in both trees.
                if (e.Kind is TableEventKind.Renamed or TableEventKind.Reparented)
                    return run.LayerPathsA.Values.Any(p => DiffIndex.IsUnder(p, pathA) && glob.Matches(p))
                        || run.LayerPathsB.Values.Any(p => DiffIndex.IsUnder(p, pathB) && glob.Matches(p));
                return glob.Matches(e.Label) || glob.Matches(pathA) || glob.Matches(pathB) || e.Shares.Any(s => glob.Matches(s.Label));
            case TableKind.Block:
            case TableKind.Group:
            case TableKind.Material:
            case TableKind.Linetype:
                return (ea is Guid ga && OnA(run.UsersA(e.Table, ga))) || (eb is Guid gb && OnB(run.UsersB(e.Table, gb)));
            default:
                return true;
        }
    }
}
