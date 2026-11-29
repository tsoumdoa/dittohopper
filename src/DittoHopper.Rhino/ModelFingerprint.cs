using DittoHopper.Core;
using Rhino.DocObjects;
using Rhino.FileIO;
using Rhino.Geometry;

namespace DittoHopper.Rhino;

/// <summary>Derives a <see cref="Model"/>'s snapshot for the diff core, sharing each entry's cached records.</summary>
internal static class ModelSnapshots
{
    public static RhinoSnapshot Of(Model m)
    {
        var src = new ModelSource
        {
            Label = m.Label,
            Units = m.Settings.Units,
            Tolerance = m.Settings.AbsoluteTolerance,
            AngleTolerance = m.Settings.AngleTolerance,
            CurrentLayer = m.Settings.CurrentLayer,
        };
        src.Layers.AddRange(m.Layers);
        src.Materials.AddRange(m.Materials);
        src.Linetypes.AddRange(m.Linetypes);
        src.Groups.AddRange(m.Groups);
        foreach (var p in m.HatchPatterns) src.HatchPatterns[p.Index] = GeometryHasher.PatternKey(p);
        foreach (var d in m.DimStyles) src.DimStyles[d.Id] = d.Name ?? "";
        foreach (var b in m.Blocks)
            src.Blocks.Add(new SourceBlock(b.Id, b.Name, b.Linked, [.. b.Members.Select(e => new SourceObject(e.Id, e.Shared, e.SharedAttributes, e))]));
        foreach (var o in m.Objects) src.Objects.Add(new SourceObject(o.Id, o.Shared, o.SharedAttributes, o));
        src.Skipped.AddRange(m.Skipped);
        var snapshot = SnapshotReader.ReadShared(src);
        if (m.LiveSource is { } live)
        {
            snapshot.DocumentSerialNumber = live.Document;
            snapshot.DocumentVersion = live.ChangeCount;
        }
        return snapshot;
    }
}

/// <summary>
/// Write Model's exact content fingerprint of a <see cref="Model"/> (Core's <see cref="Core.Fingerprint"/>): a file is
/// skipped only when the file on disk has the same one. "When in doubt, it differs": skipping a real change loses data,
/// while a needless rewrite only costs a write.
/// <para>
/// It is the full persisted form of the file the writer would build (<see cref="ModelWriter.Build"/>), not a choice of
/// fields: every object's geometry and attributes, and every layer, material, linetype, dimension style, group, hatch
/// pattern and block definition (with its members), each as opennurbs serialises it (<c>ToJSON</c>, user data included,
/// no render or analysis meshes); and the file's settings (render settings included), notes, earth anchor, named
/// construction planes, document user text, preview image and lights. Building first means the fingerprint sees exactly
/// what a write puts on disk (renumbered tables, text as the writer writes it), so a Model and the file it was written to
/// fingerprint alike.
/// </para>
/// <para>
/// Normalised, each proven volatile on a write/read round trip and carrying no user content (tests show each):
/// <list type="bullet">
/// <item>user data copy counts and chunk CRCs (<see cref="ArchiveNormaliser"/>);</item>
/// <item>derived values a write computes and caches (bounding boxes, whether a Brep is solid): settled before serialising;</item>
/// <item>block definition member ids, which <c>AllInstanceDefinitions.Add</c> reassigns on every write: zeroed in the
/// definition and its members.</item>
/// </list>
/// Views and named views aren't included: RhinoCommon's file reader doesn't list them, so Write Model marks them as not
/// checked.
/// </para>
/// </summary>
public static class ModelFingerprint
{
    public const string Objects = "object";

    private static readonly SerializationOptions Options = new() { WriteUserData = true, WriteRenderMeshes = false, WriteAnalysisMeshes = false };

    /// <summary>The fingerprint of the file a write of <paramref name="m"/> builds, and what that build couldn't carry.</summary>
    internal static (Fingerprint Fingerprint, IReadOnlyList<string> Losses) Of(Model m)
    {
        var losses = new List<string>(m.Carried.Lost);
        byte[] bytes;
        using (var built = ModelWriter.Build(m, losses)) bytes = CarriedTables.Bytes(built, ModelWriter.Options(8));
        // What a write persists, read back as any reader would read the file: a table entry in a file being built can't
        // always be read (a block definition whose id was set is looked up by its old one).
        using var file = File3dm.FromByteArray(bytes) ?? throw new InvalidDataException("The built model could not be read back.");
        return (Of(file), losses);
    }

    /// <summary>The fingerprint of a file as read (from disk, or from bytes).</summary>
    public static Fingerprint Of(File3dm f)
    {
        var fp = new Fingerprint();
        fp.Add("settings", "settings", Properties(new ExactHash("settings"), f.Settings).Finish());
        if (f.Settings.RenderSettings is { } rs) fp.Add("settings", "render", Json(rs, "render"));
        fp.Add("settings", "notes", Properties(new ExactHash("notes"), f.Notes).Finish());
        fp.Add("settings", "earth", Properties(new ExactHash("earth"), f.EarthAnchorPoint).Finish());
        fp.Add("settings", "preview", Preview(f.GetPreviewImage()));
        int cplane = 0;
        foreach (var c in f.AllNamedConstructionPlanes) fp.Add("cplane", $"{cplane++}", Properties(new ExactHash("cplane"), c).Finish());
        for (int i = 0; i < f.Strings.Count; i++)
            if (f.Strings.GetKey(i) is { } key) fp.Add("text", key, new ExactHash("text").Add(f.Strings.GetValue(i)).Finish());
        foreach (var x in f.AllLayers) fp.Add("layer", x.Id.ToString(), Json(x, "layer"));
        foreach (var x in f.AllMaterials) fp.Add("material", x.Id.ToString(), Json(x, "material"));
        foreach (var x in f.AllLinetypes) fp.Add("linetype", x.Id.ToString(), Json(x, "linetype"));
        foreach (var x in f.AllDimStyles) if (!x.IsDeleted) fp.Add("dimstyle", x.Id.ToString(), Json(x, "dimstyle"));
        foreach (var x in f.AllGroups) fp.Add("group", x.Id.ToString(), Json(x, "group"));
        foreach (var x in f.AllHatchPatterns) fp.Add("hatch-pattern", x.Id.ToString(), Json(x, "hatch-pattern"));

        var members = new Dictionary<Guid, File3dmObject>();
        foreach (var o in f.Objects)
        {
            if (o.Attributes.IsInstanceDefinitionObject) members[o.Id] = o;
            else fp.Add(Objects, o.Id.ToString(), Entry(o.Geometry, o.Attributes, []));
        }
        foreach (var d in f.AllInstanceDefinitions)
        {
            // Member ids are reassigned by every write (AllInstanceDefinitions.Add): they don't count; the members do.
            var ids = d.GetObjectIds();
            var h = new ExactHash("block").Add(Normalised(d, ids));
            foreach (var member in ids.Where(members.ContainsKey).Select(id => Entry(members[id].Geometry, members[id].Attributes, ids)).Order())
                h.Add(member);
            fp.Add("block", d.Id.ToString(), h.Finish());
        }
        return fp;
    }

    private static UInt128 Entry(GeometryBase g, ObjectAttributes a, IReadOnlyCollection<Guid> volatileIds)
    {
        Settle(g);
        return new ExactHash("entry").Add(g.GetType().Name).Add(Normalised(g, volatileIds)).Add(Normalised(a, volatileIds)).Finish();
    }

    private static UInt128 Json(global::Rhino.Runtime.CommonObject o, string tag) => new ExactHash(tag).Add(Normalised(o, [])).Finish();

    /// <summary>An object's opennurbs serialization, normalised (<see cref="ArchiveNormaliser"/>), with volatile ids zeroed.</summary>
    internal static byte[] Normalised(global::Rhino.Runtime.CommonObject o, IReadOnlyCollection<Guid> volatileIds)
    {
        var bytes = ArchiveNormaliser.Normalise(Data(o.ToJSON(Options)));
        return volatileIds.Count == 0 ? bytes : ArchiveNormaliser.ZeroIds(bytes, volatileIds);
    }

    /// <summary>The serialised bytes of a <c>ToJSON</c> result (the opennurbs build number beside them is left out).</summary>
    internal static byte[] Data(string json)
    {
        int at = json.IndexOf("\"data\":\"", StringComparison.Ordinal);
        if (at < 0) return System.Text.Encoding.UTF8.GetBytes(json);
        at += 8;
        int end = json.IndexOf('"', at);
        return Convert.FromBase64String(json[at..end]);
    }

    /// <summary>
    /// The two Models' fingerprints differ only in SubD objects (present in both), whose serialization holds a runtime
    /// serial that changes with every write and read: the one difference the normalising can't remove, so such a file is
    /// rewritten every time. False when anything else differs.
    /// </summary>
    public static bool OnlySubD(Model a, Model b)
    {
        string[] sections = ["settings", "cplane", "text", "layer", "material", "linetype", "dimstyle", "group", "hatch-pattern", "block"];
        if (sections.Any(s => Fingerprint.Differing(a.Fingerprint, b.Fingerprint, s).Count > 0)) return false;
        var subd = a.Objects.Where(o => o.Shared is SubD).Select(o => o.Id.ToString()).ToHashSet();
        subd.IntersectWith(b.Objects.Where(o => o.Shared is SubD).Select(o => o.Id.ToString()));
        var differing = Fingerprint.Differing(a.Fingerprint, b.Fingerprint, Objects);
        return differing.Count > 0 && differing.All(subd.Contains);
    }

    /// <summary>Two objects serialise alike (normalised): used to check that render settings copied whole.</summary>
    internal static bool Same(global::Rhino.Runtime.CommonObject a, global::Rhino.Runtime.CommonObject b) =>
        Normalised(a, []).AsSpan().SequenceEqual(Normalised(b, []));

    /// <summary>
    /// Geometry caches some derived values (bounding boxes, whether a Brep is solid) the first time they are asked for,
    /// and serializes them; writing a file asks for them. Settle them first, so geometry as read, as written and as read
    /// back prints alike. The values are derived, so this changes nothing the geometry means.
    /// </summary>
    internal static void Settle(GeometryBase g)
    {
        g.GetBoundingBox(false);
        g.GetBoundingBox(true);
        if (g is Brep b)
        {
            _ = b.IsSolid;
            foreach (var f in b.Faces) f.GetBoundingBox(false);
            foreach (var e in b.Edges) e.GetBoundingBox(false);
        }
    }

    /// <summary>
    /// Every public readable property of a settings object that has no serialization of its own (settings, notes, earth
    /// anchor, construction planes): all of them, in name order, values exact; nested structs (points, planes) by their own
    /// properties. Not a selection: a property added by a later RhinoCommon is included too.
    /// </summary>
    private static ExactHash Properties(ExactHash h, object? o, int depth = 0)
    {
        if (o is null) return h.Add((string?)null);
        foreach (var p in o.GetType().GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance).OrderBy(p => p.Name, StringComparer.Ordinal))
        {
            if (p.GetIndexParameters().Length > 0 || !p.CanRead) continue;
            object? v;
            try { v = p.GetValue(o); }
            catch (System.Reflection.TargetInvocationException) { continue; }
            h.Add(p.Name);
            switch (v)
            {
                case null: h.Add((string?)null); break;
                case double d: h.Add(d); break;
                case float d: h.Add(d); break;
                case bool b: h.Add(b); break;
                case string s: h.Add(s); break;
                case Guid g: h.Add(g); break;
                case Enum e: h.Add(Convert.ToInt64(e, System.Globalization.CultureInfo.InvariantCulture)); break;
                case System.Drawing.Color c: h.Add((long)c.ToArgb()); break;
                case global::Rhino.Runtime.CommonObject co: h.Add(Normalised(co, [])); break;
                case IConvertible c when v.GetType().IsPrimitive: h.Add(Convert.ToInt64(c, System.Globalization.CultureInfo.InvariantCulture)); break;
                default:
                    if (v.GetType().IsValueType && depth < 3) Properties(h, v, depth + 1);
                    else h.Add(v.GetType().FullName); // a reference type without a serialization: its kind only
                    break;
            }
        }
        return h;
    }

    private static UInt128 Preview(System.Drawing.Bitmap? image)
    {
        var h = new ExactHash("preview");
        if (image is null) return h.Add((string?)null).Finish();
        h.Add((long)image.Width).Add((long)image.Height);
        for (int y = 0; y < image.Height; y++)
            for (int x = 0; x < image.Width; x++) h.Add((long)image.GetPixel(x, y).ToArgb());
        return h.Finish();
    }
}
