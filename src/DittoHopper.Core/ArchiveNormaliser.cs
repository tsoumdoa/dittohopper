using System.Buffers.Binary;

namespace DittoHopper.Core;

/// <summary>
/// Normalises one object's opennurbs serialization (the bytes of a <c>CommonObject.ToJSON</c> "data" field: a stream of
/// 3dm chunks) for Write Model's exact fingerprint. Only fields whose meaning is known are touched, found by parsing the
/// archive's structure; everything else, every user data payload included, is kept byte for byte. When in doubt, it
/// differs. Normalised, each proven volatile on a write/read round trip:
/// <list type="bullet">
/// <item><b>User data copy counts.</b> An object's class chunk holds its data, then one chunk per piece of user data: a
/// version byte, a header chunk (<c>TCODE_OPENNURBS_CLASS_USERDATA_HEADER</c>: the class id, the user data id, then
/// <c>m_userdata_copycount</c>), then the user data's own chunks. The copy count is a runtime counter opennurbs moves on
/// every copy, read and write; what it means is only whether the user data is copied at all (0: never), so a positive
/// count becomes 1 and 0 stays 0. The header chunk's CRC, derived from the count, is left out. The user data's own chunks
/// are kept as they are.</item>
/// <item><b>Block definition members.</b> Their ids are reassigned by every write. Given the definition's member ids,
/// only the member list in the definition's own data (a count, then exactly those ids in order) is cleared, and the CRCs
/// around it, derived from it, left out. The same ids anywhere else are kept.</item>
/// </list>
/// Not normalised: user data inside an object's own data (a Brep face's, say) is part of that object's opaque data, so
/// such an object differs on every write and its file is rewritten each time; likewise a SubD, whose data holds a runtime
/// serial number at a place only its private format knows. A needless write, never a missed change.
/// </summary>
public static class ArchiveNormaliser
{
    public const uint ClassChunk = 0x00027FFA, ClassId = 0x0002FFFB, ClassData = 0x0002FFFC, UserData = 0x00027FFD, UserDataHeader = 0x0002FFF9;
    private const uint ShortBit = 0x80000000, CrcBit = 0x00008000;

    /// <summary>The offset of the copy count in a user data header: after the class id and the user data id.</summary>
    public const int CopyCountOffset = 32;

    /// <param name="data">An object's serialization.</param>
    /// <param name="members">A block definition's member ids, in its order: their list in its data is cleared.</param>
    public static byte[] Normalise(ReadOnlySpan<byte> data, IReadOnlyList<Guid>? members = null)
    {
        var output = new List<byte>(data.Length);
        int pos = 0;
        while (Header(data, pos, out uint tcode, out int length))
        {
            if (tcode == ClassChunk)
            {
                Append(output, data.Slice(pos, 12));
                Class(data.Slice(pos + 12, length), output, members);
            }
            else Append(output, data.Slice(pos, 12 + length));
            pos += 12 + length;
        }
        Append(output, data[pos..]);
        return [.. output];
    }

    /// <summary>
    /// A complete chunk's header at <paramref name="pos"/>: its type code and the length of its content (0 for a short
    /// chunk, whose value is in the header). False when what is there isn't a whole chunk. Overflow-safe.
    /// </summary>
    private static bool Header(ReadOnlySpan<byte> span, int pos, out uint tcode, out int length)
    {
        tcode = 0;
        length = 0;
        if (pos < 0 || span.Length - pos < 12) return false;
        tcode = BinaryPrimitives.ReadUInt32LittleEndian(span[pos..]);
        if ((tcode & ShortBit) != 0) return true; // the 8 bytes after the code are its value
        long value = BinaryPrimitives.ReadInt64LittleEndian(span[(pos + 4)..]);
        if (value < 0 || value > span.Length - pos - 12) return false;
        length = (int)value;
        return true;
    }

    /// <summary>An object's class chunk: its class id, its data, its user data chunks, its end.</summary>
    private static void Class(ReadOnlySpan<byte> span, List<byte> output, IReadOnlyList<Guid>? members)
    {
        int pos = 0;
        while (Header(span, pos, out uint tcode, out int length))
        {
            var content = span.Slice(pos + 12, length);
            Append(output, span.Slice(pos, 12));
            if (tcode == UserData) Userdata(content, output);
            else if (tcode == ClassData && members is { Count: > 0 }) Members(content, (tcode & CrcBit) != 0, output, members);
            else Append(output, content);
            pos += 12 + length;
        }
        Append(output, span[pos..]);
    }

    /// <summary>One piece of user data: its version byte and header chunk (the copy count normalised), then its own chunks as they are.</summary>
    private static void Userdata(ReadOnlySpan<byte> span, List<byte> output)
    {
        if (!Header(span, 1, out uint tcode, out int length) || tcode != UserDataHeader)
        {
            Append(output, span);
            return;
        }
        bool crc = (tcode & CrcBit) != 0;
        var body = span.Slice(13, length);
        if (crc) body = body[..^Math.Min(4, body.Length)];
        if (body.Length < CopyCountOffset + 4)
        {
            Append(output, span);
            return;
        }
        Append(output, span[..13]);
        Append(output, body[..CopyCountOffset]);
        int count = BinaryPrimitives.ReadInt32LittleEndian(body[CopyCountOffset..]);
        Span<byte> normal = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(normal, count > 0 ? 1 : count); // copied, or never
        Append(output, normal);
        Append(output, body[(CopyCountOffset + 4)..]);
        if (crc) Append(output, [0, 0, 0, 0]); // derived from the count above
        Append(output, span[(13 + length)..]);
    }

    /// <summary>
    /// A block definition's data: its member list (a count, then exactly the member ids in order) cleared, inside the one
    /// versioned chunk the data is, with the CRCs derived from it left out. Kept as it is when the list isn't found.
    /// </summary>
    private static void Members(ReadOnlySpan<byte> span, bool crc, List<byte> output, IReadOnlyList<Guid> members)
    {
        var body = crc && span.Length >= 4 ? span[..^4] : span;
        var copy = body.ToArray();
        bool cleared;
        if (Header(copy, 0, out uint inner, out int length) && (inner & ShortBit) == 0 && 12 + length == copy.Length)
        {
            int end = (inner & CrcBit) != 0 && length >= 4 ? 12 + length - 4 : 12 + length;
            cleared = ClearList(copy.AsSpan(12, end - 12), members);
            if (cleared && end < copy.Length) copy.AsSpan(end, 4).Clear(); // the inner chunk's CRC
        }
        else cleared = ClearList(copy, members);
        Append(output, copy);
        if (crc && span.Length >= 4) Append(output, cleared ? [0, 0, 0, 0] : span[^4..]);
    }

    /// <summary>Clears the ids of the first run "count, then exactly these ids in order"; true when there was one.</summary>
    private static bool ClearList(Span<byte> span, IReadOnlyList<Guid> ids)
    {
        var pattern = new byte[4 + 16 * ids.Count];
        BinaryPrimitives.WriteInt32LittleEndian(pattern, ids.Count);
        for (int i = 0; i < ids.Count; i++) ids[i].TryWriteBytes(pattern.AsSpan(4 + 16 * i, 16));
        int at = span.IndexOf(pattern);
        if (at < 0) return false;
        span.Slice(at + 4, 16 * ids.Count).Clear();
        return true;
    }

    private static void Append(List<byte> output, ReadOnlySpan<byte> bytes)
    {
        foreach (byte b in bytes) output.Add(b);
    }
}
