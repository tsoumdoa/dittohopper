using System.Collections.Concurrent;
using System.IO.Hashing;

namespace DittoHopper.Grasshopper;

/// <summary>
/// The version of a .3dm file a snapshot reads: an XxHash64 of its bytes, so a file replaced with one of the same
/// length and the same timestamps still reads as another version.
/// <para>
/// Hashing reads the whole file, so it is done only when a check is due: the first time, when the file's length or
/// times changed, or when the watcher on its folder saw a change to it since the last hash. Otherwise the last hash
/// stands and a check costs one file-system stat, so the solution-start check of every direct file stays cheap however
/// big the model. Reading a new version then reads the file twice (hash, then parse); the second read comes from the
/// OS cache and the parse dominates. A folder that can't be watched (some network shares) has no watcher: its files are
/// hashed at every check, which is slower but never misses a change.
/// </para>
/// </summary>
public static class FileVersions
{
    private sealed class Entry
    {
        public long Length;
        public DateTime Written, Created;
        public ulong Hash;
        public volatile bool Due;
    }

    private static readonly ConcurrentDictionary<string, Entry> entries = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, FileSystemWatcher?> watchers = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The version of the file at <paramref name="fullPath"/>. Throws IOException when it is missing or unreadable.</summary>
    public static ulong Of(string fullPath)
    {
        var info = new FileInfo(fullPath);
        if (!info.Exists) throw new IOException($"File not found: {fullPath}");
        bool watched = Watch(info.DirectoryName!);
        if (watched && entries.TryGetValue(info.FullName, out var known) && !known.Due && known.Length == info.Length
            && known.Written == info.LastWriteTimeUtc && known.Created == info.CreationTimeUtc)
            return known.Hash;
        // Recorded before hashing, so a write while it hashes marks it due again.
        var entry = new Entry { Length = info.Length, Written = info.LastWriteTimeUtc, Created = info.CreationTimeUtc };
        entries[info.FullName] = entry;
        using var stream = new FileStream(info.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.SequentialScan);
        var hash = new XxHash64();
        hash.Append(stream);
        entry.Hash = hash.GetCurrentHashAsUInt64();
        return entry.Hash;
    }

    /// <summary>True when the file is missing, unreadable, or not at <paramref name="version"/> any more.</summary>
    public static bool Changed(string fullPath, ulong version)
    {
        try { return Of(fullPath) != version; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
    }

    /// <summary>True when the watcher saw a change to the file since it was last hashed: for tests.</summary>
    internal static bool IsDue(string fullPath) => entries.TryGetValue(Path.GetFullPath(fullPath), out var e) && e.Due;

    private static bool Watch(string folder) => watchers.GetOrAdd(folder, Create) is not null;

    private static FileSystemWatcher? Create(string folder)
    {
        try
        {
            var w = new FileSystemWatcher(folder)
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime | NotifyFilters.Attributes,
                IncludeSubdirectories = false,
                InternalBufferSize = 1 << 16,
            };
            w.Changed += (_, e) => MarkDue(e.FullPath);
            w.Created += (_, e) => MarkDue(e.FullPath);
            w.Deleted += (_, e) => MarkDue(e.FullPath);
            w.Renamed += (_, e) => { MarkDue(e.FullPath); MarkDue(e.OldFullPath); };
            // Events were lost: every file in the folder is due.
            w.Error += (_, _) =>
            {
                foreach (var (path, entry) in entries)
                    if (string.Equals(Path.GetDirectoryName(path), folder, StringComparison.OrdinalIgnoreCase)) entry.Due = true;
            };
            w.EnableRaisingEvents = true;
            return w;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return null;
        }
    }

    private static void MarkDue(string path)
    {
        if (entries.TryGetValue(path, out var e)) e.Due = true;
    }
}
