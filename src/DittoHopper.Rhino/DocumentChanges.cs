using Rhino.DocObjects;
using Rhino.DocObjects.Tables;
using RhinoDoc = Rhino.RhinoDoc;

namespace DittoHopper.Rhino;

/// <summary>
/// Counts the changes to each open document that a snapshot of it would see, so a live snapshot can tell later whether
/// its document has moved on (<see cref="RhinoSnapshot.DocumentVersion"/>). Started by the first live snapshot. Use on
/// Rhino's UI thread.
/// <para>
/// The events are exactly what <see cref="RhinoSnapshot.FromDocument"/> reads: the object table (lights included) and
/// object attributes; the layer (and current layer), material, linetype, group, hatch pattern, dimension style and
/// block tables; and the units and tolerances. Reading anything new there means subscribing to its event here.
/// RhinoCommon has no catch-all document change event, and headless documents raise none of these.
/// </para>
/// </summary>
public static class DocumentChanges
{
    private static readonly Dictionary<uint, long> counts = [];
    private static readonly Dictionary<uint, string> settings = [];
    private static bool started;

    private static readonly HashSet<uint> closed = [];

    /// <summary>Raised after a change to a document is counted.</summary>
    public static event Action<RhinoDoc>? Changed;

    /// <summary>Raised when a document closes, after it is recorded as closed (<see cref="IsClosed"/>).</summary>
    public static event Action<RhinoDoc>? Closed;

    /// <summary>
    /// Subscribes once; later calls do nothing. Started before the first solution that could capture a document
    /// (Grasshopper loading DittoHopper, or the first DittoHopper component added to a definition), so an edit in that
    /// first solution is counted too.
    /// </summary>
    public static void Start()
    {
        if (started) return;
        started = true;
        Subscribe(true);
    }

    /// <summary>Unsubscribes, as if never started: for tests of a cold start.</summary>
    internal static void Stop()
    {
        if (!started) return;
        started = false;
        Subscribe(false);
    }

    /// <summary>True once <see cref="Start"/> subscribed.</summary>
    public static bool Started => started;

    private static void Subscribe(bool on)
    {
        if (on)
        {
            RhinoDoc.AddRhinoObject += OnObject;
            RhinoDoc.DeleteRhinoObject += OnObject;
            RhinoDoc.UndeleteRhinoObject += OnObject;
            RhinoDoc.ReplaceRhinoObject += OnReplace;
            RhinoDoc.ModifyObjectAttributes += OnAttributes;
            RhinoDoc.LightTableEvent += OnLight;
            RhinoDoc.LayerTableEvent += OnLayer;
            RhinoDoc.MaterialTableEvent += OnMaterial;
            RhinoDoc.LinetypeTableEvent += OnLinetype;
            RhinoDoc.GroupTableEvent += OnGroup;
            RhinoDoc.HatchPatternTableEvent += OnHatch;
            RhinoDoc.DimensionStyleTableEvent += OnDimStyle;
            RhinoDoc.InstanceDefinitionTableEvent += OnBlock;
            RhinoDoc.CloseDocument += OnClose;
            RhinoDoc.DocumentPropertiesChanged += OnProperties;
            RhinoDoc.UserStringChanged += OnUserString;
        }
        else
        {
            RhinoDoc.AddRhinoObject -= OnObject;
            RhinoDoc.DeleteRhinoObject -= OnObject;
            RhinoDoc.UndeleteRhinoObject -= OnObject;
            RhinoDoc.ReplaceRhinoObject -= OnReplace;
            RhinoDoc.ModifyObjectAttributes -= OnAttributes;
            RhinoDoc.LightTableEvent -= OnLight;
            RhinoDoc.LayerTableEvent -= OnLayer;
            RhinoDoc.MaterialTableEvent -= OnMaterial;
            RhinoDoc.LinetypeTableEvent -= OnLinetype;
            RhinoDoc.GroupTableEvent -= OnGroup;
            RhinoDoc.HatchPatternTableEvent -= OnHatch;
            RhinoDoc.DimensionStyleTableEvent -= OnDimStyle;
            RhinoDoc.InstanceDefinitionTableEvent -= OnBlock;
            RhinoDoc.CloseDocument -= OnClose;
            RhinoDoc.DocumentPropertiesChanged -= OnProperties;
            RhinoDoc.UserStringChanged -= OnUserString;
        }
    }

    private static void OnObject(object? _, RhinoObjectEventArgs e) => Heard(e.TheObject?.Document);
    private static void OnReplace(object? _, RhinoReplaceObjectEventArgs e) => Heard(e.Document);
    private static void OnAttributes(object? _, RhinoModifyObjectAttributesEventArgs e) => Heard(e.Document);
    private static void OnLight(object? _, LightTableEventArgs e) => Heard(e.Document);
    private static void OnLayer(object? _, LayerTableEventArgs e) => Heard(e.Document);
    private static void OnMaterial(object? _, MaterialTableEventArgs e) => Heard(e.Document);
    private static void OnLinetype(object? _, LinetypeTableEventArgs e) => Heard(e.Document);
    private static void OnGroup(object? _, GroupTableEventArgs e) => Heard(e.Document);
    private static void OnHatch(object? _, HatchPatternTableEventArgs e) => Heard(e.Document);
    private static void OnDimStyle(object? _, DimStyleTableEventArgs e) => Heard(e.Document);
    private static void OnBlock(object? _, InstanceDefinitionTableEventArgs e) => Heard(e.Document);
    private static void OnClose(object? _, global::Rhino.DocumentEventArgs e) => NoteClosed(e.Document);
    private static void OnUserString(object? _, RhinoDoc.UserStringChangedArgs e) => Heard(e.Document);

    private static void OnProperties(object? _, global::Rhino.DocumentEventArgs e)
    {
        // Only the settings a snapshot reads count: other document properties don't change a diff.
        if (e.Document is { } doc && !Equals(Read(doc), settings.GetValueOrDefault(doc.RuntimeSerialNumber))) Heard(doc);
    }

    /// <summary>
    /// An edit as a subscribed event reports it: counted only once tracking has started, as in Rhino. Headless documents
    /// raise no events, so tests that need this behaviour call it themselves.
    /// </summary>
    public static void Heard(RhinoDoc? doc)
    {
        if (started) Note(doc);
    }

    /// <summary>The number of changes counted for <paramref name="doc"/> so far.</summary>
    public static long Count(RhinoDoc doc) => counts.GetValueOrDefault(doc.RuntimeSerialNumber);

    /// <summary>
    /// Every document's change count, which documents are open (headless ones included) and which have closed, as of
    /// now: what a solution captures when it starts, so it can judge a live snapshot against the model as it was then,
    /// whatever changes during it.
    /// </summary>
    public static Moment Capture()
    {
        var open = new HashSet<uint>(RhinoDoc.OpenDocuments(true).Select(d => d.RuntimeSerialNumber));
        Prune(open);
        return new(new Dictionary<uint, long>(counts), new HashSet<uint>(closed), open);
    }

    /// <summary>
    /// Forgets documents that are no longer open: their counts, settings and close markers. A document whose close is
    /// in progress is still open, so its marker stays until it is gone; once gone, "not open" says the same. So the
    /// history, and the cost of a capture, follow the open documents, not the session.
    /// </summary>
    private static void Prune(IReadOnlySet<uint> open)
    {
        foreach (var sn in counts.Keys.Where(k => !open.Contains(k)).ToList()) counts.Remove(sn);
        foreach (var sn in settings.Keys.Where(k => !open.Contains(k)).ToList()) settings.Remove(sn);
        closed.RemoveWhere(k => !open.Contains(k));
    }

    /// <summary>True while anything is recorded for the document: for tests of the pruning.</summary>
    internal static bool Knows(uint serialNumber) =>
        counts.ContainsKey(serialNumber) || settings.ContainsKey(serialNumber) || closed.Contains(serialNumber);

    /// <summary>The documents' change counts, opens and closes at one moment (<see cref="Capture"/>).</summary>
    public sealed class Moment(IReadOnlyDictionary<uint, long> counts, IReadOnlySet<uint> closed, IReadOnlySet<uint> open)
    {
        /// <summary>
        /// True when a live snapshot of document <paramref name="serial"/>, taken at <paramref name="version"/>, doesn't
        /// describe that document as it was at this moment: the document was closed or not open then (a document
        /// disposed without a close event isn't open either), or the snapshot was taken at another change count, before
        /// later edits or after edits made since this moment. Judged from this record alone, never by looking the
        /// document up now, so a document that goes away after this moment doesn't change the answer.
        /// </summary>
        public bool Outdates(uint serial, long version) =>
            closed.Contains(serial) || !open.Contains(serial) || counts.GetValueOrDefault(serial) != version;
    }

    /// <summary>Records the settings a snapshot read, so a later properties change is compared with them.</summary>
    internal static void Seen(RhinoDoc doc) => settings[doc.RuntimeSerialNumber] = Read(doc);

    /// <summary>Counts a change to <paramref name="doc"/>. The events above call it; tests on headless documents call it themselves.</summary>
    public static void Note(RhinoDoc? doc)
    {
        if (doc is null) return;
        uint sn = doc.RuntimeSerialNumber;
        counts[sn] = counts.GetValueOrDefault(sn) + 1;
        settings[sn] = Read(doc);
        Changed?.Invoke(doc);
    }

    /// <summary>
    /// Records that <paramref name="doc"/> is closing: a live snapshot of it no longer describes anything open. The
    /// CloseDocument event calls it, while the document still exists; tests on headless documents call it themselves.
    /// </summary>
    public static void NoteClosed(RhinoDoc? doc)
    {
        if (doc is null || !closed.Add(doc.RuntimeSerialNumber)) return;
        Closed?.Invoke(doc);
    }

    /// <summary>
    /// True once the document with this runtime serial number has closed, while it still exists (serial numbers are never
    /// reused). Once the document is gone the marker is pruned; it is then not found by its serial number at all.
    /// </summary>
    public static bool IsClosed(uint serialNumber) => closed.Contains(serialNumber);

    /// <summary>
    /// The document settings a snapshot or a written file holds: units and tolerances (relative too), page units and
    /// tolerances, the base point, the notes and the earth anchor. A properties change that moves any of them counts.
    /// </summary>
    private static string Read(RhinoDoc doc) => string.Join("|", doc.ModelUnitSystem, R(doc.ModelAbsoluteTolerance), R(doc.ModelAngleToleranceRadians),
        R(doc.ModelRelativeTolerance), doc.PageUnitSystem, R(doc.PageAbsoluteTolerance), R(doc.PageAngleToleranceRadians), R(doc.PageRelativeTolerance),
        doc.ModelBasepoint.ToString("R", System.Globalization.CultureInfo.InvariantCulture), doc.Notes ?? "",
        R(doc.EarthAnchorPoint?.EarthBasepointLatitude ?? 0), R(doc.EarthAnchorPoint?.EarthBasepointLongitude ?? 0), R(doc.EarthAnchorPoint?.EarthBasepointElevation ?? 0));

    private static string R(double v) => v.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
}
