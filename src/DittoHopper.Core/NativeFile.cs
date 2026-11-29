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
    // (Rights used by the staging file and the lock: see CreateExclusive and OpenExclusive.)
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
        var h = CreateFileW(path, GenericRead | Delete | ReadAttributes | ReadControl, 0, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        error = h.IsInvalid ? Marshal.GetLastWin32Error() : 0;
        return h;
    }

    private const uint GenericWrite = 0x40000000, ReadControl = 0x00020000, WriteDac = 0x00040000, WriteOwner = 0x00080000, Synchronize = 0x00100000;

    /// <summary>
    /// Creates a new file (never an existing one) and holds it with no sharing, with every right a staging file needs: its
    /// bytes, its streams and its security written, then renamed into place or deleted, all through this one handle.
    /// Invalid on failure, with the Win32 error (<see cref="FileExists"/> when the name is taken).
    /// </summary>
    public static SafeFileHandle CreateExclusive(string path, out int error)
    {
        var h = CreateFileW(path, GenericRead | GenericWrite | Delete | ReadAttributes | ReadControl | WriteDac | WriteOwner, 0, IntPtr.Zero, 1 /* CREATE_NEW */, 0, IntPtr.Zero);
        error = h.IsInvalid ? Marshal.GetLastWin32Error() : 0;
        return h;
    }

    /// <summary>
    /// Deletes the open file now, through its handle: marked for deletion, then the handle closed, which frees its name at
    /// once (this must be the file's only handle). Returns 0, or the Win32 error (the handle is left open then).
    /// </summary>
    public static int DeleteNow(SafeFileHandle h)
    {
        int error = DeleteOnClose(h);
        if (error == 0) h.Dispose();
        return error;
    }

    /// <summary>
    /// Sends a file to the Recycle Bin, with no dialog of any kind (no confirmation, progress or error UI). False, with why,
    /// when its drive has no Recycle Bin (a network share, some removable drives), when the file is too large for the bin
    /// (Windows would then delete it for good: more than 5% of the drive, the bin's smallest default share), or when
    /// Windows doesn't recycle it; the file is then left where it is.
    /// </summary>
    public static bool Recycle(string path, out string why)
    {
        why = "";
        string full = Path.GetFullPath(path);
        string root = Path.GetPathRoot(full) ?? "";
        var info = new RecycleBinInfo { Size = Marshal.SizeOf<RecycleBinInfo>() };
        bool available = BinAvailable?.Invoke(full) ?? SHQueryRecycleBinW(root, ref info) == 0;
        if (!available)
        {
            why = "its drive has no Recycle Bin";
            return false;
        }
        try
        {
            if (new FileInfo(full).Length > new DriveInfo(root).TotalSize / 20)
            {
                why = "it is too large for the Recycle Bin";
                return false;
            }
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            why = "its size or drive can't be read";
            return false;
        }
        var op = new FileOperation { Function = 3 /* FO_DELETE */, From = full + "\0\0", Flags = 0x4 | 0x10 | 0x40 | 0x200 | 0x400 /* silent, no confirmation, allow undo, no mkdir confirmation, no error UI */ };
        int result = SHFileOperationW(ref op);
        if (result != 0 || op.Aborted != 0 || File.Exists(full))
        {
            why = $"Windows didn't recycle it (error 0x{result:x})";
            return false;
        }
        return true;
    }

    /// <summary>Test hook: whether a path's drive has a Recycle Bin (here: none, as on a network share).</summary>
    internal static Func<string, bool>? BinAvailable;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct FileOperation
    {
        public IntPtr Window;
        public uint Function;
        public string From;
        public string? To;
        public ushort Flags;
        public int Aborted;
        public IntPtr NameMappings;
        public string? Title;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RecycleBinInfo
    {
        public int Size;
        public long Bytes, Items;
    }

    [DllImport("shell32", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperationW(ref FileOperation operation);

    [DllImport("shell32", CharSet = CharSet.Unicode)]
    private static extern int SHQueryRecycleBinW(string root, ref RecycleBinInfo info);

    /// <summary>Forces what was written through the handle to the disk.</summary>
    public static bool Flush(SafeFileHandle h) => FlushFileBuffers(h);

    /// <summary>
    /// The named data streams of an open file (<c>:name:$DATA</c>, the unnamed main stream left out), read through its
    /// handle. Null when Windows can't list them.
    /// </summary>
    public static IReadOnlyList<string>? Streams(SafeFileHandle h)
    {
        int size = 64 * 1024;
        IntPtr buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (!GetFileInformationByHandleEx(h, 7 /* FileStreamInfo */, buffer, (uint)size))
                return Marshal.GetLastWin32Error() == 38 /* ERROR_HANDLE_EOF: no streams */ ? [] : null;
            var names = new List<string>();
            for (int at = 0; ;)
            {
                int next = Marshal.ReadInt32(buffer, at);
                int length = Marshal.ReadInt32(buffer, at + 4);
                string name = Marshal.PtrToStringUni(buffer + at + 24, length / 2);
                if (name != "::$DATA") names.Add(name);
                if (next == 0) break;
                at += next;
            }
            return names;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>Reads a named stream of an open file (<c>:name:$DATA</c>) through its handle.</summary>
    public static byte[] ReadStream(SafeFileHandle file, string stream)
    {
        using var s = Relative(file, stream, GenericRead, 1 /* FILE_OPEN */);
        long length = RandomAccess.GetLength(s);
        var bytes = new byte[length];
        for (int read = 0; read < length;)
        {
            int n = RandomAccess.Read(s, bytes.AsSpan(read), read);
            if (n == 0) break;
            read += n;
        }
        return bytes;
    }

    /// <summary>Writes a new named stream on an open file (<c>:name:$DATA</c>) through its handle.</summary>
    public static void WriteStream(SafeFileHandle file, string stream, byte[] bytes)
    {
        using var s = Relative(file, stream, GenericWrite, 2 /* FILE_CREATE */);
        RandomAccess.Write(s, bytes, 0);
        if (FailStreamFlush || !FlushFileBuffers(s)) throw new IOException($"The stream {stream} couldn't be flushed to disk.");
    }

    /// <summary>Test hook: every stream flush fails, as on a disk that can't take it.</summary>
    internal static bool FailStreamFlush;

    /// <summary>
    /// The file system of the volume an open file is on ("NTFS", "ReFS", "FAT32", "exFAT"…), or null when Windows can't say.
    /// </summary>
    public static string? FileSystem(SafeFileHandle h)
    {
        var name = new char[64];
        return GetVolumeInformationByHandleW(h, null, 0, out _, out _, out _, name, (uint)name.Length) ? new string(name).TrimEnd('\0') : null;
    }

    /// <summary>A stream of an open file, opened relative to its handle (so the file's own no-sharing lock still holds).</summary>
    private static SafeFileHandle Relative(SafeFileHandle file, string stream, uint access, uint disposition)
    {
        IntPtr text = Marshal.StringToHGlobalUni(stream);
        IntPtr name = Marshal.AllocHGlobal(IntPtr.Size * 2);
        try
        {
            Marshal.WriteInt16(name, 0, (short)(stream.Length * 2));
            Marshal.WriteInt16(name, 2, (short)(stream.Length * 2));
            Marshal.WriteIntPtr(name, IntPtr.Size, text);
            var attributes = new ObjectAttributes
            {
                Length = Marshal.SizeOf<ObjectAttributes>(), RootDirectory = file.DangerousGetHandle(), ObjectName = name, Attributes = 0x40, // case-insensitive
            };
            int status = NtCreateFile(out var h, access | Synchronize, ref attributes, out _, IntPtr.Zero, 0x80, 7, disposition,
                0x20 | 0x40 /* synchronous, not a directory */, IntPtr.Zero, 0);
            if (status != 0)
            {
                h.Dispose();
                throw new IOException($"The stream {stream} couldn't be opened (NTSTATUS 0x{status:x8}).");
            }
            return h;
        }
        finally
        {
            Marshal.FreeHGlobal(name);
            Marshal.FreeHGlobal(text);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ObjectAttributes
    {
        public int Length;
        public IntPtr RootDirectory, ObjectName;
        public uint Attributes;
        public IntPtr SecurityDescriptor, SecurityQualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock
    {
        public IntPtr Status, Information;
    }

    [DllImport("ntdll")]
    private static extern int NtCreateFile(out SafeFileHandle handle, uint access, ref ObjectAttributes attributes, out IoStatusBlock status,
        IntPtr allocation, uint fileAttributes, uint share, uint disposition, uint options, IntPtr ea, uint eaLength);

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool FlushFileBuffers(SafeFileHandle h);

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle h, int infoClass, IntPtr info, uint size);

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeInformationByHandleW(SafeFileHandle h, char[]? volume, uint volumeSize, out uint serial,
        out uint maxComponent, out uint flags, char[] fileSystem, uint fileSystemSize);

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
