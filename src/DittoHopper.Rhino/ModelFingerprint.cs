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
        for (int k = 0; k < m.HatchPatterns.Count; k++) src.HatchPatterns[m.HatchPatternIndices[k]] = GeometryHasher.PatternKey(m.HatchPatterns[k]);
        foreach (var d in m.DimStyles)
        {
            src.DimStyles[d.Id] = d.Name ?? "";
            src.StyleObjects[d.Id] = d;
        }
        foreach (var b in m.Blocks)
            src.Blocks.Add(new SourceBlock(b.Id, b.Name, b.Linked, [.. b.Members.Select(e => new SourceObject(e.Id, e.Shared, e.SharedAttributes, e))]));
        foreach (var o in m.Objects) src.Objects.Add(new SourceObject(o.Id, o.Shared, o.SharedAttributes, o));
        src.Skipped.AddRange(m.Skipped);
        foreach (var (key, value) in m.DocumentText) src.DocumentText[key] = value;
        src.Notes = m.Carried.Notes;
        var snapshot = SnapshotReader.ReadShared(src);
        if (m.LiveSource is { } live)
        {
            snapshot.DocumentSerialNumber = live.Document;
            snapshot.DocumentVersion = live.ChangeCount;
        }
        // Every live origin, not only the first (Sol's review round 2, item 1): a merge of two open documents is stale when
        // either changes. An origin without a count can't be checked, so it is out of date at once (count -1).
        snapshot.LiveOrigins = [.. m.Sources.Where(s => s.Document is not null).Select(s => new LiveOrigin(s.Document!.Value, s.ChangeCount ?? -1)).Distinct()];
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

    /// <summary>The current layer a file's settings name (in the Rhino 8 this runs in; not in the RhinoCommon 8.20 it builds against).</summary>
    internal static Guid? CurrentLayerId(File3dmSettings s) =>
        CurrentLayerAvailable && typeof(File3dmSettings).GetProperty("CurrentLayerId")?.GetValue(s) is Guid g && g != Guid.Empty ? g : null;

    /// <summary>Sets the current layer a file's settings name, where this Rhino can.</summary>
    internal static void SetCurrentLayer(File3dmSettings s, Guid layer)
    {
        if (CurrentLayerAvailable) typeof(File3dmSettings).GetProperty("CurrentLayerId")?.SetValue(s, layer);
    }

    /// <summary>
    /// Whether this Rhino can read and write a file's current layer: <c>File3dmSettings.CurrentLayerId</c> exists from
    /// Rhino 8.36. Before that the current layer is unknown, and every file lists it as a loss.
    /// </summary>
    internal static bool CurrentLayerAvailable => CurrentLayerOverride ?? typeof(File3dmSettings).GetProperty("CurrentLayerId") is not null;

    /// <summary>Test hook: simulates a Rhino with (true) or without (false) <c>CurrentLayerId</c>.</summary>
    internal static bool? CurrentLayerOverride;

    /// <summary>
    /// Every <see cref="ModelSettings"/> field, each checked against the file a write builds: what comes back otherwise is
    /// a listed loss, and custom units also block the write (Write Model). A test asserts this covers every field, so a
    /// field added later can't be dropped silently.
    /// </summary>
    internal static readonly IReadOnlyDictionary<string, Func<Model, File3dmSettings, string?>> SettingsChecks = new Dictionary<string, Func<Model, File3dmSettings, string?>>
    {
        [nameof(ModelSettings.Units)] = (m, f) => m.Settings.Units == global::Rhino.UnitSystem.CustomUnits
            ? "its custom units (their name and scale) can't be written by RhinoCommon's file writer"
            : f.ModelUnitSystem != m.Settings.Units ? $"its units ({m.Settings.Units}) can't be written as they are" : null,
        [nameof(ModelSettings.AbsoluteTolerance)] = (m, f) => f.ModelAbsoluteTolerance != m.Settings.AbsoluteTolerance ? "its absolute tolerance can't be written as it is" : null,
        [nameof(ModelSettings.AngleTolerance)] = (m, f) => f.ModelAngleToleranceRadians != m.Settings.AngleTolerance ? "its angle tolerance can't be written as it is" : null,
        [nameof(ModelSettings.RelativeTolerance)] = (m, f) => f.ModelRelativeTolerance != m.Settings.RelativeTolerance ? "its relative tolerance can't be written as it is" : null,
        [nameof(ModelSettings.CurrentLayer)] = (m, f) => !CurrentLayerAvailable
            ? "its current layer can't be carried on this Rhino version (RhinoCommon before 8.36 can't read or write it)"
            : m.Settings.CurrentLayer is not Guid current || CurrentLayerId(f) == current ? null
            : m.Layers.Any(l => l.Id == current) ? "its current layer can't be written as it is"
            : "its current layer isn't in this Model, so another layer is current in the file written",
    };

    /// <summary>A Model's fingerprint for one .3dm version, and what a write in that version can't carry.</summary>
    internal sealed record Built(Fingerprint Fingerprint, IReadOnlyList<string> Losses);

    /// <summary>
    /// The fingerprint of the file a write of <paramref name="m"/> in <paramref name="version"/> puts on disk, as any reader
    /// reads it back, and what that write can't carry: the build's own losses, plus everything the file as read back holds
    /// differently from the Model (<see cref="Audit"/>).
    /// </summary>
    internal static Built Of(Model m, int version)
    {
        var losses = new List<string>(m.Carried.Lost);
        var written = new Dictionary<Guid, (GeometryBase Geometry, ObjectAttributes Attributes)>();
        byte[] bytes;
        using (var built = ModelWriter.Build(m, losses, written)) bytes = CarriedTables.Bytes(built, ModelWriter.Options(version));
        // What a write persists, read back as any reader would read the file: a table entry in a file being built can't
        // always be read (a block definition whose id was set is looked up by its old one).
        using var file = File3dm.FromByteArray(bytes) ?? throw new InvalidDataException("The built model could not be read back.");
        Audit(m, file, written, losses, bytes);
        losses.AddRange(m.Carried.Uncarried(file.Settings));
        foreach (var (name, check) in SettingsChecks)
            if (check(m, file.Settings) is { } lost) losses.Add(lost);
        if (m.Carried.PageUnits == global::Rhino.UnitSystem.CustomUnits)
            losses.Add("its custom page units (their name and scale) can't be written by RhinoCommon's file writer");
        return new Built(Of(file, bytes), losses);
    }

    /// <summary>
    /// The fingerprint of a .3dm file's bytes as any reader reads them, its .3dm version included: Write Model's
    /// fingerprint of the file on disk, taken as it is (never rebuilt through the writer, so whatever the writer would
    /// drop from it shows as a difference).
    /// </summary>
    public static Fingerprint OfBytes(byte[] bytes)
    {
        using var file = File3dm.FromByteArray(bytes) ?? throw new InvalidDataException("It is not a .3dm file Rhino can read.");
        return Of(file, bytes);
    }

    /// <summary>The fingerprint of the file at <paramref name="path"/> as it is on disk (<see cref="OfBytes"/>).</summary>
    public static Fingerprint OfFile(string path) => OfBytes(File.ReadAllBytes(path));

    private static Fingerprint Of(File3dm f, byte[] bytes) =>
        Entries(f).Add("archive", "version", new ExactHash("archive").Add(ArchiveVersion(bytes)).Finish()).Build();

    /// <summary>The .3dm version in a file's header ("3D Geometry File Format" and the version, right-aligned in 8 characters).</summary>
    internal static long ArchiveVersion(byte[] bytes) =>
        bytes.Length >= 32 && long.TryParse(System.Text.Encoding.ASCII.GetString(bytes, 24, 8).Trim(), out long v) ? v : -1;

    /// <summary>
    /// Checks the file a write builds, as read back, against what it was meant to hold: each object's geometry and
    /// attributes (block members included) and each block definition must serialise as the Model's, normalised as for the
    /// fingerprint. What differs is listed as a loss by kind, so Write never says "no change" for data it would drop.
    /// Text is written as plain text, so it is compared by what it shows (<see cref="TextLook"/>) and its user data, not byte
    /// for byte; SubD (whose data holds a runtime serial) isn't compared.
    /// </summary>
    private static void Audit(Model m, File3dm back, IReadOnlyDictionary<Guid, (GeometryBase Geometry, ObjectAttributes Attributes)> written, List<string> losses, byte[] bytes)
    {
        var kinds = new SortedDictionary<string, int>(StringComparer.Ordinal);
        int attributes = 0, texts = 0, formatted = 0;
        foreach (var (id, (g, a)) in written)
        {
            if (back.Objects.FindId(id) is not { } o) continue; // left out: the build said so
            if (g is TextEntity meantText)
            {
                // Text is written as plain text: its words, height, plane and style must come back as meant, and what it shows
                // (TextLook) must too, or its formatting is lost (a plain text written as plain text loses nothing). Its own data
                // isn't the same bytes, so its user data is compared by itself, as the rest of an object's is below.
                if (o.Geometry is not TextEntity got || got.PlainText != meantText.PlainText || got.TextHeight != meantText.TextHeight
                    || got.Plane != meantText.Plane || got.DimensionStyleId != meantText.DimensionStyleId && back.AllDimStyles.Any(d => d.Id == meantText.DimensionStyleId))
                    texts++;
                else if (!TextLook(got, back.AllDimStyles.FirstOrDefault(d => d.Id == got.DimensionStyleId)).SequenceEqual(TextLook(meantText, m.DimStyles.FirstOrDefault(d => d.Id == meantText.DimensionStyleId))))
                    formatted++;
                if (!Verified(meantText, o.Geometry))
                    kinds[g.GetType().Name] = kinds.GetValueOrDefault(g.GetType().Name) + 1;
            }
            else
            {
                var meant = g.Duplicate();
                Settle(meant);
                Settle(o.Geometry);
                if (!Normalised(meant).AsSpan().SequenceEqual(Normalised(o.Geometry)))
                    kinds[g.GetType().Name] = kinds.GetValueOrDefault(g.GetType().Name) + 1;
            }
            // A block member's own id is reassigned by the write: its attributes are compared without it.
            bool member = o.Attributes.IsInstanceDefinitionObject;
            if (!Normalised(member ? Anonymous(a) : a).AsSpan().SequenceEqual(Normalised(member ? Anonymous(o.Attributes) : o.Attributes))) attributes++;
        }
        foreach (var (kind, n) in kinds)
            losses.Add($"{Describe.Plural(n, kind + " object")} can't be written exactly: RhinoCommon's file writer drops some of {(n == 1 ? "its" : "their")} data (user data, say)");
        if (texts > 0)
            losses.Add($"{Describe.Plural(texts, "text object")} can't be written with {(texts == 1 ? "its" : "their")} words, height, plane or style as {(texts == 1 ? "it is" : "they are")}");
        if (formatted > 0)
            losses.Add($"{Describe.Plural(formatted, "text object")} {(formatted == 1 ? "loses its" : "lose their")} formatting (bold or underlined words, a mask or frame, orientation, scale, wrapping or rotation, say): RhinoCommon's file writer writes text as plain text");
        if (attributes > 0)
            losses.Add($"{Describe.Plural(attributes, "object")} can't keep all {(attributes == 1 ? "its" : "their")} attributes: RhinoCommon's file writer drops some (user data, say)");
        var blocks = new List<string>();
        File3dm? renamed = null; // a definition renamed (or given a new id) on merge is compared under the name and id it was read with
        try
        {
            foreach (var b in m.Blocks)
            {
                if (b.Linked || b.Definition is not { } meant) continue;
                bool other = meant.Name != b.Name || meant.Id != b.Id;
                var file = other ? renamed ??= File3dm.FromByteArray(bytes) ?? throw new InvalidDataException("The built model could not be read back.") : back;
                var d = file.AllInstanceDefinitions.FirstOrDefault(x => x.Id == b.Id);
                if (d is null) continue;
                var ids = d.GetObjectIds();
                if (other)
                {
                    d.Name = meant.Name;
                    d.Id = meant.Id;
                }
                // RhinoCommon leaves a definition's managed user data out of its serialization, so it is compared item by
                // item too: another plug-in's data the writer can't carry is listed (Sol's fourth review of PR #16).
                if (!Normalised(meant, meant.GetObjectIds()).AsSpan().SequenceEqual(Normalised(d, ids)) || !Verified(meant, d)) blocks.Add($"'{b.Name}'");
            }
        }
        finally { renamed?.Dispose(); }
        if (blocks.Count > 0)
            losses.Add($"block definition{(blocks.Count == 1 ? "" : "s")} {string.Join(", ", blocks)} can't be written exactly: RhinoCommon's file writer drops some of {(blocks.Count == 1 ? "its" : "their")} data (its units or user data, say)");
    }

    /// <summary>
    /// What a text shows, value by value (a key per value, for the audit to compare and a test to name): every public
    /// property of the text itself (orientation, dimension scale, rich text, justification, mask, wrapping, rotation,
    /// DrawForward and whatever a later RhinoCommon adds), and its effective dimension style (its parent with its overrides
    /// applied) whole, as the tally compares a member annotation's style. Only identity is set aside: which style entry it
    /// points to and how (the style id, the parent and override objects, the font's table index), checked on its own, and
    /// the effective style's id, index, name and parent. User data is the audit's own check (reading a text's
    /// <c>UserDictionary</c> attaches one), and whether a file holds it isn't what it shows. Taken from a copy, its rich
    /// text settled first: a text just read from a file reports its rich text in another form until it is first asked for.
    /// When in doubt, it differs.
    /// </summary>
    internal static IReadOnlyDictionary<string, UInt128> TextLook(TextEntity text, global::Rhino.DocObjects.DimensionStyle? parent)
    {
        var look = new SortedDictionary<string, UInt128>(StringComparer.Ordinal);
        using var t = (TextEntity)text.Duplicate();
        _ = t.RichText;
        foreach (var p in t.GetType().GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance).OrderBy(p => p.Name, StringComparer.Ordinal))
        {
            if (p.GetIndexParameters().Length > 0 || !p.CanRead || TextIdentity.Contains(p.Name)) continue;
            object? v = null;
            bool read = true;
            try { v = p.GetValue(t); }
            catch (System.Reflection.TargetInvocationException) { read = false; }
            // A value this can't read or compare exactly is unverifiable: it never equals anything, so it is a loss.
            look[p.Name] = (read ? Exact(v) : null) ?? new ExactHash("unverifiable").Add(Guid.NewGuid()).Finish();
        }
        if (parent is null) look["style"] = new ExactHash("style").Add("none").Finish();
        else
        {
            using var effective = t.GetDimensionStyle(parent);
            using var aligned = effective.Duplicate();
            aligned.Id = Guid.Empty;
            aligned.Index = 0;
            aligned.Name = "";
            aligned.ParentId = Guid.Empty;
            look["style"] = new ExactHash("style").Add(Normalised(aligned)).Finish();
        }
        return look;
    }

    /// <summary>A value's exact hash for <see cref="TextLook"/>, or null when it can't be compared exactly (<see cref="Strict"/>).</summary>
    internal static UInt128? Exact(object? v)
    {
        var h = new ExactHash("text");
        return Strict(h, v, 0) ? h.Finish() : null;
    }

    /// <summary>
    /// Adds a value for <see cref="TextLook"/> exactly, or says it can't: scalars, text, ids, colours and serialisable
    /// objects as themselves; a struct (a plane, a point) or a font by every public property, each as strictly (a font's
    /// face, family, weight, bold, italic, underline and the rest; never just its type). Anything else, or a getter that
    /// throws, can't be compared: false.
    /// </summary>
    private static bool Strict(ExactHash h, object? v, int depth)
    {
        switch (v)
        {
            case null: h.Add((string?)null); return true;
            case double d: h.Add(d); return true;
            case float d: h.Add(d); return true;
            case bool b: h.Add(b); return true;
            case string s: h.Add(s); return true;
            case Guid g: h.Add(g); return true;
            case Enum e: h.Add(e.GetType().FullName).Add(e.ToString("D")); return true;
            case System.Drawing.Color c: h.Add((long)c.ToArgb()); return true;
            case ulong u: h.Add(unchecked((long)u)); return true;
            case IConvertible c when v.GetType().IsPrimitive: h.Add(Convert.ToInt64(c, System.Globalization.CultureInfo.InvariantCulture)); return true;
            case global::Rhino.Runtime.CommonObject co: h.Add(Normalised(co)); return true;
        }
        // By properties only where the properties are the whole value: RhinoCommon's planes, points, vectors and intervals,
        // and a font. Any other struct (a System.Numerics.Vector2 keeps its values in fields) or type can't be compared.
        if (depth >= 3 || v is not (Plane or Point3d or Vector3d or Point2d or Vector2d or Interval or global::Rhino.DocObjects.Font)) return false;
        h.Add(v.GetType().FullName);
        foreach (var p in v.GetType().GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance).OrderBy(p => p.Name, StringComparer.Ordinal))
        {
            if (p.GetIndexParameters().Length > 0 || !p.CanRead) continue;
            object? x;
            try { x = p.GetValue(v); }
            catch (System.Reflection.TargetInvocationException) { return false; }
            h.Add(p.Name);
            if (!Strict(h, x, depth + 1)) return false;
        }
        return true;
    }

    private static readonly HashSet<string> TextIdentity = new(StringComparer.Ordinal)
    {
        nameof(TextEntity.DimensionStyleId), nameof(TextEntity.DimensionStyle), nameof(TextEntity.ParentDimensionStyle),
        nameof(TextEntity.HasPropertyOverrides), "FontIndex",
        nameof(TextEntity.IsDocumentControlled), nameof(TextEntity.HasUserData), nameof(TextEntity.UserDictionary), nameof(TextEntity.UserData),
    };

    /// <summary>The fingerprint of a file as read (from disk, or from bytes), without its .3dm version.</summary>
    public static Fingerprint Of(File3dm f) => Entries(f).Build();

    private static Fingerprint.Builder Entries(File3dm f)
    {
        var fp = new Fingerprint.Builder();
        fp.Add("settings", "settings", Properties(new ExactHash("settings"), f.Settings).Finish());
        if (f.Settings.RenderSettings is { } rs) fp.Add("settings", "render", Json(rs, "render"));
        fp.Add("settings", "notes", Properties(new ExactHash("notes"), f.Notes).Finish());
        fp.Add("settings", "earth", Properties(new ExactHash("earth"), f.EarthAnchorPoint).Finish());
        fp.Add("settings", "preview", Preview(f.GetPreviewImage()));
        int cplane = 0;
        foreach (var c in f.AllNamedConstructionPlanes) fp.Add("cplane", $"{cplane++}", Properties(new ExactHash("cplane"), c).Finish());
        // Every other table the file reader lists, so a file holding anything a write wouldn't put there is never "unchanged".
        // (Never AllViews: in RhinoCommon it shares one table with AllNamedViews and, read first, empties both.)
        foreach (var v in f.AllNamedViews) fp.Add("named-view", v.Name ?? "", Properties(new ExactHash("named-view"), v).Finish());
        foreach (var e in f.EmbeddedFiles) fp.Add("embedded", e.Filename ?? e.Id.ToString(), Content("embedded", e));
        foreach (var r in f.RenderMaterials) fp.Add("render", "material:" + Key(r), Content("render", r));
        foreach (var r in f.RenderEnvironments) fp.Add("render", "environment:" + Key(r), Content("render", r));
        foreach (var r in f.RenderTextures) fp.Add("render", "texture:" + Key(r), Content("render", r));
        foreach (var d in f.PlugInData) fp.Add("plug-in", d.PlugInId.ToString(), new ExactHash("plug-in").Add(d.PlugInId).Finish());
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
            else fp.Add(Objects, o.Id.ToString(), Entry(o.Geometry, o.Attributes));
        }
        foreach (var d in f.AllInstanceDefinitions)
        {
            // Member ids are reassigned by every write (AllInstanceDefinitions.Add): they don't count; the members do.
            var ids = d.GetObjectIds();
            var h = new ExactHash("block").Add(Normalised(d, ids));
            foreach (var member in ids.Where(members.ContainsKey).Select(id => Entry(members[id].Geometry, Anonymous(members[id].Attributes))).Order())
                h.Add(member);
            fp.Add("block", d.Id.ToString(), h.Finish());
        }
        return fp;
    }

    /// <summary>
    /// A block member's full content (round 4): its type, its geometry (a settled copy) and its attributes as opennurbs
    /// serialises them, normalised, in full (never a hash), with its own id and every index-valued reference set aside: the
    /// attributes' layer, material and linetype indices and groups, a hatch's pattern index. Those are references, which
    /// the tally resolves and compares beside this (<see cref="DefinitionMember"/>); in the bytes they'd be the same
    /// numbers for different entries once a table is reordered.
    /// </summary>
    internal static string MemberContent(GeometryBase g, ObjectAttributes a)
    {
        using var copy = g.Duplicate();
        if (copy is Hatch h) h.PatternIndex = 0;
        Settle(copy);
        using var attributes = Anonymous(a);
        attributes.LayerIndex = 0;
        attributes.MaterialIndex = 0;
        attributes.LinetypeIndex = 0;
        attributes.RemoveFromAllGroups();
        return copy.GetType().Name + ":" + Convert.ToBase64String(Normalised(copy)) + ":" + Convert.ToBase64String(Normalised(attributes));
    }

    private static UInt128 Entry(GeometryBase g, ObjectAttributes a)
    {
        Settle(g);
        return new ExactHash("entry").Add(g.GetType().Name).Add(Normalised(g)).Add(Normalised(a)).Finish();
    }

    /// <summary>
    /// A block member's attributes without its own id, which every write reassigns (<c>AllInstanceDefinitions.Add</c>):
    /// members count by content. Set through the API on a copy, not found in the bytes.
    /// </summary>
    internal static ObjectAttributes Anonymous(ObjectAttributes a)
    {
        var copy = a.Duplicate();
        copy.ObjectId = Guid.Empty;
        return copy;
    }

    private static UInt128 Json(global::Rhino.Runtime.CommonObject o, string tag) => new ExactHash(tag).Add(Normalised(o)).Finish();

    /// <summary>An entry with no settled serialization of its own (render content, an embedded file): its serialization when
    /// it has one, else its id, kind, name and XML, as far as RhinoCommon exposes them.</summary>
    private static UInt128 Content(string tag, object o)
    {
        var h = new ExactHash(tag).Add(o.GetType().FullName);
        if (o is global::Rhino.Runtime.CommonObject co)
        {
            try { return h.Add(Normalised(co)).Finish(); }
            catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or ArgumentException) { }
        }
        foreach (string name in new[] { "Id", "TypeId", "Name", "Filename", "Xml" })
            if (o.GetType().GetProperty(name) is { } p)
            {
                try { h.Add(name).Add(p.GetValue(o)?.ToString()); }
                catch (System.Reflection.TargetInvocationException) { h.Add(name).Add("?"); }
            }
        return h.Finish();
    }

    private static string Key(object o)
    {
        try { return o.GetType().GetProperty("Id")?.GetValue(o)?.ToString() ?? o.GetHashCode().ToString(System.Globalization.CultureInfo.InvariantCulture); }
        catch (System.Reflection.TargetInvocationException) { return "?"; }
    }

    /// <summary>One value's exact hash, as the settings fingerprint takes it: for checking settings one by one.</summary>
    internal static UInt128 Value(object? value) => Properties(new ExactHash("value"), new Box(value)).Finish();

    /// <summary>An object's exact hash by every public property (as the settings fingerprint takes a settings object): a named view's, say.</summary>
    internal static UInt128 Of(object o) => Properties(new ExactHash("object"), o).Finish();

    private sealed record Box(object? Value);

    /// <summary>
    /// An object's opennurbs serialization, normalised (<see cref="ArchiveNormaliser"/>), with volatile ids zeroed. It never
    /// changes the object: a SubD's cached boxes are serialised, so a settled copy is serialised instead, as its copies below.
    /// </summary>
    internal static byte[] Normalised(global::Rhino.Runtime.CommonObject o, IReadOnlyList<Guid>? members = null)
    {
        if (o is not SubD subd) return ArchiveNormaliser.CanonicalUserData(ArchiveNormaliser.Normalise(Data(o.ToJSON(Options)), members));
        using var settled = (SubD)subd.Duplicate();
        Settle(settled);
        return ArchiveNormaliser.CanonicalUserData(WithoutSerial(settled, ArchiveNormaliser.Normalise(Data(settled.ToJSON(Options)), members)));
    }

    /// <summary>
    /// An object's user data as serialised, one chunk per piece in a canonical order, when each piece attached to it is
    /// accounted for by a chunk of its own in its own bytes: as many chunks as pieces, each chunk's user data id distinct
    /// and one the object holds (<c>UserDataList.Contains</c>), and no managed piece that declines to be written
    /// (ShouldWrite false). Null otherwise: a piece another plug-in's data RhinoCommon leaves out of a definition's
    /// serialization, a piece never written, two chunks of one id (an unbalanced writer can make them stand in for a
    /// missing piece), or bytes that can't be taken apart. Sol's fifth and sixth reviews of PR #16.
    /// </summary>
    internal static IReadOnlyList<byte[]>? CoveredUserData(global::Rhino.Runtime.CommonObject o) => CoveredUserData(o, Normalised(o));

    /// <summary><see cref="CoveredUserData(global::Rhino.Runtime.CommonObject)"/> of <paramref name="o"/> given its normalised bytes (a test hook).</summary>
    internal static IReadOnlyList<byte[]>? CoveredUserData(global::Rhino.Runtime.CommonObject o, byte[] normalised)
    {
        if (ArchiveNormaliser.UserDataPieces(normalised) is not { } pieces || pieces.Count != o.UserData.Count) return null;
        var ids = new HashSet<Guid>();
        foreach (var piece in pieces)
            if (!ids.Add(piece.Id) || !o.UserData.Contains(piece.Id)) return null;
        foreach (var data in o.UserData)
            if (data is { ShouldWrite: false }) return null; // (native pieces enumerate as null)
        return [.. pieces.Select(p => p.Chunk)];
    }

    /// <summary>
    /// The one rule for user data (Sol's fifth and sixth reviews of PR #16): <paramref name="copy"/> (what is compared,
    /// kept or written in <paramref name="original"/>'s place: a remapped member, an aligned table entry, a rebuilt instance,
    /// a definition or object read back; or the original itself) holds the same user data only when every piece on the
    /// ORIGINAL is covered by its own bytes (<see cref="CoveredUserData(global::Rhino.Runtime.CommonObject)"/>, checked before any copy, which may
    /// reset a piece), and the copy's chunks are exactly those. Anything else is unverifiable, so never "the same".
    /// </summary>
    internal static bool Verified(global::Rhino.Runtime.CommonObject original, global::Rhino.Runtime.CommonObject copy) =>
        CoveredUserData(original) is { } mine
        && (ReferenceEquals(original, copy) || ArchiveNormaliser.UserDataPieces(Normalised(copy)) is { } theirs
            && theirs.Count == mine.Count && theirs.Zip(mine).All(z => z.First.Chunk.AsSpan().SequenceEqual(z.Second)));

    /// <summary>
    /// The kinds of <paramref name="original"/>'s user data that fail <see cref="Verified"/> against <paramref name="copy"/>:
    /// a managed piece by its type's name (not written, not in the bytes, or not the same in the copy), a native piece (user
    /// text, say) as "native user data", and "unreadable user data" when the original's bytes can't be taken apart.
    /// </summary>
    internal static IReadOnlyList<string> Unverified(global::Rhino.Runtime.CommonObject original, global::Rhino.Runtime.CommonObject copy)
    {
        var failed = new SortedSet<string>(StringComparer.Ordinal);
        var mine = ArchiveNormaliser.UserDataPieces(Normalised(original));
        var theirs = ArchiveNormaliser.UserDataPieces(Normalised(copy));
        if (mine is null) return ["unreadable user data"];
        static Dictionary<Guid, List<byte[]>> ById(IReadOnlyList<ArchiveNormaliser.UserDataPiece>? pieces) =>
            (pieces ?? []).GroupBy(p => p.Id).ToDictionary(g => g.Key, g => g.Select(p => p.Chunk).ToList());
        var before = ById(mine);
        var after = ById(theirs);
        bool Same(Guid id) => before.TryGetValue(id, out var a) && a.Count == 1 && after.TryGetValue(id, out var b) && b.Count == 1 && a[0].AsSpan().SequenceEqual(b[0]);
        var managed = new HashSet<Guid>();
        foreach (var data in original.UserData)
        {
            if (data is null) continue;
            var id = data.GetType().GUID;
            managed.Add(id);
            if (!data.ShouldWrite || !Same(id)) failed.Add(data.GetType().Name);
        }
        foreach (var id in before.Keys.Where(id => !managed.Contains(id)))
            if (!Same(id)) failed.Add("native user data");
        if (failed.Count == 0 && !Verified(original, copy)) failed.Add("unverifiable user data");
        return [.. failed];
    }

    /// <summary>
    /// An object's own Rhino user dictionary (what <c>UserDictionary</c> returns), read without adding one: that getter
    /// attaches an empty dictionary to an object that has none, which would change a Model's shared data (Sol's third
    /// review of PR #16). Rhino's type exactly: another plug-in's subclass of the user dictionary is its own user data,
    /// carried whole or listed by the audit, never mistaken for this one (fourth review).
    /// </summary>
    internal static global::Rhino.Collections.ArchivableDictionary? DictionaryOf(global::Rhino.Runtime.CommonObject o)
    {
        foreach (var data in o.UserData)
            if (data is global::Rhino.DocObjects.Custom.UserDictionary dictionary && data.GetType() == RhinoDictionary) return dictionary.Dictionary; // (native-only items enumerate as null)
        return null;
    }

    /// <summary>The type of Rhino's own user dictionary (internal to RhinoCommon), as its <c>UserDictionary</c> getter makes it.</summary>
    private static readonly Lazy<Type> rhinoDictionary = new(() =>
    {
        using var probe = new Point(Point3d.Origin);
        _ = probe.UserDictionary;
        return probe.UserData[0].GetType();
    });

    private static Type RhinoDictionary => rhinoDictionary.Value;

    /// <summary>
    /// A SubD's data holds a runtime counter, and CRCs that follow from it, which every read and copy changes, at a place
    /// only SubD's private format knows. The SubD is round-tripped twice through its own serialization (user data and all
    /// stay), and <see cref="ArchiveNormaliser.ClearVolatile"/> clears, only inside its own geometry data chunk, exactly
    /// the bytes that differ between the copies and the CRCs of the chunks holding them; its user data chunks stay byte
    /// for byte. An edit is the same in every copy, so it is never cleared. When the copies can't be compared, nothing is.
    /// The SubD and each copy are settled alike first (<see cref="Settle"/>): its level data serialises cached bounding
    /// boxes, which a copy lacks until they are computed, and a difference there is one the layout doesn't explain.
    /// </summary>
    private static byte[] WithoutSerial(SubD s, byte[] bytes)
    {
        var copies = new List<byte[]>();
        var copy = s;
        for (int k = 0; k < 2; k++)
        {
            if (global::Rhino.Runtime.CommonObject.FromJSON(copy.ToJSON(Options)) is not SubD next) return bytes;
            Settle(next); // as the SubD itself was: a copy lacks its cached boxes until they are computed
            copies.Add(ArchiveNormaliser.Normalise(Data(next.ToJSON(Options))));
            copy = next;
        }
        return ArchiveNormaliser.ClearVolatile(bytes, copies);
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

    /// <summary>Two objects serialise alike (normalised): used to check that render settings copied whole.</summary>
    internal static bool Same(global::Rhino.Runtime.CommonObject a, global::Rhino.Runtime.CommonObject b) =>
        Normalised(a).AsSpan().SequenceEqual(Normalised(b));

    /// <summary>
    /// Geometry caches some derived values (bounding boxes, whether a Brep is solid, whether a mesh is closed) the first
    /// time they are asked for, and serializes them; writing a file, a snapshot or a review asks for them. Settle them
    /// first, so geometry as read, as written and as read back prints alike, whatever was asked of it before. The values
    /// are derived, so this changes nothing the geometry means. (A mesh's closed flag: a snapshot's topology summary sets
    /// it on the Model's shared mesh after its fingerprint was taken, so a write of an open mesh never settled. Its manifold
    /// and solid orientation flags are cached and serialised alike, so they are settled too.)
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
        else if (g is Mesh m)
        {
            _ = m.IsClosed;
            _ = m.IsManifold();
            _ = m.SolidOrientation();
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
                case global::Rhino.Runtime.CommonObject co: h.Add(Normalised(co)); break;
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
