using Grasshopper.Kernel;
using Rhino;

namespace DittoHopper.Grasshopper;

/// <summary>
/// Work that must run on Rhino's UI thread once every Grasshopper solution has unwound: Write Model's writes. A
/// definition nested in another (a cluster's, or one a component solves from its own SolveInstance) ends its solution
/// while the outer one is still running, so a write at its <c>SolutionEnd</c> would land mid-solution. Posted work runs
/// on <see cref="RhinoApp.Idle"/>, which Rhino raises only once its message queue is empty, after every solution has
/// returned; and it waits again while any loaded definition is solving.
/// <para>
/// Work is never done late: each item has a deadline, <see cref="TimeoutMs"/> after it was posted. One still waiting
/// then (an outer solution, a modal dialog or a command kept Rhino busy) is dropped, and told why, instead of running
/// against a moment the user has moved on from. Each piece of work re-validates what it acts on when it runs.
/// </para>
/// </summary>
internal static class UiQueue
{
    /// <summary>
    /// How long posted work may wait for a safe point: 10 seconds. A write is posted when the solution that planned it
    /// ends, and normally runs within milliseconds; anything still blocking it after 10 s (a long outer solution, a dialog,
    /// a running command) means the user has moved on, so a write then would land at a moment nobody asked for. Pressing
    /// Write again after it is dropped costs one click.
    /// </summary>
    public const long TimeoutMs = 10_000;

    /// <summary>The clock deadlines are measured with (milliseconds): tests replace it.</summary>
    internal static Func<long> Clock = () => Environment.TickCount64;

    private static string Late => $"it waited more than {TimeoutMs / 1000} s for Grasshopper and Rhino to be free";

    private sealed record Item(Action Run, Action<string> Expired, long Deadline);

    private static readonly List<Item> pending = [];
    private static bool hooked, draining;

    /// <summary>How many actions are waiting: for tests.</summary>
    public static int Pending => pending.Count;

    /// <summary>Counts switches of Rhino's active document, so posted work can tell the document it was planned on is gone.</summary>
    public static long ActiveDocumentEpoch { get; private set; }

    private static bool watching;

    /// <summary>Starts counting active-document switches (once).</summary>
    public static void Watch()
    {
        if (watching) return;
        watching = true;
        RhinoDoc.ActiveDocumentChanged += (_, _) => ActiveDocumentEpoch++;
    }

    /// <summary>Posts <paramref name="run"/>; <paramref name="expired"/> is told why when it is dropped at its deadline.</summary>
    public static void Post(Action run, Action<string> expired)
    {
        Watch();
        pending.Add(new Item(run, expired, Clock() + TimeoutMs));
        if (hooked) return;
        hooked = true;
        RhinoApp.Idle += OnIdle;
    }

    private static void OnIdle(object? sender, EventArgs e) => Drain();

    /// <summary>
    /// Drops what is past its deadline, then runs what is waiting, unless a definition is solving (then it waits for the
    /// next idle). Returns how many ran. Headless test hosts have no idle loop, so tests call this after their solutions.
    /// </summary>
    public static int Drain(params GH_Document[] alsoCheck)
    {
        if (draining) return 0; // called from inside an item (it pumped messages): one item at a time
        draining = true;
        try { return DrainOnce(alsoCheck); }
        finally { draining = false; }
    }

    private static int DrainOnce(GH_Document[] alsoCheck)
    {
        long now = Clock();
        foreach (var late in pending.Where(i => now > i.Deadline).ToList())
        {
            pending.Remove(late);
            late.Expired(Late);
        }
        int ran = 0;
        if (!AnySolving(alsoCheck))
        {
            foreach (var item in pending.ToList())
            {
                // Taken just before it runs: one that throws leaves the rest queued, for the next idle.
                pending.Remove(item);
                // Each item's deadline is checked just before it runs: an earlier item may have taken the time.
                if (Clock() > item.Deadline)
                {
                    item.Expired(Late);
                    continue;
                }
                item.Run();
                ran++;
            }
        }
        if (pending.Count == 0 && hooked)
        {
            hooked = false;
            RhinoApp.Idle -= OnIdle;
        }
        return ran;
    }

    /// <summary>A loaded definition, or one given, is in the middle of a solution.</summary>
    public static bool AnySolving(IEnumerable<GH_Document>? alsoCheck = null)
    {
        var docs = global::Grasshopper.Instances.DocumentServer is { } server ? server.ToList() : [];
        return docs.Concat(alsoCheck ?? []).Any(d => d is not null && d.SolutionState == GH_ProcessStep.Process);
    }
}
