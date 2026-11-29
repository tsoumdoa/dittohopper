using DittoHopper.Core;
using DittoHopper.Rhino;
using Grasshopper.Kernel;
using Rhino;
using Rhino.FileIO;

namespace DittoHopper.Grasshopper;

/// <summary>
/// The snapshots a component takes itself, shared by Snapshot and Model Diff (its A as a path, its B as a path or the
/// open document). File reads are cached per file version (<see cref="FileVersion"/>: length and last write time), so
/// re-solving never re-reads an unchanged file; a change on disk expires the owner (<see cref="FileWatch"/>, and the
/// owner's solution-start <see cref="Preflight"/>). A live snapshot is cached per document version
/// (<see cref="DocumentChanges"/>), so it is taken again after any change it would see; the owner is expired once edits
/// have paused for <see cref="RefreshDelay"/>. A last-saved snapshot follows the document's saves.
/// <para>
/// Use: <see cref="Begin"/> before a solve, the readers during it, <see cref="End"/> after it; <see cref="Removed"/> and
/// <see cref="ContextChanged"/> from the owner's overrides. Snapshots it hands out are never disposed by it, because
/// downstream data may still use them after the cache moves on: dropping an entry lets the GC finalize the geometry.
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

    private readonly Dictionary<string, RhinoSnapshot> cache = [];
    private readonly Dictionary<(RhinoSnapshot, string), RhinoSnapshot> filtered = [];
    private readonly HashSet<string> used = [];
    private readonly HashSet<(RhinoSnapshot, string)> usedViews = [];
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
    /// solution): what it read isn't the model as of the start, so the owner treats its result as stale.
    /// </summary>
    public bool StaleRead { get; private set; }

    /// <summary>
    /// The files this solve read and their versions, as one key: what a follow-up for a file changed during the solution
    /// is tied to, so the same change never asks for a second one.
    /// </summary>
    public string ReadKey => string.Join("|", files.OrderBy(f => f.Key, StringComparer.OrdinalIgnoreCase)
        .Select(f => $"{f.Key}:{f.Value?.Length}:{f.Value?.WrittenTicks}"));

    /// <summary>True while it watches the files the last solve read.</summary>
    public bool WatchingFiles => tracking;

    /// <summary>How many snapshots were actually taken (files read, documents captured): for tests of the caching.</summary>
    public int Taken { get; private set; }

    public void Begin()
    {
        used.Clear();
        usedViews.Clear();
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
            Forget(key);
        foreach (var key in filtered.Keys.Where(k => !usedViews.Contains(k)).ToList())
            filtered.Remove(key);
        bool inContext = InContext();
        Watch((liveDoc is not null || savedDoc is not null) && inContext);
        TrackFiles(inContext);
    }

    /// <summary>The owner's result went away (its input cleared, even with the solver off): stop listening.</summary>
    public void Release()
    {
        liveDoc = savedDoc = null;
        files.Clear();
        Watch(false);
        TrackFiles(false);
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

    /// <summary>
    /// The owner's Rhino document (the active one without), live or as last saved. Throws InvalidOperationException when
    /// there is no document, or no last save. <paramref name="label"/> is "Live" or "Last saved".
    /// </summary>
    public RhinoSnapshot Document(bool saved, out string label)
    {
        var doc = OpenDocument(owner) ?? throw new InvalidOperationException("There is no active Rhino document.");
        if (!saved)
        {
            liveDoc = doc.RuntimeSerialNumber;
            label = "Live";
            DocumentChanges.Start();
            return Cached($"doc:{doc.RuntimeSerialNumber}:{DocumentChanges.Count(doc)}", () => RhinoSnapshot.FromDocument(doc));
        }
        savedDoc = doc.RuntimeSerialNumber;
        label = "Last saved";
        string? path = doc.Path;
        if (string.IsNullOrEmpty(path) || !System.IO.File.Exists(path))
            throw new InvalidOperationException(
                "This document has not been saved yet, so there is no last save to compare with. Save it once, then try again.");
        return FromFile(path, Path.GetFileName(path) + " (last saved)");
    }

    /// <summary>A .3dm file, read without opening it; a relative path is relative to the owner's .gh file. Throws IOException.</summary>
    public RhinoSnapshot File(string source, out string label)
    {
        var path = Resolve(source);
        label = Path.GetFileName(path);
        return FromFile(path, null);
    }

    private RhinoSnapshot FromFile(string path, string? label)
    {
        var file = new FileInfo(path);
        if (FileVersion.Of(file.FullName) is not { } version)
        {
            // Still watched and checked: when the file comes back, the next solution reads it.
            files[file.FullName] = null;
            throw new IOException($"File not found: {path}");
        }
        if (atStart.TryGetValue(file.FullName, out var start) && start != version) StaleRead = true;
        files[file.FullName] = version;
        string key = $"file:{file.FullName.ToUpperInvariant()}:{version.Length}:{version.WrittenTicks}:{label}";
        return Cached(key, () =>
        {
            using var model = File3dm.Read(file.FullName) ?? throw new IOException($"Could not read '{path}' as a Rhino file.");
            return RhinoSnapshot.FromFile(model, label ?? file.Name);
        });
    }

    private RhinoSnapshot Cached(string key, Func<RhinoSnapshot> create)
    {
        used.Add(key);
        if (!cache.TryGetValue(key, out var s))
        {
            cache[key] = s = create();
            Taken++;
        }
        return s;
    }

    /// <summary>Strips the quotes Explorer's "Copy as path" adds, and resolves relative paths against the owner's .gh file.</summary>
    private string Resolve(string source)
    {
        string path = source.Trim().Trim('"');
        if (!Path.IsPathRooted(path) && owner.OnPingDocument()?.FilePath is { Length: > 0 } gh)
            path = Path.Combine(Path.GetDirectoryName(gh)!, path);
        return path;
    }

    /// <summary>Keeps matching layers (and their parents, so paths stay whole) and the objects on matching layers.</summary>
    public RhinoSnapshot Filter(RhinoSnapshot s, LayerPatterns glob)
    {
        var key = (s, string.Join("\n", glob.Text.Select(t => $"{t.Length}:{t}")));
        usedViews.Add(key);
        if (filtered.TryGetValue(key, out var hit)) return hit;

        var model = s.Model;
        var paths = DiffRun.LayerPaths(model);
        var byId = model.Layers.GroupBy(l => l.Id).ToDictionary(g => g.Key, g => g.First());
        var matching = model.Layers.Where(l => glob.Matches(paths.GetValueOrDefault(l.Id))).Select(l => l.Id).ToHashSet();
        var keep = new HashSet<Guid>(matching);
        foreach (var id in matching)
            for (var p = byId[id].ParentId; p is Guid parent && byId.ContainsKey(parent) && keep.Add(parent);)
                p = byId[parent].ParentId;

        var view = s.WithModel(model with
        {
            Layers = [.. model.Layers.Where(l => keep.Contains(l.Id))],
            Objects = [.. model.Objects.Where(o => matching.Contains(o.LayerId))],
        });
        filtered[key] = view;
        return view;
    }

    /// <summary>Drops a cache entry. Never disposes: published data may still use the snapshot.</summary>
    private void Forget(string key)
    {
        if (!cache.Remove(key, out var s)) return;
        foreach (var k in filtered.Keys.Where(k => ReferenceEquals(k.Item1, s)).ToList())
            filtered.Remove(k);
    }

    private void ForgetAll()
    {
        cache.Clear();
        filtered.Clear();
    }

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
        ForgetAll();
    }

    public void ContextChanged(GH_DocumentContext context)
    {
        switch (context)
        {
            case GH_DocumentContext.Close:
                Watch(false);
                TrackFiles(false);
                ForgetAll();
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
