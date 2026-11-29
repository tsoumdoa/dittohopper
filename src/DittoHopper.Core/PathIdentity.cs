using System.Runtime.InteropServices;

namespace DittoHopper.Core;

/// <summary>
/// A file's identity as Windows knows it, so two spellings of one file are never taken for two files: Write Model
/// compares targets, backups, files open in Rhino and a Model's own sources through it.
/// <list type="bullet">
/// <item>A file or folder that exists is its volume serial number and file index (<c>GetFileInformationByHandle</c>):
/// the same for an 8.3 name, another casing, a link or junction, a hard link, and a share of the same disk
/// (<c>\\localhost\C$\…</c>).</item>
/// <item>A path that doesn't exist yet is the identity of its nearest existing folder, plus the rest of the path compared
/// without case.</item>
/// </list>
/// Paths Windows would quietly rewrite are rejected rather than interpreted (<see cref="Invalid"/>): extended and device
/// paths (<c>\\?\</c>, <c>\\.\</c>), and names ending in a dot or a space (Windows drops those, so <c>a.3dm.</c> and
/// <c>a.3dm</c> would be one file).
/// </summary>
public static class PathIdentity
{
    /// <summary>A file's identity: <see cref="Volume"/> and <see cref="Index"/> of the nearest existing file or folder,
    /// and <see cref="Rest"/>, the path below it that doesn't exist yet (upper case; empty for an existing file). Both
    /// numbers 0: Windows couldn't say, and <see cref="Rest"/> is the whole full path.</summary>
    public readonly record struct FileKey(uint Volume, ulong Index, string Rest);

    /// <summary>For display and dictionaries of path text only; compare files with <see cref="Of"/> or <see cref="Same"/>.</summary>
    public static readonly StringComparer Comparer = StringComparer.OrdinalIgnoreCase;

    /// <summary>
    /// Why <paramref name="path"/> can't be used as a file path, or null: an extended or device path, or a name ending in
    /// a dot or a space. "." and ".." are ordinary dot segments, resolved as usual.
    /// </summary>
    public static string? Invalid(string path)
    {
        string p = path.Replace('/', '\\');
        if (p.StartsWith(@"\\?\", StringComparison.Ordinal) || p.StartsWith(@"\\.\", StringComparison.Ordinal) || p.StartsWith(@"\??\", StringComparison.Ordinal))
            return $"'{path}' is an extended or device path (\\\\?\\, \\\\.\\): give an ordinary path";
        foreach (string segment in p.Split('\\'))
            if (segment is not ("" or "." or "..") && (segment.EndsWith('.') || segment.EndsWith(' ')))
                return $"'{segment}' in '{path}' ends with a dot or a space, which Windows drops (so it would name another file): remove it";
        return null;
    }

    /// <summary>The identity of the file <paramref name="path"/> names (a full path, valid by <see cref="Invalid"/>).</summary>
    public static FileKey Of(string path)
    {
        string full = Path.GetFullPath(path);
        string existing = full;
        var rest = new Stack<string>();
        while (true)
        {
            if (OperatingSystem.IsWindows())
            {
                using var h = NativeFile.OpenForIdentity(existing);
                if (NativeFile.Query(h) is { } info)
                    return new FileKey(info.Volume, info.Index, string.Join('\\', rest).ToUpperInvariant());
            }
            if (File.Exists(existing) || Directory.Exists(existing)) break; // there, but Windows won't say what it is
            string? parent = Path.GetDirectoryName(existing);
            if (parent is null || parent == existing) break;
            rest.Push(Path.GetFileName(existing));
            existing = parent;
        }
        return new FileKey(0, 0, full.ToUpperInvariant());
    }

    /// <summary>Whether two paths name one file.</summary>
    public static bool Same(string a, string b) => Of(a) == Of(b);

    /// <summary>
    /// The path for display and provenance: full, with what exists of it resolved by Windows (8.3 names long, links
    /// followed, the real casing); the rest appended as given. Not for comparing files: use <see cref="Of"/>.
    /// </summary>
    public static string Canonical(string path)
    {
        string full = Path.GetFullPath(path);
        string existing = full;
        var rest = new Stack<string>();
        while (!File.Exists(existing) && !Directory.Exists(existing))
        {
            string? parent = Path.GetDirectoryName(existing);
            if (parent is null || parent == existing) return full;
            rest.Push(Path.GetFileName(existing));
            existing = parent;
        }
        string resolved = Final(existing) ?? existing;
        while (rest.Count > 0) resolved = Path.Combine(resolved, rest.Pop());
        return resolved;
    }

    /// <summary>The final path of an existing file or folder: links followed, short names long, the real casing.</summary>
    private static string? Final(string path)
    {
        if (!OperatingSystem.IsWindows()) return null;
        using var handle = NativeFile.OpenForIdentity(path);
        if (handle.IsInvalid) return Long(path);
        return NativeFile.FinalPath(handle) ?? Long(path);
    }

    private static string? Long(string path)
    {
        var buffer = new char[1024];
        uint n = GetLongPathNameW(path, buffer, (uint)buffer.Length);
        return n == 0 || n >= buffer.Length ? null : new string(buffer, 0, (int)n);
    }

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetLongPathNameW(string shortPath, [Out] char[] longPath, uint size);
}
