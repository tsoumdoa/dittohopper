using System.Reflection;
using DittoHopper.Core;
using Rhino.DocObjects;
using Rhino.FileIO;
using Rhino.Geometry;
using RhinoDoc = Rhino.RhinoDoc;

namespace DittoHopper.Rhino;

/// <summary>
/// The base source's tables that DittoHopper never edits, carried opaquely and written back unchanged:
/// <list type="bullet">
/// <item>named construction planes, notes and the earth anchor;</item>
/// <item>the model base point and URL, page units and tolerances, and the render settings (image size and the rest);</item>
/// <item>the preview image;</item>
/// <item>lights. <c>File3dm</c> can't add a light from its geometry, but it copies one from another file's object table
/// with its id and attributes, so a file's lights are kept here as those objects and written when the Model still holds
/// them.</item>
/// </list>
/// They are kept as a small in-memory .3dm archive, so a Model holds no native file and no handle. <see cref="Lost"/>
/// lists what the source held that can't be carried (render content, embedded files, other plug-ins' document data, a
/// document's lights and named views): Write Model shows it on each file before Write is pressed.
/// </summary>
public sealed class CarriedTables
{
    public static readonly CarriedTables Empty = new(null, [], new HashSet<Guid>());

    private readonly byte[]? archive;

    private CarriedTables(byte[]? archive, IReadOnlyList<string> lost, IReadOnlySet<Guid> lights)
    {
        this.archive = archive;
        Lost = lost;
        Lights = lights;
    }

    /// <summary>The carried tables as kept (a small .3dm archive), read-only: for tests that nothing changes them.</summary>
    internal ReadOnlyMemory<byte> Archive => archive;

    /// <summary>The source's page (layout) unit system, from the carried settings.</summary>
    public global::Rhino.UnitSystem PageUnits => pageUnits.Value;

    private Lazy<global::Rhino.UnitSystem>? pageUnitsLazy;
    private Lazy<global::Rhino.UnitSystem> pageUnits => pageUnitsLazy ??= new(() =>
    {
        if (archive is null) return global::Rhino.UnitSystem.None;
        using var carrier = File3dm.FromByteArray(archive);
        return carrier?.Settings.PageUnitSystem ?? global::Rhino.UnitSystem.None;
    });

    /// <summary>The source's notes, from the carried tables; null when it has none. Read once, when a diff first asks.</summary>
    public string? Notes => notes.Value;

    private Lazy<string?>? notesLazy;
    private Lazy<string?> notes => notesLazy ??= new(() =>
    {
        if (archive is null) return null;
        using var carrier = File3dm.FromByteArray(archive);
        return carrier?.Notes?.Notes is { Length: > 0 } text ? text : null;
    });

    /// <summary>What the source held that can't be carried: warnings on each file it affects.</summary>
    public IReadOnlyList<string> Lost { get; }

    /// <summary>The ids of the lights carried, with their attributes, ready to write.</summary>
    internal IReadOnlySet<Guid> Lights { get; }

    /// <summary>These carried tables with <paramref name="more"/> listed as lost too (a merge's or split's losses).</summary>
    internal CarriedTables WithLost(IEnumerable<string> more) => new(archive, [.. Lost, .. more], Lights);

    /// <summary>
    /// Merge Models' carried tables: the base's, with the other models' named views and named construction planes added
    /// (one with a name the base has, and other content, is renamed <c>Name (file)</c>; an identical one is merged), and
    /// everything else the base's: notes, the earth anchor, the file settings, render settings, the preview image and
    /// lights. What another model has differently is reported; what that drops (its notes, its lights, render content and
    /// embedded files it couldn't carry anyway) is listed as lost, so Write Model shows it before Write.
    /// </summary>
    /// <summary>A merged model's carried tables, the scale into the base's units, and the ids its objects got.</summary>
    internal sealed record MergePart(CarriedTables Carried, string Tag, double Scale, IReadOnlyDictionary<Guid, Guid> Objects);

    /// <summary>
    /// Length-valued carried fields (v3b review, item 10), each converted or listed. Only another model's named views and
    /// named construction planes come into a merge's carried tables. A construction plane from a part in other units is
    /// converted: its origin, grid spacing and snap spacing. A named view from such a part can't be: a view in a file table
    /// hands out a copy of its viewport, and adding a view whose viewport was changed resets its camera (measured on Rhino
    /// 8), so its camera, target, frustum and focal blur distance can't be rewritten; it is left out and listed, never
    /// carried in the other units. Everything else carried (the base point, the earth anchor, render settings with the
    /// ground plane and sun, the linetype display scale, grid defaults, page tolerances) is the base's, already in the merged
    /// model's units; another model's are not carried (reported). A merged-in view's clipping planes are named by object ids:
    /// when the merge gave one of them a new id, the view is listed.
    /// </summary>
    public static readonly IReadOnlyList<string> ConvertedOnMerge =
    [
        "named construction plane: origin, grid spacing, snap spacing (converted)",
        "named view: camera location and direction, target point, frustum, focal blur distance (RhinoCommon can't rewrite them in a file: such a view is left out and listed)",
        "the base point, earth anchor, render settings (ground plane altitude, sun), linetype display scale, grid defaults, page tolerances: the base's, already in the merged units; another model's are not carried (reported)",
    ];

    internal static CarriedTables Merge(CarriedTables first, IReadOnlyList<MergePart> others, List<string> report, List<string> warnings)
    {
        if (others.Count == 0) return first;
        var lost = new List<string>(first.Lost);
        using var carrier = first.archive is null ? new File3dm() : File3dm.FromByteArray(first.archive) ?? new File3dm();
        var views = new Dictionary<string, UInt128>(StringComparer.OrdinalIgnoreCase);
        foreach (var v in carrier.AllNamedViews) views[v.Name ?? ""] = ModelFingerprint.Of(v);
        var planes = new Dictionary<string, UInt128>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in carrier.AllNamedConstructionPlanes) planes[c.Name ?? ""] = ModelFingerprint.Of(c);
        void Say(string line, bool warn = false)
        {
            report.Add(line);
            if (warn) warnings.Add(line);
        }
        foreach (var (carried, tag, scale, objects) in others)
        {
            lost.AddRange(carried.Lost.Select(l => $"{tag}: {l}"));
            if (carried.archive is null) continue;
            using var other = File3dm.FromByteArray(carried.archive);
            if (other is null) continue;
            string file = Path.GetFileNameWithoutExtension(tag);
            int clipped = 0, unconverted = 0;
            foreach (var v in other.AllNamedViews)
            {
                if (scale != 1)
                {
                    unconverted++;
                    continue;
                }
                if (v.ClippingPlanesIds is { Length: > 0 } clips && clips.Any(id => objects.TryGetValue(id, out var n) && n != id)) clipped++;
                string name = v.Name ?? "";
                var hash = ModelFingerprint.Of(v);
                if (views.TryGetValue(name, out var kept))
                {
                    if (kept == hash) continue;
                    string renamed = MergeNames.Rename(name, file, views.ContainsKey);
                    Say($"Named view '{name}' in {tag} differs from an earlier model's: renamed '{renamed}'.", warn: true);
                    v.Name = renamed;
                    name = renamed;
                    hash = ModelFingerprint.Of(v);
                }
                carrier.AllNamedViews.Add(v);
                views[name] = hash;
            }
            if (unconverted > 0) lost.Add($"{tag}: {Describe.Plural(unconverted, "named view")} can't be converted into the merged units (RhinoCommon can't rewrite a view's camera in a file): left out");
            if (clipped > 0) lost.Add($"{tag}: {Describe.Plural(clipped, "named view")} name{(clipped == 1 ? "s" : "")} clipping planes the merge gave new ids, and keep{(clipped == 1 ? "s" : "")} the old ones");
            foreach (var c in other.AllNamedConstructionPlanes)
            {
                if (scale != 1)
                {
                    var p = c.Plane;
                    p.Origin = new Point3d(p.Origin.X * scale, p.Origin.Y * scale, p.Origin.Z * scale);
                    c.Plane = p;
                    c.GridSpacing *= scale;
                    c.SnapSpacing *= scale;
                }
                string name = c.Name ?? "";
                var hash = ModelFingerprint.Of(c);
                if (planes.TryGetValue(name, out var kept))
                {
                    if (kept == hash) continue;
                    string renamed = MergeNames.Rename(name, file, planes.ContainsKey);
                    Say($"Named construction plane '{name}' in {tag} differs from an earlier model's: renamed '{renamed}'.", warn: true);
                    c.Name = renamed;
                    name = renamed;
                    hash = ModelFingerprint.Of(c);
                }
                carrier.AllNamedConstructionPlanes.Add(c);
                planes[name] = hash;
            }
            if (other.Notes is { } notes && !string.IsNullOrEmpty(notes.Notes) && notes.Notes != carrier.Notes?.Notes)
                lost.Add($"{tag}'s notes aren't carried: the base's are");
            var differ = Carried().Where(p =>
            {
                try { return ModelFingerprint.Value(p.GetValue(carrier.Settings)) != ModelFingerprint.Value(p.GetValue(other.Settings)); }
                catch (TargetInvocationException) { return true; }
            }).Select(p => p.Name).ToList();
            if (differ.Count > 0)
                Say($"{tag}'s file settings differ from the base's ({string.Join(", ", differ.Take(4))}{(differ.Count > 4 ? $" and {Describe.Count(differ.Count - 4)} more" : "")}): the base's are kept.");
            if (other.Settings.RenderSettings is { } rs && carrier.Settings.RenderSettings is { } mine && !ModelFingerprint.Same(rs, mine))
                Say($"{tag}'s render settings differ from the base's: the base's are kept.");
            if (other.EarthAnchorPoint is { } earth && ModelFingerprint.Of(earth) != ModelFingerprint.Of(carrier.EarthAnchorPoint ?? new EarthAnchorPoint()))
                Say($"{tag}'s earth anchor differs from the base's: the base's is kept.");
            int lights = carried.Lights.Count;
            if (lights > 0) lost.Add($"{tag}: {Describe.Plural(lights, "light")} can't be merged (RhinoCommon writes lights only from the file they were read from): left out");
        }
        return new CarriedTables(Bytes(carrier), lost, first.Lights);
    }

    /// <summary>Copies the carried tables of an open file.</summary>
    internal static CarriedTables From(File3dm file)
    {
        using var carrier = new File3dm();
        foreach (var c in file.AllNamedConstructionPlanes) carrier.AllNamedConstructionPlanes.Add(c);
        if (file.Notes is { } notes) carrier.Notes = Copy(notes);
        CopyEarthAnchor(file.EarthAnchorPoint, carrier);
        CopySettings(file.Settings, carrier.Settings);
        var lost = new List<string>();
        if (file.Settings.RenderSettings is { } rs && !CopyRender(rs, carrier.Settings.RenderSettings))
            lost.Add("some render settings can't be carried (Rhino's render settings are copied property by property)");
        if (file.GetPreviewImage() is { } preview) carrier.SetPreviewImage(preview);
        // Named views only: RhinoCommon's File3dm.AllViews and AllNamedViews return one shared table (whichever is read first),
        // and AllViews read first empties both, so the model views can't be read or written. Never touch AllViews.
        foreach (var v in file.AllNamedViews) carrier.AllNamedViews.Add(v);
        var lights = new HashSet<Guid>();
        foreach (var o in file.Objects)
            if (o.Geometry is Light)
            {
                carrier.Objects.Add(o);
                lights.Add(o.Id);
            }
        int render = Count(file.RenderMaterials) + Count(file.RenderEnvironments) + Count(file.RenderTextures);
        if (render > 0) lost.Add($"{Describe.Plural(render, "Rhino render content item")} (render materials, environments, textures) can't be carried; the material table and its colours are");
        int embedded = Count(file.EmbeddedFiles);
        if (embedded > 0) lost.Add($"{Describe.Plural(embedded, "embedded file")} can't be carried");
        int plugIns = PlugIns(file);
        if (plugIns > 0) lost.Add($"{Describe.Plural(plugIns, "plug-in's document data", "plug-ins' document data")} can't be carried");
        return new CarriedTables(Bytes(carrier), lost, lights);
    }

    /// <summary>Plug-in document data a file holds beyond what writing any file creates.</summary>
    internal static int PlugIns(File3dm file)
    {
        int n = 0;
        foreach (var d in file.PlugInData) if (!Regenerated.Value.Contains(d.PlugInId)) n++;
        return n;
    }

    /// <summary>
    /// The plug-ins whose document data a written file always holds, because writing a file creates it (Rhino's render
    /// data, say): found by writing an empty file once. Only other plug-ins' data is reported as lost.
    /// </summary>
    private static readonly Lazy<HashSet<Guid>> Regenerated = new(() =>
    {
        using var empty = new File3dm();
        using var back = File3dm.FromByteArray(Bytes(empty));
        var ids = new HashSet<Guid>();
        if (back is not null) foreach (var d in back.PlugInData) ids.Add(d.PlugInId);
        return ids;
    });

    /// <summary>
    /// Copies the carried tables of a document: named construction planes, notes, the earth anchor, page settings and
    /// render settings. A document's lights and named views can't be carried: RhinoCommon can't add a light to a file
    /// except from another file, and its file reader doesn't list views.
    /// </summary>
    internal static CarriedTables From(RhinoDoc doc)
    {
        using var carrier = new File3dm();
        for (int i = 0; i < doc.NamedConstructionPlanes.Count; i++) carrier.AllNamedConstructionPlanes.Add(doc.NamedConstructionPlanes[i]);
        if (!string.IsNullOrEmpty(doc.Notes)) carrier.Notes = new File3dmNotes { Notes = doc.Notes };
        CopyEarthAnchor(doc.EarthAnchorPoint, carrier);
        carrier.Settings.ModelBasepoint = doc.ModelBasepoint;
        carrier.Settings.PageUnitSystem = doc.PageUnitSystem;
        carrier.Settings.PageAbsoluteTolerance = doc.PageAbsoluteTolerance;
        carrier.Settings.PageAngleToleranceRadians = doc.PageAngleToleranceRadians;
        carrier.Settings.PageRelativeTolerance = doc.PageRelativeTolerance;
        var lost = new List<string>();
        if (doc.RenderSettings is { } rs && !CopyRender(rs, carrier.Settings.RenderSettings))
            lost.Add("some render settings can't be carried (Rhino's render settings are copied property by property)");
        int lights = doc.Lights.Count(l => l is not null && !l.IsDeleted);
        if (lights > 0) lost.Add($"{Describe.Plural(lights, "light")} from the open document can't be written (RhinoCommon writes lights only from a file): they are left out");
        for (int i = 0; i < doc.NamedViews.Count; i++) carrier.AllNamedViews.Add(doc.NamedViews[i]);
        // Every carried setting the document exposes under the same name (display modes and precision, linetype scale…).
        foreach (var p in Carried())
        {
            if (typeof(RhinoDoc).GetProperty(p.Name, BindingFlags.Public | BindingFlags.Instance) is not { CanRead: true } d || !p.PropertyType.IsAssignableFrom(d.PropertyType)) continue;
            try { p.SetValue(carrier.Settings, d.GetValue(doc)); }
            catch (TargetInvocationException) { }
        }
        int render = doc.RenderMaterials.Count + doc.RenderEnvironments.Count + doc.RenderTextures.Count;
        if (render > 0) lost.Add($"{Describe.Plural(render, "Rhino render content item")} (render materials, environments, textures) can't be carried; the material table and its colours are");
        return new CarriedTables(Bytes(carrier), lost, new HashSet<Guid>());
    }

    /// <summary>A file's bytes with no author (a revision of 1 writes no revision history) and no staging path.</summary>
    internal static byte[] Bytes(File3dm file, File3dmWriteOptions? options = null)
    {
        file.Revision = 1;
        return options is null ? file.ToByteArray() : file.ToByteArray(options);
    }

    private static int Count<T>(IEnumerable<T>? items)
    {
        int n = 0;
        if (items is null) return 0;
        foreach (var _ in items) n++;
        return n;
    }

    private static File3dmNotes Copy(File3dmNotes n) => new() { Notes = n.Notes, IsHtml = n.IsHtml, IsVisible = n.IsVisible, WindowRectangle = n.WindowRectangle };

    private static void CopyEarthAnchor(EarthAnchorPoint? from, File3dm to)
    {
        if (from is null) return;
        to.EarthAnchorPoint = new EarthAnchorPoint
        {
            EarthBasepointLatitude = from.EarthBasepointLatitude,
            EarthBasepointLongitude = from.EarthBasepointLongitude,
            EarthBasepointElevation = from.EarthBasepointElevation,
            EarthBasepointElevationCoordinateSystem = from.EarthBasepointElevationCoordinateSystem,
            ModelBasePoint = from.ModelBasePoint,
            ModelNorth = from.ModelNorth,
            ModelEast = from.ModelEast,
            Name = from.Name,
            Description = from.Description,
        };
    }

    /// <summary>The settings the Model holds itself (units and tolerances) or that are copied on their own (render settings).</summary>
    private static readonly HashSet<string> NotCarried = new(StringComparer.Ordinal)
    {
        "ModelUnitSystem", "ModelAbsoluteTolerance", "ModelAngleToleranceRadians", "ModelAngleToleranceDegrees", "ModelRelativeTolerance", "RenderSettings",
        "CurrentLayerId", // the Model's own (ModelSettings.CurrentLayer): the carrier has no layers
    };

    private static IEnumerable<PropertyInfo> Carried() =>
        typeof(File3dmSettings).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanRead && p.CanWrite && p.SetMethod is { IsPublic: true } && p.GetIndexParameters().Length == 0 && !NotCarried.Contains(p.Name));

    /// <summary>
    /// Copies every public settable setting (the base point, the model URL, page units and tolerances, display modes and
    /// precision, meshing parameters, grid defaults, current table entries…), except those the Model holds itself.
    /// </summary>
    private static void CopySettings(File3dmSettings from, File3dmSettings to)
    {
        foreach (var p in Carried())
        {
            try
            {
                object? value = p.GetValue(from);
                // RhinoCommon's File3dmSettings colour getter and setter disagree about alpha: measured, each get → set flips
                // it (A=0 ↔ A=255). The copy undoes that, and Uncarried checks the round trip.
                if (value is System.Drawing.Color c) value = System.Drawing.Color.FromArgb(255 - c.A, c.R, c.G, c.B);
                p.SetValue(to, value);
            }
            catch (TargetInvocationException) { } // reported by Uncarried
        }
    }

    /// <summary>
    /// The settings a written file holds differently from the source's: each a loss, so none is dropped silently.
    /// </summary>
    internal IReadOnlyList<string> Uncarried(File3dmSettings written)
    {
        if (archive is null) return [];
        using var carrier = File3dm.FromByteArray(archive);
        if (carrier is null) return [];
        var differ = new List<string>();
        foreach (var p in Carried())
        {
            try
            {
                if (ModelFingerprint.Value(p.GetValue(carrier.Settings)) != ModelFingerprint.Value(p.GetValue(written))) differ.Add(p.Name);
            }
            catch (TargetInvocationException) { differ.Add(p.Name); }
        }
        return differ.Count == 0 ? [] : [$"the setting{(differ.Count == 1 ? "" : "s")} {string.Join(", ", differ)} can't be written as the source has {(differ.Count == 1 ? "it" : "them")}"];
    }

    /// <summary>
    /// Copies render settings property by property: RhinoCommon has no way to assign them whole. Every public settable
    /// property is copied, and every get-only property whose object is itself settable (write-through) one level down.
    /// Returns false when what was copied isn't the whole (their serializations differ): the caller reports it.
    /// </summary>
    internal static bool CopyRender(global::Rhino.Render.RenderSettings from, global::Rhino.Render.RenderSettings to)
    {
        Copy(from, to, depth: 0);
        return ModelFingerprint.Same(from, to);
    }

    private static void Copy(object from, object to, int depth)
    {
        foreach (var p in from.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (p.GetIndexParameters().Length > 0 || !p.CanRead) continue;
            try
            {
                object? value = p.GetValue(from);
                if (p.CanWrite && p.SetMethod is { IsPublic: true }) p.SetValue(to, value);
                else if (depth == 0 && value is not null && !p.PropertyType.IsValueType && p.PropertyType != typeof(string)
                    && p.GetValue(to) is { } target)
                    Copy(value, target, depth + 1);
            }
            catch (Exception ex) when (ex is TargetInvocationException or ArgumentException or NotSupportedException or InvalidOperationException)
            {
                // Not settable here; the serialization check reports what didn't copy.
            }
        }
    }

    /// <summary>
    /// Writes the carried tables into a file being built. <paramref name="light"/> says whether the Model still holds a
    /// carried light (by id) and gives its layer's index in the new file; null leaves it out. A light keeps its id and
    /// attributes, on that layer.
    /// </summary>
    internal void WriteTo(File3dm file, Func<Guid, int?> light, List<string> losses,
        IDictionary<Guid, (GeometryBase Geometry, ObjectAttributes Attributes)>? written = null)
    {
        if (archive is null) return;
        using var carrier = File3dm.FromByteArray(archive) ?? throw new InvalidDataException("The carried tables could not be read back.");
        foreach (var c in carrier.AllNamedConstructionPlanes) file.AllNamedConstructionPlanes.Add(c);
        if (carrier.Notes is { } notes && (!string.IsNullOrEmpty(notes.Notes) || notes.IsVisible)) file.Notes = Copy(notes);
        CopyEarthAnchor(carrier.EarthAnchorPoint, file);
        CopySettings(carrier.Settings, file.Settings);
        if (carrier.Settings.RenderSettings is { } rs) CopyRender(rs, file.Settings.RenderSettings);
        if (carrier.GetPreviewImage() is { } preview) file.SetPreviewImage(preview);
        foreach (var v in carrier.AllNamedViews) file.AllNamedViews.Add(v);
        foreach (var o in carrier.Objects)
        {
            if (o.Geometry is not Light) continue;
            if (light(o.Id) is not int layer) continue;
            file.Objects.Add(o);
            // (FindId doesn't see a light just added: look it up by enumerating.)
            if (file.Objects.FirstOrDefault(x => x.Id == o.Id) is not { } added)
            {
                losses.Add($"a light ({o.Id}) can't be written: it is left out");
                continue;
            }
            if (added.Attributes.LayerIndex != layer) added.Attributes.LayerIndex = layer;
            if (written is not null)
            {
                var a = o.Attributes.Duplicate();
                a.LayerIndex = layer;
                written[o.Id] = (o.Geometry.Duplicate(), a);
            }
        }
    }
}
