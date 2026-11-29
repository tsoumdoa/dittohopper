using DittoHopper.Core;
using DittoHopper.Rhino;
using Grasshopper.Kernel;

namespace DittoHopper.Grasshopper;

/// <summary>
/// Captures one model: a .3dm file, the active document as it is now, or the active document as last saved. The
/// caching, the document watch and the debounced refresh are <see cref="SnapshotSource"/>'s, shared with Model Diff,
/// which takes its own snapshots from a path or the open document. Use this component for what Model Diff can't take
/// directly: a Layers filter, the last save, or a snapshot held back (a Data Dam) before the diff.
/// </summary>
public sealed class SnapshotComponent : DittoComponent
{
    private readonly SnapshotSource source;

    public SnapshotComponent()
        : base("Snapshot", "Snapshot",
            "Captures a Rhino model for Model Diff: a .3dm file (read without opening it), or the active document. " +
            "File reads are cached until the file changes. A live document snapshot updates itself shortly after you edit; " +
            "a last-saved one when you save. Model Diff takes a path or the open document itself; use Snapshot to filter " +
            "layers, to diff the last save, or to hold a snapshot back.",
            DiffPanel)
    {
        source = new SnapshotSource(this);
    }

    public override Guid ComponentGuid => new("5b0f7e21-3c4a-4f6e-9a51-2d8c1b7e0a01");
    public override GH_Exposure Exposure => GH_Exposure.primary;
    protected override ComponentIcon IconKind => ComponentIcon.Snapshot;

    protected override void RegisterInputParams(GH_InputParamManager p)
    {
        p.AddTextParameter("Source", "Source",
            "Path of a .3dm file. Leave empty for the active Rhino document. A relative path is relative to this Grasshopper file.",
            GH_ParamAccess.item);
        p[0].Optional = true;
        p.AddTextParameter("Layers", "Layers",
            "Only objects on these layers. " + LayerPatterns.Help + " Filter both sides the same way: an object that left the " +
            "filtered layers shows as removed.",
            GH_ParamAccess.list);
        p[1].Optional = true;
        p.AddBooleanParameter("Saved", "Saved",
            "Only when Source is empty. True: the active document as last saved on disk. False: the active document as it is now. " +
            "Diff a Saved snapshot against a live one to see what you changed this session.",
            GH_ParamAccess.item, false);
    }

    protected override void RegisterOutputParams(GH_OutputParamManager p) =>
        p.AddGenericParameter("Snapshot", "Snapshot", "The model snapshot. Connect to A or B of Model Diff.", GH_ParamAccess.item);

    protected override void BeforeSolveInstance()
    {
        fromFollowUp = followUpExpired;
        followUpExpired = false;
        source.Begin();
        Message = null;
        base.BeforeSolveInstance();
    }

    /// <summary>How many times it solved: for tests.</summary>
    internal int Solves { get; private set; }

    protected override void SolveInstance(IGH_DataAccess da)
    {
        Solves++;
        string? path = null;
        da.GetData(0, ref path);
        var glob = new LayerPatterns(Texts(da, 1));
        bool saved = false;
        da.GetData(2, ref saved);
        if (saved && !string.IsNullOrWhiteSpace(path))
            AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, "Saved only applies to the active document, when Source is empty: ignored.");

        RhinoSnapshot snapshot;
        string label;
        // Say which kind of snapshot this is even when taking it fails.
        if (string.IsNullOrWhiteSpace(path)) Message = saved ? "Last saved" : "Live";
        try
        {
            snapshot = string.IsNullOrWhiteSpace(path) ? source.Document(saved, out label) : source.File(path, out label);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or InvalidDataException or UnauthorizedAccessException)
        {
            AddRuntimeMessage(GH_RuntimeMessageLevel.Error, ex.Message);
            return;
        }
        Message = label;

        if (!glob.MatchesAll)
        {
            snapshot = source.Filter(snapshot, glob);
            if (snapshot.Model.Objects.Count == 0)
                AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, $"No objects on layers matching {glob}.");
        }
        da.SetData(0, new SnapshotGoo(snapshot));
    }

    protected override void AfterSolveInstance()
    {
        source.End();
        // The file changed during this solution before it was read: the next solution, whose start includes the change,
        // reads it again (and expires what is downstream). Never from a solve its own follow-up started: follow-ups don't
        // chain; a change during the follow-up is caught by the folder watcher or the solution-start check. What this
        // solution passed on may reflect the newer file (Grasshopper's file semantics).
        if (source.StaleRead && !fromFollowUp && OnPingDocument() is { } doc && !followUp)
        {
            followUp = true;
            FollowUps++;
            doc.ScheduleSolution(SnapshotSource.RefreshDelay, scheduled =>
            {
                followUp = false;
                if (!ReferenceEquals(OnPingDocument(), scheduled) || Locked) return;
                followUpExpired = true;
                ExpireSolution(false);
            });
        }
        base.AfterSolveInstance();
    }

    private bool followUp, followUpExpired, fromFollowUp;

    /// <summary>How many follow-up solutions this component asked for: for tests of the bound.</summary>
    internal int FollowUps { get; private set; }

    /// <summary>
    /// The top-level solution start: if the file this component read has changed on disk since (its length or last write
    /// time), expire it and its downstream now, so this solution reads the new version before anything uses the old one.
    /// The folder watcher does the same between solutions; this catches a missed or late event.
    /// </summary>
    protected override void SolutionStarted(GH_Document document)
    {
        if (source.Preflight() && !Locked) ExpireSolution(false);
    }

    protected override void DocumentMoved()
    {
        followUp = followUpExpired = fromFollowUp = false;
        source.Moved();
    }

    public override void RemovedFromDocument(GH_Document document)
    {
        source.Removed();
        base.RemovedFromDocument(document);
    }

    public override void DocumentContextChanged(GH_Document document, GH_DocumentContext context)
    {
        source.ContextChanged(context);
        base.DocumentContextChanged(document, context);
    }
}
