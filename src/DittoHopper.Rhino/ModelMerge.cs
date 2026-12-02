using DittoHopper.Core;
using Rhino.DocObjects;
using Rhino.FileIO;
using Rhino.Geometry;

namespace DittoHopper.Rhino;

/// <summary>A merge that can't be made: a Prefix count, custom units, nothing to merge.</summary>
public sealed class MergeException(string message) : Exception(message);

/// <summary>What Merge Models made: the merged Model, and its Report, one line per clash, rename, conversion and id change.</summary>
public sealed record MergeResult(Model Model, IReadOnlyList<string> Report)
{
    /// <summary>The Report lines that are warnings (a rename, a conversion, a loss): the component shows them as warnings.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

/// <summary>
/// Merge Models: combines parts into one Model, in memory (nothing touches disk; only Write Model writes). Models merge
/// in list order; the first is the base, whose settings, current layer and carried tables win.
/// <para>
/// The clash policy (decided; "when in doubt, it differs", v3b review): same-named layers (the same full path, after the
/// prefix), block definitions, materials, linetypes, dimension styles and hatch patterns merge only when their whole
/// serialised content is the same once references are mapped into the merged tables and the identity fields (id, index,
/// name, parent) set aside; for layers, visible, locked and expanded are working state too, so the earlier layer's win and
/// the Report says so. Anything else that differs, user text included, renames the later one <c>Name (file)</c> (a
/// counter on a further clash), reported, and its users follow it. Groups are never merged. Document user text with the
/// same key keeps the base's value.
/// </para>
/// <para>
/// References follow their entries: layers, materials, linetypes, groups and hatch patterns through the merged indices;
/// instances, nested ones included, through the merged definitions; annotations through the merged styles, styles' and
/// leaders' arrow blocks through the merged definitions, and clipping planes' participation lists. What can't follow (an
/// arrow block an annotation overrides, a text field naming an object that got a new id, a re-pointed instance's plug-in
/// user data) is listed as a loss.
/// </para>
/// <para>
/// A part in other units is scaled about the origin into the base's units: geometry, block definitions (once) and
/// instance placements, hatch patterns, dimension styles, text height overrides, and the named views and construction
/// planes it brings; what can't be scaled is listed as a loss. Every id DittoHopper gives is a name-based UUID of its
/// inputs and a counter, retried until it is free, so a rerun gives the same Model with the same ids. The merged Model
/// records, for each input, the id every input entry has in it: a tally of the merge against its inputs decides by that.
/// </para>
/// </summary>
public static class ModelMerge
{
    private const string Space = "dittohopper-merge";

    /// <param name="prefixes">None (no prefix), one for every model, or one per model.</param>
    public static MergeResult Merge(IReadOnlyList<Model> models, IReadOnlyList<string> prefixes)
    {
        if (models.Count == 0) throw new MergeException("Models is empty: connect the models to merge.");
        if (prefixes.Count > 1 && prefixes.Count != models.Count)
            throw new MergeException($"Prefix has {Describe.Plural(prefixes.Count, "item")} for {Describe.Plural(models.Count, "model")}: give one for every model, or one per model.");
        var m = new Merger(models, prefixes);
        return m.Run();
    }

    /// <summary>
    /// Nest Layers: moves top-level layers under <paramref name="parent"/> (a layer path, <c>Issue-A</c> or
    /// <c>Issue-A::Consultant</c>, with Merge's tokens), in memory. It is Merge Models' layer pass on one model with the
    /// prefix <c>parent::</c>, so it follows Merge's rules: a moved layer keeps its id (a diff against the un-nested model
    /// reads it as moved, not deleted and added), and so do its sublayers, colours, materials, linetypes and print
    /// settings; a parent level that isn't there is made with an id from its path (the same on every run), and one that is
    /// there is used; a moved layer whose new path is taken merges with the layer there when identical and is renamed
    /// <c>Name (file)</c> and reported when not, its objects following it. <paramref name="layers"/> picks which top-level
    /// layers move (empty: all of them); the parent path's own top-level layer never moves. Every entry nothing changes
    /// is shared with <paramref name="model"/>, which is never changed.
    /// </summary>
    /// <param name="index">The {Index} token: the model's place in the list it came in, from 0.</param>
    public static MergeResult Nest(Model model, string? parent, LayerPatterns layers, int index = 0)
    {
        string text = (parent ?? "").Trim();
        if (text.Length == 0) throw new MergeException("Give Parent: the layer path to nest under, such as Issue-A or Issue-A::Consultant.");
        string resolved = PathTemplate.Resolve(text, new TemplateValues(FileOf(model), model.Name, index), safe: false);
        if (resolved.Split("::").Any(s => s.Trim().Length == 0))
            throw new TemplateException($"Parent '{text}' gives the layer path '{resolved}', which has an empty level: a layer name can't be empty.");
        // Rhino cuts a name at a control character: Issue:\0x would be stored as Issue:, past the colon check below.
        if (resolved.Any(char.IsControl))
            throw new TemplateException($"Parent '{text}' gives a layer path with a control character (a tab, line break or NUL): a layer name can't hold one.");
        if (resolved.Split("::").FirstOrDefault(s => !ModelComponent.IsValidComponentName(s)) is { } bad)
            throw new TemplateException($"Parent '{text}' gives the layer name '{bad}', which Rhino doesn't take as a layer name: rename it.");
        // A level starting or ending with ':' reads two ways in a path (Issue: ▸ Walls and Issue ▸ :Walls are both
        // Issue:::Walls): rejected, so every path Nest Layers compares means one thing.
        if (resolved.Split("::").FirstOrDefault(s => s.StartsWith(':') || s.EndsWith(':')) is { } colon)
            throw new TemplateException($"Parent '{text}' gives the layer name '{colon}', which starts or ends with ':' and would read ambiguously in a layer path such as {resolved}::Walls: rename it.");
        return new Merger([model], [text + "::"]) { Nest = new NestRule(layers, resolved, index) }.Run();
    }

    /// <summary>Nest Layers' options for the merge's layer pass: which top-level layers move, under which path.</summary>
    private sealed record NestRule(LayerPatterns Layers, string Parent, int Index)
    {
        /// <summary>The parent path's own top-level layer, which stays where it is.</summary>
        public string Top => Parent.Split("::")[0];

        public bool Moves(Layer topLevel) =>
            !string.Equals(topLevel.Name, Top, StringComparison.OrdinalIgnoreCase) && Layers.Matches(topLevel.Name ?? "");
    }

    /// <summary>The {File} token of a Model: its first source file's name without extension (a Split part keeps its whole's).</summary>
    public static string? FileOf(Model m) =>
        m.SourceFiles.FirstOrDefault() is { } path ? Path.GetFileNameWithoutExtension(path) : null;


    private sealed class Merger(IReadOnlyList<Model> models, IReadOnlyList<string> prefixes)
    {
        /// <summary>Nest Layers (one model): only these top-level layers take the prefix. Null for Merge Models.</summary>
        public NestRule? Nest { get; init; }

        private readonly List<string> report = [], warnings = [], lost = [];
        private readonly ModelBuilder b = new();
        private readonly List<MergeInput> inputs = [];

        // The merged tables, by name (as Rhino compares names: without case) and by id.
        private readonly Dictionary<string, int> layerByPath = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<int, string> pathOfLayer = [];
        private readonly Dictionary<int, Layer> layerAt = [];
        private readonly Dictionary<int, int> layerOwner = [];
        private readonly HashSet<Guid> ids = [];
        private readonly Dictionary<string, int> materialByName = new(StringComparer.OrdinalIgnoreCase), linetypeByName = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, DimensionStyle> styleByName = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, int> hatchByName = new(StringComparer.OrdinalIgnoreCase); // name → place in b.HatchPatterns
        private readonly HashSet<string> groupNames = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, BlockEntry> blockByName = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>The members each registered definition had in its own model, before any remap: what the rule checks.</summary>
        private readonly Dictionary<string, IReadOnlyList<ObjectEntry>> membersAsRead = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<Guid> objectIds = [];
        private readonly Dictionary<string, (int Model, string Value)> text = new(StringComparer.Ordinal);
        private int nextLayer, nextMaterial, nextLinetype, nextStyle, nextGroup, nextHatch;
        private int mergedLayers, mergedTables, layerState, reassigned, keyClashes, prefixedLayerIds;
        /// <summary>Each layer id the models brought, with every path it had in its own model (before any prefix).</summary>
        private readonly Dictionary<Guid, HashSet<string>> layerPathsById = [];
        private readonly List<string> stateLayers = [];
        private readonly Dictionary<string, Guid> stableKeys = new(StringComparer.Ordinal);

        public MergeResult Run()
        {
            var first = models[0];
            b.Name = first.Name;
            b.Label = models.Count == 1 ? first.Label : $"{(first.Label.Length > 0 ? first.Label : "model 0")} + {Describe.Plural(models.Count - 1, "model")} (merged)";
            b.Settings = first.Settings;
            foreach (var model in models)
                foreach (var s in model.Sources)
                    if (!b.Sources.Contains(s)) b.Sources.Add(s);
            // Indices: the base keeps its own, so its entries (and its objects' attributes) are shared; later models' entries
            // are numbered after the base's highest.
            nextLayer = first.Layers.Select(l => l.Index).DefaultIfEmpty(-1).Max() + 1;
            nextMaterial = first.Materials.Select(x => x.Index).DefaultIfEmpty(-1).Max() + 1;
            nextLinetype = first.Linetypes.Select(x => x.Index).DefaultIfEmpty(-1).Max() + 1;
            nextStyle = first.DimStyles.Select(x => x.Index).DefaultIfEmpty(-1).Max() + 1;
            nextGroup = first.Groups.Select(x => x.Index).DefaultIfEmpty(-1).Max() + 1;
            nextHatch = first.HatchPatternIndices.DefaultIfEmpty(-1).Max() + 1;
            var scales = new double[models.Count];
            var objectMaps = new Dictionary<Guid, Guid>[models.Count];
            for (int i = 0; i < models.Count; i++) (scales[i], objectMaps[i]) = Add(i);
            if (mergedLayers > 0) report.Add($"{Describe.Plural(mergedLayers, "layer")} in more than one model {(mergedLayers == 1 ? "is" : "are")} identical: merged.");
            if (mergedTables > 0) report.Add($"{Describe.Plural(mergedTables, "block definition, material, linetype, dimension style or hatch pattern", "block definitions, materials, linetypes, dimension styles or hatch patterns")} in more than one model {(mergedTables == 1 ? "is" : "are")} identical: merged.");
            if (layerState > 0)
                report.Add($"{Describe.Plural(layerState, "merged layer")} differ{(layerState == 1 ? "s" : "")} only in visible, locked or expanded ({string.Join(", ", stateLayers.Take(Review.Names))}{(stateLayers.Count > Review.Names ? $" and {Describe.Count(stateLayers.Count - Review.Names)} more" : "")}): working state, so {(Nest is null ? "the earlier model's is kept" : "the layer already there keeps its own")}.");
            if (prefixedLayerIds > 0)
                report.Add($"{Describe.Plural(prefixedLayerIds, "layer")} under the prefix {(prefixedLayerIds == 1 ? "has" : "have")} the same path and id as an earlier model's layer (files from one template): {(prefixedLayerIds == 1 ? "it is a layer of its own, with a new id" : "each is a layer of its own, with a new id")} derived from the old one.");
            if (reassigned > 0) Warn($"{Describe.Plural(reassigned, "object id")} {(reassigned == 1 ? "was" : "were")} in more than one model (two files from one template, say): the later object{(reassigned == 1 ? " gets" : "s get")} a new id, derived from the old one, its model's position and file, so a rerun gives the same ids.");
            if (keyClashes > 0) Warn($"{Describe.Plural(keyClashes, "object")} share{(keyClashes == 1 ? "s" : "")} a stable key ({DiffSettings.DefaultStableKey}) with an object of another model: both keep their user text, and Model Diff will pair only one of each.");

            var carried = CarriedTables.Merge(first.Carried,
                [.. models.Skip(1).Select((x, k) => new CarriedTables.MergePart(x.Carried, Tag(k + 1), scales[k + 1], objectMaps[k + 1]))], report, warnings);
            b.Carried = lost.Count == 0 ? carried : carried.WithLost(lost);
            foreach (var model in models)
                foreach (var s in model.Skipped)
                    if (!b.Skipped.Contains(s)) b.Skipped.Add(s);
            // This operation's lines first, then what the inputs' makers said: Write Model shows the first few.
            b.Report.AddRange(report);
            foreach (var model in models) b.Report.AddRange(model.Report);
            // The current layer follows its layer: to the layer it merged into (an identical clash), or none when it's gone.
            if (first.Settings.CurrentLayer is Guid current && !b.Layers.Any(l => l.Id == current))
                b.Settings = b.Settings with { CurrentLayer = inputs[0].Map.Layers.TryGetValue(current, out var now) && b.Layers.Any(l => l.Id == now) ? now : null };
            b.Lineage = new ModelLineage { MergedFrom = inputs };
            return new MergeResult(b.Build(), [.. report]) { Warnings = [.. warnings] };
        }

        private void Warn(string line)
        {
            report.Add(line);
            warnings.Add(line);
        }

        private string Tag(int i) => FileOf(models[i]) is { Length: > 0 } f ? f + ".3dm" : $"model {i}";

        private string Prefix(int i) => prefixes.Count == 0 ? "" : prefixes.Count == 1 ? prefixes[0] ?? "" : prefixes[i] ?? "";

        /// <summary>
        /// A new id for an entry whose id is taken: a name-based UUID of the table, the old id, the model's position and file
        /// and a counter, the first one free in <paramref name="taken"/> (v3b review, item 8: a repeated merge could otherwise
        /// hand out an id an earlier merge had already given). Claimed in <paramref name="taken"/>.
        /// </summary>
        private Guid Fresh(string table, Guid old, int i, HashSet<Guid> taken)
        {
            for (int n = 0; ; n++)
            {
                var id = NameUuid.From(Space, table, old.ToString("D"), i.ToString(System.Globalization.CultureInfo.InvariantCulture), FileOf(models[i]),
                    n == 0 ? null : n.ToString(System.Globalization.CultureInfo.InvariantCulture));
                if (taken.Add(id)) return id;
            }
        }

        /// <summary>A table entry's id, or a new one when another entry already has it.</summary>
        private Guid Own(string table, Guid id, int i, ref int collisions)
        {
            if (ids.Add(id)) return id;
            collisions++;
            return Fresh(table, id, i, ids);
        }

        private (double Scale, Dictionary<Guid, Guid> Objects) Add(int i)
        {
            var model = models[i];
            var file = FileOf(model);
            bool isBase = i == 0;
            double scale = Scale(i);
            var x = scale == 1 ? Transform.Identity : Transform.Scale(Point3d.Origin, scale);
            int idClashes = 0;
            var idMap = new IdMap();

            // Linetypes (not scaled: their pattern lengths stay as they are, which is listed).
            var linetypes = new Dictionary<int, int>();
            int patterned = 0;
            foreach (var lt in model.Linetypes)
            {
                if (scale != 1 && lt.SegmentCount > 0) patterned++;
                if (linetypeByName.TryGetValue(lt.Name ?? "", out int existing) && b.Linetypes.First(t => t.Index == existing) is var other && Same(Aligned(new Linetype(lt)), Aligned(new Linetype(other)), lt, other))
                {
                    linetypes[lt.Index] = existing;
                    mergedTables++;
                    continue;
                }
                string name = linetypeByName.ContainsKey(lt.Name ?? "") ? Renamed("Linetype", lt.Name ?? "", file, linetypeByName.ContainsKey, i) : lt.Name ?? "";
                Guid id = Own("linetype", lt.Id, i, ref idClashes);
                Linetype entry = lt;
                if (!isBase || id != lt.Id || name != lt.Name)
                    entry = new Linetype(lt) { Name = name, Id = id, Index = isBase ? lt.Index : nextLinetype++ };
                b.Linetypes.Add(entry);
                linetypes[lt.Index] = entry.Index;
                linetypeByName[name] = entry.Index;
            }
            if (patterned > 0) Lose($"{Tag(i)}: {Describe.Plural(patterned, "linetype")} with a dash pattern {(patterned == 1 ? "isn't" : "aren't")} scaled with the model (×{Num(scale)}): {(patterned == 1 ? "its" : "their")} dash lengths stay as they were");
            foreach (var lt in model.Linetypes) if (linetypes.TryGetValue(lt.Index, out int n)) idMap.Linetypes[lt.Id] = b.Linetypes.First(t => t.Index == n).Id;

            var materials = new Dictionary<int, int>();
            foreach (var mat in model.Materials)
            {
                if (materialByName.TryGetValue(mat.Name ?? "", out int existing) && b.Materials.First(t => t.Index == existing) is var other && Same(Aligned(new Material(mat)), Aligned(new Material(other)), mat, other))
                {
                    materials[mat.Index] = existing;
                    mergedTables++;
                    continue;
                }
                string name = materialByName.ContainsKey(mat.Name ?? "") ? Renamed("Material", mat.Name ?? "", file, materialByName.ContainsKey, i) : mat.Name ?? "";
                Guid id = Own("material", mat.Id, i, ref idClashes);
                Material entry = mat;
                if (!isBase || id != mat.Id || name != mat.Name)
                    entry = new Material(mat) { Name = name, Id = id, Index = isBase ? mat.Index : nextMaterial++ };
                b.Materials.Add(entry);
                materials[mat.Index] = entry.Index;
                materialByName[name] = entry.Index;
            }
            foreach (var mat in model.Materials) if (materials.TryGetValue(mat.Index, out int n)) idMap.Materials[mat.Id] = b.Materials.First(t => t.Index == n).Id;

            // Hatch patterns by the Model's index for each (v3b review, item 4: a pattern from a file reports -1).
            var hatches = new Dictionary<int, int>();
            for (int k = 0; k < model.HatchPatterns.Count; k++)
            {
                var p = model.HatchPatterns[k];
                int index = model.HatchPatternIndices[k];
                string pname = p.Name ?? "";
                if (hatchByName.TryGetValue(pname, out int at) && Same(Aligned(new HatchPattern(p)), Aligned(new HatchPattern(b.HatchPatterns[at])), p, b.HatchPatterns[at]))
                {
                    hatches[index] = b.HatchIndices[at];
                    mergedTables++;
                    continue;
                }
                string name = hatchByName.ContainsKey(pname) ? Renamed("Hatch pattern", pname, file, hatchByName.ContainsKey, i) : pname;
                Guid id = Own("hatch", p.Id, i, ref idClashes);
                var entry = isBase && id == p.Id && name == pname ? p : new HatchPattern(p) { Name = name, Id = id };
                int merged = isBase ? index : nextHatch++;
                hatches[index] = merged;
                hatchByName[name] = b.HatchPatterns.Count;
                b.HatchPatterns.Add(entry);
                b.HatchIndices.Add(merged);
            }

            var layers = AddLayers(i, file, materials, linetypes, ref idClashes);
            foreach (var l in model.Layers) if (layers.TryGetValue(l.Index, out int n)) idMap.Layers[l.Id] = layerAt[n].Id;

            var groups = new Dictionary<int, int>();
            foreach (var g in model.Groups)
            {
                string gname = g.Name ?? "";
                bool clash = gname.Length > 0 && groupNames.Contains(gname);
                string name = clash ? Renamed("Group", gname, file, groupNames.Contains, i, never: true) : gname;
                Guid id = Own("group", g.Id, i, ref idClashes);
                if (isBase && !clash && id == g.Id)
                {
                    b.Groups.Add(g);
                    groups[g.Index] = g.Index;
                }
                else
                {
                    var made = NewGroup(isBase ? g.Index : nextGroup++, name, id);
                    b.Groups.Add(made);
                    groups[g.Index] = made.Index;
                }
                idMap.Groups[g.Id] = id;
                if (name.Length > 0) groupNames.Add(name);
            }

            // Object ids first, so references to objects (clipping planes, text fields) can follow them.
            var objectMap = new Dictionary<Guid, Guid>();
            foreach (var o in model.Objects)
            {
                Guid id = o.Id;
                if (!objectIds.Add(id))
                {
                    id = Fresh("object", o.Id, i, objectIds);
                    reassigned++;
                }
                objectMap[o.Id] = id;
            }

            var remap = new Remapper(scale, x, layers, materials, linetypes, groups, hatches, objectMap, model.DimStyles);
            var blocks = AddBlocks(i, file, remap);
            var styles = AddStyles(i, file, scale, blocks, ref idClashes);
            remap.Styles = styles;
            remap.MergedStyles = id => b.DimStyles.FirstOrDefault(d => d.Id == id);
            FixMembers(i, blocks, remap);
            if (idClashes > 0) Warn($"{Tag(i)}: {Describe.Plural(idClashes, "table entry id")} (materials, linetypes, styles, hatch patterns or groups) {(idClashes == 1 ? "was" : "were")} taken by another model's entry under another name: given new ids, derived from the old ones.");
            foreach (var (old, merged) in blocks) idMap.Blocks[old] = merged;

            foreach (var o in model.Objects)
            {
                Guid id = objectMap[o.Id];
                if (o.SharedAttributes.GetUserString(DiffSettings.DefaultStableKey) is { Length: > 0 } key)
                {
                    if (stableKeys.TryGetValue(key, out var other) && other != id) keyClashes++;
                    else stableKeys[key] = id;
                }
                b.Objects.Add(remap.Entry(o, id));
                idMap.Objects[o.Id] = id;
            }
            remap.Report(Tag(i), scale, Lose);

            foreach (var (key, value) in model.DocumentText)
            {
                if (text.TryGetValue(key, out var kept))
                {
                    if (kept.Value != value) Warn($"Document user text '{key}': {Tag(i)} has another value than {Tag(kept.Model)}; {Tag(kept.Model)}'s is kept.");
                    continue;
                }
                text[key] = (i, value);
                b.DocumentText.Add(new(key, value));
            }
            inputs.Add(new MergeInput(model, idMap, Nest is null ? $"merge input {i} ({Tag(i)})" : $"before Nest Layers ({Tag(i)})"));
            return (scale, objectMap);
        }

        /// <summary>Multiplies the model's lengths into the base's units; 1 for the base or the same units. Reported.</summary>
        private double Scale(int i)
        {
            var (from, to) = (models[i].Settings.Units, models[0].Settings.Units);
            if (i == 0) return 1;
            double s = 1;
            if (from != to)
            {
                if (from == global::Rhino.UnitSystem.CustomUnits || to == global::Rhino.UnitSystem.CustomUnits)
                    throw new MergeException($"{Tag(i)} is in {from} and the base ({Tag(0)}) in {to}: custom units can't be converted (RhinoCommon doesn't give their scale for a file).");
                if (from == global::Rhino.UnitSystem.None || to == global::Rhino.UnitSystem.None)
                {
                    Warn($"{Tag(i)} is in {from} and the base ({Tag(0)}) in {to}: without units on both sides it isn't scaled.");
                    return 1;
                }
                s = global::Rhino.RhinoMath.UnitScale(from, to);
                Warn($"{Tag(i)}: {from} → {to}, scaled ×{Num(s)} about the origin (geometry, block definitions, hatch patterns, dimension styles, named views and construction planes).");
            }
            // (v3b review, item 11: compared for a part in the same units too, with a factor of 1.)
            double tol = models[i].Settings.AbsoluteTolerance * s;
            if (tol < models[0].Settings.AbsoluteTolerance * (1 - 1e-9))
                Warn($"{Tag(i)}'s absolute tolerance ({Num(tol)} {to}) is tighter than the base's ({Num(models[0].Settings.AbsoluteTolerance)} {to}): the merged model has the base's.");
            return s;
        }

        private static string Num(double v) => v.ToString("0.######", System.Globalization.CultureInfo.InvariantCulture);

        private void Lose(string line)
        {
            lost.Add(line);
            report.Add(line);
            warnings.Add(line);
        }

        private string Renamed(string table, string name, string? file, Func<string, bool> taken, int i, bool never = false)
        {
            string renamed = MergeNames.Rename(name, file, taken);
            Warn(never
                ? $"{table} '{name}' is in {Tag(i)} and an earlier model: groups are never merged, so {Tag(i)}'s is renamed '{renamed}'."
                : $"{table} '{name}' in {Tag(i)} differs from an earlier model's: renamed '{renamed}', and what uses it follows.");
            return renamed;
        }

        /// <summary>
        /// The model's layers, parents first: each top-level layer under the prefix (parent layers made by it get ids from
        /// their path), each full path merged with an earlier layer whose whole content is the same (v3b review, item 6: its
        /// serialization, user text and all, once its references are mapped and its identity and working state set aside),
        /// or renamed when it differs.
        /// </summary>
        private Dictionary<int, int> AddLayers(int i, string? file, Dictionary<int, int> materials, Dictionary<int, int> linetypes, ref int idClashes)
        {
            var model = models[i];
            bool isBase = i == 0;
            var map = new Dictionary<int, int>();
            var byId = model.Layers.GroupBy(l => l.Id).ToDictionary(g => g.Key, g => g.First());
            var originals = ModelFilter.Paths(model); // once per model: a path looked up per layer made a merge quadratic
            var values = new TemplateValues(file, model.Name, Nest?.Index ?? i);
            string prefix = Prefix(i);
            var done = new HashSet<Guid>();
            int clashes = 0, prefixed = 0;
            var moved = new List<string>();
            // Nest Layers: the top-level layers moved under the parent, and the moved layers merged into an identical one.
            var nested = new List<string>();
            var nestMerged = new List<string>();
            void Visit(Layer l, int depth)
            {
                if (!done.Add(l.Id) || depth > 1000) return;
                Layer? parent = l.ParentLayerId != Guid.Empty && byId.TryGetValue(l.ParentLayerId, out var p) ? p : null;
                if (parent is not null) Visit(parent, depth + 1);
                string name = l.Name ?? "";
                string original = originals.GetValueOrDefault(l.Index) ?? name;
                // Under a prefix, a layer whose id an earlier model's layer had at the same path, and only there (one
                // template), is expected to be another layer now: said once in the Report. An id an earlier model had at any
                // other path is a real conflict, warned.
                bool template = layerPathsById.TryGetValue(l.Id, out var seen) && seen.Count == 1 && seen.Contains(original);
                if (seen is null) layerPathsById[l.Id] = seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                seen.Add(original);
                int? parentIndex = parent is not null && map.TryGetValue(parent.Index, out int pi) ? pi : null;
                bool moves = parent is null && prefix.Length > 0 && (Nest is null || Nest.Moves(l));
                if (moves)
                {
                    var segments = MergeNames.Prefixed(prefix, values, name);
                    for (int k = 0; k < segments.Count - 1; k++) parentIndex = Chain(parentIndex, segments[k]);
                    name = segments[^1];
                }
                string parentPath = parentIndex is int pp ? pathOfLayer[pp] + "::" : "";
                int linetype = linetypes.TryGetValue(l.LinetypeIndex, out int lti) ? lti : l.LinetypeIndex;
                int material = materials.TryGetValue(l.RenderMaterialIndex, out int mi) ? mi : l.RenderMaterialIndex;
                if (layerByPath.TryGetValue(parentPath + name, out int existing))
                {
                    var e = layerAt[existing];
                    if (SameLayer(l, linetype, material, e))
                    {
                        map[l.Index] = existing;
                        if (layerOwner[existing] != i) mergedLayers++;
                        if (Nest is not null)
                        {
                            nestMerged.Add(original);
                            if (moves) nested.Add($"{original} → {parentPath + name}");
                        }
                        if (e.IsVisible != l.IsVisible || e.IsLocked != l.IsLocked || e.IsExpanded != l.IsExpanded)
                        {
                            layerState++;
                            stateLayers.Add(parentPath + name);
                        }
                        return;
                    }
                    string renamed = MergeNames.Rename(name, file, n => layerByPath.ContainsKey(parentPath + n));
                    Warn(Nest is null
                        ? $"Layer '{parentPath + name}' in {Tag(i)} differs from an earlier model's (its settings or user text): renamed '{parentPath + renamed}', and its objects follow it."
                        : $"Layer '{original}' can't move to '{parentPath + name}': another layer is there and differs (its settings or user text). Renamed '{parentPath + renamed}', and its objects follow it.");
                    name = renamed;
                }
                if (moves && Nest is not null) nested.Add($"{original} → {parentPath + name}");
                Guid id = Own("layer", l.Id, i, ref clashes);
                if (id != l.Id && prefix.Length > 0 && template) prefixed++;
                else if (id != l.Id) moved.Add($"'{original}' → '{parentPath + name}'");
                Guid parentId = parentIndex is int q ? layerAt[q].Id : Guid.Empty;
                Layer entry = l;
                bool same = isBase && id == l.Id && name == l.Name && parentId == l.ParentLayerId && linetype == l.LinetypeIndex && material == l.RenderMaterialIndex;
                if (!same)
                {
                    entry = Copy(l);
                    entry.Index = isBase ? l.Index : nextLayer++;
                    entry.Name = name;
                    entry.Id = id;
                    entry.ParentLayerId = parentId;
                    entry.LinetypeIndex = linetype;
                    entry.RenderMaterialIndex = material;
                }
                Register(entry, parentPath + name, i);
                map[l.Index] = entry.Index;
            }
            if (Nest is not null)
            {
                // The layers that stay first (the parent's own tree among them), so a parent already there is found and
                // used, and a moved layer meets what is at its new path.
                Layer Root(Layer l)
                {
                    for (int d = 0; d < 1000 && l.ParentLayerId != Guid.Empty && byId.TryGetValue(l.ParentLayerId, out var up); d++) l = up;
                    return l;
                }
                foreach (var l in model.Layers) if (!Nest.Moves(Root(l))) Visit(l, 0);
            }
            foreach (var l in model.Layers) Visit(l, 0);
            if (Nest is not null) NestReport(model, nested, nestMerged);
            if (moved.Count > 0)
                Warn($"{Tag(i)}: {Describe.Plural(moved.Count, "layer")} {(moved.Count == 1 ? "has" : "have")} the id of an earlier model's layer at another path (one template, with a layer renamed in one of them, say): " +
                    $"a layer of {(moved.Count == 1 ? "its" : "their")} own with a new id ({string.Join(", ", moved.Take(Review.Names))}{(moved.Count > Review.Names ? $" and {Describe.Count(moved.Count - Review.Names)} more" : "")}). A diff against the original shows what moved to {(moved.Count == 1 ? "it" : "them")}; a tally of the merge decides by its provenance.");
            idClashes += clashes - moved.Count - prefixed;
            prefixedLayerIds += prefixed;
            return map;
        }

        /// <summary>
        /// A layer is the earlier one when their serialisations are the same with references mapped into the merged tables
        /// (linetype, render material), the identity fields (id, index, name, parent: the path is the identity) and the
        /// working state (visible, locked, expanded, persistent visibility and locking) taken from the earlier layer. Nothing
        /// else is set aside: user text, colours, print settings, section and every other field must agree.
        /// </summary>
        private static bool SameLayer(Layer later, int linetype, int material, Layer earlier)
        {
            var a = Copy(later);
            var e = Copy(earlier);
            foreach (var l in new[] { a, e })
            {
                l.Id = Guid.Empty;
                l.Index = 0;
                l.ParentLayerId = Guid.Empty;
                l.Name = earlier.Name;
            }
            a.LinetypeIndex = linetype;
            a.RenderMaterialIndex = material;
            // The earlier layer's own references, from its own entry (Sol's sixth review: a copy through its serialization
            // comes back with no material, so a layer with one never matched an exact copy of itself).
            e.LinetypeIndex = earlier.LinetypeIndex;
            e.RenderMaterialIndex = earlier.RenderMaterialIndex;
            a.IsVisible = earlier.IsVisible;
            a.IsLocked = earlier.IsLocked;
            a.IsExpanded = earlier.IsExpanded;
            a.SetPersistentVisibility(earlier.GetPersistentVisibility());
            a.SetPersistentLocking(earlier.GetPersistentLocking());
            return Same(a, e, later, earlier);
        }

        /// <summary>A parent layer a prefix asks for under <paramref name="parent"/>: the one already there, or a new one with an id from its path.</summary>
        private int Chain(int? parent, string name)
        {
            string path = (parent is int p ? pathOfLayer[p] + "::" : "") + name;
            if (layerByPath.TryGetValue(path, out int existing))
            {
                if (Nest is not null && layerOwner[existing] >= 0 && usedParents.Add(path)) report.Add($"Layer '{path}' is already in the model: used as the parent.");
                return existing;
            }
            // Nest Layers: the id comes from the path as Rhino compares it (without case), so retyping Parent in another case
            // keeps it; and it never takes an id one of the input's layers has (a renamed earlier parent, say), which a
            // moved layer keeps.
            Guid id;
            if (Nest is null)
            {
                id = NameUuid.From(Space, "layer-path", path);
                if (!ids.Add(id)) id = Fresh("layer-path", id, 0, ids);
            }
            else
            {
                string key = path.ToUpperInvariant();
                id = NameUuid.From(Space, "layer-path", key);
                for (int n = 1; models[0].Layers.Any(x => x.Id == id) || !ids.Add(id); n++)
                    id = NameUuid.From(Space, "layer-path", key, n.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            var l = new Layer { Name = name, Id = id, ParentLayerId = parent is int q ? layerAt[q].Id : Guid.Empty };
            l.Index = nextLayer++;
            Register(l, path, -1);
            report.Add(Nest is null ? $"Layer '{path}' made by the prefix." : $"Layer '{path}' made as the parent.");
            return l.Index;
        }

        private readonly HashSet<string> usedParents = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Nest Layers' summary: what moved where (or why nothing did), and the moved layers merged into one already there.</summary>
        private void NestReport(Model model, List<string> nested, List<string> merged)
        {
            var nest = Nest!;
            static string Some(List<string> list) =>
                string.Join(", ", list.Take(Review.Names)) + (list.Count > Review.Names ? $" and {Describe.Count(list.Count - Review.Names)} more" : "");
            var layerIds = model.Layers.Select(l => l.Id).ToHashSet();
            var topLevel = model.Layers.Where(l => !layerIds.Contains(l.ParentLayerId)).Select(l => l.Name ?? "").ToList();
            if (nested.Count == 0)
            {
                Warn(nest.Layers.MatchesAll
                    ? $"Nothing to nest: the model has no top-level layer besides {nest.Top}."
                    : $"Nothing nested: no top-level layer matches Layers ({nest.Layers}).");
                return;
            }
            // First, so Write Model's notes lead with it.
            report.Insert(0, $"{Describe.Plural(nested.Count, "layer")} nested under {nest.Parent}: {Some(nested)}.");
            if (nest.Layers.Unmatched(topLevel) is { Count: > 0 } unmatched)
                Warn($"Layers {string.Join(", ", unmatched)} match{(unmatched.Count == 1 ? "es" : "")} no top-level layer: Nest Layers moves top-level layers only.");
            if (merged.Count > 0)
                report.Add($"{Describe.Plural(merged.Count, "moved layer")} {(merged.Count == 1 ? "is" : "are")} identical to the layer already at {(merged.Count == 1 ? "its" : "their")} new path: merged into it, objects and all ({Some(merged)}).");
        }

        private void Register(Layer l, string path, int owner)
        {
            b.Layers.Add(l);
            layerByPath[path] = l.Index;
            pathOfLayer[l.Index] = path;
            layerAt[l.Index] = l;
            layerOwner[l.Index] = owner;
        }

        private Dictionary<Guid, Guid> AddBlocks(int i, string? file, Remapper remap)
        {
            var model = models[i];
            var map = new Dictionary<Guid, Guid>();
            remap.Blocks = map;
            int idClashes = 0;
            // Member annotations wait for FixMembers, once every definition and style of this model is in the merged tables
            // (round 2, item 5): an arrow block can be a definition added after the one the annotation sits in.
            remap.DeferAnnotations = true;
            foreach (var blk in Ordered(model.Blocks))
            {
                var members = blk.Members.Select(e => remap.Entry(e, e.Id)).ToList();
                if (blockByName.TryGetValue(blk.Name, out var existing) && SameBlock(blk, members, existing, membersAsRead[blk.Name]))
                {
                    map[blk.Id] = existing.Id;
                    mergedTables++;
                    continue;
                }
                string name = blockByName.ContainsKey(blk.Name) ? Renamed("Block definition", blk.Name, file, blockByName.ContainsKey, i) : blk.Name;
                Guid id = blk.Id;
                if (!ids.Add(id))
                {
                    id = Fresh("block", blk.Id, i, ids);
                    idClashes++;
                }
                bool same = i == 0 && name == blk.Name && id == blk.Id && members.Zip(blk.Members).All(z => ReferenceEquals(z.First, z.Second));
                var entry = same ? blk : blk with { Id = id, Name = name, Members = members };
                b.Blocks.Add(entry);
                blockByName[name] = entry;
                membersAsRead[name] = blk.Members;
                map[blk.Id] = id;
            }
            remap.DeferAnnotations = false;
            if (idClashes > 0) Warn($"{Tag(i)}: {Describe.Plural(idClashes, "block definition id")} {(idClashes == 1 ? "was" : "were")} taken by another model's definition: given new ids; {(idClashes == 1 ? "its" : "their")} instances follow.");
            return map;
        }

        /// <summary>
        /// Two definitions of one name are the same when their members serialise alike (geometry, with nested definitions
        /// through the merge's map, and attributes with layers and other tables through it, their own ids aside), and their
        /// description, URL, user text and link agree, and the definitions themselves serialise alike with their identity
        /// (id, name, index) and member ids set aside (Sol's review round 2, item 4: no field-picking, so a definition's user
        /// dictionary, other user data and units count). Exact: when in doubt they differ, and the later one is renamed. A
        /// definition holding an annotation is compared before the styles are merged, so it differs ("when in doubt"); so
        /// does one read from a file beside one made in code, whose definition data can't be compared.
        /// </summary>
        private static bool SameBlock(BlockEntry blk, List<ObjectEntry> members, BlockEntry existing, IReadOnlyList<ObjectEntry> existingAsRead)
        {
            if (blk.Description != existing.Description || blk.Url != existing.Url || blk.UrlDescription != existing.UrlDescription
                || blk.SourceArchive != existing.SourceArchive || !blk.UserText.SequenceEqual(existing.UserText) || members.Count != existing.Members.Count
                || members.Any(e => e.Shared is AnnotationBase) || existing.Members.Any(e => e.Shared is AnnotationBase))
                return false;
            if ((blk.Definition is null) != (existing.Definition is null)) return false;
            // The rule for user data (Sol's fifth and sixth reviews, ModelFingerprint.Verified): each definition, and each
            // member as its model holds it (before the merge's remap, whose copy can reset a piece), every piece covered by
            // its own bytes; and what is compared (the remapped member, its attributes without their id) carrying exactly
            // those. A definition or member that isn't is kept apart: renamed and reported.
            if (blk.Definition is { } d1 && !ModelFingerprint.Verified(d1, d1) || existing.Definition is { } d2 && !ModelFingerprint.Verified(d2, d2)) return false;
            if (blk.Definition is { } mine && existing.Definition is { } theirs && !SameDefinitionData(mine, theirs)) return false;
            static string? Key(ObjectEntry asRead, ObjectEntry compared)
            {
                using var attributes = ModelFingerprint.Anonymous(compared.SharedAttributes);
                if (!ModelFingerprint.Verified(asRead.Shared, compared.Shared) || !ModelFingerprint.Verified(asRead.SharedAttributes, attributes)) return null;
                return Convert.ToHexString(ModelFingerprint.Normalised(compared.Shared)) + "|" + Convert.ToHexString(ModelFingerprint.Normalised(attributes));
            }
            var mineKeys = blk.Members.Zip(members, Key).ToList();
            var theirKeys = existingAsRead.Zip(existing.Members, Key).ToList();
            if (mineKeys.Concat(theirKeys).Any(k => k is null)) return false;
            return mineKeys.Order(StringComparer.Ordinal).SequenceEqual(theirKeys.Order(StringComparer.Ordinal), StringComparer.Ordinal);
        }

        /// <summary>
        /// A definition's own data, serialised whole (user data included), against another's of the same name: each side's
        /// member ids cleared, and each one's own id field, found where the layout puts it, cleared with the CRCs around it
        /// (<see cref="ArchiveNormaliser.NormaliseDefinition"/>). Nothing else is touched: an id in user data stays data. When
        /// either field can't be found, they differ. (A definition can't be copied through its serialization to set its id,
        /// nor its id set once its file is closed: both measured.)
        /// </summary>
        internal static bool SameDefinitionData(InstanceDefinitionGeometry d, InstanceDefinitionGeometry like) =>
            d.Name == like.Name && d.GetObjectIds().Length == like.GetObjectIds().Length
            && Own(d) is { } mine && Own(like) is { } theirs && mine.AsSpan().SequenceEqual(theirs);

        private static byte[]? Own(InstanceDefinitionGeometry d) =>
            ArchiveNormaliser.NormaliseDefinition(ModelFingerprint.Data(d.ToJSON(new SerializationOptions { WriteUserData = true, WriteRenderMeshes = false, WriteAnalysisMeshes = false })), d.GetObjectIds(), d.Id)
                is { } own ? ArchiveNormaliser.CanonicalUserData(own) : null; // user data is a set: its order isn't the definition's

        /// <summary>
        /// The model's dimension styles, parents first, scaled when the model is, their arrow blocks and parent mapped into
        /// the merged tables before they are compared (v3b review, item 7), merged with an identical earlier one or renamed.
        /// </summary>
        private Dictionary<Guid, Guid> AddStyles(int i, string? file, double scale, Dictionary<Guid, Guid> blocks, ref int idClashes)
        {
            var model = models[i];
            bool isBase = i == 0;
            var map = new Dictionary<Guid, Guid>();
            var byId = model.DimStyles.GroupBy(d => d.Id).ToDictionary(g => g.Key, g => g.First());
            var order = new List<DimensionStyle>();
            var seen = new HashSet<Guid>();
            void Visit(DimensionStyle d, int depth)
            {
                if (!seen.Add(d.Id) || depth > 100) return;
                if (d.ParentId != Guid.Empty && byId.TryGetValue(d.ParentId, out var p)) Visit(p, depth + 1);
                order.Add(d);
            }
            foreach (var d in model.DimStyles) Visit(d, 0);
            Guid Block(Guid id) => id == Guid.Empty ? id : blocks.TryGetValue(id, out var n) ? n : id;
            foreach (var d in order)
            {
                var candidate = d.Duplicate();
                if (scale != 1) candidate.ScaleLengthValues(scale);
                // (Set only what moves: setting a style's arrow block, even to its own value, changes how it serialises.)
                if (Block(d.ArrowBlockId1) is var a1 && a1 != d.ArrowBlockId1) candidate.ArrowBlockId1 = a1;
                if (Block(d.ArrowBlockId2) is var a2 && a2 != d.ArrowBlockId2) candidate.ArrowBlockId2 = a2;
                if (Block(d.LeaderArrowBlockId) is var la && la != d.LeaderArrowBlockId) candidate.LeaderArrowBlockId = la;
                if (d.ParentId != Guid.Empty && map.TryGetValue(d.ParentId, out var parent) && parent != d.ParentId) candidate.ParentId = parent;
                if (styleByName.TryGetValue(d.Name ?? "", out var existing) && Same(Aligned(candidate.Duplicate()), Aligned(existing.Duplicate()), d, existing))
                {
                    map[d.Id] = existing.Id;
                    mergedTables++;
                    continue;
                }
                string name = styleByName.ContainsKey(d.Name ?? "") ? Renamed("Dimension style", d.Name ?? "", file, styleByName.ContainsKey, i) : d.Name ?? "";
                Guid id = Own("dimstyle", d.Id, i, ref idClashes);
                bool unchanged = isBase && id == d.Id && name == d.Name && Same(Aligned(candidate.Duplicate()), Aligned(d.Duplicate()), d, d);
                var entry = unchanged ? d : candidate;
                if (!unchanged)
                {
                    entry.Name = name;
                    entry.Id = id;
                    entry.Index = isBase ? d.Index : nextStyle++;
                }
                b.DimStyles.Add(entry);
                map[d.Id] = id;
                styleByName[name] = entry;
            }
            return map;
        }

        /// <summary>
        /// The model's definitions added in this merge, their member annotations remapped now that the block and style maps
        /// are whole (round 2, items 5 and 6): scaled, pointed at the merged style and arrow blocks, their overrides kept.
        /// </summary>
        private void FixMembers(int i, Dictionary<Guid, Guid> blocks, Remapper remap)
        {
            var added = blocks.Values.ToHashSet();
            for (int k = 0; k < b.Blocks.Count; k++)
            {
                var blk = b.Blocks[k];
                if (!added.Contains(blk.Id) || !blk.Members.Any(e => e.Shared is AnnotationBase)) continue;
                var members = blk.Members.Select(e => e.Shared is AnnotationBase a && remap.Annotation(a) is var c && !ReferenceEquals(c, a)
                    ? new ObjectEntry(e.Id, c, e.SharedAttributes.Duplicate(), owned: true) : e).ToList();
                if (members.Zip(blk.Members).All(z => ReferenceEquals(z.First, z.Second))) continue;
                var fixedEntry = blk with { Members = members };
                b.Blocks[k] = fixedEntry;
                blockByName[blk.Name] = fixedEntry;
            }
            _ = i;
        }

        private static List<BlockEntry> Ordered(IReadOnlyList<BlockEntry> blocks)
        {
            var byId = blocks.GroupBy(x => x.Id).ToDictionary(g => g.Key, g => g.First());
            var order = new List<BlockEntry>();
            var seen = new HashSet<Guid>();
            void Visit(BlockEntry x)
            {
                if (!seen.Add(x.Id)) return;
                foreach (var m in x.Members)
                    if (m.Shared is InstanceReferenceGeometry r && byId.TryGetValue(r.ParentIdefId, out var nested)) Visit(nested);
                order.Add(x);
            }
            foreach (var x in blocks) Visit(x);
            return order;
        }

        private static Layer Copy(Layer l) =>
            global::Rhino.Runtime.CommonObject.FromJSON(l.ToJSON(new SerializationOptions())) as Layer
            ?? throw new InvalidDataException($"The layer '{l.Name}' could not be copied.");

        /// <summary>A group of its own with this index, name and id: made in a scratch file (a group's index can't be set otherwise).</summary>
        private static Group NewGroup(int index, string name, Guid id)
        {
            using var scratch = new File3dm();
            for (int k = 0; k <= index; k++) scratch.AllGroups.AddGroup();
            var g = scratch.AllGroups.Last();
            g.Name = name;
            g.Id = id;
            g.EnsurePrivateCopy();
            if (g.Index != index) throw new InvalidDataException($"A group could not be numbered {index}.");
            return g;
        }

        /// <summary>
        /// Two table entries are the same when their aligned copies serialise alike, and each original's user data passes the
        /// rule against its copy (<see cref="ModelFingerprint.Verified"/>: checked on the originals, since a copy can reset a
        /// piece and make it look covered).
        /// </summary>
        private static bool Same(global::Rhino.Runtime.CommonObject a, global::Rhino.Runtime.CommonObject c,
            global::Rhino.Runtime.CommonObject originalA, global::Rhino.Runtime.CommonObject originalC) =>
            ModelFingerprint.Verified(originalA, a) && ModelFingerprint.Verified(originalC, c) && ModelFingerprint.Same(a, c);

        private static T Aligned<T>(T component) where T : ModelComponent
        {
            component.Id = Guid.Empty;
            if (component is not HatchPattern) component.Index = 0;
            return component;
        }
    }

    /// <summary>
    /// One model's objects and block members into the merged tables: attributes renumbered (layer, material, linetype,
    /// groups), geometry scaled into the base's units, instances pointed at the merged definitions (keeping all their user
    /// data where they can), hatches at the merged patterns, annotations at the merged styles and arrow blocks, clipping
    /// planes' participation lists at the merged objects and layers. An entry nothing changes is shared. What can't follow
    /// is counted, and <see cref="Report"/> lists it as a loss.
    /// </summary>
    private sealed class Remapper(double scale, Transform x, Dictionary<int, int> layers, Dictionary<int, int> materials, Dictionary<int, int> linetypes,
        Dictionary<int, int> groups, Dictionary<int, int> hatches, Dictionary<Guid, Guid> objects, IReadOnlyList<DimensionStyle> ownStyles)
    {
        public Dictionary<Guid, Guid> Blocks { get; set; } = [];
        public Dictionary<Guid, Guid> Styles { get; set; } = [];
        public Func<Guid, DimensionStyle?> MergedStyles { get; set; } = _ => null;

        private int unrestored, fields, userData, scaledAnnotations;
        private readonly SortedSet<string> userDataKinds = new(StringComparer.Ordinal);

        /// <summary>While definitions are added: annotations are left as they are, for <see cref="Annotation"/> once the maps are whole.</summary>
        public bool DeferAnnotations { get; set; }

        public ObjectEntry Entry(ObjectEntry o, Guid id)
        {
            var a = Attributes(o.SharedAttributes, id);
            var g = Geometry(o.Shared);
            if (ReferenceEquals(a, o.SharedAttributes) && ReferenceEquals(g, o.Shared) && id == o.Id) return o;
            return new ObjectEntry(id, ReferenceEquals(g, o.Shared) ? g.Duplicate() : g, ReferenceEquals(a, o.SharedAttributes) ? a.Duplicate() : a, owned: true);
        }


        /// <summary>Lists what this model's objects and members couldn't carry.</summary>
        public void Report(string tag, double s, Action<string> lose)
        {
            static string S(int n) => n == 1 ? "" : "s";
            if (unrestored > 0)
                lose($"{tag}: {Describe.Plural(unrestored, "annotation")} override{(unrestored == 1 ? "s" : "")} {(unrestored == 1 ? "its" : "their")} style (a length, an arrow block, text height…) in a way RhinoCommon didn't keep once the merge restyled{(s == 1 ? "" : " or scaled")} {(unrestored == 1 ? "it" : "them")}: {(unrestored == 1 ? "it follows" : "they follow")} the merged style there");
            if (fields > 0)
                lose($"{tag}: {Describe.Plural(fields, "text")} {(fields == 1 ? "has a field" : "have fields")} naming an object the merge gave a new id: the field{S(fields)} still name{(fields == 1 ? "s" : "")} the old one");
            if (userData > 0)
                lose($"{tag}: {Describe.Plural(userData, "block instance")} pointed at a merged or renamed definition had plug-in user data that can't be verified as kept ({string.Join(", ", userDataKinds)}): RhinoCommon's copy of it isn't, piece by piece, the original as serialised, so it may be changed or left out");
            _ = scaledAnnotations;
        }

        private static int Map(Dictionary<int, int> map, int index) => map.TryGetValue(index, out int n) ? n : index;

        private ObjectAttributes Attributes(ObjectAttributes a, Guid id)
        {
            var list = a.GetGroupList() ?? [];
            bool changes = a.ObjectId != id && !a.IsInstanceDefinitionObject
                || Map(layers, a.LayerIndex) != a.LayerIndex
                || a.MaterialIndex >= 0 && Map(materials, a.MaterialIndex) != a.MaterialIndex
                || a.LinetypeIndex >= 0 && Map(linetypes, a.LinetypeIndex) != a.LinetypeIndex
                || list.Any(g => Map(groups, g) != g);
            if (!changes) return a;
            var c = a.Duplicate();
            if (!a.IsInstanceDefinitionObject) c.ObjectId = id;
            c.LayerIndex = Map(layers, a.LayerIndex);
            if (a.MaterialIndex >= 0) c.MaterialIndex = Map(materials, a.MaterialIndex);
            if (a.LinetypeIndex >= 0) c.LinetypeIndex = Map(linetypes, a.LinetypeIndex);
            if (list.Length > 0)
            {
                c.RemoveFromAllGroups();
                foreach (int g in list) c.AddToGroup(Map(groups, g));
            }
            return c;
        }

        private Guid Block(Guid id) => id == Guid.Empty ? id : Blocks.TryGetValue(id, out var n) ? n : id;

        /// <summary>Every field of a dimension style an annotation can override.</summary>
        private static readonly DimensionStyle.Field[] AllFields =
            [.. Enum.GetValues<DimensionStyle.Field>().Where(f => f is not DimensionStyle.Field.Unset and not DimensionStyle.Field.Count)];

        /// <summary>
        /// An annotation into the merged model (Sol's review round 2, items 5 and 6): scaled, pointed at its merged style, its
        /// own arrow blocks (a leader's, a centre mark's) at the merged definitions, and every style property it overrides
        /// kept. Assigning a style drops an annotation's overrides, and a transform doesn't scale them, so they are captured
        /// from the original first (its style as it sees it, parent and overrides), scaled when the model is, their arrow
        /// blocks mapped, and set again as overrides of the new style. Any override RhinoCommon doesn't keep is listed. The
        /// annotation itself when nothing changes.
        /// </summary>
        public GeometryBase Annotation(AnnotationBase ann)
        {
            var overridden = ann.HasPropertyOverrides ? AllFields.Where(ann.IsPropertyOverridden).ToList() : [];
            Guid style = Styles.TryGetValue(ann.DimensionStyleId, out var merged) ? merged : ann.DimensionStyleId;
            bool restyle = style != ann.DimensionStyleId;
            bool arrowsMove = References.ArrowBlocks(ann, id => ownStyles.FirstOrDefault(d => d.Id == id)).Any(id => Block(id) != id);
            if (References.FieldIds(ann).Any(id => objects.TryGetValue(id, out var n) && n != id)) fields++;
            if (!restyle && scale == 1 && !arrowsMove) return ann;

            var c = (AnnotationBase)ann.Duplicate();
            if (scale != 1)
            {
                scaledAnnotations++;
                c.Transform(x);
            }
            if (restyle) c.DimensionStyleId = style;
            if (c is Leader l && Block(l.LeaderArrowBlockId) is var la && la != l.LeaderArrowBlockId) l.LeaderArrowBlockId = la;
            if (c is Centermark cm)
            {
                if (Block(cm.ArrowBlockId1) is var a1 && a1 != cm.ArrowBlockId1) cm.ArrowBlockId1 = a1;
                if (Block(cm.ArrowBlockId2) is var a2 && a2 != cm.ArrowBlockId2) cm.ArrowBlockId2 = a2;
            }
            if (overridden.Count == 0) return c;

            // The overrides, as the original sees them, scaled and their arrow blocks mapped, set again on the new style.
            if (ownStyles.FirstOrDefault(d => d.Id == ann.DimensionStyleId) is not { } parent)
            {
                unrestored++;
                return c;
            }
            using var effective = ann.GetDimensionStyle(parent);
            var wanted = effective.Duplicate();
            // Each length it overrides (round 3, item 2): the value wanted, from the original's value and its units, set
            // explicitly (never ScaleLengthValues, which doesn't convert every field), then read back below.
            var expected = new List<(References.Length Spec, double Value)>();
            foreach (var f in overridden)
                if (References.Lengths.TryGetValue(f, out var spec))
                {
                    double value = spec.Get(effective) * spec.Factor(effective, scale);
                    spec.Set(wanted, value);
                    expected.Add((spec, value));
                }
            if (Block(wanted.ArrowBlockId1) is var w1 && w1 != wanted.ArrowBlockId1) wanted.ArrowBlockId1 = w1;
            if (Block(wanted.ArrowBlockId2) is var w2 && w2 != wanted.ArrowBlockId2) wanted.ArrowBlockId2 = w2;
            if (Block(wanted.LeaderArrowBlockId) is var wl && wl != wanted.LeaderArrowBlockId) wanted.LeaderArrowBlockId = wl;
            wanted.ClearAllFieldOverrides();
            foreach (var f in overridden) wanted.SetFieldOverride(f);
            bool set = c.SetOverrideDimStyle(wanted);
            // Kept: every field still overridden; each length read back as the value wanted, and the arrow blocks as mapped.
            var target = MergedStyles(style) ?? parent;
            using var now = c.GetDimensionStyle(target);
            static bool Near(double p, double q) => Math.Abs(p - q) <= 1e-9 * Math.Max(1, Math.Max(Math.Abs(p), Math.Abs(q)));
            bool kept = set && overridden.All(c.IsPropertyOverridden)
                && expected.All(x => Near(x.Spec.Get(now), x.Value))
                && (!overridden.Contains(DimensionStyle.Field.ArrowBlockId1) || now.ArrowBlockId1 == wanted.ArrowBlockId1)
                && (!overridden.Contains(DimensionStyle.Field.ArrowBlockId2) || now.ArrowBlockId2 == wanted.ArrowBlockId2)
                && (!overridden.Contains(DimensionStyle.Field.LeaderArrowBlock) || now.LeaderArrowBlockId == wanted.LeaderArrowBlockId);
            if (!kept) unrestored++;
            return c;
        }

        private GeometryBase Geometry(GeometryBase g)
        {
            switch (g)
            {
                case InstanceReferenceGeometry r:
                {
                    var def = Block(r.ParentIdefId);
                    // A placement scaled into the base's units: the definition is scaled already, so S·T·S⁻¹, never twice.
                    var t = scale == 1 ? r.Xform : x * r.Xform * Transform.Scale(Point3d.Origin, 1 / scale);
                    if (def == r.ParentIdefId)
                    {
                        if (scale == 1) return g;
                        // The same definition: the instance itself, re-placed (v3b review, item 9: all its user data stays).
                        var placed = (InstanceReferenceGeometry)r.Duplicate();
                        if (r.Xform.TryGetInverse(out var inverse)) placed.Transform(t * inverse);
                        return placed;
                    }
                    // Another definition: a new instance (its definition can't be changed in place), its user data copied by
                    // RhinoCommon itself, every piece with its type and payload (never by hand: another plug-in's subclass of
                    // the user dictionary carries more than its entries; Sol's fourth review of PR #16). Then verified: the
                    // new instance's user data must serialise as the original's, or the instance is listed as losing it.
                    var made = new InstanceReferenceGeometry(def, t);
                    global::Rhino.DocObjects.Custom.UserData.Copy(r, made);
                    if (!ModelFingerprint.Verified(r, made))
                    {
                        userData++;
                        userDataKinds.UnionWith(ModelFingerprint.Unverified(r, made));
                    }
                    return made;
                }
                case AnnotationBase ann:
                    return DeferAnnotations ? g : Annotation(ann);
                case Hatch h:
                {
                    int pattern = Map(hatches, h.PatternIndex);
                    if (scale == 1 && pattern == h.PatternIndex) return g;
                    var c = (Hatch)h.Duplicate();
                    c.PatternIndex = pattern;
                    if (scale != 1)
                    {
                        c.Transform(x);
                        c.ScalePattern(x);
                    }
                    return c;
                }
                case ClippingPlaneSurface clip when References.Participation(clip) is { } p:
                {
                    var objectIds = p.Objects.Select(id => objects.TryGetValue(id, out var n) ? n : id).ToList();
                    var layerIndices = p.Layers.Select(l => Map(layers, l)).ToList();
                    if (scale == 1 && objectIds.SequenceEqual(p.Objects) && layerIndices.SequenceEqual(p.Layers)) return g;
                    var c = (ClippingPlaneSurface)clip.Duplicate();
                    if (scale != 1) c.Transform(x);
                    c.SetClipParticipation(objectIds, layerIndices, p.Exclusion);
                    return c;
                }
                default:
                    if (scale == 1) return g;
                    var copy = g.Duplicate();
                    copy.Transform(x);
                    return copy;
            }
        }
    }
}
