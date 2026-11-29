using DittoHopper.Core;
using Rhino.DocObjects;
using Rhino.FileIO;
using Rhino.Geometry;
using RhinoDoc = Rhino.RhinoDoc;

namespace DittoHopper.Rhino;

/// <summary>
/// The base source's tables that DittoHopper never edits, carried opaquely and written back unchanged: named
/// construction planes, notes, the earth anchor and the model base point and URL, page units and
/// tolerances. They are kept as a small in-memory .3dm archive (no objects), so a Model holds no native file and no
/// handle; Write Model copies them from it into the file it builds. <see cref="Lost"/> lists what a file held that
/// can't be carried: Rhino 8 render content, embedded files, plug-in data.
/// </summary>
public sealed class CarriedTables
{
    public static readonly CarriedTables Empty = new(null, [], []);

    private readonly byte[]? archive;

    private CarriedTables(byte[]? archive, IReadOnlyList<string> lost, IReadOnlyList<(string Key, UInt128 Hash)> prints)
    {
        this.archive = archive;
        Lost = lost;
        Prints = prints;
    }

    /// <summary>What the base source held that can't be carried: written as warnings on each file it affects.</summary>
    public IReadOnlyList<string> Lost { get; }

    /// <summary>The carried entries' exact hashes, for the fingerprint.</summary>
    internal IReadOnlyList<(string Key, UInt128 Hash)> Prints { get; }

    /// <summary>Copies the carried tables of an open file.</summary>
    internal static CarriedTables From(File3dm file)
    {
        using var carrier = new File3dm();
        foreach (var c in file.AllNamedConstructionPlanes) carrier.AllNamedConstructionPlanes.Add(c);
        if (file.Notes is { } notes) carrier.Notes = Copy(notes);
        CopyEarthAnchor(file.EarthAnchorPoint, carrier);
        CopySettings(file.Settings, carrier.Settings);
        var lost = new List<string>();
        int render = Count(file.RenderMaterials) + Count(file.RenderEnvironments) + Count(file.RenderTextures);
        if (render > 0) lost.Add($"{Describe.Plural(render, "Rhino render content item")} (render materials, environments, textures) can't be carried; the material table and its colours are");
        int embedded = Count(file.EmbeddedFiles);
        if (embedded > 0) lost.Add($"{Describe.Plural(embedded, "embedded file")} can't be carried");
        int plugIns = 0;
        foreach (var d in file.PlugInData) if (!Regenerated.Value.Contains(d.PlugInId)) plugIns++;
        if (plugIns > 0) lost.Add($"{Describe.Plural(plugIns, "plug-in's document data", "plug-ins' document data")} can't be carried");
        return Finish(carrier, lost);
    }

    /// <summary>
    /// The plug-ins whose document data a written file always holds, because writing a file creates it (Rhino's render
    /// data, say): found by writing an empty file once. Only other plug-ins' data is reported as lost.
    /// </summary>
    private static readonly Lazy<HashSet<Guid>> Regenerated = new(() =>
    {
        using var empty = new File3dm();
        using var back = File3dm.FromByteArray(empty.ToByteArray());
        var ids = new HashSet<Guid>();
        if (back is not null) foreach (var d in back.PlugInData) ids.Add(d.PlugInId);
        return ids;
    });

    /// <summary>Copies the carried tables of a document: its named construction planes, notes, earth anchor and page settings.</summary>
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
        int render = doc.RenderMaterials.Count + doc.RenderEnvironments.Count + doc.RenderTextures.Count;
        if (doc.NamedViews.Count > 0) lost.Add($"{Describe.Plural(doc.NamedViews.Count, "named view")} can't be carried: RhinoCommon's file reader doesn't list views");
        if (render > 0) lost.Add($"{Describe.Plural(render, "Rhino render content item")} (render materials, environments, textures) can't be carried; the material table and its colours are");
        return Finish(carrier, lost);
    }

    private static CarriedTables Finish(File3dm carrier, List<string> lost) => new(carrier.ToByteArray(), lost, Print(carrier));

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

    private static void CopySettings(File3dmSettings from, File3dmSettings to)
    {
        to.ModelBasepoint = from.ModelBasepoint;
        to.ModelUrl = from.ModelUrl;
        to.PageUnitSystem = from.PageUnitSystem;
        to.PageAbsoluteTolerance = from.PageAbsoluteTolerance;
        to.PageAngleToleranceRadians = from.PageAngleToleranceRadians;
        to.PageRelativeTolerance = from.PageRelativeTolerance;
    }

    /// <summary>Writes the carried tables into a file being built.</summary>
    internal void WriteTo(File3dm file)
    {
        if (archive is null) return;
        using var carrier = File3dm.FromByteArray(archive) ?? throw new InvalidDataException("The carried tables could not be read back.");
        foreach (var c in carrier.AllNamedConstructionPlanes) file.AllNamedConstructionPlanes.Add(c);
        if (carrier.Notes is { } notes && !string.IsNullOrEmpty(notes.Notes)) file.Notes = Copy(notes);
        CopyEarthAnchor(carrier.EarthAnchorPoint, file);
        CopySettings(carrier.Settings, file.Settings);
    }

    /// <summary>The fingerprint's view of the carried tables: what a written file must have to count as unchanged.</summary>
    private static List<(string, UInt128)> Print(File3dm f)
    {
        var prints = new List<(string, UInt128)>();
        foreach (var c in f.AllNamedConstructionPlanes)
            prints.Add(($"cplane:{c.Name}", ModelFingerprint.Plane(new ExactHash("cplane").Add(c.Name), c.Plane).Finish()));
        if (f.Notes is { Notes: { Length: > 0 } text } n) prints.Add(("notes", new ExactHash("notes").Add(text).Add(n.IsHtml).Finish()));
        if (f.EarthAnchorPoint is { } e && e.EarthLocationIsSet())
            prints.Add(("earth", ModelFingerprint.Point(new ExactHash("earth").Add(e.EarthBasepointLatitude).Add(e.EarthBasepointLongitude)
                .Add(e.EarthBasepointElevation).Add((long)e.EarthBasepointElevationCoordinateSystem), e.ModelBasePoint).Finish()));
        var s = f.Settings;
        prints.Add(("settings", ModelFingerprint.Point(new ExactHash("carried-settings").Add(s.ModelUrl ?? "").Add((long)s.PageUnitSystem)
            .Add(s.PageAbsoluteTolerance).Add(s.PageAngleToleranceRadians).Add(s.PageRelativeTolerance), s.ModelBasepoint).Finish()));
        return prints;
    }
}

/// <summary>
/// Reads a .3dm file or a document into a <see cref="Model"/>: every entry is copied out (geometry and attributes
/// duplicated, table entries made private copies), so the Model keeps nothing of the file, which is closed at once.
/// Call on a thread that may use RhinoCommon.
/// </summary>
public static class ModelReader
{
    /// <summary>Reads a file without opening it in Rhino. Throws IOException when it can't be read.</summary>
    public static Model FromFile(string path, string? label = null)
    {
        string full = Path.GetFullPath(path);
        var version = FileVersion.Of(full);
        using var file = File3dm.Read(full) ?? throw new IOException($"Could not read '{path}' as a Rhino file.");
        return FromFile(file, ModelOrigin.File(full, version), label ?? Path.GetFileName(full), Path.GetFileNameWithoutExtension(full));
    }

    /// <summary>Copies an open file. The file can be disposed afterwards.</summary>
    public static Model FromFile(File3dm file, ModelOrigin origin, string label, string name)
    {
        var b = new ModelBuilder
        {
            Name = name,
            Label = label,
            Settings = new ModelSettings(file.Settings.ModelUnitSystem, file.Settings.ModelAbsoluteTolerance,
                file.Settings.ModelAngleToleranceRadians, file.Settings.ModelRelativeTolerance),
        };
        b.Sources.Add(origin);
        // File3dm tables: enumerate with foreach; their IList indexers and CopyTo return nulls (RhinoCommon 8.36).
        foreach (var l in file.AllLayers) b.Layers.Add(Private(l));
        foreach (var m in file.AllMaterials) b.Materials.Add(Private(m));
        foreach (var l in file.AllLinetypes) b.Linetypes.Add(Private(l));
        foreach (var d in file.AllDimStyles) b.DimStyles.Add(Private(d));
        foreach (var g in file.AllGroups) b.Groups.Add(Private(g));
        foreach (var p in file.AllHatchPatterns) b.HatchPatterns.Add(Private(p));
        for (int i = 0; i < file.Strings.Count; i++)
            if (file.Strings.GetKey(i) is { } key) b.DocumentText.Add(new(key, file.Strings.GetValue(i) ?? ""));

        var members = new Dictionary<Guid, ObjectEntry>();
        int empty = 0;
        foreach (var o in file.Objects)
        {
            if (o.Geometry is null)
            {
                empty++;
                continue;
            }
            var entry = new ObjectEntry(o.Id, o.Geometry.Duplicate(), o.Attributes.Duplicate());
            // Block member geometry is in the object table too, flagged as instance definition objects.
            if (o.Attributes.IsInstanceDefinitionObject) members[o.Id] = entry;
            else b.Objects.Add(entry);
        }
        if (empty > 0) b.Skipped.Add($"{empty} objects without geometry");
        foreach (var d in file.AllInstanceDefinitions)
        {
            string? archive = string.IsNullOrEmpty(d.SourceArchive) ? null : d.SourceArchive;
            var parts = archive is not null ? [] : d.GetObjectIds().Where(members.ContainsKey).Select(id => members[id]).ToList();
            b.Blocks.Add(new BlockEntry(d.Id, d.Name ?? "", d.Description ?? "", d.Url ?? "", d.UrlDescription ?? "", archive, parts));
        }
        b.Carried = CarriedTables.From(file);
        return b.Build();
    }

    /// <summary>
    /// Copies a live document at its current change count (<see cref="DocumentChanges"/>), hidden and locked objects
    /// included. Worksession reference objects and layers are skipped and noted.
    /// </summary>
    public static Model FromDocument(RhinoDoc doc, string? label = null)
    {
        DocumentChanges.Start();
        long count = DocumentChanges.Count(doc);
        DocumentChanges.Seen(doc);
        string name = string.IsNullOrEmpty(doc.Name) ? "" : Path.GetFileNameWithoutExtension(doc.Name);
        var b = new ModelBuilder
        {
            Name = name,
            Label = label ?? (string.IsNullOrEmpty(doc.Name) ? "Untitled" : doc.Name),
            Settings = new ModelSettings(doc.ModelUnitSystem, doc.ModelAbsoluteTolerance, doc.ModelAngleToleranceRadians, doc.ModelRelativeTolerance)
            {
                CurrentLayer = doc.Layers.CurrentLayer?.Id,
            },
        };
        b.Sources.Add(ModelOrigin.Live(doc, count));
        int referenceLayers = 0, referenceObjects = 0;
        foreach (var l in doc.Layers)
        {
            if (l.IsDeleted) continue;
            if (l.IsReference) referenceLayers++;
            else b.Layers.Add(Private(l));
        }
        foreach (var m in doc.Materials) if (!m.IsDeleted) b.Materials.Add(Private(m));
        foreach (var l in doc.Linetypes) if (!l.IsDeleted) b.Linetypes.Add(Private(l));
        foreach (var d in doc.DimStyles) if (!d.IsDeleted) b.DimStyles.Add(Private(d));
        foreach (var g in doc.Groups) if (!g.IsDeleted) b.Groups.Add(Private(g));
        foreach (var p in doc.HatchPatterns) if (!p.IsDeleted) b.HatchPatterns.Add(Private(p));
        for (int i = 0; i < doc.Strings.Count; i++)
            if (doc.Strings.GetKey(i) is { } key) b.DocumentText.Add(new(key, doc.Strings.GetValue(i) ?? ""));
        foreach (var d in doc.InstanceDefinitions)
        {
            if (d is null || d.IsDeleted) continue;
            bool linked = d.UpdateType is InstanceDefinitionUpdateType.Linked or InstanceDefinitionUpdateType.LinkedAndEmbedded || d.IsReference;
            var parts = linked ? [] : d.GetObjects().Where(o => o.Geometry is not null)
                .Select(o => new ObjectEntry(o.Id, o.Geometry.Duplicate(), o.Attributes.Duplicate())).ToList();
            b.Blocks.Add(new BlockEntry(d.Id, d.Name ?? "", d.Description ?? "", d.Url ?? "", d.UrlDescription ?? "",
                linked ? (string.IsNullOrEmpty(d.SourceArchive) ? "(linked)" : d.SourceArchive) : null, parts));
        }
        var all = new ObjectEnumeratorSettings
        {
            NormalObjects = true, LockedObjects = true, HiddenObjects = true, IncludeLights = true,
            ReferenceObjects = true, DeletedObjects = false, IncludeGrips = false, IncludePhantoms = false, IdefObjects = false,
        };
        foreach (var o in doc.Objects.GetObjectList(all))
        {
            if (o.IsReference) referenceObjects++;
            else if (o.Geometry is not null) b.Objects.Add(new ObjectEntry(o.Id, o.Geometry.Duplicate(), o.Attributes.Duplicate()));
        }
        if (referenceObjects > 0) b.Skipped.Add($"{referenceObjects} worksession reference objects");
        if (referenceLayers > 0) b.Skipped.Add($"{referenceLayers} worksession reference layers");
        b.Carried = CarriedTables.From(doc);
        return b.Build();
    }

    /// <summary>The entry as a copy of its own, detached from the file or document it came from.</summary>
    private static T Private<T>(T component) where T : ModelComponent
    {
        component.EnsurePrivateCopy();
        return component;
    }
}
