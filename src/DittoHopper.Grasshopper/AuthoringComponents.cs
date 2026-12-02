using DittoHopper.Core;
using DittoHopper.Rhino;
using GH_IO.Serialization;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Data;
using Grasshopper.Kernel.Parameters;
using Grasshopper.Kernel.Types;
using Model = DittoHopper.Rhino.Model;

namespace DittoHopper.Grasshopper;

/// <summary>
/// Merge Models: combines parts into one Model, in memory (<see cref="ModelMerge"/>). Nothing touches disk: only Write
/// Model writes, and only when its Write button is clicked. The Report lists every clash, rename, conversion and id change;
/// renames, conversions and losses are warnings on the component too.
/// </summary>
public sealed class MergeModelsComponent : DittoComponent
{
    private (IReadOnlyList<Model> Models, string Prefixes, MergeResult Result)? last;

    public MergeModelsComponent()
        : base("Merge Models", "Merge",
            "Combines Models into one, in list order: the first is the base, whose settings and carried tables win. Same-named layers, " +
            "block definitions, materials, linetypes and dimension styles merge when identical; otherwise the later is renamed " +
            "'Name (file)' and reported. A model in other units is scaled into the base's. Nothing is written: connect Write Model.",
            ModelPanel)
    { }

    public override Guid ComponentGuid => new("5b0f7e21-3c4a-4f6e-9a51-2d8c1b7e0a0e");
    public override GH_Exposure Exposure => GH_Exposure.secondary;
    protected override ComponentIcon IconKind => ComponentIcon.MergeModels;

    protected override void RegisterInputParams(GH_InputParamManager p)
    {
        p.AddGenericParameter("Models", "Models", "The Models to merge, in order: the first is the base.", GH_ParamAccess.list);
        p.AddTextParameter("Prefix", "Prefix",
            "Optional text put in front of each model's top-level layers: one for every model, or one per model. {File}:: nests a " +
            "model's layers under a layer named after its file; {File}- renames them. Tokens: {File} (the model's file name), " +
            "{Name} (its name), {Index} (from 0); {{ and }} are braces. Empty: layer paths stay as they are.", GH_ParamAccess.list);
        p[1].Optional = true;
    }

    protected override void RegisterOutputParams(GH_OutputParamManager p)
    {
        p.AddGenericParameter("Model", "Model", "The merged Model. Check it with Model Diff (A the merged Model, B the parts: a tally), then Write Model.", GH_ParamAccess.item);
        p.AddTextParameter("Report", "Report", "One line per clash, rename, unit conversion and id change. It also travels on the Model, so Write Model shows it.", GH_ParamAccess.list);
    }

    /// <summary>How many merges ran (not counting cache hits): for tests.</summary>
    internal int Merges { get; private set; }

    protected override void SolveInstance(IGH_DataAccess da)
    {
        var goos = new List<IGH_Goo>();
        da.GetDataList(0, goos);
        var models = new List<Model>();
        foreach (var goo in goos)
        {
            if (Unwrap<Model>(goo) is { } m) models.Add(m);
            else
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, $"Models needs DittoHopper Models (Open Model), not {goo?.TypeName ?? "nothing"}.");
                return;
            }
        }
        if (models.Count == 0)
        {
            AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "Connect the Models to merge.");
            return;
        }
        var prefixes = Texts(da, 1);
        string key = string.Join("\n", prefixes.Select(t => $"{t?.Length}:{t}"));
        MergeResult result;
        if (last is { } c && c.Prefixes == key && c.Models.Count == models.Count && c.Models.Zip(models).All(z => ReferenceEquals(z.First, z.Second)))
            result = c.Result;
        else
        {
            try
            {
                result = ModelMerge.Merge(models, prefixes);
            }
            catch (Exception ex) when (ex is MergeException or TemplateException or InvalidDataException)
            {
                last = null;
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, ex.Message);
                return;
            }
            Merges++;
            last = (models, key, result);
        }
        foreach (string line in result.Report)
            AddRuntimeMessage(result.Warnings.Contains(line) ? GH_RuntimeMessageLevel.Warning : GH_RuntimeMessageLevel.Remark, line);
        Message = Describe.Plural(models.Count, "model");
        da.SetData(0, new ModelGoo(result.Model));
        da.SetDataList(1, result.Report);
    }
}

/// <summary>
/// Nest Layers: moves a Model's top-level layers under a new (or existing) parent layer, in memory
/// (<see cref="ModelMerge.Nest"/>, Merge's prefix pass on one model). Moved layers keep their ids, so a diff against the
/// un-nested model reads them as moved; the parent gets an id from its path, the same on every run. Nothing is written.
/// </summary>
public sealed class NestLayersComponent : DittoComponent
{
    /// <summary>The last result per iteration, so a re-solve with the same inputs hands on the same Models.</summary>
    private readonly Dictionary<int, (Model Model, string Key, MergeResult Result)> last = [];

    public NestLayersComponent()
        : base("Nest Layers", "Nest",
            "Moves a Model's top-level layers under a parent layer, such as Issue-A or Issue-A::Consultant: the parent is made " +
            "(or used, when it is there), and the layers keep their ids, sublayers, colours, materials and print settings, so a " +
            "diff reads them as moved. A clash with a layer already at the new path merges when identical and is renamed " +
            "'Name (file)' and reported when not. Nothing is written: connect Write Model.",
            ModelPanel)
    { }

    public override Guid ComponentGuid => new("5b0f7e21-3c4a-4f6e-9a51-2d8c1b7e0a10");
    public override GH_Exposure Exposure => GH_Exposure.secondary;
    protected override ComponentIcon IconKind => ComponentIcon.NestLayers;

    protected override void RegisterInputParams(GH_InputParamManager p)
    {
        p.AddGenericParameter("Model", "Model", "The model whose layers to nest.", GH_ParamAccess.item);
        p.AddTextParameter("Parent", "Parent",
            "The parent layer's path: Issue-A, or Issue-A::Consultant for a deeper one. Tokens: {File} (the model's file name), " +
            "{Name} (its name), {Index} (its place in the list, from 0); {{ and }} are braces.", GH_ParamAccess.item);
        p.AddTextParameter("Layers", "Layers",
            "Optional: the top-level layers to move, by name. " + LayerPatterns.Help + " The parent's own top-level layer never moves.",
            GH_ParamAccess.list);
        p[2].Optional = true;
    }

    protected override void RegisterOutputParams(GH_OutputParamManager p)
    {
        p.AddGenericParameter("Model", "Model", "The model with its layers nested. Check it with Model Diff, then Write Model.", GH_ParamAccess.item);
        p.AddTextParameter("Report", "Report", "What moved where, the parent made or used, and every clash and rename. It also travels on the Model, so Write Model shows it.", GH_ParamAccess.list);
    }

    /// <summary>How many nests ran (not counting cache hits): for tests.</summary>
    internal int Nests { get; private set; }

    private int iterations;

    protected override void BeforeSolveInstance()
    {
        Message = null;
        iterations = 0;
        base.BeforeSolveInstance();
    }

    protected override void AfterSolveInstance()
    {
        foreach (int k in last.Keys.Where(k => k >= iterations).ToList()) last.Remove(k);
        base.AfterSolveInstance();
    }

    protected override void SolveInstance(IGH_DataAccess da)
    {
        iterations = Math.Max(iterations, da.Iteration + 1);
        if (Input<Model>(da, 0, "a DittoHopper Model") is not { } model) return;
        string? parent = null;
        da.GetData(1, ref parent);
        var layers = new LayerPatterns(Texts(da, 2));
        string key = $"{parent?.Length}:{parent}|" + string.Join("\n", layers.Text.Select(t => $"{t.Length}:{t}"));
        MergeResult result;
        if (last.TryGetValue(da.Iteration, out var c) && ReferenceEquals(c.Model, model) && c.Key == key) result = c.Result;
        else
        {
            try
            {
                result = ModelMerge.Nest(model, parent, layers, da.Iteration);
            }
            catch (Exception ex) when (ex is MergeException or TemplateException or InvalidDataException)
            {
                last.Remove(da.Iteration);
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, ex.Message);
                return;
            }
            Nests++;
            last[da.Iteration] = (model, key, result);
        }
        foreach (string line in result.Report)
            AddRuntimeMessage(result.Warnings.Contains(line) ? GH_RuntimeMessageLevel.Warning : GH_RuntimeMessageLevel.Remark, line);
        Message = parent?.Trim();
        da.SetData(0, new ModelGoo(result.Model));
        da.SetDataList(1, result.Report);
    }
}

/// <summary>
/// Split Model: one Model per part, in memory (<see cref="ModelSplit"/>). The rule is chosen from the right-click menu
/// (saved in the .gh file), which swaps the inputs: named layer patterns (the default: Names and a Patterns tree, one
/// branch per name, first match wins), top-level layer, layer depth (Depth) or a user-text key (Key). Objects that match
/// no part are an error, and nothing goes out: Models and Names are empty, so a Write Model downstream writes nothing.
/// </summary>
public sealed class SplitModelComponent : DittoComponent
{
    private SplitRule rule = SplitRule.Patterns;
    private (Model Model, string Key, SplitResult Result)? last;

    public SplitModelComponent()
        : base("Split Model", "Split",
            "Splits a Model into one Model per part, by named layer patterns (the default), top-level layer, layer depth or a " +
            "user-text key: right-click to choose. Every object must go to exactly one part: objects that match none are an " +
            "error, listed by layer, and nothing goes out. Block definitions are copied into each part that uses them. Nothing " +
            "is written: connect Write Model with a path such as out/{Name}.3dm.",
            ModelPanel)
    { }

    public override Guid ComponentGuid => new("5b0f7e21-3c4a-4f6e-9a51-2d8c1b7e0a0f");
    public override GH_Exposure Exposure => GH_Exposure.secondary;
    protected override ComponentIcon IconKind => ComponentIcon.SplitModel;

    /// <summary>The rule, chosen from the menu.</summary>
    public SplitRule Rule => rule;

    protected override void RegisterInputParams(GH_InputParamManager p)
    {
        p.AddGenericParameter("Model", "Model", "The model to split.", GH_ParamAccess.item);
        foreach (var param in RuleInputs(SplitRule.Patterns)) p.AddParameter(param.Param, param.Name, param.Name, param.Description, param.Access);
    }

    private sealed record RuleInput(IGH_Param Param, string Name, string Description, GH_ParamAccess Access);

    private static IEnumerable<RuleInput> RuleInputs(SplitRule rule) => rule switch
    {
        SplitRule.Patterns =>
        [
            new(new Param_String(), "Names", "One name per part, unique: the part's Model's name ({Name} for Write Model).", GH_ParamAccess.list),
            new(new Param_String(), "Patterns",
                "Layer patterns, one branch per name in the same order, one pattern per item (commas are part of layer names). An " +
                "object goes to the first part with a pattern that matches its layer. Structure::* matches the layers under " +
                "Structure, not Structure itself. A last branch of * catches the rest.", GH_ParamAccess.tree),
        ],
        SplitRule.Depth => [new(new Param_Integer(), "Depth", "Layer levels a part's path is cut to: 2 makes Structure::Columns a part. An object on a shallower layer goes to that layer's part.", GH_ParamAccess.item)],
        SplitRule.UserText => [new(new Param_String(), "Key", "The user-text key: one part per distinct value (exact, case-sensitive). Objects without it, or with an empty value, are leftovers.", GH_ParamAccess.item)],
        _ => [],
    };

    protected override void RegisterOutputParams(GH_OutputParamManager p)
    {
        p.AddGenericParameter("Models", "Models", "One Model per part, named after it, sharing every entry with the input. Empty when objects match no part.", GH_ParamAccess.list);
        p.AddTextParameter("Names", "Names", "The parts' names, in the order of Models. Empty when objects match no part.", GH_ParamAccess.list);
        p.AddTextParameter("Leftovers", "Leftovers", "Objects that match no part, one 'layer (count)' line per layer, largest first. Empty when every object has a part.", GH_ParamAccess.list);
    }

    /// <summary>Changes the rule, swapping the inputs as Grasshopper's own variable components do. Undoable.</summary>
    public void SetRule(SplitRule value)
    {
        if (value == rule) return;
        RecordUndoEvent("Split rule");
        Rebuild(value);
        ExpireSolution(true);
    }

    private void Rebuild(SplitRule value)
    {
        rule = value;
        last = null;
        for (int i = Params.Input.Count - 1; i >= 1; i--) Params.UnregisterInputParameter(Params.Input[i], true);
        foreach (var input in RuleInputs(value))
        {
            input.Param.Name = input.Name;
            input.Param.NickName = input.Name;
            input.Param.Description = input.Description;
            input.Param.Access = input.Access;
            input.Param.Optional = value == SplitRule.Depth;
            Params.RegisterInputParam(input.Param);
        }
        if (value == SplitRule.Depth && Params.Input[1] is Param_Integer depth) depth.PersistentData.Append(new GH_Integer(2));
        Params.OnParametersChanged();
        Attributes?.ExpireLayout();
    }

    public override void AppendAdditionalMenuItems(System.Windows.Forms.ToolStripDropDown menu)
    {
        base.AppendAdditionalMenuItems(menu);
        Menu_AppendSeparator(menu);
        foreach (var (r, text) in new[]
        {
            (SplitRule.Patterns, "Named layer patterns"), (SplitRule.TopLevel, "Top-level layer"),
            (SplitRule.Depth, "Layer depth"), (SplitRule.UserText, "User-text key"),
        })
            Menu_AppendItem(menu, text, (_, _) => SetRule(r), true, rule == r);
    }

    /// <summary>How many splits ran (not counting cache hits): for tests.</summary>
    internal int Splits { get; private set; }

    protected override void SolveInstance(IGH_DataAccess da)
    {
        Message = RuleLabel(rule);
        if (Input<Model>(da, 0, "a DittoHopper Model") is not { } model) return;
        SplitRules rules;
        string key;
        try
        {
            (rules, key) = Rules(da);
        }
        catch (SplitException ex)
        {
            AddRuntimeMessage(GH_RuntimeMessageLevel.Error, ex.Message);
            return;
        }
        SplitResult result;
        if (last is { } c && ReferenceEquals(c.Model, model) && c.Key == key) result = c.Result;
        else
        {
            result = ModelSplit.Split(model, rules);
            Splits++;
            last = (model, key, result);
        }
        da.SetDataList(2, result.Leftovers);
        if (result.Error is { } error)
        {
            AddRuntimeMessage(GH_RuntimeMessageLevel.Error, error);
            return;
        }
        foreach (string w in result.Warnings) AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, w);
        foreach (string r in result.Remarks) AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, r);
        da.SetDataList(0, result.Models.Select(m => new ModelGoo(m)));
        da.SetDataList(1, result.Names);
    }

    private static string RuleLabel(SplitRule rule) => rule switch
    {
        SplitRule.TopLevel => "Top-level",
        SplitRule.Depth => "Depth",
        SplitRule.UserText => "User text",
        _ => "Patterns",
    };

    /// <summary>The rule's inputs, read and checked, and a key for the cache.</summary>
    private (SplitRules Rules, string Key) Rules(IGH_DataAccess da)
    {
        switch (rule)
        {
            case SplitRule.TopLevel:
                return (SplitRules.ByTopLevel(), "A");
            case SplitRule.Depth:
            {
                int depth = 2;
                da.GetData(1, ref depth);
                return (SplitRules.ByDepth(depth), $"B{depth}");
            }
            case SplitRule.UserText:
            {
                string? key = null;
                da.GetData(1, ref key);
                return (SplitRules.ByUserText(key), "D" + key);
            }
            default:
            {
                var names = Texts(da, 1);
                if (!da.GetDataTree(2, out GH_Structure<GH_String> tree) || tree is null) tree = new GH_Structure<GH_String>();
                var branches = tree.Branches.Select(b => (IReadOnlyList<string?>)[.. b.Select(x => x?.Value)]).ToList();
                var rules = SplitRules.ByPatterns(names.Select(n => (string?)n).ToList(), branches);
                string key = "C" + string.Join("\n", names.Select(n => $"{n?.Length}:{n}")) + "|" +
                    string.Join("\n", branches.Select(b => string.Join("\t", b.Select(x => $"{x?.Length}:{x}"))));
                return (rules, key);
            }
        }
    }

    // ---- Saved with the .gh file: the rule. The inputs are rebuilt for it before Grasshopper reads them by index. ----

    private const string Chunk = "DittoSplit";

    public override bool Write(GH_IWriter writer)
    {
        writer.CreateChunk(Chunk).SetInt32("Rule", (int)rule);
        return base.Write(writer);
    }

    public override bool Read(GH_IReader reader)
    {
        var saved = SplitRule.Patterns;
        try
        {
            if (reader.FindChunk(Chunk) is { } c && c.ItemExists("Rule") && Enum.IsDefined(typeof(SplitRule), c.GetInt32("Rule"))) saved = (SplitRule)c.GetInt32("Rule");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }
        if (saved != rule) Rebuild(saved);
        return base.Read(reader);
    }
}
