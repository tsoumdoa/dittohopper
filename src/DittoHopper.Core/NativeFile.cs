using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DittoHopper.Core;

/// <summary>
/// The few Windows file operations Write Model needs that .NET doesn't offer: a file opened so nobody else can open it,
/// its identity and version read through that handle, and a rename or delete through the same handle, so the file acted
/// on is the one that was checked. A rename never replaces an existing file.
/// </summary>
public static class NativeFile
{
    /// <summary>A file's identity (volume serial number and file index) and version (length and last write time).</summary>
    public readonly record struct Info(uint Volume, ulong Index, long Length, long WrittenTicks)
    {
        public FileVersion Version => new(Length, WrittenTicks);
    }

    private const uint GenericRead = 0x80000000, Delete = 0x00010000, ReadAttributes = 0x80;
    private const uint OpenExisting = 3, BackupSemantics = 0x02000000;
    private const int FileRenameInfoClass = 3, FileDispositionInfoClass = 4;

    /// <summary>Win32 errors: sharing violation, lock violation, file exists, already exists.</summary>
    public const int SharingViolation = 32, LockViolation = 33, FileExists = 80, AlreadyExists = 183;

    /// <summary>
    /// Opens an existing file for reading, renaming and deleting with no sharing at all: until the handle is closed, no
    /// other program can open, change, rename or delete it. Invalid on failure, with the Win32 error.
    /// </summary>
    public static SafeFileHandle OpenExclusive(string path, out int error)
    {
        var h = CreateFileW(path, GenericRead | Delete | ReadAttributes, 0, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        error = h.IsInvalid ? Marshal.GetLastWin32Error() : 0;
        return h;
    }

    /// <summary>Opens an existing file or folder only to read its attributes, sharing everything (it locks nothing).</summary>
    public static SafeFileHandle OpenForIdentity(string path) =>
        CreateFileW(path, ReadAttributes, 7, IntPtr.Zero, OpenExisting, BackupSemantics, IntPtr.Zero);

    /// <summary>The identity and version of an open file, or null.</summary>
    public static Info? Query(SafeFileHandle h)
    {
        if (h.IsInvalid || !GetFileInformationByHandle(h, out var i)) return null;
        long written = DateTime.FromFileTimeUtc(((long)i.WriteHigh << 32) | i.WriteLow).Ticks;
        return new Info(i.Serial, ((ulong)i.IndexHigh << 32) | i.IndexLow, ((long)i.SizeHigh << 32) | i.SizeLow, written);
    }

    /// <summary>
    /// Renames the open file to <paramref name="fullPath"/> (a full path; same volume), never replacing a file already
    /// there. Returns 0, or the Win32 error (<see cref="AlreadyExists"/> when the name is taken).
    /// </summary>
    public static int Rename(SafeFileHandle h, string fullPath)
    {
        char[] name = fullPath.ToCharArray();
        int root = IntPtr.Size == 8 ? 8 : 4, length = root + IntPtr.Size, text = length + 4;
        int size = text + (name.Length + 1) * 2;
        IntPtr p = Marshal.AllocHGlobal(size);
        try
        {
            for (int i = 0; i < size; i++) Marshal.WriteByte(p, i, 0); // ReplaceIfExists = false; no root directory
            Marshal.WriteInt32(p, length, name.Length * 2);
            Marshal.Copy(name, 0, p + text, name.Length);
            return SetFileInformationByHandle(h, FileRenameInfoClass, p, (uint)size) ? 0 : Marshal.GetLastWin32Error();
        }
        finally
        {
            Marshal.FreeHGlobal(p);
        }
    }

    /// <summary>Marks the open file to be deleted when the handle closes. Returns 0, or the Win32 error.</summary>
    public static int DeleteOnClose(SafeFileHandle h)
    {
        IntPtr p = Marshal.AllocHGlobal(4);
        try
        {
            Marshal.WriteInt32(p, 1);
            return SetFileInformationByHandle(h, FileDispositionInfoClass, p, 4) ? 0 : Marshal.GetLastWin32Error();
        }
        finally
        {
            Marshal.FreeHGlobal(p);
        }
    }

    /// <summary>Where the open file is now, as Windows names it (no <c>\\?\</c> prefix), or null.</summary>
    public static string? FinalPath(SafeFileHandle h)
    {
        var buffer = new char[1024];
        uint n = GetFinalPathNameByHandleW(h, buffer, (uint)buffer.Length, 0);
        if (n == 0 || n >= buffer.Length) return null;
        string path = new(buffer, 0, (int)n);
        return path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) ? @"\\" + path[8..]
            : path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint Attributes, CreatedLow, CreatedHigh, AccessedLow, AccessedHigh, WriteLow, WriteHigh, Serial, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint mode, uint flags, IntPtr template);

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle h, out ByHandleFileInformation info);

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle h, int infoClass, IntPtr info, uint size);

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle h, [Out] char[] path, uint size, uint flags);
}
