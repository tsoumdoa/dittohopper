using DittoHopper.Core;
using DittoHopper.Rhino;
using Grasshopper.Kernel;
using Rhino;
using Rhino.FileIO;

namespace DittoHopper.Grasshopper;

/// <summary>
/// The snapshots a component takes itself, shared by Snapshot and Model Diff (its A as a path, its B as a path or the
/// open document). File reads are cached per file version (path, size, last write time), so re-solving never re-reads
/// an unchanged file. A live snapshot is cached per document version (<see cref="DocumentChanges"/>), so it is taken
/// again after any change it would see; the owner is expired <see cref="RefreshDelay"/> after an edit, once edits pause.
/// A last-saved snapshot follows the document's saves.
/// <para>
/// Use: <see cref="Begin"/> before a solve, the readers during it, <see cref="End"/> after it; <see cref="Removed"/> and
/// <see cref="ContextChanged"/> from the owner's overrides. Snapshots it hands out are never disposed by it, because
/// downstream data may still use them after the cache moves on: dropping an entry lets the GC finalize the geometry.
/// </para>
/// </summary>
public sealed class SnapshotSource(GH_Component owner)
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
    private bool watching, refreshScheduled;

    /// <summary>True when the last solve took a live snapshot of the open document.</summary>
    public bool Live => liveDoc is not null;

    /// <summary>How many snapshots were actually taken (files read, documents captured): for tests of the caching.</summary>
    public int Taken { get; private set; }

    public void Begin()
    {
        used.Clear();
        usedViews.Clear();
        liveDoc = savedDoc = null;
    }

    /// <summary>Forgets what this solve didn't use, and watches the documents it read live or as last saved.</summary>
    public void End()
    {
        foreach (var key in cache.Keys.Where(k => !used.Contains(k)).ToList())
            Forget(key);
        foreach (var key in filtered.Keys.Where(k => !usedViews.Contains(k)).ToList())
            filtered.Remove(key);
        Watch(liveDoc is not null || savedDoc is not null);
    }

    /// <summary>
    /// The owner's Rhino document (the active one without), live or as last saved. Throws InvalidOperationException when
    /// there is no document, or no last save. <paramref name="label"/> is "Live" or "Last saved".
    /// </summary>
    public RhinoSnapshot Document(bool saved, out string label)
    {
        var doc = owner.OnPingDocument()?.RhinoDocument ?? RhinoDoc.ActiveDoc
            ?? throw new InvalidOperationException("There is no active Rhino document.");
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
        if (!file.Exists) throw new IOException($"File not found: {path}");
        string key = $"file:{file.FullName.ToUpperInvariant()}:{file.Length}:{file.LastWriteTimeUtc.Ticks}:{label}";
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
    /// Expires the owner once edits pause, on the UI thread, rather than on every event. The cache keys decide what is
    /// captured again: a live one by the document's change count, a file one by the file's version.
    /// </summary>
    private void Refresh() => RhinoApp.InvokeOnUiThread(new Action(() =>
    {
        if (refreshScheduled || owner.Locked || owner.OnPingDocument() is not { } doc) return;
        refreshScheduled = true;
        doc.ScheduleSolution(RefreshDelay, _ =>
        {
            refreshScheduled = false;
            owner.ExpireSolution(false);
        });
    }));

    public void Removed()
    {
        Watch(false);
        ForgetAll();
    }

    public void ContextChanged(GH_DocumentContext context)
    {
        switch (context)
        {
            case GH_DocumentContext.Close:
                Watch(false);
                ForgetAll();
                break;
            case GH_DocumentContext.Unloaded:
                Watch(false);
                break;
            case GH_DocumentContext.Loaded when liveDoc is not null || savedDoc is not null:
                // Edits made while the definition was in the background weren't seen.
                Watch(true);
                Refresh();
                break;
        }
    }
}
