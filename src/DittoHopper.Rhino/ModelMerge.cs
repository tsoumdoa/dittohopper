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
/// The clash policy (decided): same-named layers (the same full path, after the prefix), block definitions, materials,
/// linetypes, dimension styles and hatch patterns merge when identical, otherwise the later one is renamed
/// <c>Name (file)</c> (a counter on a further clash) and reported, and its users follow it. Layers compare colour,
/// linetype, material, print colour and print width; visible, locked and expanded are working state, so the earlier
/// layer's win and the Report says so. Groups are never merged (a later same-named group is renamed). Document user text
/// with the same key keeps the base's value. Named views and named construction planes merge into the base's carried
/// tables, renamed when they differ; the other carried tables are the base's, and what that drops is listed.
/// </para>
/// <para>
/// A part in other units is scaled about the origin into the base's units: geometry, block definitions, instance
/// placements, hatch patterns (<c>Hatch.ScalePattern</c>), dimension styles (<c>DimensionStyle.ScaleLengthValues</c>)
/// and annotations' text height overrides. What can't be scaled (linetype patterns, other annotation overrides) is listed
/// as a loss. Every id DittoHopper gives (a parent layer made by a prefix, an id reassigned on a collision) is a
/// name-based UUID of its inputs, so a rerun gives the same Model with the same ids.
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

    /// <summary>The {File} token of a Model: its first source file's name without extension (a Split part keeps its whole's).</summary>
    public static string? FileOf(Model m) =>
        m.SourceFiles.FirstOrDefault() is { } path ? Path.GetFileNameWithoutExtension(path) : null;

    private sealed class Merger(IReadOnlyList<Model> models, IReadOnlyList<string> prefixes)
    {
        private readonly List<string> report = [], warnings = [], lost = [];
        private readonly ModelBuilder b = new();

        // The merged tables, by name (as Rhino compares names: without case) and by id.
        private readonly Dictionary<string, int> layerByPath = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<int, string> pathOfLayer = [];
        private readonly Dictionary<int, Layer> layerAt = [];
        private readonly Dictionary<int, int> layerOwner = [];
        private readonly HashSet<Guid> ids = [];
        private readonly Dictionary<string, int> materialByName = new(StringComparer.OrdinalIgnoreCase), linetypeByName = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, DimensionStyle> styleByName = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, int> hatchByName = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> groupNames = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, BlockEntry> blockByName = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<Guid, (int Model, BlockEntry Block)> blockSource = [];
        private readonly HashSet<Guid> objectIds = [];
        private readonly Dictionary<string, (int Model, string Value)> text = new(StringComparer.Ordinal);
        private int nextLayer, nextMaterial, nextLinetype, nextStyle, nextGroup;
        private int mergedLayers, mergedTables, layerState, reassigned, keyClashes;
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
            for (int i = 0; i < models.Count; i++) Add(i);
            if (mergedLayers > 0) report.Add($"{Describe.Plural(mergedLayers, "layer")} in more than one model {(mergedLayers == 1 ? "is" : "are")} identical: merged.");
            if (mergedTables > 0) report.Add($"{Describe.Plural(mergedTables, "block definition, material, linetype, dimension style or hatch pattern", "block definitions, materials, linetypes, dimension styles or hatch patterns")} in more than one model {(mergedTables == 1 ? "is" : "are")} identical: merged.");
            if (layerState > 0)
                report.Add($"{Describe.Plural(layerState, "merged layer")} differ{(layerState == 1 ? "s" : "")} only in visible, locked or expanded ({string.Join(", ", stateLayers.Take(Review.Names))}{(stateLayers.Count > Review.Names ? $" and {Describe.Count(stateLayers.Count - Review.Names)} more" : "")}): working state, so the earlier model's is kept.");
            if (reassigned > 0) Warn($"{Describe.Plural(reassigned, "object id")} {(reassigned == 1 ? "was" : "were")} in more than one model (two files from one template, say): the later object{(reassigned == 1 ? " gets" : "s get")} a new id, derived from the old one, its model's position and file, so a rerun gives the same ids.");
            if (keyClashes > 0) Warn($"{Describe.Plural(keyClashes, "object")} share{(keyClashes == 1 ? "s" : "")} a stable key ({DiffSettings.DefaultStableKey}) with an object of another model: both keep their user text, and Model Diff will pair only one of each.");

            var carried = CarriedTables.Merge(first.Carried, [.. models.Skip(1).Select((x, k) => (x.Carried, Tag(k + 1)))], report, warnings);
            b.Carried = lost.Count == 0 ? carried : carried.WithLost(lost);
            foreach (var model in models)
                foreach (var s in model.Skipped)
                    if (!b.Skipped.Contains(s)) b.Skipped.Add(s);
            foreach (var model in models) b.Report.AddRange(model.Report);
            b.Report.AddRange(report);
            if (first.Settings.CurrentLayer is Guid current && !b.Layers.Any(l => l.Id == current))
                b.Settings = b.Settings with { CurrentLayer = null };
            return new MergeResult(b.Build(), [.. report]) { Warnings = [.. warnings] };
        }

        private void Warn(string line)
        {
            report.Add(line);
            warnings.Add(line);
        }

        private string Tag(int i) => FileOf(models[i]) is { Length: > 0 } f ? f + ".3dm" : $"model {i}";

        private string Prefix(int i) => prefixes.Count == 0 ? "" : prefixes.Count == 1 ? prefixes[0] ?? "" : prefixes[i] ?? "";

        private Guid FreshId(string table, Guid old, int i) => NameUuid.From(Space, table, old.ToString("D"), i.ToString(System.Globalization.CultureInfo.InvariantCulture), FileOf(models[i]));

        /// <summary>A table entry's id, or a new one when another entry already has it.</summary>
        private Guid Own(string table, Guid id, int i, ref int collisions)
        {
            if (ids.Add(id)) return id;
            collisions++;
            var fresh = FreshId(table, id, i);
            ids.Add(fresh);
            return fresh;
        }

        private void Add(int i)
        {
            var model = models[i];
            var file = FileOf(model);
            bool isBase = i == 0;
            double scale = Scale(i);
            var x = scale == 1 ? Transform.Identity : Transform.Scale(Point3d.Origin, scale);
            int idClashes = 0;

            // Linetypes (not scaled: their pattern lengths stay as they are, which is listed).
            var linetypes = new Dictionary<int, int>();
            int patterned = 0;
            foreach (var lt in model.Linetypes)
            {
                if (scale != 1 && lt.SegmentCount > 0) patterned++;
                if (linetypeByName.TryGetValue(lt.Name ?? "", out int existing) && Same(Aligned(new Linetype(lt)), Aligned(new Linetype(b.Linetypes.First(t => t.Index == existing)))))
                {
                    linetypes[lt.Index] = existing;
                    mergedTables++;
                    continue;
                }
                string name = linetypeByName.ContainsKey(lt.Name ?? "") ? Renamed("Linetype", lt.Name ?? "", file, linetypeByName.ContainsKey, i) : lt.Name ?? "";
                Guid id = Own("linetype", lt.Id, i, ref idClashes);
                Linetype entry = lt;
                if (!isBase || id != lt.Id || name != lt.Name)
                {
                    entry = new Linetype(lt) { Name = name, Id = id, Index = isBase ? lt.Index : nextLinetype++ };
                }
                b.Linetypes.Add(entry);
                linetypes[lt.Index] = entry.Index;
                linetypeByName[name] = entry.Index;
            }
            if (patterned > 0) Lose($"{Tag(i)}: {Describe.Plural(patterned, "linetype")} with a dash pattern {(patterned == 1 ? "isn't" : "aren't")} scaled with the model (×{Num(scale)}): {(patterned == 1 ? "its" : "their")} dash lengths stay as they were");

            var materials = new Dictionary<int, int>();
            foreach (var mat in model.Materials)
            {
                if (materialByName.TryGetValue(mat.Name ?? "", out int existing) && Same(Aligned(new Material(mat)), Aligned(new Material(b.Materials.First(t => t.Index == existing)))))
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

            // Hatch patterns are numbered by their place in the table (a pattern read from a file has no index of its own).
            var hatches = new Dictionary<int, int>();
            for (int k = 0; k < model.HatchPatterns.Count; k++)
            {
                var p = model.HatchPatterns[k];
                string pname = p.Name ?? "";
                if (hatchByName.TryGetValue(pname, out int existing) && Same(Aligned(new HatchPattern(p)), Aligned(new HatchPattern(b.HatchPatterns[existing]))))
                {
                    hatches[k] = existing;
                    mergedTables++;
                    continue;
                }
                string name = hatchByName.ContainsKey(pname) ? Renamed("Hatch pattern", pname, file, hatchByName.ContainsKey, i) : pname;
                Guid id = Own("hatch", p.Id, i, ref idClashes);
                var entry = isBase && id == p.Id && name == pname ? p : new HatchPattern(p) { Name = name, Id = id };
                hatches[k] = b.HatchPatterns.Count;
                hatchByName[name] = b.HatchPatterns.Count;
                b.HatchPatterns.Add(entry);
            }

            // Dimension styles, scaled first when the model is (their text heights, arrows and gaps are lengths).
            var styles = new Dictionary<Guid, Guid>();
            foreach (var d in model.DimStyles)
            {
                var candidate = d;
                if (scale != 1)
                {
                    candidate = d.Duplicate();
                    candidate.ScaleLengthValues(scale);
                }
                if (styleByName.TryGetValue(d.Name ?? "", out var existing) && Same(Aligned(candidate.Duplicate()), Aligned(existing.Duplicate())))
                {
                    styles[d.Id] = existing.Id;
                    mergedTables++;
                    continue;
                }
                string name = styleByName.ContainsKey(d.Name ?? "") ? Renamed("Dimension style", d.Name ?? "", file, styleByName.ContainsKey, i) : d.Name ?? "";
                Guid id = Own("dimstyle", d.Id, i, ref idClashes);
                var entry = candidate;
                if (!isBase || id != d.Id || name != d.Name || !ReferenceEquals(candidate, d))
                {
                    entry = ReferenceEquals(candidate, d) ? d.Duplicate() : candidate;
                    entry.Name = name;
                    entry.Id = id;
                    entry.Index = isBase ? d.Index : nextStyle++;
                }
                b.DimStyles.Add(entry);
                styles[d.Id] = id;
                styleByName[name] = entry;
            }

            var layers = AddLayers(i, file, materials, linetypes, ref idClashes);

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
                if (name.Length > 0) groupNames.Add(name);
            }
            if (idClashes > 0) Warn($"{Tag(i)}: {Describe.Plural(idClashes, "table entry id")} (layers, materials, linetypes, styles or groups) {(idClashes == 1 ? "was" : "were")} taken by another model's entry under another name: given new ids, derived from the old ones.");

            var remap = new Remapper(scale, x, layers, materials, linetypes, groups, hatches, styles, isBase);
            var blocks = AddBlocks(i, file, remap);
            remap.Blocks = blocks;

            int annotations = 0;
            foreach (var o in model.Objects)
            {
                Guid id = o.Id;
                if (!objectIds.Add(id))
                {
                    id = FreshId("object", o.Id, i);
                    objectIds.Add(id);
                    reassigned++;
                }
                if (o.SharedAttributes.GetUserString(DiffSettings.DefaultStableKey) is { Length: > 0 } key)
                {
                    if (stableKeys.TryGetValue(key, out var other) && other != id) keyClashes++;
                    else stableKeys[key] = id;
                }
                if (scale != 1 && o.Shared is AnnotationBase) annotations++;
                var entry = remap.Entry(o, id);
                b.Objects.Add(entry);
            }
            if (annotations > 0)
                Lose($"{Tag(i)}: {Describe.Plural(annotations, "annotation")} {(annotations == 1 ? "is" : "are")} scaled ×{Num(scale)} with {(annotations == 1 ? "its" : "their")} dimension style and text height; other per-object overrides of style lengths (arrow size, gaps) aren't scaled");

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
        }

        /// <summary>Multiplies the model's lengths into the base's units; 1 for the base or the same units. Reported.</summary>
        private double Scale(int i)
        {
            var (from, to) = (models[i].Settings.Units, models[0].Settings.Units);
            if (i == 0 || from == to) return 1;
            if (from == global::Rhino.UnitSystem.CustomUnits || to == global::Rhino.UnitSystem.CustomUnits)
                throw new MergeException($"{Tag(i)} is in {from} and the base ({Tag(0)}) in {to}: custom units can't be converted (RhinoCommon doesn't give their scale for a file).");
            if (from == global::Rhino.UnitSystem.None || to == global::Rhino.UnitSystem.None)
            {
                Warn($"{Tag(i)} is in {from} and the base ({Tag(0)}) in {to}: without units on both sides it isn't scaled.");
                return 1;
            }
            double s = global::Rhino.RhinoMath.UnitScale(from, to);
            Warn($"{Tag(i)}: {from} → {to}, scaled ×{Num(s)} about the origin (geometry, block definitions, hatch patterns, dimension styles).");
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
        /// their path), each full path merged with an identical earlier layer or renamed when it differs.
        /// </summary>
        private Dictionary<int, int> AddLayers(int i, string? file, Dictionary<int, int> materials, Dictionary<int, int> linetypes, ref int idClashes)
        {
            var model = models[i];
            bool isBase = i == 0;
            var map = new Dictionary<int, int>();
            var byId = model.Layers.GroupBy(l => l.Id).ToDictionary(g => g.Key, g => g.First());
            var values = new TemplateValues(file, model.Name, i);
            string prefix = Prefix(i);
            var done = new HashSet<Guid>();
            int clashes = 0;
            var moved = new List<string>();
            void Visit(Layer l, int depth)
            {
                if (!done.Add(l.Id) || depth > 1000) return;
                Layer? parent = l.ParentLayerId != Guid.Empty && byId.TryGetValue(l.ParentLayerId, out var p) ? p : null;
                if (parent is not null) Visit(parent, depth + 1);
                string name = l.Name ?? "";
                int? parentIndex = parent is not null && map.TryGetValue(parent.Index, out int pi) ? pi : null;
                if (parent is null && prefix.Length > 0)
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
                    if (e.Color == l.Color && e.PlotColor == l.PlotColor && e.PlotWeight == l.PlotWeight && e.LinetypeIndex == linetype && e.RenderMaterialIndex == material)
                    {
                        map[l.Index] = existing;
                        if (layerOwner[existing] != i) mergedLayers++;
                        if (e.IsVisible != l.IsVisible || e.IsLocked != l.IsLocked || e.IsExpanded != l.IsExpanded)
                        {
                            layerState++;
                            stateLayers.Add(parentPath + name);
                        }
                        return;
                    }
                    string renamed = MergeNames.Rename(name, file, n => layerByPath.ContainsKey(parentPath + n));
                    Warn($"Layer '{parentPath + name}' in {Tag(i)} differs from an earlier model's (colour, linetype, material or print settings): renamed '{parentPath + renamed}', and its objects follow it.");
                    name = renamed;
                }
                Guid id = Own("layer", l.Id, i, ref clashes);
                if (id != l.Id) moved.Add($"'{PathIn(model, l)}' → '{parentPath + name}'");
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
            foreach (var l in model.Layers) Visit(l, 0);
            if (moved.Count > 0)
                Warn($"{Tag(i)}: {Describe.Plural(moved.Count, "layer")} {(moved.Count == 1 ? "has" : "have")} the id of an earlier model's layer at another path (one template, or a layer two parts share, such as the one their block definitions' members sit on): " +
                    $"a layer of {(moved.Count == 1 ? "its" : "their")} own with a new id ({string.Join(", ", moved.Take(Review.Names))}{(moved.Count > Review.Names ? $" and {Describe.Count(moved.Count - Review.Names)} more" : "")}). A diff against the original shows what moved to {(moved.Count == 1 ? "it" : "them")}; a tally matches by what the objects use.");
            idClashes += clashes - moved.Count;
            return map;
        }

        private static string PathIn(Model model, Layer l)
        {
            var byId = model.Layers.GroupBy(x => x.Id).ToDictionary(g => g.Key, g => g.First());
            var names = new List<string> { l.Name ?? "" };
            for (var p = l; p.ParentLayerId != Guid.Empty && byId.TryGetValue(p.ParentLayerId, out var parent) && names.Count < 100; p = parent) names.Insert(0, parent.Name ?? "");
            return string.Join("::", names);
        }

        /// <summary>A parent layer a prefix asks for under <paramref name="parent"/>: the one already there, or a new one with an id from its path.</summary>
        private int Chain(int? parent, string name)
        {
            string path = (parent is int p ? pathOfLayer[p] + "::" : "") + name;
            if (layerByPath.TryGetValue(path, out int existing)) return existing;
            var l = new Layer { Name = name, Id = NameUuid.From(Space, "layer-path", path), ParentLayerId = parent is int q ? layerAt[q].Id : Guid.Empty };
            l.Index = nextLayer++;
            ids.Add(l.Id);
            Register(l, path, -1);
            report.Add($"Layer '{path}' made by the prefix.");
            return l.Index;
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
            foreach (var blk in Ordered(model.Blocks))
            {
                var members = blk.Members.Select(e => remap.Entry(e, e.Id)).ToList();
                if (blockByName.TryGetValue(blk.Name, out var existing) && SameBlock(blk, members, existing))
                {
                    map[blk.Id] = existing.Id;
                    mergedTables++;
                    continue;
                }
                string name = blockByName.ContainsKey(blk.Name) ? Renamed("Block definition", blk.Name, file, blockByName.ContainsKey, i) : blk.Name;
                Guid id = blk.Id;
                if (blockSource.ContainsKey(id) || !ids.Add(id))
                {
                    id = FreshId("block", blk.Id, i);
                    ids.Add(id);
                    idClashes++;
                }
                bool same = i == 0 && name == blk.Name && id == blk.Id && members.Zip(blk.Members).All(z => ReferenceEquals(z.First, z.Second));
                var entry = same ? blk : blk with { Id = id, Name = name, Members = members };
                b.Blocks.Add(entry);
                blockByName[name] = entry;
                blockSource[id] = (i, entry);
                map[blk.Id] = id;
            }
            if (idClashes > 0) Warn($"{Tag(i)}: {Describe.Plural(idClashes, "block definition id")} {(idClashes == 1 ? "was" : "were")} taken by another model's definition: given new ids; {(idClashes == 1 ? "its" : "their")} instances follow.");
            return map;
        }

        /// <summary>
        /// Two definitions of one name are the same when their members serialise alike (geometry, with nested definitions
        /// through the merge's map, and attributes with layers and other tables through it, their own ids aside), and their
        /// description, URL, user text and link agree. Exact: when in doubt they differ, and the later one is renamed.
        /// </summary>
        private static bool SameBlock(BlockEntry blk, List<ObjectEntry> members, BlockEntry existing)
        {
            if (blk.Description != existing.Description || blk.Url != existing.Url || blk.UrlDescription != existing.UrlDescription
                || blk.SourceArchive != existing.SourceArchive || !blk.UserText.SequenceEqual(existing.UserText) || members.Count != existing.Members.Count)
                return false;
            static string Key(ObjectEntry e) =>
                Convert.ToHexString(ModelFingerprint.Normalised(e.Shared)) + "|" + Convert.ToHexString(ModelFingerprint.Normalised(ModelFingerprint.Anonymous(e.SharedAttributes)));
            return members.Select(Key).Order(StringComparer.Ordinal).SequenceEqual(existing.Members.Select(Key).Order(StringComparer.Ordinal), StringComparer.Ordinal);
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

        private static bool Same(global::Rhino.Runtime.CommonObject a, global::Rhino.Runtime.CommonObject c) => ModelFingerprint.Same(a, c);

        private static T Aligned<T>(T component) where T : ModelComponent
        {
            component.Id = Guid.Empty;
            if (component is not HatchPattern) component.Index = 0;
            return component;
        }
    }

    /// <summary>
    /// One model's objects and block members into the merged tables: attributes renumbered (layer, material, linetype,
    /// groups), geometry scaled into the base's units, instances pointed at the merged definitions, hatches at the merged
    /// patterns, annotations at the merged dimension styles. An entry nothing changes is shared.
    /// </summary>
    private sealed class Remapper(double scale, Transform x, Dictionary<int, int> layers, Dictionary<int, int> materials, Dictionary<int, int> linetypes,
        Dictionary<int, int> groups, Dictionary<int, int> hatches, Dictionary<Guid, Guid> styles, bool isBase)
    {
        public Dictionary<Guid, Guid> Blocks { get; set; } = [];

        public ObjectEntry Entry(ObjectEntry o, Guid id)
        {
            var a = Attributes(o.SharedAttributes, id);
            var g = Geometry(o.Shared);
            if (ReferenceEquals(a, o.SharedAttributes) && ReferenceEquals(g, o.Shared) && id == o.Id) return o;
            return new ObjectEntry(id, ReferenceEquals(g, o.Shared) ? g.Duplicate() : g, ReferenceEquals(a, o.SharedAttributes) ? a.Duplicate() : a, owned: true);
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

        private GeometryBase Geometry(GeometryBase g)
        {
            switch (g)
            {
                case InstanceReferenceGeometry r:
                {
                    var def = Blocks.TryGetValue(r.ParentIdefId, out var d) ? d : r.ParentIdefId;
                    // A placement scaled into the base's units: the definition is scaled already, so S·T·S⁻¹, never twice.
                    var t = scale == 1 ? r.Xform : x * r.Xform * Transform.Scale(Point3d.Origin, 1 / scale);
                    if (def == r.ParentIdefId && scale == 1) return g;
                    var made = new InstanceReferenceGeometry(def, t);
                    var strings = r.GetUserStrings();
                    foreach (string? k in strings.AllKeys) if (k is not null) made.SetUserString(k, strings[k]);
                    return made;
                }
                case AnnotationBase ann:
                {
                    bool restyle = styles.TryGetValue(ann.DimensionStyleId, out var style) && style != ann.DimensionStyleId;
                    if (scale == 1 && !restyle) return g;
                    var c = (AnnotationBase)ann.Duplicate();
                    if (restyle) c.DimensionStyleId = style;
                    if (scale != 1)
                    {
                        bool overridden = ann.IsPropertyOverridden(DimensionStyle.Field.TextHeight);
                        double height = ann.TextHeight;
                        c.Transform(x);
                        if (overridden) c.TextHeight = height * scale;
                    }
                    return c;
                }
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
                default:
                    if (scale == 1) return g;
                    var copy = g.Duplicate();
                    copy.Transform(x);
                    return copy;
            }
        }

        public bool IsBase => isBase;
    }
}
