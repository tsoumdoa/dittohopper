using System.Buffers;
using System.Buffers.Binary;
using System.IO.Hashing;
using System.Text;

namespace DittoHopper.Core;

/// <summary>
/// Canonical geometry hash: a type tag, then a stream of values, with every coordinate snapped to a grid
/// (usually the model's absolute tolerance) before hashing with xxHash64. Two geometries hash equal when
/// they have the same tag, the same value sequence, and coordinates within one grid cell of each other.
/// A coordinate near a cell boundary can snap either way; that only costs a ladder step, never correctness.
/// </summary>
public sealed class CanonicalHash
{
    private const byte CoordTag = 1, IntTag = 2, TextTag = 3, NullTag = 4;
    private readonly XxHash64 hash = new();
    private readonly double grid;
    private readonly byte[] buffer = new byte[9];

    public CanonicalHash(string typeTag, double grid)
    {
        if (!(grid > 0) || double.IsInfinity(grid))
            throw new ArgumentOutOfRangeException(nameof(grid), "The hash grid must be a positive number.");
        this.grid = grid;
        Span<byte> length = stackalloc byte[4];
        byte[] tag = Encoding.UTF8.GetBytes(typeTag);
        BinaryPrimitives.WriteInt32LittleEndian(length, tag.Length);
        hash.Append(length);
        hash.Append(tag);
    }

    /// <summary>Adds a coordinate, snapped to the grid.</summary>
    public CanonicalHash Add(double coordinate)
    {
        if (!double.IsFinite(coordinate))
            throw new ArgumentOutOfRangeException(nameof(coordinate), "Coordinates must be finite.");
        return Write(CoordTag, checked((long)Math.Round(coordinate / grid, MidpointRounding.AwayFromZero)));
    }

    public CanonicalHash Add(Vec3 p) => Add(p.X).Add(p.Y).Add(p.Z);

    /// <summary>Adds an exact integer, such as a degree, a count or an index.</summary>
    public CanonicalHash Add(long value) => Write(IntTag, value);

    /// <summary>Adds text exactly, length-prefixed; null and empty differ.</summary>
    public CanonicalHash Add(string? text)
    {
        if (text is null)
            return Write(NullTag, 0);
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        Write(TextTag, bytes.Length);
        hash.Append(bytes);
        return this;
    }

    public ulong Finish() => hash.GetCurrentHashAsUInt64();

    private CanonicalHash Write(byte tag, long value)
    {
        buffer[0] = tag;
        BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(1), value);
        hash.Append(buffer);
        return this;
    }
}

/// <summary>Short ids derived from content, so the same inputs give the same ids on every run.</summary>
internal static class StableId
{
    public static string From(string prefix, params string?[] parts)
    {
        var hash = new XxHash64();
        foreach (string? part in parts) AppendPart(hash, part);
        return Finish(prefix, hash);
    }

    public static void AppendPart(XxHash64 hash, string? part)
    {
        if (part is null)
        {
            Span<byte> len = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(len, -1);
            hash.Append(len);
            return;
        }
        int maxBytes = Encoding.UTF8.GetMaxByteCount(part.Length);
        if (maxBytes <= 252)
        {
            Span<byte> buf = stackalloc byte[256];
            int written = Encoding.UTF8.GetBytes(part, buf[4..]);
            BinaryPrimitives.WriteInt32LittleEndian(buf, written);
            hash.Append(buf[..(4 + written)]);
            return;
        }
        byte[] rented = ArrayPool<byte>.Shared.Rent(4 + maxBytes);
        try
        {
            int written = Encoding.UTF8.GetBytes(part, rented.AsSpan(4));
            BinaryPrimitives.WriteInt32LittleEndian(rented, written);
            hash.Append(rented.AsSpan(0, 4 + written));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    public static void AppendGuidN(XxHash64 hash, Guid? id)
    {
        if (id is not { } g)
        {
            Span<byte> len = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(len, -1);
            hash.Append(len);
            return;
        }
        Span<char> chars = stackalloc char[32];
        g.TryFormat(chars, out _, "N");
        Span<byte> buf = stackalloc byte[36];
        BinaryPrimitives.WriteInt32LittleEndian(buf, 32);
        for (int i = 0; i < 32; i++) buf[4 + i] = (byte)chars[i];
        hash.Append(buf);
    }

    public static string Finish(string prefix, XxHash64 hash) =>
        prefix + "-" + hash.GetCurrentHashAsUInt64().ToString("x16");
}
