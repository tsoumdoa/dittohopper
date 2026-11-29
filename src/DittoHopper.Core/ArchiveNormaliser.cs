using System.Buffers.Binary;

namespace DittoHopper.Core;

/// <summary>
/// Normalises one object's opennurbs serialization (the bytes of a <c>CommonObject.ToJSON</c> "data" field: a stream of
/// 3dm chunks) for Write Model's exact fingerprint. The fingerprint is the full persisted form; only these, proven
/// volatile on a write/read round trip and carrying no user content, are normalised:
/// <list type="bullet">
/// <item><b>User data copy counts.</b> Each user data header chunk (<c>TCODE_OPENNURBS_CLASS_USERDATA_HEADER</c>, inside a <c>TCODE_OPENNURBS_CLASS_USERDATA</c> chunk after its
/// one-byte version) stores
/// the class id, the user data id, then <c>m_userdata_copycount</c>, a runtime counter opennurbs increments every time the
/// object is copied (so every read and every write moves it). Those 4 bytes are zeroed; the ids, the transform and the
/// user data itself stay.</item>
/// <item><b>Chunk CRCs.</b> A chunk whose type code has the CRC bit ends with a CRC32 of its own content. It is derived
/// from bytes that are all hashed anyway, so it is left out (it would otherwise carry the copy count's change).</item>
/// </list>
/// Chunks are walked where their content is known to be chunks: an object's class chunk and its user data chunk; inside
/// an object's data, a nested object (a Brep's curves and surfaces, say) is recognised by its class chunk followed by a
/// 20-byte class-id chunk, and walked the same way. Data that is exactly one chunk is walked too (its CRC left out).
/// Not normalised, so it differs on every write: a SubD's data holds a runtime serial number that grows with every
/// write and read, at a place only its private format knows; a file holding SubD is rewritten each time (accepted: a
/// needless write, never a missed change). Anything that doesn't parse is kept byte for byte: when in doubt, it
/// differs.
/// </summary>
public static class ArchiveNormaliser
{
    public const uint ClassChunk = 0x00027FFA, ClassId = 0x0002FFFB, ClassData = 0x0002FFFC, UserData = 0x00027FFD, UserDataHeader = 0x0002FFF9;
    private const uint ShortBit = 0x80000000, CrcBit = 0x00008000;

    /// <summary>The offset of the copy count in a user data header: after the class id and the user data id.</summary>
    public const int CopyCountOffset = 32;

    public static byte[] Normalise(ReadOnlySpan<byte> data)
    {
        var output = new List<byte>(data.Length);
        Sequence(data, output);
        return [.. output];
    }

    /// <summary>A run of chunks; stops (keeping the rest raw) at the first thing that isn't one.</summary>
    private static void Sequence(ReadOnlySpan<byte> span, List<byte> output)
    {
        int pos = 0;
        while (pos + 12 <= span.Length)
        {
            if (!TryChunk(span, pos, out uint tcode, out int length))
            {
                Append(output, span[pos..]);
                return;
            }
            int end = Chunk(span, pos, tcode, length, output);
            pos = end;
        }
        Append(output, span[pos..]);
    }

    /// <summary>A chunk's header at <paramref name="pos"/>: its type code and the length of its content (0 for a short chunk).</summary>
    private static bool TryChunk(ReadOnlySpan<byte> span, int pos, out uint tcode, out int length)
    {
        tcode = BinaryPrimitives.ReadUInt32LittleEndian(span[pos..]);
        long value = BinaryPrimitives.ReadInt64LittleEndian(span[(pos + 4)..]);
        length = 0;
        if ((tcode & ShortBit) != 0) return true; // the value is the data
        if (value < 0 || pos + 12 + value > span.Length) return false;
        length = (int)value;
        return true;
    }

    /// <summary>Emits one chunk normalised; returns where it ends.</summary>
    private static int Chunk(ReadOnlySpan<byte> span, int pos, uint tcode, int length, List<byte> output)
    {
        Append(output, span.Slice(pos, 12));
        if ((tcode & ShortBit) != 0) return pos + 12;
        int start = pos + 12, end = start + length;
        bool crc = (tcode & CrcBit) != 0 && length >= 4;
        int contentEnd = crc ? end - 4 : end;
        var content = span[start..contentEnd];
        switch (tcode)
        {
            case ClassChunk:
                Sequence(content, output);
                break;
            case UserData when content.Length > 13 && BinaryPrimitives.ReadUInt32LittleEndian(content[1..]) == UserDataHeader:
                // A versioned chunk: one byte of version, then the header chunk and the data chunk.
                Append(output, content[..1]);
                Sequence(content[1..], output);
                break;
            case UserData:
                Sequence(content, output);
                break;
            case UserDataHeader when content.Length >= CopyCountOffset + 4:
                Append(output, content[..CopyCountOffset]);
                Append(output, [0, 0, 0, 0]); // m_userdata_copycount: a runtime copy counter, not content
                Append(output, content[(CopyCountOffset + 4)..]);
                break;
            case ClassData:
                Raw(content, output);
                break;
            default:
                Raw(content, output);
                break;
        }
        if (crc) Append(output, [0, 0, 0, 0]); // derived from the content above
        return end;
    }

    /// <summary>Object data: kept as it is, except nested objects, which are walked like the outer one.</summary>
    private static void Raw(ReadOnlySpan<byte> span, List<byte> output)
    {
        // Data that is exactly one chunk (an object's data is often one versioned chunk with a CRC): walk it, so its CRC,
        // derived from bytes hashed anyway, doesn't carry a normalised change.
        if (span.Length >= 12 && TryChunk(span, 0, out uint whole, out int wholeLength) && (whole & ShortBit) == 0 && 12 + wholeLength == span.Length)
        {
            Chunk(span, 0, whole, wholeLength, output);
            return;
        }
        int copied = 0;
        for (int i = 0; i + 24 <= span.Length; i++)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(span[i..]) != ClassChunk) continue;
            if (!TryChunk(span, i, out _, out int length) || length < 12) continue;
            // A nested object starts with its class-id chunk: 16 bytes of id and a 4-byte CRC.
            if (BinaryPrimitives.ReadUInt32LittleEndian(span[(i + 12)..]) != ClassId || BinaryPrimitives.ReadInt64LittleEndian(span[(i + 16)..]) != 20) continue;
            Append(output, span[copied..i]);
            copied = Chunk(span, i, ClassChunk, length, output);
            i = copied - 1;
        }
        Append(output, span[copied..]);
    }

    /// <summary>
    /// Zeroes every occurrence of the given ids' 16 bytes: for ids a write is known to reassign (block definition members),
    /// so they don't count.
    /// </summary>
    public static byte[] ZeroIds(byte[] data, IEnumerable<Guid> ids)
    {
        var copy = (byte[])data.Clone();
        Span<byte> id = stackalloc byte[16];
        foreach (var g in ids)
        {
            if (g == Guid.Empty) continue;
            g.TryWriteBytes(id);
            for (int at = copy.AsSpan().IndexOf(id); at >= 0;)
            {
                copy.AsSpan(at, 16).Clear();
                int next = copy.AsSpan(at + 16).IndexOf(id);
                at = next < 0 ? -1 : at + 16 + next;
            }
        }
        return copy;
    }

    private static void Append(List<byte> output, ReadOnlySpan<byte> bytes)
    {
        foreach (byte b in bytes) output.Add(b);
    }
}
