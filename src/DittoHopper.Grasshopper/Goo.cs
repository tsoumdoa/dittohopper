using System.Drawing;
using DittoHopper.Core;
using Core = DittoHopper.Core;
using Model = DittoHopper.Rhino.Model;
using DittoHopper.Rhino;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Types;
using Rhino.Geometry;

namespace DittoHopper.Grasshopper;

/// <summary>Base for the DittoHopper components: one tab, an icon drawn in code.</summary>
public abstract class DittoComponent(string name, string nickname, string description, string subcategory)
    : GH_Component(name, nickname, description, Tab, subcategory)
{
    public const string Tab = "DittoHopper";
    public const string ModelPanel = "Model", DiffPanel = "Diff", ReviewPanel = "Review", WritePanel = "Write";

    private Bitmap? icon;

    protected abstract ComponentIcon IconKind { get; }

    protected override Bitmap Icon => icon ??= Icons.Create(IconKind);

    private GH_Document? bound;

    /// <summary>
    /// True from the top-level start of a solution of this component's document, as this component heard it, until that
    /// solution ends: the solution has a start record for this component. False for a solution it didn't hear start
    /// (it was just pasted, say), which a component judging "as of the start" must treat as unknown.
    /// </summary>
    protected bool InRecordedSolution { get; private set; }

    /// <summary>
    /// Starts counting document changes before this definition's first solution can capture a document, so an edit made
    /// in that solution is counted too (<see cref="DocumentChanges.Start"/>; Grasshopper loading DittoHopper starts it as
    /// well), and listens to the document's solution starts and ends. Every way into a document comes through here or
    /// <see cref="MovedBetweenDocuments"/>: adding, undoing a delete, opening a file (Add), pasting and inserting a user
    /// object or cluster contents (Moved).
    /// </summary>
    public override void AddedToDocument(GH_Document document)
    {
        DocumentChanges.Start();
        Bind(document);
        base.AddedToDocument(document);
    }

    public override void RemovedFromDocument(GH_Document document)
    {
        Bind(null);
        base.RemovedFromDocument(document);
    }

    /// <summary>
    /// Pasting (and inserting a user object) builds the objects in a temporary definition, then moves them: listen to
    /// the new document instead, and drop what belonged to the old one (<see cref="DocumentMoved"/>).
    /// </summary>
    public override void MovedBetweenDocuments(GH_Document oldDocument, GH_Document newDocument)
    {
        DocumentChanges.Start();
        Bind(newDocument);
        DocumentMoved();
        base.MovedBetweenDocuments(oldDocument, newDocument);
    }

    /// <summary>Forget whatever was tied to the previous document: solution-start records, pending callbacks.</summary>
    protected virtual void DocumentMoved() { }

    /// <summary>The top-level start of a solution of this component's document, before anything is computed.</summary>
    protected virtual void SolutionStarted(GH_Document document) { }

    /// <summary>The end of a solution of this component's document: no solution is running any more (Write Model writes here).</summary>
    protected virtual void SolutionEnded(GH_Document document) { }

    /// <summary>
    /// An Undo or Redo in this component's document. Grasshopper raises it inside <c>PerformUndo</c>/<c>PerformRedo</c>,
    /// before the solution that undo starts (measured in v3a), whether or not the undo touches this component.
    /// </summary>
    protected virtual void UndoneOrRedone(GH_Document document) { }

    private void Bind(GH_Document? document)
    {
        if (ReferenceEquals(bound, document)) return;
        if (bound is not null)
        {
            bound.SolutionStart -= OnSolutionStart;
            bound.SolutionEnd -= OnSolutionEnd;
            bound.UndoStateChanged -= OnUndoStateChanged;
        }
        bound = document;
        InRecordedSolution = false;
        if (document is null) return;
        document.SolutionStart += OnSolutionStart;
        document.SolutionEnd += OnSolutionEnd;
        document.UndoStateChanged += OnUndoStateChanged;
    }

    private void OnUndoStateChanged(object sender, GH_DocUndoEventArgs e)
    {
        if (ReferenceEquals(sender, bound) && e.Operation is GH_UndoOperation.Undo or GH_UndoOperation.Redo) UndoneOrRedone(bound!);
    }

    private void OnSolutionStart(object sender, GH_SolutionEventArgs e)
    {
        if (sender is not GH_Document doc || doc.SolutionState == GH_ProcessStep.Process || !ReferenceEquals(OnPingDocument(), doc)) return;
        InRecordedSolution = true;
        SolutionStarted(doc);
    }

    private void OnSolutionEnd(object sender, GH_SolutionEventArgs e)
    {
        if (!ReferenceEquals(sender, bound)) return;
        InRecordedSolution = false;
        if (sender is GH_Document doc && ReferenceEquals(OnPingDocument(), doc)) SolutionEnded(doc);
    }

    /// <summary>The value inside a goo, a wrapper or a script variable.</summary>
    protected static T? Unwrap<T>(IGH_Goo? goo) where T : class => goo switch
    {
        null => null,
        GH_Goo<T> typed => typed.Value,
        GH_ObjectWrapper wrapper => wrapper.Value as T,
        _ => goo.ScriptVariable() as T,
    };

    protected T? Input<T>(IGH_DataAccess da, int index, string what) where T : class
    {
        IGH_Goo? goo = null;
        if (!da.GetData(index, ref goo) || goo is null) return null;
        var value = Unwrap<T>(goo);
        if (value is null)
            AddRuntimeMessage(GH_RuntimeMessageLevel.Error, $"{Params.Input[index].NickName} needs {what}, not {goo.TypeName}.");
        return value;
    }

    private protected DiffSettings? ReadDiffSettings(IGH_DataAccess da, int index)
    {
        IGH_Goo? goo = null;
        if (!da.GetData(index, ref goo) || goo is null) return new DiffSettings();
        if (Unwrap<DiffSettings>(goo) is { } settings) return settings;
        AddRuntimeMessage(GH_RuntimeMessageLevel.Error, $"Settings needs Diff Settings, not {goo.TypeName}.");
        return null;
    }

    protected List<string> Texts(IGH_DataAccess da, int index)
    {
        var list = new List<string>();
        da.GetDataList(index, list);
        return list;
    }
}

/// <summary>
/// The Model wire: a whole .3dm in memory (<see cref="Model"/>). Immutable, so duplicating it costs nothing. Its type name
/// is "DittoHopper Model", so it isn't confused with Rhino 8's own Model Object and Model Layer types.
/// </summary>
public sealed class ModelGoo : GH_Goo<Model>
{
    public ModelGoo() { }
    public ModelGoo(Model value) : base(value) { }

    public override bool IsValid => Value is not null;
    public override string TypeName => "DittoHopper Model";
    public override string TypeDescription => "A whole Rhino model in memory: objects, layers, blocks, materials and the rest";
    public override IGH_Goo Duplicate() => new ModelGoo(Value); // immutable
    public override string ToString() => Value?.ToString() ?? "No model";
}

public sealed class SettingsGoo : GH_Goo<DiffSettings>
{
    public SettingsGoo() { }
    public SettingsGoo(DiffSettings value) : base(value) { }

    public override bool IsValid => Value is not null;
    public override string TypeName => "Diff Settings";
    public override string TypeDescription => "What a diff compares and how";
    public override IGH_Goo Duplicate() => new SettingsGoo(Value);
    public override string ToString() => Value is null ? "No settings" : Vocabulary.Describe(Value);
}

public sealed class ResultGoo : GH_Goo<DiffRun>
{
    public ResultGoo() { }
    public ResultGoo(DiffRun value) : base(value) { }

    public override bool IsValid => Value is not null;
    public override string TypeName => "Diff Result";
    public override string TypeDescription => "What changed between two models, and what did not";
    public override IGH_Goo Duplicate() => new ResultGoo(Value);
    public override string ToString() => Value?.ToString() ?? "No result";
}

/// <summary>A tally (Model Diff with two or more Models on B): the whole against its parts. Diff Filter and Diff Preview take it.</summary>
public sealed class TallyGoo : GH_Goo<TallyRun>
{
    public TallyGoo() { }
    public TallyGoo(TallyRun value) : base(value) { }

    public override bool IsValid => Value is not null;
    public override string TypeName => "Tally Result";
    public override string TypeDescription => "A whole against its parts: missing, in two parts, extra and changed objects";
    public override IGH_Goo Duplicate() => new TallyGoo(Value);
    public override string ToString() => Value?.ToString() ?? "No tally";
}

/// <summary>Turns snapshot geometry into Grasshopper geometry.</summary>
internal static class Geometry
{
    /// <summary>
    /// Plain GH geometry, a copy the caller owns, scaled by <paramref name="scale"/> about the origin (a unit
    /// conversion). A block instance becomes its insertion point. Null for types Grasshopper has no geometry for.
    /// </summary>
    public static IGH_GeometricGoo? ToGoo(GeometryBase? g, double scale = 1)
    {
        GeometryBase? copy = g switch
        {
            null => null,
            InstanceReferenceGeometry i => new global::Rhino.Geometry.Point(InsertionPoint(i)),
            Extrusion e => e.ToBrep(true),
            _ => g.Duplicate(),
        };
        if (copy is null) return null;
        if (scale != 1) copy.Transform(Transform.Scale(Point3d.Origin, scale));
        return GH_Convert.ToGeometricGoo(copy);
    }

    /// <summary>
    /// Like <see cref="ToGoo"/>, but takes ownership of an already-duplicated <paramref name="owned"/> geometry
    /// so non-Extrusion objects are not duplicated a second time.
    /// </summary>
    public static IGH_GeometricGoo? ToGooOwned(GeometryBase? owned, double scale = 1)
    {
        if (owned is null) return null;
        GeometryBase? copy = null;
        try
        {
            switch (owned)
            {
                case InstanceReferenceGeometry i:
                    copy = new global::Rhino.Geometry.Point(InsertionPoint(i));
                    break;
                case Extrusion e:
                    copy = e.ToBrep(true);
                    break;
                default:
                    copy = owned;
                    owned = null;
                    break;
            }
            if (copy is null) return null;
            if (scale != 1) copy.Transform(Transform.Scale(Point3d.Origin, scale));
            var goo = GH_Convert.ToGeometricGoo(copy);
            if (goo is not null) copy = null;
            return goo;
        }
        finally
        {
            owned?.Dispose();
            copy?.Dispose();
        }
    }

    public static Point3d InsertionPoint(InstanceReferenceGeometry i)
    {
        var p = Point3d.Origin;
        p.Transform(i.Xform);
        return p;
    }
}
