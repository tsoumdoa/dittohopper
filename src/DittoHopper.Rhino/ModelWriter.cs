using DittoHopper.Core;
using Rhino.DocObjects;
using Rhino.FileIO;
using Rhino.Geometry;
using RhinoDoc = Rhino.RhinoDoc;

namespace DittoHopper.Rhino;

/// <summary>
/// Builds a fresh <c>File3dm</c> from a <see cref="Model"/> and serialises it. A file that was read is never changed in
/// place and written back. Table entries keep their ids (block definitions included); table indices are renumbered as
/// the new file numbers them, and every reference follows. Render and analysis meshes are never written: Rhino rebuilds
/// them. A written file carries no author (its revision history isn't written) and no local path: the bytes are made in
/// memory (<see cref="Bytes"/>), never by Rhino writing to the staging path.
/// </summary>
public static class ModelWriter
{
    /// <summary>The .3dm versions Write Model writes: 8 (the default) and 7. Older ones can't hold SubD and other data.</summary>
    public static readonly IReadOnlyList<int> Versions = [8, 7];

    /// <summary>The write options: the version, user data, and no render or analysis meshes.</summary>
    public static File3dmWriteOptions Options(int version)
    {
        var o = new File3dmWriteOptions { Version = version, SaveUserData = true };
        o.EnableRenderMeshes(ObjectType.AnyObject, false);
        o.EnableAnalysisMeshes(ObjectType.AnyObject, false);
        return o;
    }

    /// <summary>The bytes a write of <paramref name="m"/> puts on disk.</summary>
    public static byte[] Bytes(Model m, int version)
    {
        if (!Versions.Contains(version)) throw new ArgumentOutOfRangeException(nameof(version), $"Version must be 8 or 7, not {version}.");
        using var file = Build(m, []);
        return CarriedTables.Bytes(file, Options(version));
    }

    /// <summary>Writes <paramref name="m"/> to <paramref name="path"/> directly (no temp file, no checks): for tests.</summary>
    public static void Write(Model m, string path, int version) => File.WriteAllBytes(path, Bytes(m, version));

    /// <summary>
    /// The file a write of <paramref name="m"/> puts on disk, in memory; the caller disposes it. Everything the Model holds
    /// that this file can't hold is added to <paramref name="losses"/>, never dropped silently. <paramref name="written"/>,
    /// when given, receives what each object was meant to be written as (by id: its geometry and its renumbered
    /// attributes), for <see cref="ModelFingerprint"/> to check the file against.
    /// </summary>
    public static File3dm Build(Model m, List<string> losses, IDictionary<Guid, (GeometryBase Geometry, ObjectAttributes Attributes)>? written = null)
    {
        var f = new File3dm();
        try
        {
            var s = m.Settings;
            f.Settings.ModelUnitSystem = s.Units;
            f.Settings.ModelAbsoluteTolerance = s.AbsoluteTolerance;
            f.Settings.ModelAngleToleranceRadians = s.AngleTolerance;
            f.Settings.ModelRelativeTolerance = s.RelativeTolerance;

            // Hatch patterns by the Model's index for each (a pattern from a file reports -1), to their place in this file.
            int before = f.AllHatchPatterns.Count();
            foreach (var p in m.HatchPatterns) f.AllHatchPatterns.Add(p);
            if (f.AllHatchPatterns.Count() != before + m.HatchPatterns.Count) throw new InvalidDataException("A hatch pattern could not be added.");
            var patterns = new IndexMap(m.HatchPatternIndices.Select((old, k) => (old, k)).GroupBy(x => x.old).ToDictionary(g => g.Key, g => before + g.First().k));
            var linetypes = Add(f.AllLinetypes, m.Linetypes);
            var materials = Add(f.AllMaterials, m.Materials);
            Add(f.AllDimStyles, m.DimStyles);
            var layers = Add(f.AllLayers, m.Layers);
            var groups = Add(f.AllGroups, m.Groups);
            if (!linetypes.Identity || !materials.Identity)
                foreach (var l in m.Layers)
                    if (f.AllLayers.FindIndex(layers[l.Index]) is { } added)
                    {
                        added.LinetypeIndex = linetypes[l.LinetypeIndex];
                        added.RenderMaterialIndex = materials[l.RenderMaterialIndex];
                    }
            var remap = new Remap(layers, materials, linetypes, groups, patterns);
            // The current layer is the Model's (the carried settings have no layers to name it).
            // (CurrentLayerId is in the Rhino 8 this runs in, not in the RhinoCommon 8.20 it builds against.)
            if (s.CurrentLayer is Guid current && f.AllLayers.Any(l => l.Id == current))
                ModelFingerprint.SetCurrentLayer(f.Settings, current);

            foreach (var b in Ordered(m.Blocks))
            {
                if (b.Linked)
                {
                    losses.Add($"linked block definition '{b.Name}' is written as a link to {b.SourceArchive}; its content isn't compared");
                    if (f.AllInstanceDefinitions.AddLinked(b.SourceArchive, b.Name, b.Description) < 0)
                        throw new InvalidDataException($"Block definition '{b.Name}' could not be added.");
                }
                else if (f.AllInstanceDefinitions.Add(b.Name, b.Description, b.Url, b.UrlDescription, Point3d.Origin,
                    b.Members.Select(e => remap.Geometry(e.Shared)), b.Members.Select(e => remap.Attributes(e.SharedAttributes, null))) < 0)
                    throw new InvalidDataException($"Block definition '{b.Name}' could not be added.");
                if (f.AllInstanceDefinitions.FindName(b.Name) is not { } d) continue;
                // The definition's own user text, and its members' geometry user text (which adding some kinds drops), at every
                // nesting level: each definition is an entry of its own. Set before the id: a definition whose id was set
                // can't be read in this file any more.
                foreach (var (key, value) in b.UserText) d.SetUserString(key, value);
                // Its user dictionary too (round 2, item 4): a file keeps it. What else a definition holds that this can't carry
                // (another plug-in's user data, its units) the audit lists.
                if (b.Definition?.UserDictionary is { Count: > 0 } dictionary) d.UserDictionary.ReplaceContentsWith(dictionary);
                if (!b.Linked && d.GetObjectIds() is { } members && members.Length == b.Members.Count)
                    for (int i = 0; i < members.Length; i++)
                    {
                        CopyUserText(f, members[i], b.Members[i].Shared);
                        if (written is not null) written[members[i]] = (remap.Geometry(b.Members[i].Shared), remap.Attributes(b.Members[i].SharedAttributes, null));
                    }
                // A definition keeps its id, so instances (and nested definitions) still point to it.
                if (d.Id != b.Id) d.Id = b.Id;
            }

            // Lights come from the carried tables, with their ids and attributes: only those the Model still holds, each on
            // its layer as the Model has it, renumbered.
            var lights = m.Objects.Where(o => o.Shared is Light).ToDictionary(o => o.Id, o => o.SharedAttributes.LayerIndex);
            m.Carried.WriteTo(f, id => lights.TryGetValue(id, out int layer) ? Math.Max(0, layers[layer]) : null, losses, written);
            int uncarried = lights.Keys.Count(id => !m.Carried.Lights.Contains(id));
            if (uncarried > 0 && !m.Carried.Lost.Any(l => l.Contains("light")))
                losses.Add($"{Describe.Plural(uncarried, "light")} can't be written (RhinoCommon writes lights only from a file they were read from): left out");

            int text = 0;
            var unwritten = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var o in m.Objects)
            {
                if (o.Shared is Light) continue;
                var a = remap.Attributes(o.SharedAttributes, o.Id);
                var g = remap.Geometry(o.Shared);
                bool ok = true;
                try
                {
                    Guid added = Guid.Empty;
                    switch (g)
                    {
                        case TextEntity t:
                            // RhinoCommon's File3dm can't add a TextEntity: plain text with its plane, height, font, bold, italic
                            // and justification is what it can write.
                            text++;
                            // The font's name is its quartet name ("Arial"); FaceName is the face within it ("Regular"). v3a
                            // passed FaceName, so AddText made a style for a font called "Regular", which the clean-up below
                            // deleted, and the text came back at the default height, unlisted (found in v3b; the audit now
                            // compares text's words, height, plane and style). With the font's name, AddText uses the
                            // Model's own style for it, and the height asked for stays.
                            string font = t.Font?.QuartetName is { Length: > 0 } q ? q : t.Font?.FamilyName is { Length: > 0 } fam ? fam : "Arial";
                            added = f.Objects.AddText(t.PlainText, t.Plane, t.TextHeight, font, t.Font?.Bold ?? false, t.Font?.Italic ?? false, t.Justification, a);
                            break;
                        case LinearDimension d:
                            added = f.Objects.AddLinearDimension(d, a);
                            break;
                        case AngularDimension d:
                            added = f.Objects.AddAngularDimension(d, a);
                            break;
                        case RadialDimension d:
                            added = f.Objects.AddRadialDimension(d, a);
                            break;
                        case OrdinateDimension d:
                            added = f.Objects.AddOrdinateDimension(d, a);
                            break;
                        default:
                            added = f.Objects.Add(g, a);
                            ok = added == o.Id;
                            break;
                    }
                    // Some of these paths (a point's, text's) drop the geometry's user text: set it on what was added.
                    if (added != Guid.Empty) CopyUserText(f, added, g);
                    if (ok && added != Guid.Empty && written is not null) written[o.Id] = (g, a);
                }
                catch (NotSupportedException)
                {
                    ok = false;
                }
                if (!ok) unwritten[g.GetType().Name] = unwritten.GetValueOrDefault(g.GetType().Name) + 1;
            }
            if (text > 0) losses.Add($"{Describe.Plural(text, "text object")} {(text == 1 ? "is" : "are")} written as plain text: formatting beyond font, bold and italic isn't carried");
            foreach (var (kind, n) in unwritten.OrderBy(k => k.Key))
                losses.Add($"{Describe.Plural(n, kind + " object")} can't be written by RhinoCommon's file writer and {(n == 1 ? "is" : "are")} left out");
            // Adding plain text can add a dimension style (named after the font) that the Model doesn't have: drop it, so
            // the file holds the Model's tables only. Such text falls back to the default style.
            var styles = m.DimStyles.Select(d => d.Id).ToHashSet();
            foreach (var extra in f.AllDimStyles.Where(d => !styles.Contains(d.Id)).ToList()) f.AllDimStyles.Delete(extra);
            foreach (var (key, value) in m.DocumentText)
            {
                int slash = key.IndexOf('\\');
                if (slash > 0) f.Strings.SetString(key[..slash], key[(slash + 1)..], value);
                else f.Strings.SetString(key, value);
            }
            return f;
        }
        catch
        {
            f.Dispose();
            throw;
        }
    }

    /// <summary>Test switch: off, the writer doesn't set geometry user text the file's add drops (so the audit must list it).</summary>
    internal static bool CarryUserText = true;

    /// <summary>Sets <paramref name="source"/>'s geometry user text on the object <paramref name="id"/> of a file being built.</summary>
    private static void CopyUserText(File3dm f, Guid id, GeometryBase source)
    {
        if (!CarryUserText || source.UserStringCount == 0 || f.Objects.FindId(id)?.Geometry is not { } added) return;
        var strings = source.GetUserStrings();
        foreach (string? key in strings.AllKeys)
            if (key is not null && added.GetUserString(key) != strings[key]) added.SetUserString(key, strings[key]);
    }

    /// <summary>Old index → new index for one table; <see cref="Identity"/> when nothing moved.</summary>
    private sealed class IndexMap(Dictionary<int, int> map)
    {
        public bool Identity { get; } = map.All(kv => kv.Key == kv.Value);
        public bool Has(int old) => map.ContainsKey(old);
        public int this[int old] => map.TryGetValue(old, out int i) ? i : (Identity ? old : -1);
    }

    private static IndexMap Add<T>(File3dmCommonComponentTable<T> table, IEnumerable<T> items) where T : ModelComponent
    {
        var olds = new List<(int Index, Guid Id)>();
        foreach (var item in items)
        {
            table.Add(item);
            olds.Add((item.Index, item.Id));
        }
        var now = new Dictionary<Guid, int>();
        foreach (var item in table) now.TryAdd(item.Id, item.Index);
        return new IndexMap(olds.Where(o => now.ContainsKey(o.Id)).GroupBy(o => o.Index).ToDictionary(g => g.Key, g => now[g.First().Id]));
    }

    /// <summary>Attributes and geometry renumbered into the new file's tables; the entry's own when nothing moved.</summary>
    private sealed class Remap(IndexMap layers, IndexMap materials, IndexMap linetypes, IndexMap groups, IndexMap patterns)
    {
        private readonly bool identity = layers.Identity && materials.Identity && linetypes.Identity && groups.Identity;

        public ObjectAttributes Attributes(ObjectAttributes a, Guid? id)
        {
            if (identity && (id is null || a.ObjectId == id)) return a;
            var copy = a.Duplicate();
            if (id is Guid set) copy.ObjectId = set;
            if (identity) return copy;
            copy.LayerIndex = Math.Max(0, layers[a.LayerIndex]);
            if (a.MaterialIndex >= 0) copy.MaterialIndex = materials[a.MaterialIndex];
            if (a.LinetypeIndex >= 0) copy.LinetypeIndex = linetypes[a.LinetypeIndex];
            var list = a.GetGroupList() ?? [];
            if (list.Length > 0)
            {
                copy.RemoveFromAllGroups();
                foreach (int g in list) if (groups[g] is int n and >= 0) copy.AddToGroup(n);
            }
            return copy;
        }

        /// <summary>A hatch on a table pattern follows it; a built-in pattern (not in the table) keeps its own index.</summary>
        public GeometryBase Geometry(GeometryBase g)
        {
            if (g is not Hatch h || patterns.Identity || !patterns.Has(h.PatternIndex)) return g;
            var copy = (Hatch)h.Duplicate();
            copy.PatternIndex = patterns[h.PatternIndex];
            return copy;
        }
    }

    /// <summary>Block definitions with every nested definition before the definitions that use it.</summary>
    private static List<BlockEntry> Ordered(IReadOnlyList<BlockEntry> blocks)
    {
        var byId = blocks.GroupBy(b => b.Id).ToDictionary(g => g.Key, g => g.First());
        var order = new List<BlockEntry>();
        var state = new Dictionary<Guid, bool>(); // false: visiting; true: done
        void Visit(BlockEntry b)
        {
            if (state.TryGetValue(b.Id, out _)) return; // done, or a cycle: write it where it stands
            state[b.Id] = false;
            foreach (var m in b.Members)
                if (m.Shared is InstanceReferenceGeometry i && byId.TryGetValue(i.ParentIdefId, out var nested)) Visit(nested);
            state[b.Id] = true;
            order.Add(b);
        }
        foreach (var b in blocks) Visit(b);
        return order;
    }
}
