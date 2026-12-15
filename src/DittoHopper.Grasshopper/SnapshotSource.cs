using DittoHopper.Core;
using DittoHopper.Rhino;
using Grasshopper.Kernel;
using Rhino;

namespace DittoHopper.Grasshopper;

/// <summary>
/// The models a component reads itself, shared by Open Model, the obsolete Snapshot, Model Diff (its A as a path, its B as
/// a path or the open document) and Write Model (the files on disk). Files are read through <see cref="ModelFiles"/>, the
/// one cache keyed by path and <see cref="FileVersion"/> (length and last write time) that every reader shares, so
/// re-solving never re-reads an unchanged file and two components reading one file read it once; a change on disk expires
/// the owner (<see cref="FileWatch"/>, and the owner's solution-start <see cref="Preflight"/>). A live copy of the open
/// document is cached per document version (<see cref="DocumentChanges"/>), so it is taken again after any change it would
/// see; the owner is expired once edits have paused for <see cref="RefreshDelay"/>. A last-saved model follows the
/// document's saves.
/// <para>
/// Use: <see cref="Begin"/> before a solve, the readers during it, <see cref="End"/> after it; <see cref="Removed"/> and
/// <see cref="ContextChanged"/> from the owner's overrides. Models and snapshots it hands out are never disposed by it,
/// because downstream data may still use them after the cache moves on: dropping an entry lets the GC finalize them.
/// </para>
/// </summary>
public sealed class SnapshotSource(GH_Component owner) : FileWatch.IConsumer
{
    /// <summary>
    /// How long a live snapshot waits after an edit before it is taken again, in milliseconds: edits in a row become
    /// one refresh. Anything else that schedules a solution for a document edit (Model Diff's stale check) waits as long,
    /// since Grasshopper runs a schedule at its shortest delay.
    /// </summary>
    public const int RefreshDelay = 400;

    /// <summary>Live copies of the open document (snapshots for Model Diff's empty B, Models for Open Model).</summary>
    private readonly Dictionary<string, object> cache = [];
    private readonly HashSet<string> used = [];
    /// <summary>The <see cref="ModelFiles"/> entries this solve used.</summary>
    private readonly HashSet<string> usedFiles = new(StringComparer.Ordinal);
    /// <summary>Serial numbers of the documents this solution captured live, and read the last save of.</summary>
    private uint? liveDoc, savedDoc;
    private bool watching, tracking, refreshScheduled;
    private long lastEdit;
    /// <summary>The files the last solve read (or tried to: null for a missing file), at the version it saw.</summary>
    private readonly Dictionary<string, FileVersion?> files = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The same files' versions as of the current solution's start (<see cref="Preflight"/>).</summary>
    private Dictionary<string, FileVersion?> atStart = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The clock the debounce measures quiet periods with, in milliseconds: replaced by tests.</summary>
    internal static Func<long> Clock = () => Environment.TickCount64;

    /// <summary>True when the last solve took a live snapshot of the open document.</summary>
    public bool Live => liveDoc is not null;

    /// <summary>True while it listens to document events (edits, saves, switches).</summary>
    public bool Watching => watching;

    /// <summary>How many times a debounced refresh expired the owner: for tests.</summary>
    public int Refreshes { get; private set; }

    /// <summary>
    /// The open Rhino document a live snapshot reads: the active document, else the one the owner's Grasshopper document
    /// is bound to. On Windows these are the same document; the active one is what the user calls "this document".
    /// </summary>
    public static RhinoDoc? OpenDocument(GH_Component owner) => RhinoDoc.ActiveDoc ?? owner.OnPingDocument()?.RhinoDocument;

    /// <summary>
    /// At the owner's top-level solution start: records the versions of the files the last solve read, as of this start,
    /// and returns true when any of them has changed (or gone) since that solve read it. A stat per file, no reading.
    /// </summary>
    public bool Preflight()
    {
        atStart = files.Keys.ToDictionary(p => p, p => FileVersion.Of(p), StringComparer.OrdinalIgnoreCase);
        return files.Any(f => atStart[f.Key] != f.Value);
    }

    /// <summary>
    /// This solve read a file whose version differs from the one it had at the solution's start (it changed during the
    /// solution): what it read isn't the model as of the start. Every owner asks for a follow-up solution that reads it
    /// again; Model Diff also treats its result as stale. Open Model passes the newer file on (file semantics).
    /// </summary>
    public bool StaleRead { get; private set; }

    /// <summary>True while it watches the files the last solve read.</summary>
    public bool WatchingFiles => tracking;

    /// <summary>How many models were actually taken by this owner (files read, documents captured): for tests of the caching.</summary>
    public int Taken { get; private set; }

    /// <summary>The files the last solve read, and the version each had then (null: missing).</summary>
    public IReadOnlyDictionary<string, FileVersion?> Files => files;

    public void Begin()
    {
        used.Clear();
        usedFiles.Clear();
        files.Clear();
        StaleRead = false;
        liveDoc = savedDoc = null;
    }

    /// <summary>
    /// Forgets what this solve didn't use, and watches the documents it read live or as last saved: only while the
    /// owner is in a loaded definition, never while it is unloaded or closing, even when it is made to solve then.
    /// </summary>
    public void End()
    {
        foreach (var key in cache.Keys.Where(k => !used.Contains(k)).ToList())
            cache.Remove(key);
        ModelFiles.Retain(this, usedFiles);
        bool inContext = InContext();
        Watch((liveDoc is not null || savedDoc is not null) && inContext);
        TrackFiles(inContext);
    }

    /// <summary>The input cleared, possibly with the solver off. Release this reader's models and watches now.</summary>
    public void Release()
    {
        // An empty solve drops this reader's references without disturbing other readers.
        Begin();
        End();
    }

    private void TrackFiles(bool on)
    {
        tracking = on && files.Count > 0;
        FileWatch.Track(this, tracking ? files.Keys : []);
    }

    /// <summary>A file the last solve read changed on disk: called on a worker thread, so it only asks for a refresh.</summary>
    void FileWatch.IConsumer.FileChanged(string fullPath) => Refresh();

    /// <summary>The owner is in a definition that is loaded: not unloaded, not closing, not removed.</summary>
    private bool InContext() => owner.OnPingDocument() is { } doc && doc.Context is not (GH_DocumentContext.Unloaded or GH_DocumentContext.Close);

    /// <summary>A file resolved and checked on the UI thread, ready to be read on a background worker if not cached.</summary>
    public sealed record PreparedFile(string FullPath, FileVersion Version, string Label, string CacheKey, RhinoSnapshot? Cached, LayerPatterns? Layers);

    /// <summary>
    /// The owner's Rhino document (the active one without), live or as last saved, as a snapshot for the diff: v2's live
    /// path, which copies no Model. Throws InvalidOperationException when there is no document, or no last save.
    /// <paramref name="label"/> is "Live" or "Last saved".
    /// </summary>
    public RhinoSnapshot Document(bool saved, out string label, LayerPatterns? layers = null)
    {
        var doc = OpenDocument(owner) ?? throw new InvalidOperationException("There is no active Rhino document.");
        if (!saved)
        {
            liveDoc = doc.RuntimeSerialNumber;
            label = "Live";
            DocumentChanges.Start();
            string lk = layers is { MatchesAll: false } ? "|layers:" + string.Join("\n", layers.Text.Select(t => $"{t.Length}:{t}")) : "";
            return Cached($"doc:{doc.RuntimeSerialNumber}:{DocumentChanges.Count(doc)}{lk}", () => RhinoSnapshot.FromDocument(doc, null, layers));
        }
        return LastSaved(doc, out label).Snapshot;
    }

    /// <summary>
    /// The owner's Rhino document as a Model: a copy taken at its current change count (live), or its file as last saved.
    /// Throws InvalidOperationException when there is no document, or no last save.
    /// </summary>
    public Model DocumentModel(bool saved, out string label)
    {
        var doc = OpenDocument(owner) ?? throw new InvalidOperationException("There is no active Rhino document.");
        if (!saved)
        {
            liveDoc = doc.RuntimeSerialNumber;
            label = "Live";
            DocumentChanges.Start();
            return Cached($"model:{doc.RuntimeSerialNumber}:{DocumentChanges.Count(doc)}", () => ModelReader.FromDocument(doc));
        }
        return LastSaved(doc, out label);
    }

    private Model LastSaved(RhinoDoc doc, out string label)
    {
        savedDoc = doc.RuntimeSerialNumber;
        label = "Last saved";
        string? path = doc.Path;
        if (string.IsNullOrEmpty(path) || !System.IO.File.Exists(path))
            throw new InvalidOperationException(
                "This document has not been saved yet, so there is no last save to compare with. Save it once, then try again.");
        return Read(Path.GetFullPath(path), Path.GetFileName(path) + " (last saved)") ?? throw new IOException($"File not found: {path}");
    }

    /// <summary>A .3dm file's lean diff snapshot, read without opening it; a relative path is relative to the owner's .gh file. Throws IOException.</summary>
    public RhinoSnapshot File(string source, out string label, LayerPatterns? layers = null, CancellationToken cancellation = default)
    {
        var prepared = PrepareFile(source, layers);
        label = prepared.Label;
        if (prepared.Cached is { } hit)
        {
            usedFiles.Add(prepared.CacheKey);
            return hit;
        }
        int reads = ModelFiles.Reads;
        var snap = ModelFiles.GetSnapshot(prepared.FullPath, prepared.Version, null, layers, out string key, cancellation);
        usedFiles.Add(key);
        if (ModelFiles.Reads != reads) Taken++;
        return snap;
    }

    /// <summary>
    /// Resolves <paramref name="source"/>, stats its <see cref="FileVersion"/>, updates watch/staleness tracking, and
    /// checks the shared cache without reading from disk on a miss. Used by async diffing so file I/O runs off the UI thread.
    /// </summary>
    public PreparedFile PrepareFile(string source, LayerPatterns? layers = null)
    {
        var fullPath = Resolve(source);
        string label = Path.GetFileName(fullPath);
        if (FileVersion.Of(fullPath) is not { } version)
        {
            files[fullPath] = null;
            throw new IOException($"File not found: {source}");
        }
        if (atStart.TryGetValue(fullPath, out var start) && start != version) StaleRead = true;
        files[fullPath] = version;
        var cached = ModelFiles.TryGetCachedSnapshot(fullPath, version, null, layers, out string key);
        usedFiles.Add(key);
        return new PreparedFile(fullPath, version, label, key, cached, layers);
    }

    /// <summary>Records that a background file read completed and should be retained and counted in <see cref="Taken"/>.</summary>
    public void NoteBackgroundRead(string cacheKey, bool didRead)
    {
        usedFiles.Add(cacheKey);
        if (didRead) Taken++;
    }

    /// <summary>A .3dm file as a Model, read without opening it; a relative path is relative to the owner's .gh file. Throws IOException.</summary>
    public Model FileModel(string source, out string label)
    {
        var path = Resolve(source);
        label = Path.GetFileName(path);
        return Read(path, null) ?? throw new IOException($"File not found: {source}");
    }

    /// <summary>
    /// The file at <paramref name="fullPath"/> as a Model, or null when it doesn't exist; either way it is watched, so its
    /// creation or a change expires the owner. Throws IOException when it exists but can't be read.
    /// </summary>
    public Model? TryFileModel(string fullPath) => Read(fullPath, null);

    private Model? Read(string fullPath, string? label)
    {
        if (FileVersion.Of(fullPath) is not { } version)
        {
            // Still watched and checked: when the file comes back, the next solution reads it.
            files[fullPath] = null;
            return null;
        }
        if (atStart.TryGetValue(fullPath, out var start) && start != version) StaleRead = true;
        files[fullPath] = version;
        int reads = ModelFiles.Reads;
        var model = ModelFiles.Get(fullPath, version, label, out string key);
        usedFiles.Add(key);
        if (ModelFiles.Reads != reads) Taken++;
        return model;
    }

    private T Cached<T>(string key, Func<T> create) where T : class
    {
        used.Add(key);
        if (!cache.TryGetValue(key, out var s))
        {
            cache[key] = s = create();
            Taken++;
        }
        return (T)s;
    }

    /// <summary>
    /// Strips the quotes Explorer's "Copy as path" adds, and resolves a relative path against the owner's .gh file. A
    /// relative path while the .gh file is unsaved is an error (InvalidOperationException), as for every v3 path input.
    /// </summary>
    public string Resolve(string source)
    {
        try
        {
            string path = WritePaths.Clean(source);
            if (PathIdentity.Invalid(path) is { } invalid) throw new InvalidOperationException(invalid + ".");
            if (Path.IsPathRooted(path) && !Path.IsPathFullyQualified(path))
                throw new InvalidOperationException($"'{path}' is only partly qualified (a drive without a folder, or a folder without a drive): give a full path, or one relative to this Grasshopper file.");
            if (!Path.IsPathRooted(path))
            {
                if (GhFolder(owner) is not { } folder)
                    throw new InvalidOperationException($"'{path}' is relative, and this Grasshopper file isn't saved yet: save it, or give a full path.");
                path = Path.Combine(folder, path);
            }
            return PathIdentity.Canonical(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new IOException($"'{source}' is not a valid path: {ex.Message}");
        }
    }

    /// <summary>The folder of the owner's .gh file, or null while it is unsaved.</summary>
    public static string? GhFolder(GH_Component owner) =>
        owner.OnPingDocument()?.FilePath is { Length: > 0 } gh ? Path.GetDirectoryName(gh) : null;

    private void Watch(bool on)
    {
        if (on == watching) return;
        watching = on;
        if (on)
        {
            DocumentChanges.Start();
            DocumentChanges.Changed += Edited;
            RhinoDoc.EndSaveDocument += OnSaved;
            RhinoDoc.EndOpenDocument += OnSwitched;
            RhinoDoc.NewDocument += OnSwitched;
            RhinoDoc.CloseDocument += OnSwitched;
            RhinoDoc.ActiveDocumentChanged += OnSwitched;
        }
        else
        {
            DocumentChanges.Changed -= Edited;
            RhinoDoc.EndSaveDocument -= OnSaved;
            RhinoDoc.EndOpenDocument -= OnSwitched;
            RhinoDoc.NewDocument -= OnSwitched;
            RhinoDoc.CloseDocument -= OnSwitched;
            RhinoDoc.ActiveDocumentChanged -= OnSwitched;
        }
    }

    /// <summary>A change a snapshot would see expires a live snapshot of that document; the cache key has moved on already.</summary>
    private void Edited(RhinoDoc doc)
    {
        if (doc.RuntimeSerialNumber == liveDoc) Refresh();
    }

    /// <summary>Saving changes the file a last-saved snapshot reads (its cache key follows the file version).</summary>
    private void OnSaved(object? sender, DocumentSaveEventArgs e)
    {
        if (e.Document is { } doc && doc.RuntimeSerialNumber == savedDoc) Refresh();
    }

    /// <summary>Another document may now be the active one: both kinds of document snapshot look again.</summary>
    private void OnSwitched(object? sender, EventArgs e) => Refresh();

    /// <summary>
    /// Expires the owner once edits have paused for <see cref="RefreshDelay"/>, on the UI thread, rather than on every
    /// event: each edit starts the quiet period again. The cache keys decide what is captured again: a live one by the
    /// document's change count, a file one by the file's version.
    /// </summary>
    private void Refresh() => RhinoApp.InvokeOnUiThread(new Action(() =>
    {
        lastEdit = Clock();
        if (refreshScheduled || !CanRefresh() || owner.OnPingDocument() is not { } doc) return;
        refreshScheduled = true;
        Schedule(doc, RefreshDelay);
    }));

    /// <summary>
    /// A pending refresh. When it comes due it checks again that the owner is still in that definition, unlocked, loaded
    /// and listening; and if an edit came since it was asked for, it waits out the rest of the quiet period instead.
    /// </summary>
    private void Schedule(GH_Document doc, int delay) => doc.ScheduleSolution(delay, scheduled =>
    {
        if (!ReferenceEquals(owner.OnPingDocument(), scheduled) || !CanRefresh())
        {
            refreshScheduled = false;
            return;
        }
        long quiet = Clock() - lastEdit;
        if (quiet < RefreshDelay)
        {
            Schedule(scheduled, (int)Math.Max(1, RefreshDelay - quiet));
            return;
        }
        refreshScheduled = false;
        Refreshes++;
        owner.ExpireSolution(false);
    });

    private bool CanRefresh() => (watching || tracking) && !owner.Locked && InContext();

    /// <summary>The owner moved to another definition (pasted): a refresh pending in the old one is dropped there.</summary>
    public void Moved()
    {
        refreshScheduled = false;
        atStart = new(StringComparer.OrdinalIgnoreCase);
    }

    public void Removed()
    {
        Watch(false);
        TrackFiles(false);
        cache.Clear();
        ModelFiles.Release(this);
    }

    public void ContextChanged(GH_DocumentContext context)
    {
        switch (context)
        {
            case GH_DocumentContext.Close:
                Removed();
                break;
            case GH_DocumentContext.Unloaded:
                Watch(false);
                TrackFiles(false);
                break;
            case GH_DocumentContext.Loaded when liveDoc is not null || savedDoc is not null || files.Count > 0:
                // Edits made while the definition was in the background weren't seen.
                Watch(liveDoc is not null || savedDoc is not null);
                TrackFiles(true);
                Refresh();
                break;
        }
    }
}
