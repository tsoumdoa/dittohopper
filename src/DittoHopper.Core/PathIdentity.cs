using System.Runtime.InteropServices;

namespace DittoHopper.Core;

/// <summary>
/// One name for one file, so two spellings of a path are never taken for two files: Write Model compares targets,
/// backups, files open in Rhino and a Model's own sources through it. <see cref="Canonical"/> makes a path full, drops a
/// <c>\\?\</c> prefix, and resolves what exists of it on disk through Windows (8.3 short names to long ones, symbolic
/// links and junctions to their targets, the real casing); what doesn't exist yet is appended as given. Compare the
/// results with <see cref="Comparer"/> (case-insensitive, as Windows file names are).
/// </summary>
public static class PathIdentity
{
    public static readonly StringComparer Comparer = StringComparer.OrdinalIgnoreCase;

    public static bool Same(string a, string b) => Comparer.Equals(Canonical(a), Canonical(b));

    public static string Canonical(string path)
    {
        string full = Strip(Path.GetFullPath(Strip(path)));
        // The longest part of the path that exists, resolved by Windows; the rest appended as given.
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

    /// <summary>The <c>\\?\</c> and <c>\\?\UNC\</c> prefixes off.</summary>
    private static string Strip(string path) =>
        path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) ? @"\\" + path[8..]
        : path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..]
        : path;

    /// <summary>The final path of an existing file or folder: links followed, short names long, the real casing.</summary>
    private static string? Final(string path)
    {
        if (!OperatingSystem.IsWindows()) return null;
        // FILE_FLAG_BACKUP_SEMANTICS opens folders too; no access rights asked, so nothing is locked.
        using var handle = CreateFileW(path, 0, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero, FileMode.Open, 0x02000000, IntPtr.Zero);
        if (handle.IsInvalid) return Long(path);
        var buffer = new char[1024];
        uint n = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
        if (n == 0 || n >= buffer.Length) return Long(path);
        return Strip(new string(buffer, 0, (int)n));
    }

    private static string? Long(string path)
    {
        var buffer = new char[1024];
        uint n = GetLongPathNameW(path, buffer, (uint)buffer.Length);
        return n == 0 || n >= buffer.Length ? null : new string(buffer, 0, (int)n);
    }

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string name, uint access, FileShare share, IntPtr security,
        FileMode mode, uint flags, IntPtr template);

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(Microsoft.Win32.SafeHandles.SafeFileHandle handle, [Out] char[] path, uint size, uint flags);

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetLongPathNameW(string shortPath, [Out] char[] longPath, uint size);
}
