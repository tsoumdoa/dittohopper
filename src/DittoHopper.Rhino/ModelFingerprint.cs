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
            src.Blocks.Add(new SourceBlock(b.Id, b.Name, b.Linked, [.. b.Members.Select(e => new SourceObject(e.Id, e.Geometry, e.Attributes, e))]));
        foreach (var o in m.Objects) src.Objects.Add(new SourceObject(o.Id, o.Geometry, o.Attributes, o));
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
/// The exact content fingerprint of a <see cref="Model"/> (Core's <see cref="Core.Fingerprint"/>): Write Model skips a file
/// whose fingerprint equals the Model's. It covers, unsnapped and in a fixed order:
/// <list type="bullet">
/// <item>units and tolerances;</item>
/// <item>every layer, material, linetype, dimension style, group, hatch pattern and block definition (by id, with its
/// content; table references by id, never by index, since a written file renumbers them);</item>
/// <item>every object: its geometry as opennurbs serializes it (no render or analysis meshes), and its attributes (name,
/// layer, colour, material, linetype, print colour and width and their sources, display order, visibility, mode, space,
/// decoration, wire density, shadows, groups, user text, URL);</item>
/// <item>document user text, and the carried tables (<see cref="CarriedTables"/>).</item>
/// </list>
/// What doesn't survive a write is left out, and the round-trip tests prove the rest survives: a SubD's serialization
/// (its control net is used instead), a text's formatting (written as plain text: its plain text, plane, height, font
/// and justification are used), a block definition's member ids (its members by content instead), and a hatch's pattern
/// index (its pattern by content instead).
/// </summary>
public static class ModelFingerprint
{
    public const string Objects = "object", Layers = "layer", Blocks = "block";

    private static readonly SerializationOptions Options = new() { WriteUserData = true, WriteRenderMeshes = false, WriteAnalysisMeshes = false };

    public static Fingerprint Of(Model m)
    {
        var fp = new Fingerprint();
        var s = m.Settings;
        fp.Add("settings", "units", new ExactHash("units").Add((long)s.Units).Add(s.AbsoluteTolerance).Add(s.AngleTolerance).Add(s.RelativeTolerance).Finish());
        var maps = new Maps(m);
        foreach (var l in m.Layers)
            fp.Add(Layers, l.Id.ToString(), new ExactHash("layer").Add(l.Name ?? "").Add(l.ParentLayerId).Add((long)l.Color.ToArgb())
                .Add(maps.Linetype(l.LinetypeIndex)).Add(maps.Material(l.RenderMaterialIndex)).Add((long)l.PlotColor.ToArgb()).Add(l.PlotWeight)
                .Add(l.IsVisible).Add(l.IsLocked).Finish());
        foreach (var mat in m.Materials) fp.Add("material", mat.Id.ToString(), Material(mat));
        foreach (var lt in m.Linetypes) fp.Add("linetype", lt.Id.ToString(), Linetype(lt));
        foreach (var d in m.DimStyles) fp.Add("dimstyle", d.Id.ToString(), DimStyle(d));
        foreach (var g in m.Groups) fp.Add("group", g.Id.ToString(), new ExactHash("group").Add(g.Name ?? "").Finish());
        foreach (var p in m.HatchPatterns) fp.Add("hatch-pattern", p.Id.ToString(), new ExactHash("hatch-pattern").Add(GeometryHasher.PatternKey(p)).Finish());
        foreach (var b in m.Blocks)
        {
            var h = new ExactHash("block").Add(b.Name).Add(b.Description).Add(b.Url).Add(b.UrlDescription).Add(b.SourceArchive);
            foreach (var member in b.Members.Select(e => Entry(e, maps)).Order()) h.Add(member);
            fp.Add(Blocks, b.Id.ToString(), h.Finish());
        }
        foreach (var o in m.Objects) fp.Add(Objects, o.Id.ToString(), Entry(o, maps));
        foreach (var (k, v) in m.DocumentText) fp.Add("text", k, new ExactHash("text").Add(v).Finish());
        foreach (var (k, h) in m.Carried.Prints) fp.Add("carried", k, h);
        return fp;
    }

    /// <summary>Table indices to what a file keeps when it renumbers them: ids, and a hatch pattern's content.</summary>
    private sealed class Maps(Model m)
    {
        private readonly Dictionary<int, Guid> layers = Ids(m.Layers), materials = Ids(m.Materials), linetypes = Ids(m.Linetypes), groups = Ids(m.Groups);
        private readonly Dictionary<int, string> patterns = m.HatchPatterns.GroupBy(p => p.Index).ToDictionary(g => g.Key, g => GeometryHasher.PatternKey(g.First()));

        private static Dictionary<int, Guid> Ids(IEnumerable<ModelComponent> items) => items.GroupBy(i => i.Index).ToDictionary(g => g.Key, g => g.First().Id);

        public Guid Layer(int i) => layers.GetValueOrDefault(i);
        public Guid Material(int i) => materials.GetValueOrDefault(i);
        public Guid Linetype(int i) => linetypes.GetValueOrDefault(i);
        public Guid Group(int i) => groups.GetValueOrDefault(i);
        public string? Pattern(int i) => patterns.GetValueOrDefault(i);
    }

    private static UInt128 Entry(ObjectEntry e, Maps maps)
    {
        var h = new ExactHash("entry").Add(e.GeometryPrint);
        if (e.Geometry is Hatch hatch) h.Add(maps.Pattern(hatch.PatternIndex));
        var a = e.Attributes;
        h.Add(a.Name).Add(maps.Layer(a.LayerIndex))
            .Add((long)a.ColorSource).Add((long)a.ObjectColor.ToArgb())
            .Add((long)a.MaterialSource).Add(maps.Material(a.MaterialIndex))
            .Add((long)a.LinetypeSource).Add(maps.Linetype(a.LinetypeIndex))
            .Add((long)a.PlotColorSource).Add((long)a.PlotColor.ToArgb())
            .Add((long)a.PlotWeightSource).Add(a.PlotWeight)
            .Add((long)a.DisplayOrder).Add(a.Visible).Add((long)a.Mode).Add((long)a.Space).Add(a.ViewportId)
            .Add((long)a.ObjectDecoration).Add((long)a.WireDensity).Add(a.CastsShadows).Add(a.ReceivesShadows).Add(a.Url);
        foreach (var g in (a.GetGroupList() ?? []).Select(maps.Group).Order()) h.Add(g);
        var text = a.GetUserStrings();
        foreach (string? key in (text?.AllKeys ?? []).OfType<string>().Order(StringComparer.Ordinal)) h.Add(key).Add(text![key]);
        return h.Finish();
    }

    /// <summary>The exact fingerprint of one geometry: see the class remarks for what replaces the serialization where it doesn't survive a write.</summary>
    internal static UInt128 Geometry(GeometryBase g)
    {
        switch (g)
        {
            case SubD subd:
                return SubD(subd);
            case TextEntity t:
                return Plane(new ExactHash("text").Add(t.PlainText).Add(t.TextHeight).Add(t.Font?.FaceName).Add((long)t.Justification), t.Plane).Finish();
            case Hatch hatch:
                using (var copy = (Hatch)hatch.Duplicate())
                {
                    copy.PatternIndex = 0;
                    Settle(copy);
                    return new ExactHash("hatch").Add(copy.ToJSON(Options)).Finish();
                }
            default:
                Settle(g);
                return new ExactHash(g.GetType().Name).Add(g.ToJSON(Options)).Finish();
        }
    }

    /// <summary>
    /// Geometry caches some derived values (bounding boxes, whether a Brep is solid) the first time they are asked for,
    /// and serializes them; writing a file asks for them. Settle them first, so geometry as read, as written and as
    /// read back prints alike. The values are derived, so this changes nothing the geometry means.
    /// </summary>
    private static void Settle(GeometryBase g)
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

    private static UInt128 SubD(SubD s)
    {
        var h = new ExactHash("subd");
        var index = new Dictionary<uint, long>();
        for (var v = s.Vertices.First; v is not null; v = v.Next) index[v.Id] = index.Count;
        h.Add((long)index.Count).Add((long)s.Edges.Count).Add((long)s.Faces.Count);
        for (var v = s.Vertices.First; v is not null; v = v.Next) Point(h, v.ControlNetPoint).Add((long)v.Tag);
        foreach (var e in s.Edges) h.Add(index[e.VertexFrom.Id]).Add(index[e.VertexTo.Id]).Add((long)e.Tag);
        foreach (var f in s.Faces)
        {
            h.Add((long)f.VertexCount);
            for (int i = 0; i < f.VertexCount; i++) h.Add(index[f.VertexAt(i).Id]);
        }
        return h.Finish();
    }

    private static UInt128 Material(Material m)
    {
        var h = new ExactHash("material").Add(m.Name ?? "");
        foreach (var c in new[] { m.DiffuseColor, m.AmbientColor, m.EmissionColor, m.SpecularColor, m.ReflectionColor, m.TransparentColor })
            h.Add((long)c.ToArgb());
        foreach (double v in new[] { m.Shine, m.Transparency, m.Reflectivity, m.IndexOfRefraction, m.FresnelIndexOfRefraction, m.ReflectionGlossiness, m.RefractionGlossiness })
            h.Add(v);
        h.Add(m.FresnelReflections).Add(m.DisableLighting).Add(m.AlphaTransparency).Add(m.IsPhysicallyBased);
        foreach (var t in m.GetTextures() ?? []) h.Add(t.FileName ?? "");
        return h.Finish();
    }

    private static UInt128 Linetype(Linetype l)
    {
        var h = new ExactHash("linetype").Add(l.Name ?? "").Add((long)l.SegmentCount);
        for (int i = 0; i < l.SegmentCount; i++)
        {
            l.GetSegment(i, out double length, out bool solid);
            h.Add(length).Add(solid);
        }
        return h.Add(l.Width).Add((long)l.WidthUnits).Add((long)l.LineCapStyle).Add((long)l.LineJoinStyle).Finish();
    }

    private static UInt128 DimStyle(DimensionStyle d) =>
        new ExactHash("dimstyle").Add(d.Name ?? "").Add(d.TextHeight).Add(d.ArrowLength).Add(d.ExtensionLineExtension).Add(d.ExtensionLineOffset)
            .Add(d.DimensionScale).Add((long)d.LengthResolution).Add((long)d.AngleResolution).Add(d.Font?.FaceName).Add(d.ParentId).Finish();

    internal static ExactHash Point(ExactHash h, Point3d p) => h.Add(p.X).Add(p.Y).Add(p.Z);

    internal static ExactHash Plane(ExactHash h, Plane p)
    {
        Point(h, p.Origin);
        return h.Add(p.XAxis.X).Add(p.XAxis.Y).Add(p.XAxis.Z).Add(p.YAxis.X).Add(p.YAxis.Y).Add(p.YAxis.Z);
    }
}
