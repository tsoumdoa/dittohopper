namespace DittoHopper.Grasshopper;

/// <summary>A .3dm file's version, as Grasshopper's own file components see it: its length and last write time.</summary>
public readonly record struct FileVersion(long Length, long WrittenTicks)
{
    /// <summary>The file's version now, or null when it is missing or unreadable.</summary>
    public static FileVersion? Of(string fullPath)
    {
        try
        {
            var info = new FileInfo(fullPath);
            return info.Exists ? new FileVersion(info.Length, info.LastWriteTimeUtc.Ticks) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }
}

/// <summary>
/// Watches the folders of the files DittoHopper components read, so a change on disk (its length, last write time or
/// name) expires the components that read it. One watcher per folder, shared by the components that read files there
/// and released when the last of them stops (it is unloaded, removed, or reads no file there any more). Components
/// also check each file's version at every solution start, so a missed or late event is caught by the next solution.
/// <para>
/// A watcher that reports an error (its buffer overflowed, or the folder went away) is retired: its files rely on the
/// solution-start check until a component reading them solves again and re-arms it. Events arrive on a worker thread;
/// the components marshal what they do to Rhino's UI thread. Use <see cref="Track"/> and <see cref="Untrack"/> on the UI
/// thread.
/// </para>
/// </summary>
public static class FileWatch
{
    /// <summary>What a component does when a file it read changes: called on a worker thread.</summary>
    public interface IConsumer
    {
        void FileChanged(string fullPath);
    }

    private sealed class Folder
    {
        public FileSystemWatcher? Watcher;
        public readonly Dictionary<IConsumer, HashSet<string>> Files = new(ReferenceEqualityComparer.Instance);
    }

    private static readonly object gate = new();
    private static readonly Dictionary<string, Folder> folders = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Makes <paramref name="consumer"/> watch exactly <paramref name="fullPaths"/>: folders it no longer reads are let
    /// go, and a folder's watcher is created (or re-armed after an error) when it is needed.
    /// </summary>
    public static void Track(IConsumer consumer, IEnumerable<string> fullPaths)
    {
        var byFolder = fullPaths.GroupBy(p => Path.GetDirectoryName(p) ?? "", StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Key.Length > 0)
            .ToDictionary(g => g.Key, g => g.ToHashSet(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
        lock (gate)
        {
            foreach (var (name, folder) in folders.ToList())
                if (!byFolder.ContainsKey(name) && folder.Files.Remove(consumer)) ReleaseIfUnused(name, folder);
            foreach (var (name, files) in byFolder)
            {
                if (!folders.TryGetValue(name, out var folder)) folders[name] = folder = new Folder();
                folder.Files[consumer] = files;
                folder.Watcher ??= Create(name);
            }
        }
    }

    /// <summary>Stops watching anything for <paramref name="consumer"/>.</summary>
    public static void Untrack(IConsumer consumer) => Track(consumer, []);

    /// <summary>How many folder watchers exist, and whether a folder has one: for tests.</summary>
    internal static int Watchers
    {
        get { lock (gate) return folders.Values.Count(f => f.Watcher is not null); }
    }

    internal static FileSystemWatcher? WatcherOf(string folder)
    {
        lock (gate) return folders.TryGetValue(folder, out var f) ? f.Watcher : null;
    }

    private static void ReleaseIfUnused(string name, Folder folder)
    {
        if (folder.Files.Count > 0) return;
        folder.Watcher?.Dispose();
        folders.Remove(name);
    }

    private static FileSystemWatcher? Create(string name)
    {
        try
        {
            var w = new FileSystemWatcher(name)
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                IncludeSubdirectories = false,
            };
            w.Changed += (_, e) => Changed(name, e.FullPath);
            w.Created += (_, e) => Changed(name, e.FullPath);
            w.Deleted += (_, e) => Changed(name, e.FullPath);
            w.Renamed += (_, e) => { Changed(name, e.FullPath); Changed(name, e.OldFullPath); };
            w.Error += (_, _) => Retire(name, w);
            w.EnableRaisingEvents = true;
            return w;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            // Not watchable (a missing folder, some network shares): the solution-start check is all there is.
            return null;
        }
    }

    /// <summary>The watcher failed: retire it. Its files fall back to the solution-start check until a component re-arms it.</summary>
    private static void Retire(string name, FileSystemWatcher w)
    {
        lock (gate)
        {
            if (folders.TryGetValue(name, out var folder) && ReferenceEquals(folder.Watcher, w)) folder.Watcher = null;
        }
        w.Dispose();
    }

    private static void Changed(string name, string fullPath)
    {
        List<IConsumer> consumers;
        lock (gate)
        {
            if (!folders.TryGetValue(name, out var folder)) return;
            consumers = [.. folder.Files.Where(kv => kv.Value.Contains(fullPath)).Select(kv => kv.Key)];
        }
        foreach (var c in consumers) c.FileChanged(fullPath);
    }
}
