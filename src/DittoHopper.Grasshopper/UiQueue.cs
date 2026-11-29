using Grasshopper.Kernel;
using Rhino;

namespace DittoHopper.Grasshopper;

/// <summary>
/// Work that must run on Rhino's UI thread once every Grasshopper solution has unwound: Write Model's writes. A
/// definition nested in another (a cluster's, or one a component solves from its own SolveInstance) ends its solution
/// while the outer one is still running, so a write at its <c>SolutionEnd</c> would land mid-solution. Posted work runs
/// on <see cref="RhinoApp.Idle"/>, which Rhino raises only once its message queue is empty, after every solution has
/// returned; and it waits again while any loaded definition is solving. Each piece of work re-validates what it acts on
/// when it runs.
/// </summary>
internal static class UiQueue
{
    private static readonly List<Action> pending = [];
    private static bool hooked;

    /// <summary>How many actions are waiting: for tests.</summary>
    public static int Pending => pending.Count;

    public static void Post(Action action)
    {
        pending.Add(action);
        if (hooked) return;
        hooked = true;
        RhinoApp.Idle += OnIdle;
    }

    private static void OnIdle(object? sender, EventArgs e) => Drain();

    /// <summary>
    /// Runs what is waiting, unless a definition is solving (then it waits for the next idle). Returns how many ran.
    /// Headless test hosts have no idle loop, so tests call this after their solutions.
    /// </summary>
    public static int Drain(params GH_Document[] alsoCheck)
    {
        if (AnySolving(alsoCheck)) return 0;
        var work = pending.ToList();
        pending.Clear();
        foreach (var action in work) action();
        if (pending.Count == 0 && hooked)
        {
            hooked = false;
            RhinoApp.Idle -= OnIdle;
        }
        return work.Count;
    }

    /// <summary>A loaded definition, or one given, is in the middle of a solution.</summary>
    public static bool AnySolving(IEnumerable<GH_Document>? alsoCheck = null)
    {
        var docs = global::Grasshopper.Instances.DocumentServer is { } server ? server.ToList() : [];
        return docs.Concat(alsoCheck ?? []).Any(d => d is not null && d.SolutionState == GH_ProcessStep.Process);
    }
}
