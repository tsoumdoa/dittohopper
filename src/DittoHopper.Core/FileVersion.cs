namespace DittoHopper.Core;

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
