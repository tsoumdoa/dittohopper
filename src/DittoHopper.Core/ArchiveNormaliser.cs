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
/// such an object differs on every write and its file is rewritten each time. A SubD's runtime counter is cleared
/// separately, only where its layout is proven (<see cref="ClearVolatile"/>). A needless write, never a missed change.
/// </summary>
public static class ArchiveNormaliser
{
    public const uint ClassChunk = 0x00027FFA, ClassId = 0x0002FFFB, ClassData = 0x0002FFFC, UserData = 0x00027FFD, UserDataHeader = 0x0002FFF9,
        ClassEnd = 0x80027FFF;
    private const uint ShortBit = 0x80000000, CrcBit = 0x00008000;

    /// <summary>A class id chunk's content: the class uuid and its CRC.</summary>
    public const int ClassIdLength = 20;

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

    /// <summary>One piece of an object's user data as serialised: its user data id (from its header) and its whole chunk.</summary>
    public sealed record UserDataPiece(Guid Id, byte[] Chunk);

    /// <summary>
    /// An object's (normalised) serialization taken apart, only in the layout opennurbs writes: exactly one class chunk,
    /// holding its class id (a 16-byte uuid and its CRC), its data (at least its 4-byte CRC), its user data chunks (each a
    /// version byte, then a header chunk holding its class id and its user data id, then its own chunks) and its end chunk
    /// (a short chunk whose value is 0), with nothing before, between or after them. Null for anything else (a suffix, an
    /// unknown chunk, a user data chunk without its header, a truncation): when in doubt, it isn't taken apart.
    /// </summary>
    private static (int Own, List<UserDataPiece> UserData, int End)? Layout(ReadOnlySpan<byte> data)
    {
        if (!Header(data, 0, out uint tcode, out int length) || tcode != ClassChunk || 12 + length != data.Length) return null;
        var span = data.Slice(12, length);
        var pieces = new List<UserDataPiece>();
        int pos = 0, step = 0, own = 0, end = 0; // step 0: the class id is next, 1: its data, 2: user data or the end, 3: ended
        while (pos < span.Length)
        {
            if (step == 3 || !Header(span, pos, out uint inner, out int size)) return null;
            int chunk = 12 + size;
            switch (step)
            {
                case 0 when inner == ClassId && size == ClassIdLength: step = 1; break;
                case 1 when inner == ClassData && size >= 4: step = 2; own = 12 + pos + chunk; break; // its data, then its CRC
                case 2 when inner == UserData:
                    if (UserDataId(span.Slice(pos + 12, size)) is not { } id) return null;
                    pieces.Add(new UserDataPiece(id, span.Slice(pos, chunk).ToArray()));
                    break;
                case 2 when inner == ClassEnd && BinaryPrimitives.ReadInt64LittleEndian(span[(pos + 4)..]) == 0: step = 3; end = 12 + pos; break;
                default: return null;
            }
            pos += chunk;
        }
        if (step != 3) return null;
        pieces.Sort((x, y) => x.Chunk.AsSpan().SequenceCompareTo(y.Chunk));
        return (own, pieces, end);
    }

    /// <summary>A user data chunk's user data id: its version byte, then a whole header chunk holding the class id and then it.</summary>
    private static Guid? UserDataId(ReadOnlySpan<byte> content) =>
        Header(content, 1, out uint tcode, out int length) && tcode == UserDataHeader && length >= 32 && 13 + length <= content.Length
            ? new Guid(content.Slice(13 + 16, 16))
            : null;

    /// <summary>
    /// The user data of an object's (normalised) serialization, one piece per chunk, each with its user data id, in a
    /// canonical order (an object's user data is a set: RhinoCommon's own copy of it attaches the pieces in another order);
    /// null when the bytes aren't the layout opennurbs writes (<see cref="Layout"/>).
    /// </summary>
    public static IReadOnlyList<UserDataPiece>? UserDataPieces(ReadOnlySpan<byte> data) => Layout(data)?.UserData;

    /// <summary>
    /// An object's serialization with only the order of its top-level user data chunks made canonical: its class id and data
    /// exactly as they are, then its user data sorted, then its end. A copy or a write may attach the same pieces in another
    /// order (Sol's fifth review of PR #16: user text and a dictionary read back reversed). Unchanged when the bytes aren't
    /// the layout opennurbs writes.
    /// </summary>
    public static byte[] CanonicalUserData(byte[] data)
    {
        if (Layout(data) is not { } layout || layout.UserData.Count < 2) return data;
        return [.. data.AsSpan(0, layout.Own), .. layout.UserData.SelectMany(p => p.Chunk), .. data.AsSpan(layout.End)];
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

    /// <summary>
    /// Clears what varies between a SubD's serialization and its own round trips (<paramref name="copies"/>): its
    /// <c>GeometryContentSerialNumber</c>, a runtime counter every read and copy moves, and the CRC that follows from it.
    /// Nothing is cleared unless the serialization and every copy parse as the known SubD layout
    /// (<see cref="SubDLayout"/>), in the same places, with their CRCs checked; and every byte that differs between them
    /// is inside that counter or that CRC, and the counter does differ. Then the counter's 8 bytes are cleared, exactly the
    /// field the layout bounds (a counter that carries, 0xFF to 0x100, changes a byte no copy changed), never beyond it, and
    /// the CRC with them. Anything else (another layout, another length, a malformed or truncated archive, a difference
    /// anywhere else) leaves the bytes as they are: the file is compared raw and rewritten, never wrongly skipped. User
    /// data is never touched. Never throws.
    /// </summary>
    public static byte[] ClearVolatile(byte[] bytes, IReadOnlyList<byte[]> copies)
    {
        if (copies.Count == 0 || copies.Any(c => c is null || c.Length != bytes.Length)) return bytes;
        if (SubDLayout.Parse(bytes) is not { } layout) return bytes;
        foreach (var c in copies)
            if (SubDLayout.Parse(c) != layout) return bytes; // both parsed, and laid out the same
        var differs = new List<int>();
        for (int i = 0; i < bytes.Length; i++)
        {
            if (!copies.Any(c => c[i] != bytes[i])) continue;
            if (!layout.InSerial(i) && !layout.InCrc(i)) return bytes; // a difference the layout doesn't explain
            differs.Add(i);
        }
        if (!differs.Any(layout.InSerial)) return bytes; // nothing volatile proven (a CRC alone differing is unexplained)
        var result = (byte[])bytes.Clone();
        result.AsSpan(layout.Serial, 8).Clear(); // the counter, as the layout bounds it
        result.AsSpan(layout.Crc, 4).Clear(); // derived from the counter
        return result;
    }

    /// <summary>
    /// Where a serialised SubD keeps its runtime counter (<see cref="Serial"/>, 8 bytes) and the CRC derived from it
    /// (<see cref="Crc"/>, 4 bytes), found by parsing the layout opennurbs writes (<c>ON_SubD::Write</c>,
    /// <c>ON_SubDimple::Write</c>), every chunk bounded by its parent:
    /// <list type="bullet">
    /// <item>a class chunk, exactly the whole serialization, whose content is a chunk sequence: its class id, its class data,
    /// then user data and its end (never looked into);</item>
    /// <item>the class data (with a CRC): a presence byte, 1, then exactly one anonymous chunk (with a CRC) to its end;</item>
    /// <item>the anonymous chunk: version 1.<c>minor</c>, the level count, three maximum ids, a bounding box (48 bytes), one
    /// anonymous chunk per level, and then by minor version: (1) a byte and the texture mapping tag's chunk, (2) the
    /// symmetry's chunk, (3) the 8-byte <c>GeometryContentSerialNumber</c>, (4) a bool, a uuid, a bool and the face
    /// packing hash's chunk, to its end exactly. A minor version above 4 isn't known: no layout.</item>
    /// </list>
    /// A chunk's CRC covers the bytes written directly in it, not its nested chunks (measured): the class data's and the
    /// anonymous chunk's CRCs are checked that way, so a damaged archive has no layout. Null when anything doesn't parse.
    /// </summary>
    public readonly record struct SubDLayout(int Serial, int Crc)
    {
        public bool InSerial(int i) => i >= Serial && i < Serial + 8;
        public bool InCrc(int i) => i >= Crc && i < Crc + 4;

        public const uint Anonymous = 0x40008000;
        public const int KnownMinor = 4;

        public static SubDLayout? Parse(byte[] bytes)
        {
            try
            {
                return Read(bytes);
            }
            catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException or OverflowException)
            {
                return null; // never: every read is bounded; but a parse failure is only ever "no layout"
            }
        }

        private static SubDLayout? Read(byte[] b)
        {
            // The class chunk is the whole serialization.
            if (!Long(b, 0, b.Length, ClassChunk, crc: false, out int start, out int end) || end != b.Length) return null;
            // Its content: the class id, the class data, then the rest (user data, its end) as whole chunks to its end.
            int pos = start;
            if (!Long(b, pos, end, ClassId, crc: true, out _, out int next)) return null;
            pos = next;
            if (!Long(b, pos, end, ClassData, crc: true, out int dataStart, out int dataEnd)) return null;
            for (int p = dataEnd; p < end;)
            {
                if (!Header(b.AsSpan(0, end), p, out _, out int length)) return null;
                p += 12 + length;
                if (p == end) break;
            }
            // The class data: the presence byte (1: a SubD with content), then one anonymous chunk, to its CRC exactly.
            int dataContentEnd = dataEnd - 4;
            if (dataContentEnd - dataStart < 1 + 12 + 4 + 8 || b[dataStart] != 1) return null;
            if (!Long(b, dataStart + 1, dataContentEnd, Anonymous, crc: true, out int s, out int e) || e != dataContentEnd) return null;
            if (!CrcHolds(b, dataStart, dataEnd, [(dataStart + 1, e)])) return null;

            // The anonymous chunk: version, counts, ids, box, levels, then by minor version.
            int contentEnd = e - 4;
            pos = s;
            if (!Int(b, ref pos, contentEnd, out int major) || major != 1) return null;
            if (!Int(b, ref pos, contentEnd, out int minor) || minor < 0 || minor > KnownMinor) return null;
            if (!Int(b, ref pos, contentEnd, out int levels) || levels < 0) return null;
            if (!Skip(ref pos, contentEnd, 12 + 48)) return null; // three maximum ids; the bounding box
            var nested = new List<(int From, int To)>();
            // Each other child (a level, the texture tag, the symmetry): an anonymous chunk inside its parent whose CRC holds
            // over its whole content (measured: they hold no nested chunks), a level beginning with version 1.
            bool Child(ref int at, bool level = false)
            {
                if (!Long(b, at, contentEnd, Anonymous, crc: true, out int from, out int to)) return false;
                if (!CrcHolds(b, from, to, [])) return false;
                if (level && (to - from < 8 + 4 || BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(from, 4)) != 1)) return false;
                nested.Add((at, to));
                at = to;
                return true;
            }
            for (int l = 0; l < levels; l++)
                if (!Child(ref pos, level: true)) return null;
            // The face packing hash: version 1.x, two bytes, then (a count, a leaf hash chunk) for vertices, edges and faces
            // (measured: 8, 12, 6 for a box); its CRC leaves those chunks out, and each holds its own.
            bool Hash(ref int at)
            {
                if (!Long(b, at, contentEnd, Anonymous, crc: true, out int from, out int to)) return false;
                int end = to - 4, p = from;
                if (!Int(b, ref p, end, out int version) || version != 1 || !Skip(ref p, end, 4 + 2)) return false;
                var hashes = new List<(int From, int To)>();
                while (p < end)
                {
                    if (hashes.Count == 3 || !Skip(ref p, end, 4)) return false;
                    if (!Long(b, p, end, Anonymous, crc: true, out int hashFrom, out int hashTo) || !CrcHolds(b, hashFrom, hashTo, [])) return false;
                    hashes.Add((p, hashTo));
                    p = hashTo;
                }
                if (!CrcHolds(b, from, to, hashes)) return false;
                nested.Add((at, to));
                at = to;
                return true;
            }
            int serial = -1;
            if (minor >= 1 && !(Skip(ref pos, contentEnd, 1) && Child(ref pos))) return null; // texture domain; mapping tag
            if (minor >= 2 && !Child(ref pos)) return null; // symmetry
            if (minor >= 3)
            {
                serial = pos;
                if (!Skip(ref pos, contentEnd, 8)) return null;
            }
            if (minor >= 4 && !(Skip(ref pos, contentEnd, 1 + 16 + 1) && Hash(ref pos))) return null; // symmetric; packing id; sync; hash
            if (pos != contentEnd || serial < 0) return null;
            if (!CrcHolds(b, s, e, nested)) return null;
            return new SubDLayout(serial, contentEnd);
        }

        /// <summary>A long chunk of type <paramref name="tcode"/> at <paramref name="pos"/>, inside [.., <paramref name="limit"/>), with a CRC when asked (and room for it).</summary>
        private static bool Long(byte[] b, int pos, int limit, uint tcode, bool crc, out int start, out int end)
        {
            start = end = 0;
            if (!Header(b.AsSpan(0, limit), pos, out uint t, out int length) || t != tcode || (t & ShortBit) != 0) return false;
            if (((t & CrcBit) != 0) != crc || (crc && length < 4)) return false;
            start = pos + 12;
            end = start + length;
            return true;
        }

        private static bool Int(byte[] b, ref int pos, int limit, out int value)
        {
            value = 0;
            if (limit - pos < 4) return false;
            value = BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(pos, 4));
            pos += 4;
            return true;
        }

        private static bool Skip(ref int pos, int limit, int count)
        {
            if (limit - pos < count) return false;
            pos += count;
            return true;
        }

        /// <summary>Whether the CRC at the end of [<paramref name="start"/>, <paramref name="end"/>) is that of its direct bytes (its nested chunks left out).</summary>
        private static bool CrcHolds(byte[] b, int start, int end, IReadOnlyList<(int From, int To)> nested)
        {
            uint crc = 0;
            int pos = start;
            foreach (var (from, to) in nested)
            {
                crc = Crc32.Append(crc, b.AsSpan(pos, from - pos));
                pos = to;
            }
            crc = Crc32.Append(crc, b.AsSpan(pos, end - 4 - pos));
            return crc == BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(end - 4, 4));
        }
    }

    /// <summary>
    /// A block definition's serialization normalised for comparing with another definition (round 3, item 1): its member
    /// list cleared (<see cref="Normalise"/>), and its own id, found where the layout puts it, cleared with the CRCs of the
    /// chunks around it. Nowhere else is an id touched: the same id in user data, say, is data and stays. Null when the
    /// field isn't exactly where the layout says (<see cref="OwnIdField"/>): the caller then treats the definitions as
    /// different. When in doubt, it differs.
    /// </summary>
    public static byte[]? NormaliseDefinition(byte[] data, IReadOnlyList<Guid> members, Guid own)
    {
        if (!OwnIdField(data, own, out int idAt, out var crcs)) return null;
        var bytes = Normalise(data, members);
        if (bytes.Length != data.Length || !bytes.AsSpan(idAt, 16).SequenceEqual(own.ToByteArray())) return null;
        bytes.AsSpan(idAt, 16).Clear();
        foreach (int c in crcs) bytes.AsSpan(c, 4).Clear();
        return bytes;
    }

    /// <summary>
    /// Where a block definition's own id is in its serialization (opennurbs 8, <c>ON_InstanceDefinition::Write</c>, measured
    /// on Rhino 8): a class chunk that is the whole serialization, holding its class id chunk and then its class data chunk;
    /// the class data is one anonymous chunk (<see cref="AnonymousChunk"/>, and the class data's CRC); that chunk's content
    /// is its version as two ints, major and minor (exactly 1.0), then the model component attributes chunk
    /// (<see cref="AttributesChunk"/>, <c>WriteModelComponentAttributes</c>), whose content is its version, two ints (exactly
    /// 1 and 0), a bool (0 or 1), the "has an id" bool (1), then the 16-byte id, which must be <paramref name="own"/>. Every chunk type and
    /// version is required as measured (round 4, item 3): an unrecognised layout is not guessed at. Every chunk is bounded by
    /// its parent. <paramref name="crcs"/>: the CRCs of the attributes chunk and the chunks that enclose it. False anywhere
    /// else, and then nothing is cleared.
    /// </summary>
    public const uint AnonymousChunk = 0x40008000, AttributesChunk = 0x40008002;

    public static bool OwnIdField(ReadOnlySpan<byte> d, Guid own, out int idAt, out List<int> crcs)
    {
        idAt = -1;
        crcs = [];
        if (!Header(d, 0, out uint tcode, out int length) || tcode != ClassChunk || 12 + length != d.Length) return false;
        int pos = 12, end = 12 + length;
        if (!Header(d, pos, out tcode, out length) || tcode != ClassId || pos + 12 + length > end) return false;
        pos += 12 + length;
        if (!Header(d, pos, out tcode, out int dataLength) || tcode != ClassData || pos + 12 + dataLength > end) return false;
        bool dataCrc = (tcode & CrcBit) != 0;
        int dataStart = pos + 12, dataEnd = dataStart + dataLength;
        if (!Header(d, dataStart, out uint inner, out int innerLength) || inner != AnonymousChunk
            || 12 + innerLength + (dataCrc ? 4 : 0) != dataLength || innerLength < 8 + 12)
            return false;
        int innerStart = dataStart + 12, innerEnd = innerStart + innerLength;
        // The definition chunk's version, major and minor, exactly as measured: 1.0 (round 5, item 3).
        if (BinaryPrimitives.ReadInt32LittleEndian(d.Slice(innerStart, 4)) != 1 || BinaryPrimitives.ReadInt32LittleEndian(d.Slice(innerStart + 4, 4)) != 0)
            return false;
        int at = innerStart + 8;
        if (!Header(d, at, out uint attributes, out int attributesLength) || attributes != AttributesChunk
            || at + 12 + attributesLength > innerEnd || attributesLength < 10 + 16 + 4)
            return false;
        int content = at + 12;
        if (BinaryPrimitives.ReadInt32LittleEndian(d.Slice(content, 4)) != 1 || BinaryPrimitives.ReadInt32LittleEndian(d.Slice(content + 4, 4)) != 0
            || d[content + 8] > 1 || d[content + 9] != 1
            || !d.Slice(content + 10, 16).SequenceEqual(own.ToByteArray()))
            return false;
        idAt = content + 10;
        crcs.Add(content + attributesLength - 4);
        if ((inner & CrcBit) != 0 && innerLength >= 4) crcs.Add(innerEnd - 4);
        if (dataCrc) crcs.Add(dataEnd - 4);
        return true;
    }

    /// <summary>The CRC-32 opennurbs puts on its chunks (zlib's).</summary>
    public static class Crc32
    {
        private static readonly uint[] Table = Enumerable.Range(0, 256).Select(n =>
        {
            uint c = (uint)n;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
            return c;
        }).ToArray();

        /// <summary>The CRC of what <paramref name="crc"/> covered followed by <paramref name="data"/> (0 for nothing yet).</summary>
        public static uint Append(uint crc, ReadOnlySpan<byte> data)
        {
            uint c = ~crc;
            foreach (byte x in data) c = Table[(c ^ x) & 0xFF] ^ (c >> 8);
            return ~c;
        }
    }

    private static void Append(List<byte> output, ReadOnlySpan<byte> bytes)
    {
        foreach (byte b in bytes) output.Add(b);
    }
}
