using DittoHopper.Core;
using Rhino.DocObjects;
using Rhino.FileIO;
using Rhino.Geometry;
using RhinoDoc = Rhino.RhinoDoc;

namespace DittoHopper.Rhino;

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
        string full = PathIdentity.Canonical(path);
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
                file.Settings.ModelAngleToleranceRadians, file.Settings.ModelRelativeTolerance)
            {
                CurrentLayer = ModelFingerprint.CurrentLayerId(file.Settings),
            },
        };
        b.Sources.Add(origin);
        // File3dm tables: enumerate with foreach; their IList indexers and CopyTo return nulls (RhinoCommon 8.36).
        foreach (var l in file.AllLayers) b.Layers.Add(Private(l));
        foreach (var m in file.AllMaterials) b.Materials.Add(Private(m));
        foreach (var l in file.AllLinetypes) b.Linetypes.Add(Private(l));
        foreach (var d in file.AllDimStyles) b.DimStyles.Add(Private(d));
        foreach (var g in file.AllGroups) b.Groups.Add(Private(g));
        // A pattern read from a file reports Index -1: its index is its place in the table, which a hatch refers to.
        foreach (var p in file.AllHatchPatterns)
        {
            b.HatchIndices.Add(b.HatchPatterns.Count);
            b.HatchPatterns.Add(Private(p));
        }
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
            var entry = new ObjectEntry(o.Id, o.Geometry.Duplicate(), o.Attributes.Duplicate(), owned: true);
            // Block member geometry is in the object table too, flagged as instance definition objects.
            if (o.Attributes.IsInstanceDefinitionObject) members[o.Id] = entry;
            else b.Objects.Add(entry);
        }
        if (empty > 0) b.Skipped.Add($"{empty} objects without geometry");
        foreach (var d in file.AllInstanceDefinitions)
        {
            string? archive = string.IsNullOrEmpty(d.SourceArchive) ? null : d.SourceArchive;
            var parts = archive is not null ? [] : d.GetObjectIds().Where(members.ContainsKey).Select(id => members[id]).ToList();
            b.Blocks.Add(new BlockEntry(d.Id, d.Name ?? "", d.Description ?? "", d.Url ?? "", d.UrlDescription ?? "", archive, parts)
            {
                UserText = Strings(d.GetUserStrings()),
                Definition = Private(d),
            });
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
        var origin = ModelOrigin.Live(doc, count);
        b.Sources.Add(origin);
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
        foreach (var p in doc.HatchPatterns)
            if (!p.IsDeleted)
            {
                b.HatchIndices.Add(p.Index);
                b.HatchPatterns.Add(Private(p));
            }
        for (int i = 0; i < doc.Strings.Count; i++)
            if (doc.Strings.GetKey(i) is { } key) b.DocumentText.Add(new(key, doc.Strings.GetValue(i) ?? ""));
        foreach (var d in doc.InstanceDefinitions)
        {
            if (d is null || d.IsDeleted) continue;
            bool linked = d.UpdateType is InstanceDefinitionUpdateType.Linked or InstanceDefinitionUpdateType.LinkedAndEmbedded || d.IsReference;
            var parts = linked ? [] : d.GetObjects().Where(o => o.Geometry is not null)
                .Select(o => new ObjectEntry(o.Id, o.Geometry.Duplicate(), o.Attributes.Duplicate(), owned: true)).ToList();
            b.Blocks.Add(new BlockEntry(d.Id, d.Name ?? "", d.Description ?? "", d.Url ?? "", d.UrlDescription ?? "",
                linked ? (string.IsNullOrEmpty(d.SourceArchive) ? "(linked)" : d.SourceArchive) : null, parts)
            {
                UserText = Strings(d.GetUserStrings()),
            });
        }
        var all = new ObjectEnumeratorSettings
        {
            NormalObjects = true, LockedObjects = true, HiddenObjects = true, IncludeLights = true,
            ReferenceObjects = true, DeletedObjects = false, IncludeGrips = false, IncludePhantoms = false, IdefObjects = false,
        };
        foreach (var o in doc.Objects.GetObjectList(all))
        {
            if (o.IsReference) referenceObjects++;
            else if (o.Geometry is not null) b.Objects.Add(new ObjectEntry(o.Id, o.Geometry.Duplicate(), o.Attributes.Duplicate(), owned: true));
        }
        if (referenceObjects > 0) b.Skipped.Add($"{referenceObjects} worksession reference objects");
        if (referenceLayers > 0) b.Skipped.Add($"{referenceLayers} worksession reference layers");
        b.Carried = CarriedTables.From(doc);
        var model = b.Build();
        origin.Captured = model; // the source as captured: the commit-time live check compares the document against this
        return model;
    }

    /// <summary>
    /// For a Model of a live document: whether the document's settings that a write carries (units and every tolerance,
    /// page settings, render settings, the base point, notes, the earth anchor, named construction planes, document user
    /// text) differ now from the Model's. Write Model checks it just before writing, since not every such change raises an
    /// event <see cref="DocumentChanges"/> can count. False for a file's Model, or a document that is gone (OutOfDate says so).
    /// </summary>
    /// <summary>How many times a live document was captured again for this check: for tests.</summary>
    internal static int Recaptures { get; private set; }

    public static bool LiveSettingsChanged(Model m, IDictionary<uint, string>? recaptured = null)
    {
        // The live source compared with the source as it was captured, never the derived Model (a filtered one is a part of
        // the document) with the whole document: the whole fingerprint of each, recomputed from the document now.
        foreach (var origin in m.Sources)
        {
            if (origin.Document is not uint sn || RhinoDoc.FromRuntimeSerialNumber(sn) is not { } doc) continue; // gone: OutOfDate says so
            if (origin.Captured is not { } captured) return true; // when in doubt, it changed
            if (recaptured is null || !recaptured.TryGetValue(sn, out string? now))
            {
                Recaptures++;
                now = FromDocument(doc).Fingerprint.Value;
                if (recaptured is not null) recaptured[sn] = now;
            }
            if (now != captured.Fingerprint.Value) return true;
        }
        return false;
    }

    /// <summary>The entry as a copy of its own, detached from the file or document it came from.</summary>
    /// <summary>User text as key/value pairs, in key order.</summary>
    internal static IReadOnlyList<KeyValuePair<string, string>> Strings(System.Collections.Specialized.NameValueCollection? strings) =>
        strings is null ? [] : [.. strings.AllKeys.OfType<string>().Order(StringComparer.Ordinal).Select(k => new KeyValuePair<string, string>(k, strings[k] ?? ""))];

    private static T Private<T>(T component) where T : ModelComponent
    {
        component.EnsurePrivateCopy();
        return component;
    }
}
