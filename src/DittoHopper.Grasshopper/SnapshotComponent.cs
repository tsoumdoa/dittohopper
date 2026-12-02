using DittoHopper.Core;
using DittoHopper.Rhino;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Types;
using Model = DittoHopper.Rhino.Model;

namespace DittoHopper.Grasshopper;

/// <summary>
/// What Open Model and the obsolete Snapshot share: reading one Model (a .3dm file, the open document live, or as last
/// saved) through <see cref="SnapshotSource"/>, with v2's file semantics: the shared <see cref="FileVersion"/> cache,
/// <see cref="FileWatch"/>, the solution-start check, and one follow-up for a file that changed while it was read
/// (follow-ups never chain). The live document follows the live snapshot's rules: the debounce and the stale record.
/// </summary>
public abstract class ModelReaderComponent(string name, string nickname, string description, string subcategory)
    : DittoComponent(name, nickname, description, subcategory)
{
    private SnapshotSource? source;

    /// <summary>The reads this component makes; <see cref="SnapshotSource.Taken"/> counts them.</summary>
    public SnapshotSource Source => source ??= new SnapshotSource(this);

    /// <summary>How many times it solved: for tests.</summary>
    internal int Solves { get; private set; }

    /// <summary>How many follow-up solutions this component asked for: for tests of the bound.</summary>
    internal int FollowUps { get; private set; }

    private bool followUp, followUpExpired, fromFollowUp;

    protected override void BeforeSolveInstance()
    {
        fromFollowUp = followUpExpired;
        followUpExpired = false;
        Source.Begin();
        Message = null;
        base.BeforeSolveInstance();
    }

    /// <summary>
    /// Reads Source (index 0) and Saved (<paramref name="savedIndex"/>): a path, or the open document when Source has
    /// nothing connected and nothing stored. A connected Source with no value is an error, never the open document.
    /// Null after an error message.
    /// </summary>
    protected Model? ReadModel(IGH_DataAccess da, int savedIndex, bool connectedEmptyIsError = true)
    {
        Solves++;
        string? path = null;
        bool given = da.GetData(0, ref path) && !string.IsNullOrWhiteSpace(path);
        bool saved = false;
        da.GetData(savedIndex, ref saved);
        if (saved && given)
            AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, "Saved only applies to the open document, when Source is empty: ignored.");
        if (!given && connectedEmptyIsError && Params.Input[0].SourceCount > 0)
        {
            AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Source is connected but gets no path: check what feeds it. It never falls back to the open document.");
            return null;
        }
        // Say which kind of model this is even when reading it fails.
        if (!given) Message = saved ? "Last saved" : "Live";
        try
        {
            var model = given ? Source.FileModel(path!, out string label) : Source.DocumentModel(saved, out string _);
            if (given) Message = model.Label;
            return model;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or InvalidDataException or UnauthorizedAccessException)
        {
            AddRuntimeMessage(GH_RuntimeMessageLevel.Error, ex.Message);
            return null;
        }
    }

    protected override void AfterSolveInstance()
    {
        Source.End();
        // The file changed during this solution before it was read: the next solution, whose start includes the change,
        // reads it again (and expires what is downstream). Never from a solve its own follow-up started: follow-ups don't
        // chain; a change during the follow-up is caught by the folder watcher or the solution-start check. What this
        // solution passed on may reflect the newer file (Grasshopper's file semantics).
        if (Source.StaleRead && !fromFollowUp && OnPingDocument() is { } doc && !followUp)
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

    /// <summary>
    /// The top-level solution start: if the file this component read has changed on disk since (its length or last write
    /// time), expire it and its downstream now, so this solution reads the new version before anything uses the old one.
    /// The folder watcher does the same between solutions; this catches a missed or late event.
    /// </summary>
    protected override void SolutionStarted(GH_Document document)
    {
        if (Source.Preflight() && !Locked) ExpireSolution(false);
    }

    protected override void DocumentMoved()
    {
        followUp = followUpExpired = fromFollowUp = false;
        Source.Moved();
    }

    public override void RemovedFromDocument(GH_Document document)
    {
        Source.Removed();
        base.RemovedFromDocument(document);
    }

    public override void DocumentContextChanged(GH_Document document, GH_DocumentContext context)
    {
        Source.ContextChanged(context);
        base.DocumentContextChanged(document, context);
    }
}

/// <summary>
/// Open Model: reads one Model, a .3dm file (cached and watched by its version), or the open document when Source is
/// empty: live (a copy taken once edits pause), or as last saved with Saved = True. Replaces v2's Snapshot; filter layers
/// with Filter Model, and hold a model back with a Data Dam.
/// </summary>
public sealed class OpenModelComponent : ModelReaderComponent
{
    public OpenModelComponent()
        : base("Open Model", "Open",
            "Reads a Rhino model as a DittoHopper Model: a .3dm file (read without opening it, cached until the file changes), " +
            "or the open document when Source is empty: live, updated shortly after you edit, or as last saved with Saved = True. " +
            "Connect it to Model Diff, Filter Model or Write Model.",
            ModelPanel)
    {
    }

    public override Guid ComponentGuid => new("5b0f7e21-3c4a-4f6e-9a51-2d8c1b7e0a0b");
    public override GH_Exposure Exposure => GH_Exposure.primary;
    protected override ComponentIcon IconKind => ComponentIcon.OpenModel;

    protected override void RegisterInputParams(GH_InputParamManager p)
    {
        p.AddTextParameter("Source", "Source",
            "Path of a .3dm file. Leave empty for the open Rhino document. A relative path is relative to this Grasshopper file " +
            "(which must be saved). Connected but empty is an error, never the open document.",
            GH_ParamAccess.item);
        p[0].Optional = true;
        p.AddBooleanParameter("Saved", "Saved",
            "Only when Source is empty. True: the open document as last saved on disk (an unsaved document is an error). " +
            "False: the open document as it is now.",
            GH_ParamAccess.item, false);
    }

    protected override void RegisterOutputParams(GH_OutputParamManager p) =>
        p.AddGenericParameter("Model", "Model", "The model. Its name is the file name without extension.", GH_ParamAccess.item);

    protected override void SolveInstance(IGH_DataAccess da)
    {
        if (ReadModel(da, 1) is { } model) da.SetData(0, new ModelGoo(model));
    }
}

/// <summary>
/// v2's Snapshot, kept so v2 .gh files open and solve: registered, hidden and obsolete, with its GUID and inputs, and now
/// outputting a Model (the "Model Snapshot" wire type is gone). Its Layers filter is Filter Model's. Use Open Model and
/// Filter Model instead.
/// </summary>
public sealed class SnapshotComponent : ModelReaderComponent
{
    private (Model Input, string Key, Model Output)? filtered;

    public SnapshotComponent()
        : base("Snapshot", "Snapshot",
            "Obsolete: use Open Model, and Filter Model for its Layers. Reads a Rhino model (a .3dm file, or the active " +
            "document live or as last saved) and outputs a DittoHopper Model, so v2 definitions still work.",
            DiffPanel)
    {
    }

    public override Guid ComponentGuid => new("5b0f7e21-3c4a-4f6e-9a51-2d8c1b7e0a01");
    public override GH_Exposure Exposure => GH_Exposure.hidden;
    public override bool Obsolete => true;
    protected override ComponentIcon IconKind => ComponentIcon.Snapshot;

    protected override void RegisterInputParams(GH_InputParamManager p)
    {
        p.AddTextParameter("Source", "Source",
            "Path of a .3dm file. Leave empty for the active Rhino document. A relative path is relative to this Grasshopper file.",
            GH_ParamAccess.item);
        p[0].Optional = true;
        p.AddTextParameter("Layers", "Layers",
            "Only objects on these layers (as Filter Model). " + LayerPatterns.Help, GH_ParamAccess.list);
        p[1].Optional = true;
        p.AddBooleanParameter("Saved", "Saved",
            "Only when Source is empty. True: the active document as last saved on disk. False: the active document as it is now.",
            GH_ParamAccess.item, false);
    }

    protected override void RegisterOutputParams(GH_OutputParamManager p) =>
        p.AddGenericParameter("Snapshot", "Snapshot", "The model, as a DittoHopper Model. Connect to A or B of Model Diff.", GH_ParamAccess.item);

    protected override void SolveInstance(IGH_DataAccess da)
    {
        AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, "Snapshot is obsolete: replace it with Open Model (and Filter Model for Layers).");
        // v2's rule: an empty Source, connected or not, is the active document.
        if (ReadModel(da, 2, connectedEmptyIsError: false) is not { } model) return;
        var glob = new LayerPatterns(Texts(da, 1));
        if (!glob.MatchesAll)
        {
            // v2's projection exactly: objects and layers narrowed, every other table kept, so v2 definitions review as before.
            model = FilterModelComponent.Cached(ref filtered, model, FilterModelComponent.Key(glob, null), m => ModelFilterV2.Layers(m, glob), out _);
            if (model.Objects.Count == 0)
                AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, $"No objects on layers matching {glob}.");
        }
        da.SetData(0, new ModelGoo(model));
    }
}

/// <summary>
/// Filter Model: keeps the objects on matching layers (v2's layer patterns, one per item) and, when Objects is given, only
/// those objects (picked in Rhino, by id), with the tables they need (<see cref="ModelFilter.Layers"/>,
/// <see cref="ModelFilter.Objects"/>). Replaces Snapshot's Layers filter. The result is cached for the same input,
/// patterns and ids, so a re-solve hands Model Diff the same Model and it doesn't diff again.
/// </summary>
public sealed class FilterModelComponent : DittoComponent
{
    private (Model Input, string Key, Model Output)? last;

    public FilterModelComponent()
        : base("Filter Model", "Filter",
            "Keeps the objects on layers matching Layers, and when Objects is given only those objects (picked in Rhino), with the " +
            "layers (and parents), block definitions, materials, linetypes and groups they need. Filter both sides of a diff the " +
            "same way: an object that left the filter shows as removed.",
            ModelPanel)
    {
    }

    public override Guid ComponentGuid => new("5b0f7e21-3c4a-4f6e-9a51-2d8c1b7e0a0c");
    public override GH_Exposure Exposure => GH_Exposure.primary;
    protected override ComponentIcon IconKind => ComponentIcon.FilterModel;

    protected override void RegisterInputParams(GH_InputParamManager p)
    {
        p.AddGenericParameter("Model", "Model", "The model to filter.", GH_ParamAccess.item);
        p.AddTextParameter("Layers", "Layers", "Keep objects on these layers. " + LayerPatterns.Help, GH_ParamAccess.list);
        p[1].Optional = true;
        p.AddGenericParameter("Objects", "Objects",
            "Optional: keep only these objects. Rhino objects picked with a Model Object parameter (or referenced geometry), " +
            "object ids, or id text. With Layers too, an object must match both. Only the layers they need are kept. " +
            "Connected but empty is an error: nothing goes out.", GH_ParamAccess.list);
        p[2].Optional = true;
    }

    protected override void RegisterOutputParams(GH_OutputParamManager p) =>
        p.AddGenericParameter("Model", "Model", "The filtered model, sharing every entry with the input.", GH_ParamAccess.item);

    /// <summary>How many times it filtered (not counting cache hits): for tests.</summary>
    internal int Filters { get; private set; }

    protected override void SolveInstance(IGH_DataAccess da)
    {
        if (Input<Model>(da, 0, "a DittoHopper Model") is not { } model) return;
        var glob = new LayerPatterns(Texts(da, 1));
        List<Guid>? ids = null;
        if (Params.Input.Count > 2 && (Params.Input[2].SourceCount > 0 || !Params.Input[2].VolatileData.IsEmpty))
        {
            var goos = new List<IGH_Goo>();
            da.GetDataList(2, goos);
            ids = [];
            var unread = new List<string>();
            foreach (var goo in goos)
            {
                if (goo is null) continue;
                if (ObjectId(goo) is Guid id) ids.Add(id);
                else unread.Add(goo.TypeName);
            }
            if (unread.Count > 0)
                AddRuntimeMessage(GH_RuntimeMessageLevel.Warning,
                    $"{Describe.Plural(unread.Count, "Objects item")} {(unread.Count == 1 ? "isn't" : "aren't")} a Rhino object or an id ({string.Join(", ", unread.Distinct().Take(Review.Names))}): ignored.");
            if (ids.Count == 0)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Objects is connected but holds no object: pick some, or disconnect it to keep every object. Nothing goes out.");
                return;
            }
        }
        var picked = ids;
        var result = Cached(ref last, model, Key(glob, ids), m => picked is null ? ModelFilter.Layers(m, glob) : ModelFilter.Objects(m, picked, glob), out bool computed);
        if (computed) Filters++;
        if (ids is not null)
        {
            // Stale picks keep nothing: an error with nothing out, as connected but empty is, so a Write Model downstream
            // never offers to overwrite the last export with an empty file.
            var missing = ModelFilter.MissingIds(model, ids);
            if (result.Objects.Count == 0)
            {
                // Say which input to change: the picks (none is in the Model) or Layers (they are, on other layers).
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, missing.Count == ids.Distinct().Count()
                    ? "None of the Objects is in the Model (deleted, or from another document): pick them again. Nothing goes out."
                    : $"None of the Objects is on layers matching Layers ({glob}): change Layers, or pick objects on those layers. Nothing goes out.");
                return;
            }
            if (missing.Count > 0)
                AddRuntimeMessage(GH_RuntimeMessageLevel.Warning,
                    $"{Describe.Plural(missing.Count, "object")} in Objects {(missing.Count == 1 ? "isn't" : "aren't")} in the Model (deleted, or from another document): " +
                    $"{string.Join(", ", missing.Take(Review.Names))}{(missing.Count > Review.Names ? $" and {Describe.Count(missing.Count - Review.Names)} more" : "")}.");
        }
        else if (result.Objects.Count == 0 && !glob.MatchesAll)
            AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, $"No objects on layers matching {glob}.");
        da.SetData(0, new ModelGoo(result));
    }

    /// <summary>
    /// An object's id from an Objects item: a Rhino 8 Model Object (picked in the viewport), referenced geometry, an id,
    /// or id text. Null for anything else, and for the empty id, which is no object's.
    /// </summary>
    internal static Guid? ObjectId(IGH_Goo goo) => AnyId(goo) is Guid id && id != Guid.Empty ? id : null;

    private static Guid? AnyId(IGH_Goo goo) => goo switch
    {
        global::Grasshopper.Rhinoceros.ModelContent content => content.Id,
        IGH_GeometricGoo { IsReferencedGeometry: true } geometry => geometry.ReferenceID,
        GH_Guid guid => guid.Value,
        GH_String text => Guid.TryParse(text.Value?.Trim(), out var id) ? id : null,
        _ => goo.ScriptVariable() switch
        {
            Guid id => id,
            string text => Guid.TryParse(text.Trim(), out var id) ? id : null,
            global::Rhino.DocObjects.RhinoObject o => o.Id,
            _ => null,
        },
    };

    /// <summary>The cache key: the patterns item by item (["A", "B"] and ["A\nB"] differ), and the ids in their order.</summary>
    internal static string Key(LayerPatterns glob, IReadOnlyList<Guid>? ids) =>
        string.Join("\n", glob.Text.Select(t => $"{t.Length}:{t}")) + (ids is null ? "" : "|" + string.Join(",", ids.Select(id => id.ToString("N"))));

    /// <summary>The filter, cached on the input Model and the key.</summary>
    internal static Model Cached(ref (Model Input, string Key, Model Output)? cache, Model model, string key, Func<Model, Model> filter, out bool computed)
    {
        computed = false;
        if (cache is { } c && ReferenceEquals(c.Input, model) && c.Key == key) return c.Output;
        computed = true;
        var output = filter(model);
        cache = (model, key, output);
        return output;
    }
}
