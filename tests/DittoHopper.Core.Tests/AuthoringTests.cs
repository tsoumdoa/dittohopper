using System.Text;
using DittoHopper.Core;
using Xunit;

namespace DittoHopper.Core.Tests;

/// <summary>
/// v3a's Rhino-free parts: the path template's tokens, path sanitising and collisions, the per-file plan (new, no change,
/// changed, blocked), the exact fingerprint's ordering, name-based ids, and the plan's verdicts.
/// </summary>
public sealed class AuthoringTests
{
    private static readonly TemplateValues Structure = new("tower", "Structure::Columns", 2);

    // ---- Tokens ----

    [Fact]
    public void TokensResolveIgnoringCaseAndBracesDoubleAsLiterals()
    {
        Assert.Equal("out/tower-Structure-Columns-2.3dm", PathTemplate.Resolve("out/{File}-{name}-{INDEX}.3dm", Structure));
        Assert.Equal("{File} is tower", PathTemplate.Resolve("{{File}} is {File}", Structure));
        Assert.Equal("a}b", PathTemplate.Resolve("a}}b", Structure));
        Assert.Equal("plain.3dm", PathTemplate.Resolve("plain.3dm", Structure));
        Assert.True(PathTemplate.HasTokens("out/{Name}.3dm"));
        Assert.False(PathTemplate.HasTokens("out/{{Name}}.3dm"));
    }

    [Fact]
    public void AnUnknownTokenOrAMissingValueIsAnErrorThatNamesIt()
    {
        Assert.Contains("{Part}", Assert.Throws<TemplateException>(() => PathTemplate.Resolve("out/{Part}.3dm", Structure)).Message);
        Assert.Contains("{File}", Assert.Throws<TemplateException>(() => PathTemplate.Resolve("{File}.3dm", new TemplateValues(null, "x", 0))).Message);
        Assert.Contains("{Name}", Assert.Throws<TemplateException>(() => PathTemplate.Resolve("{Name}.3dm", new TemplateValues("f", "", 0))).Message);
        Assert.Throws<TemplateException>(() => PathTemplate.Resolve("out/{Name.3dm", Structure));
        Assert.Throws<TemplateException>(() => PathTemplate.Resolve("out/Name}.3dm", Structure));
    }

    [Fact]
    public void NamesAreMadeSafeForAFileName()
    {
        Assert.Equal("Structure-Columns", PathTemplate.SafeName("Structure::Columns"));
        Assert.Equal("A-B-C", PathTemplate.SafeName("A::B::C"));
        Assert.Equal("Level 3 (east).v2", PathTemplate.SafeName("Level 3 (east).v2"));
    }

    /// <summary>
    /// Sol's probe 3: a token value that would be more or less than one file name (a dot segment, a separator, a character
    /// a file name can't hold, a trailing dot or space that Windows drops, a device name) is an error naming it, never
    /// quietly replaced, so it can't escape the folder or alias another file.
    /// </summary>
    [Theory]
    [InlineData(".."), InlineData("."), InlineData("x/y"), InlineData(@"x\y"), InlineData("a:b"), InlineData("a*b"), InlineData("a?b"),
     InlineData("a\"b"), InlineData("a<b"), InlineData("a|b"), InlineData("tab\there"), InlineData("name."), InlineData("name "), InlineData("  "),
     InlineData("CON"), InlineData("nul.txt"), InlineData("COM1")]
    public void TokenValuesThatArentOneFileNameAreRejected(string value)
    {
        var ex = Assert.Throws<TemplateException>(() => PathTemplate.Resolve("out/{Name}.3dm", new TemplateValues(null, value, 0)));
        Assert.Contains(value, ex.Message);
        // A template's own separators and dot segments are the author's: only token values are checked.
        Assert.EndsWith(Path.Combine("defs", "x.3dm"), WritePaths.Resolve(["out/../{Name}.3dm"], [new TemplateValues(null, "x", 0)], Gh)[0], StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Sol's probe 3: a partly qualified path names a file by state outside the definition: rejected.</summary>
    [Theory]
    [InlineData("C:probe.3dm"), InlineData(@"\probe.3dm"), InlineData("/probe.3dm")]
    public void PartlyQualifiedPathsAreRejected(string path) =>
        Assert.Contains("partly qualified", Assert.Throws<TemplateException>(() => WritePaths.Resolve([path], [new TemplateValues(null, "x", 0)], Gh)).Message);

    /// <summary>Sol's probe 3: spellings of one file (a \\?\ prefix, an 8.3 name, a link to its folder) are one target.</summary>
    [Fact]
    public void AliasesOfOneFileCollide()
    {
        string root = Directory.CreateTempSubdirectory("dh-alias-long folder name-").FullName;
        try
        {
            string file = Path.Combine(root, "target.3dm");
            File.WriteAllText(file, "x");
            var two = new[] { new TemplateValues(null, "a", 0), new TemplateValues(null, "b", 1) };
            void Collide(string alias, string what)
            {
                Assert.True(PathIdentity.Same(file, alias), $"{what}: {alias}");
                Assert.Throws<TemplateException>(() => WritePaths.Resolve([file, alias], two, null));
            }
            Collide(file.ToUpperInvariant(), "another casing");
            Collide(Path.Combine(root, ".", "sub", "..", "target.3dm"), "dot segments");
            string shortName = Short(root);
            if (!string.Equals(shortName, root, StringComparison.OrdinalIgnoreCase)) Collide(Path.Combine(shortName, "target.3dm"), "an 8.3 name");
            string link = root + "-link";
            try
            {
                Directory.CreateSymbolicLink(link, root);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                link = ""; // symbolic links need the privilege or Developer Mode: not here
            }
            if (link.Length > 0)
            {
                Collide(Path.Combine(link, "target.3dm"), "a symbolic link to its folder");
                Directory.Delete(link);
            }
            // A file that doesn't exist yet: the folder that does, and its name without case.
            Assert.True(PathIdentity.Same(Path.Combine(root, "new.3dm"), Path.Combine(Short(root), "NEW.3dm")));
            Assert.False(PathIdentity.Same(Path.Combine(root, "new.3dm"), Path.Combine(root, "new2.3dm")));
            // Sol's repro: a local path and a share of the same disk (\\localhost\C$\…) are one file, existing or not.
            string unc = @"\\localhost\" + file[0] + "$" + file[2..];
            if (File.Exists(unc))
            {
                Collide(unc, "an administrative share of the same disk");
                Assert.True(PathIdentity.Same(Path.Combine(root, "new.3dm"), Path.Combine(Path.GetDirectoryName(unc)!, "new.3dm")));
            }
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    /// <summary>
    /// Sol's review, item 3: paths Windows would quietly rewrite are rejected, not interpreted: extended and device paths,
    /// and names ending in a dot or a space (Windows drops those, so they'd name another file).
    /// </summary>
    [Theory]
    [InlineData(@"\\?\C:\out\a.3dm"), InlineData(@"\\.\C:\out\a.3dm"), InlineData(@"\\?\UNC\server\share\a.3dm"), InlineData("//?/C:/out/a.3dm"),
     InlineData(@"C:\out\a.3dm."), InlineData(@"C:\out\a .\b.3dm"), InlineData(@"C:\out.\a.3dm"), InlineData(@"C:\out \a.3dm"), InlineData("out. /a.3dm")]
    public void PathsWindowsWouldRewriteAreRejected(string path)
    {
        // (Blanks around the whole path are trimmed as input text, as a Panel adds them: "C:\a.3dm " is C:\a.3dm.)
        Assert.NotNull(PathIdentity.Invalid(path));
        Assert.Throws<TemplateException>(() => WritePaths.Resolve([path], [new TemplateValues(null, "x", 0)], Gh));
    }

    [Fact]
    public void OrdinaryDotSegmentsAreFine()
    {
        Assert.Null(PathIdentity.Invalid(@"..\issue\a.3dm"));
        Assert.Null(PathIdentity.Invalid(@".\a.3dm"));
        Assert.Null(PathIdentity.Invalid(@"\\server\share\a.3dm"));
    }

    private static string Short(string path)
    {
        var buffer = new char[1024];
        uint n = GetShortPathNameW(path, buffer, (uint)buffer.Length);
        return n == 0 ? path : new string(buffer, 0, (int)n);
    }

    [System.Runtime.InteropServices.DllImport("kernel32", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern uint GetShortPathNameW(string path, [System.Runtime.InteropServices.Out] char[] shortPath, uint size);

    // ---- The archive normaliser ----

    private static byte[] Chunk(uint tcode, byte[] content)
    {
        var b = new List<byte>(BitConverter.GetBytes(tcode));
        b.AddRange(BitConverter.GetBytes((long)content.Length));
        b.AddRange(content);
        return [.. b];
    }

    private static byte[] Crc(byte[] body, uint crc) => [.. body, .. BitConverter.GetBytes(crc)];

    /// <summary>
    /// An object with user data, as opennurbs writes it: a class chunk holding its class id, its data, and one piece of
    /// user data (a version byte, a header chunk with the copy count and a CRC derived from it, then the user data's own
    /// chunk). <paramref name="payload"/> is the user data's own bytes, kept opaque.
    /// </summary>
    private static byte[] Object(int copyCount, string userText, byte[]? payload = null, byte[]? data = null)
    {
        var header = Crc([.. Guid.Parse("11111111-1111-1111-1111-111111111111").ToByteArray(), .. Guid.Parse("22222222-2222-2222-2222-222222222222").ToByteArray(),
            .. BitConverter.GetBytes(copyCount), .. new byte[128]], 0xC0000000u + (uint)copyCount);
        var own = payload ?? Encoding.UTF8.GetBytes(userText);
        var userData = Chunk(ArchiveNormaliser.UserData, [0x22, .. Chunk(ArchiveNormaliser.UserDataHeader, header), .. Chunk(0x40008000, Crc(own, (uint)own.Length))]);
        return Chunk(ArchiveNormaliser.ClassChunk, [.. Chunk(ArchiveNormaliser.ClassId, Crc(new byte[16], 7)), .. Chunk(ArchiveNormaliser.ClassData, Crc(data ?? [1, 2, 3], 9)), .. userData]);
    }

    /// <summary>
    /// Sol's reviews of PR #16 (rounds 2 to 6): an object's user data is taken apart only in the layout opennurbs writes:
    /// class id, data, user data chunks (each a version byte and a header chunk holding its class id and its user data id),
    /// end. Two objects with the same user data and other own data give the same pieces, each with its id; any suffix,
    /// unknown chunk, user data chunk without its header, end value other than 0, class id of another length or class data
    /// too short for its CRC isn't the layout: no pieces (null), so nothing is claimed about them.
    /// </summary>
    [Fact]
    public void UserDataIsTakenOnlyFromTheKnownLayout()
    {
        var id = Guid.Parse("22222222-2222-2222-2222-222222222222");
        byte[] Piece(Guid userDataId, bool header = true)
        {
            byte[] head = Crc([.. Guid.Parse("11111111-1111-1111-1111-111111111111").ToByteArray(), .. userDataId.ToByteArray(), .. BitConverter.GetBytes(1), .. new byte[128]], 5);
            return Chunk(ArchiveNormaliser.UserData, [0x22, .. Chunk(header ? ArchiveNormaliser.UserDataHeader : 0x40008000u, head), .. Chunk(0x40008000, Crc(Encoding.UTF8.GetBytes("status=issued"), 5))]);
        }
        byte[] Whole(byte[] data, byte[] inside, byte[] after, long endValue = 0, int idLength = 16, bool header = true)
        {
            byte[] end = [.. BitConverter.GetBytes(ArchiveNormaliser.ClassEnd), .. BitConverter.GetBytes(endValue)];
            return [.. Chunk(ArchiveNormaliser.ClassChunk, [.. Chunk(ArchiveNormaliser.ClassId, Crc(new byte[idLength], 7)), .. Chunk(ArchiveNormaliser.ClassData, Crc(data, 9)),
                .. Piece(id, header), .. end, .. inside]), .. after];
        }
        IReadOnlyList<ArchiveNormaliser.UserDataPiece>? Pieces(byte[] bytes) => ArchiveNormaliser.UserDataPieces(bytes);
        // Own data aside: the same user data, each piece with its user data id from its header.
        var pieces = Assert.Single(Pieces(Whole([1, 2, 3], [], []))!);
        Assert.Equal(id, pieces.Id);
        Assert.Equal(pieces.Chunk, Assert.Single(Pieces(Whole([4, 5, 6, 7], [], []))!).Chunk);
        // Not the layout: no pieces.
        Assert.Null(Pieces(Whole([1, 2, 3], [0xAA], [])));                 // a suffix inside the class chunk
        Assert.Null(Pieces(Whole([1, 2, 3], [], [0xAA])));                 // a suffix after it
        Assert.Null(Pieces(Whole([1, 2, 3], [], [], header: false)));      // a user data chunk without its header (round 6)
        foreach (long value in new long[] { 1, 2 }) Assert.Null(Pieces(Whole([1, 2, 3], [], [], endValue: value)));
        foreach (int length in new[] { 15, 17 }) Assert.Null(Pieces(Whole([1, 2, 3], [], [], idLength: length)));
        byte[] end0 = [.. BitConverter.GetBytes(ArchiveNormaliser.ClassEnd), .. new byte[8]];
        foreach (byte[] data in new byte[][] { [], [1, 2, 3] })
            Assert.Null(Pieces(Chunk(ArchiveNormaliser.ClassChunk, [.. Chunk(ArchiveNormaliser.ClassId, Crc(new byte[16], 7)), .. Chunk(ArchiveNormaliser.ClassData, data), .. end0])));
        Assert.Null(Pieces(Chunk(ArchiveNormaliser.ClassChunk, [.. Chunk(ArchiveNormaliser.ClassId, Crc(new byte[16], 7)), .. Chunk(ArchiveNormaliser.ClassData, Crc([1], 9)), .. Chunk(0x00027FF0, [9])])));
        // Two pieces in either order: one canonical serialization.
        var other = Guid.Parse("33333333-3333-3333-3333-333333333333");
        byte[] Two(bool reversed) => Chunk(ArchiveNormaliser.ClassChunk, [.. Chunk(ArchiveNormaliser.ClassId, Crc(new byte[16], 7)), .. Chunk(ArchiveNormaliser.ClassData, Crc([1], 9)),
            .. (reversed ? Piece(other) : Piece(id)), .. (reversed ? Piece(id) : Piece(other)), .. end0]);
        Assert.NotEqual(Two(false), Two(true));
        Assert.Equal(ArchiveNormaliser.CanonicalUserData(Two(false)), ArchiveNormaliser.CanonicalUserData(Two(true)));
    }

    /// <summary>Sol's review, item 7: only the copy count (positive or zero) and the header CRC derived from it are normalised.</summary>
    [Fact]
    public void TheNormaliserTouchesOnlyCopyCountsKeepingZeroApart()
    {
        var a = ArchiveNormaliser.Normalise(Object(3, "Mark=W-01"));
        Assert.Equal(a, ArchiveNormaliser.Normalise(Object(5, "Mark=W-01"))); // copied 3 or 5 times: the same
        Assert.NotEqual(a, ArchiveNormaliser.Normalise(Object(0, "Mark=W-01"))); // never copied: not the same
        Assert.NotEqual(a, ArchiveNormaliser.Normalise(Object(3, "Mark=W-02"))); // the user data counts
        Assert.Equal(Object(3, "x").Length, ArchiveNormaliser.Normalise(Object(3, "x")).Length);
        // Bytes that aren't chunks, and a length that runs past the end (or overflows), are kept as they are.
        byte[] raw = [1, 2, 3, 4, 5];
        Assert.Equal(raw, ArchiveNormaliser.Normalise(raw));
        byte[] huge = [.. BitConverter.GetBytes(ArchiveNormaliser.ClassChunk), .. BitConverter.GetBytes(long.MaxValue), 1, 2];
        Assert.Equal(huge, ArchiveNormaliser.Normalise(huge));
        byte[] near = [.. BitConverter.GetBytes(ArchiveNormaliser.ClassChunk), .. BitConverter.GetBytes((long)int.MaxValue + 5), 1, 2];
        Assert.Equal(near, ArchiveNormaliser.Normalise(near));
    }

    /// <summary>
    /// Sol's review, item 7: user data payloads, and an object's own data, are opaque. Bytes in them that look like a
    /// nested object with user data and a CRC are kept byte for byte, so two payloads that differ only there differ.
    /// </summary>
    [Fact]
    public void OpaquePayloadsThatLookLikeANestedClassAreKept()
    {
        byte[] LookAlike(uint crc, int copies) => Chunk(ArchiveNormaliser.ClassChunk, [.. Chunk(ArchiveNormaliser.ClassId, Crc(new byte[16], crc)),
            .. Chunk(ArchiveNormaliser.ClassData, Crc([4, 5, 6], crc)),
            .. Chunk(ArchiveNormaliser.UserData, [0x22, .. Chunk(ArchiveNormaliser.UserDataHeader, Crc([.. new byte[32], .. BitConverter.GetBytes(copies), .. new byte[8]], crc))])]);
        // In a user data payload.
        Assert.NotEqual(ArchiveNormaliser.Normalise(Object(1, "", payload: LookAlike(0xAAAAAAAA, 3))), ArchiveNormaliser.Normalise(Object(1, "", payload: LookAlike(0xBBBBBBBB, 3))));
        Assert.NotEqual(ArchiveNormaliser.Normalise(Object(1, "", payload: LookAlike(1, 3))), ArchiveNormaliser.Normalise(Object(1, "", payload: LookAlike(1, 5))));
        // In an object's own data, whole or among other bytes.
        Assert.NotEqual(ArchiveNormaliser.Normalise(Object(1, "x", data: LookAlike(0xAAAAAAAA, 3))), ArchiveNormaliser.Normalise(Object(1, "x", data: LookAlike(0xBBBBBBBB, 3))));
        Assert.NotEqual(ArchiveNormaliser.Normalise(Object(1, "x", data: [7, .. LookAlike(1, 3)])), ArchiveNormaliser.Normalise(Object(1, "x", data: [7, .. LookAlike(1, 5)])));
    }

    /// <summary>Sol's review, item 7: member ids are cleared only in the definition's member list, never elsewhere.</summary>
    [Fact]
    public void MemberIdsAreClearedOnlyInTheMemberList()
    {
        var (m1, m2) = (Guid.NewGuid(), Guid.NewGuid());
        byte[] Definition(Guid a, Guid b, Guid elsewhere) => Object(1, "x", data: Chunk(0x40008000,
            Crc([.. BitConverter.GetBytes(2), .. a.ToByteArray(), .. b.ToByteArray(), 9, .. elsewhere.ToByteArray()], 1)));
        var (n1, n2) = (Guid.NewGuid(), Guid.NewGuid());
        // Another write gives the members new ids: the same once the list is cleared.
        Assert.Equal(ArchiveNormaliser.Normalise(Definition(m1, m2, Guid.Empty), [m1, m2]), ArchiveNormaliser.Normalise(Definition(n1, n2, Guid.Empty), [n1, n2]));
        // A member id outside the list is content.
        Assert.NotEqual(ArchiveNormaliser.Normalise(Definition(m1, m2, m1), [m1, m2]), ArchiveNormaliser.Normalise(Definition(n1, n2, n1), [n1, n2]));
        // Not the list (another count, another order): kept as it is.
        Assert.NotEqual(ArchiveNormaliser.Normalise(Definition(m1, m2, Guid.Empty), [m2, m1]), ArchiveNormaliser.Normalise(Definition(n1, n2, Guid.Empty), [n2, n1]));
    }

    // ---- Round 6: the SubD mask ----

    /// <summary>
    /// A serialised object laid out as opennurbs writes a SubD (<see cref="ArchiveNormaliser.SubDLayout"/>, measured on Rhino
    /// 8's): a class chunk holding its class id, its class data (the presence byte, then the SubD's anonymous chunk: version
    /// 1.4, one level, ids, a box, the level's chunk, the texture tag's and symmetry's chunks, the 8-byte runtime counter
    /// <paramref name="serial"/>, then <paramref name="geometry"/> right beside it, a uuid, a bool and the packing hash's
    /// chunk), and one piece of user data whose payload holds a one-byte counter next to a one-byte user value. Every CRC
    /// is a real one, over each chunk's direct bytes (its nested chunks left out), as opennurbs computes it.
    /// </summary>
    private static byte[] SubDLike(int serial, byte geometry, byte dataCounter, byte userValue, bool presence = true)
    {
        static byte[] Leaf(byte[] body) => Chunk(0x40008000, [.. body, .. BitConverter.GetBytes(ArchiveNormaliser.Crc32.Append(0, body))]);
        var direct = new List<byte>();
        var content = new List<byte>();
        void Bytes(params byte[] x) { direct.AddRange(x); content.AddRange(x); }
        void Nested(byte[] chunk) => content.AddRange(chunk);
        Bytes([.. BitConverter.GetBytes(1), .. BitConverter.GetBytes(4)]); // version 1.4
        Bytes([.. BitConverter.GetBytes(1), .. BitConverter.GetBytes(8), .. BitConverter.GetBytes(12), .. BitConverter.GetBytes(6), .. new byte[48]]);
        Nested(Leaf([1, 0, 0, 0, 1, 0, 0, 0, 4, 4, 4, 9, 9, 9]));
        Bytes(0);
        Nested(Leaf([1, 0, 0, 0, 0, 0, 0, 0, 5]));
        Nested(Leaf([1, 0, 0, 0, 0, 0, 0, 0, 6]));
        Bytes(BitConverter.GetBytes((long)serial));
        Bytes([geometry, .. new byte[16], 0]);
        // The face packing hash: version 1.1, two bytes, then a count and a leaf hash chunk (its CRC leaves the chunk out).
        byte[] hashDirect = [1, 0, 0, 0, 1, 0, 0, 0, 0, 1, .. BitConverter.GetBytes(8)];
        Nested(Chunk(0x40008000, [.. hashDirect, .. Leaf([.. Enumerable.Range(1, 16).Select(x => (byte)x)]), .. BitConverter.GetBytes(ArchiveNormaliser.Crc32.Append(0, hashDirect))]));
        var anon = Chunk(0x40008000, [.. content, .. BitConverter.GetBytes(ArchiveNormaliser.Crc32.Append(0, direct.ToArray()))]);
        byte[] lead = presence ? [1] : [];
        var classData = Chunk(ArchiveNormaliser.ClassData, [.. lead, .. anon, .. BitConverter.GetBytes(ArchiveNormaliser.Crc32.Append(0, lead))]);
        byte[] Crc(byte[] body) => [.. body, .. BitConverter.GetBytes(ArchiveNormaliser.Crc32.Append(0, body))];
        var header = Crc([.. Guid.Parse("11111111-1111-1111-1111-111111111111").ToByteArray(), .. Guid.Parse("22222222-2222-2222-2222-222222222222").ToByteArray(),
            .. BitConverter.GetBytes(1), .. new byte[8]]);
        var userData = Chunk(ArchiveNormaliser.UserData, [0x22, .. Chunk(ArchiveNormaliser.UserDataHeader, header), .. Chunk(0x40008000, Crc([dataCounter, userValue]))]);
        return Chunk(ArchiveNormaliser.ClassChunk, [.. Chunk(ArchiveNormaliser.ClassId, Crc(new byte[16])), .. classData, .. userData, .. BitConverter.GetBytes(0x80027FFFu), .. new byte[8]]);
    }

    /// <summary>The CRC opennurbs computes is zlib's: checked against the standard check value.</summary>
    [Fact]
    public void TheChunkCrcIsZlibs() => Assert.Equal(0xCBF43926u, ArchiveNormaliser.Crc32.Append(0, "123456789"u8));

    /// <summary>Round 7: the synthetic SubD parses as the known layout, so the tests below test the mask, not the parser's refusal.</summary>
    [Fact]
    public void TheSyntheticSubDHasTheKnownLayout()
    {
        var layout = ArchiveNormaliser.SubDLayout.Parse(SubDLike(20, 7, 3, 17));
        Assert.NotNull(layout);
        Assert.Equal(20, SubDLike(20, 7, 3, 17)[layout!.Value.Serial]);
    }

    /// <summary>
    /// Round 6, blocker 3 (Sol's repro): custom user data with a one-byte counter, changed by every copy, next to a one-byte
    /// user value. Its chunk is never touched by the SubD mask, so editing the value 17 → 42 is seen; and the geometry
    /// counter alone is cleared, so an object read twice still compares equal.
    /// </summary>
    [Fact]
    public void TheSubDMaskNeverTouchesUserData()
    {
        byte[] Clear(byte serial, byte value) => ArchiveNormaliser.ClearVolatile(SubDLike(serial, 7, 3, value),
            [SubDLike((byte)(serial + 5), 7, 4, value), SubDLike((byte)(serial + 11), 7, 5, value)]);
        Assert.NotEqual(Clear(20, 17), Clear(20, 42)); // the user value counts
        // The geometry counter (and the CRCs holding it) is cleared: two reads with different serials compare equal.
        Assert.Equal(ArchiveNormaliser.ClearVolatile(SubDLike(20, 7, 3, 17), [SubDLike(25, 7, 3, 17), SubDLike(31, 7, 3, 17)]),
            ArchiveNormaliser.ClearVolatile(SubDLike(40, 7, 3, 17), [SubDLike(45, 7, 3, 17), SubDLike(51, 7, 3, 17)]));
    }

    /// <summary>Round 6, blocker 3: a geometry byte right beside the volatile counter is never cleared, so an edit to it is seen.</summary>
    [Fact]
    public void AGeometryEditBesideTheCounterIsSeen()
    {
        byte[] Clear(byte geometry) => ArchiveNormaliser.ClearVolatile(SubDLike(20, geometry, 3, 17), [SubDLike(25, geometry, 3, 17), SubDLike(31, geometry, 3, 17)]);
        Assert.NotEqual(Clear(7), Clear(8));
    }

    /// <summary>
    /// Round 7: the counter is a runtime one, so it carries (0xFE to 0x101): a byte no copy changed differs between two
    /// reads. The whole field the layout bounds is cleared, so they still compare equal; the geometry byte beside it isn't.
    /// </summary>
    [Fact]
    public void ACounterThatCarriesStillComparesEqual()
    {
        byte[] Masked(int serial, byte geometry) => ArchiveNormaliser.ClearVolatile(SubDLike(serial, geometry, 3, 17), [SubDLike(serial + 1, geometry, 3, 17), SubDLike(serial + 2, geometry, 3, 17)]);
        Assert.Equal(Masked(0xF0, 7), Masked(0x101, 7));
        Assert.NotEqual(Masked(0xF0, 7), Masked(0x101, 8));
    }

    /// <summary>The ways Sol's round-7 review damaged a SubD archive (and three more), each applied to every copy alike.</summary>
    public static IEnumerable<object[]> Damage => [["invalid nested length"], ["CRC-only chunk"], ["truncated"], ["no presence byte"], ["presence byte 0"], ["wrong CRC"], ["unknown minor version"],
        ["flipped level CRC"], ["flipped hash CRC"]];

    private static byte[] Damaged(string how, byte serial)
    {
        var b = SubDLike(serial, 7, 3, 17, presence: how != "no presence byte");
        var layout = ArchiveNormaliser.SubDLayout.Parse(SubDLike(serial, 7, 3, 17))!.Value;
        int anon = 12 + 32 + 12 + 1; // the class chunk's header, the class id chunk, the class data's header, the presence byte
        int level = anon + 12 + 8 + 16 + 48; // its first nested chunk: the level
        switch (how)
        {
            case "invalid nested length": BitConverter.GetBytes(100_000L).CopyTo(b, level + 4); break; // past its parent
            case "CRC-only chunk": BitConverter.GetBytes(2L).CopyTo(b, level + 4); break; // a CRC chunk shorter than its CRC
            case "truncated": b = b[..(layout.Serial + 4)]; break;
            case "presence byte 0": b[anon - 1] = 0; break;
            case "wrong CRC": b[layout.Crc] ^= 0xFF; break;
            case "unknown minor version": b[anon + 12 + 4] = 5; break;
            case "flipped level CRC": b[level + 12 + (int)BitConverter.ToInt64(b, level + 4) - 4] ^= 0xFF; break; // round 8, Sol's fixture
            case "flipped hash CRC": b[layout.Serial + 8 + 18 + 12 + 10 + 4 + 12 + 16] ^= 0xFF; break; // the hash chunk's own hash chunk
        }
        return b;
    }

    /// <summary>
    /// Round 7, item 4 (Sol's repro): a malformed SubD archive is never masked. Two SubDs that differ only in the counter
    /// compare equal when well formed (the counter is volatile), but damaged in any of these ways, their serializations
    /// are left as they are: compared raw, they differ. Nothing throws.
    /// </summary>
    [Theory]
    [MemberData(nameof(Damage))]
    public void AMalformedSubDIsComparedRaw(string how)
    {
        byte[] Masked(byte serial) => ArchiveNormaliser.ClearVolatile(Damaged(how, serial), [Damaged(how, (byte)(serial + 5)), Damaged(how, (byte)(serial + 11))]);
        Assert.Null(ArchiveNormaliser.SubDLayout.Parse(Damaged(how, 20)));
        Assert.Equal(Damaged(how, 20), Masked(20)); // left as it is
        Assert.NotEqual(Masked(20), Masked(40));
        // Well formed, the same two compare equal.
        byte[] Good(byte serial) => ArchiveNormaliser.ClearVolatile(SubDLike(serial, 7, 3, 17), [SubDLike((byte)(serial + 5), 7, 3, 17), SubDLike((byte)(serial + 11), 7, 3, 17)]);
        Assert.Equal(Good(20), Good(40));
    }

    /// <summary>Round 7, item 4: every truncation and every single-byte change of a SubD archive is handled without throwing, and masked only where its layout holds.</summary>
    [Fact]
    public void NoDamagedSubDThrows()
    {
        var good = SubDLike(20, 7, 3, 17);
        var copy = SubDLike(25, 7, 3, 17);
        for (int n = 0; n < good.Length; n++)
        {
            var cut = good[..n];
            Assert.Null(ArchiveNormaliser.SubDLayout.Parse(cut));
            Assert.Equal(cut, ArchiveNormaliser.ClearVolatile(cut, [copy[..n]]));
        }
        for (int i = 0; i < good.Length; i++)
        {
            var bad = (byte[])good.Clone();
            bad[i] ^= 0x5A;
            var other = (byte[])copy.Clone();
            other[i] ^= 0x5A;
            var masked = ArchiveNormaliser.ClearVolatile(bad, [other]);
            if (ArchiveNormaliser.SubDLayout.Parse(bad) is null) Assert.Equal(bad, masked);
        }
    }

    // ---- Paths ----

    private static readonly string Gh = Path.Combine(Path.GetTempPath(), "dh-paths", "defs");

    [Fact]
    public void OnePathPerModelOrOneTemplateForAll()
    {
        var models = new[] { new TemplateValues("a", "a", 0), new TemplateValues("b", "b", 1) };
        var paths = WritePaths.Resolve(["out/{Name}"], models, Gh);
        Assert.Equal([Path.Combine(Gh, "out", "a.3dm"), Path.Combine(Gh, "out", "b.3dm")], paths);
        Assert.Equal(2, WritePaths.Resolve(["x.3dm", "y.3dm"], models, Gh).Count);
        Assert.Contains("3 items for 2 models", Assert.Throws<TemplateException>(() => WritePaths.Resolve(["a", "b", "c"], models, Gh)).Message);
        Assert.Contains("use a token", Assert.Throws<TemplateException>(() => WritePaths.Resolve(["same.3dm"], models, Gh)).Message);
        Assert.Throws<TemplateException>(() => WritePaths.Resolve([], models, Gh));
        Assert.Empty(WritePaths.Resolve([], [], Gh));
    }

    [Fact]
    public void TwoModelsOnOnePathIgnoringCaseAreAnError()
    {
        var models = new[] { new TemplateValues(null, "Facade", 0), new TemplateValues(null, "FACADE", 1) };
        Assert.Contains("0 and 1", Assert.Throws<TemplateException>(() => WritePaths.Resolve(["{Name}.3dm"], models, Gh)).Message);
        // Two names that are the same once made safe.
        var safe = new[] { new TemplateValues(null, "A::B", 0), new TemplateValues(null, "A-B", 1) };
        Assert.Throws<TemplateException>(() => WritePaths.Resolve(["{Name}.3dm"], safe, Gh));
    }

    [Fact]
    public void RelativePathsResolveAgainstTheGhFolderAndNeedItSaved()
    {
        var one = new[] { new TemplateValues(null, "a", 0) };
        Assert.Equal(Path.GetFullPath(Path.Combine(Gh, "..", "issue", "a.3dm")), WritePaths.Resolve(["../issue/a.3dm"], one, Gh)[0]);
        Assert.Contains("isn't saved", Assert.Throws<TemplateException>(() => WritePaths.Resolve(["out/a.3dm"], one, null)).Message);
        string rooted = Path.Combine(Path.GetTempPath(), "x.3dm");
        Assert.Equal(rooted, WritePaths.Resolve([rooted], one, null)[0]);
        Assert.Equal(rooted, WritePaths.Resolve(["\"" + rooted + "\""], one, null)[0]);
        Assert.Contains("not a .3dm", Assert.Throws<TemplateException>(() => WritePaths.Resolve(["a.txt"], one, Gh)).Message);
    }

    // ---- The plan ----

    private static FileFacts Facts(FileVersion? disk = null, string? diskPrint = null, ReviewCounts? review = null, string model = "m1") => new()
    {
        Path = @"C:\out\a.3dm",
        ModelFingerprint = model,
        ModelObjects = 12,
        Disk = disk,
        DiskFingerprint = diskPrint,
        Review = review,
    };

    private static readonly FileVersion V1 = new(100, 1000);

    [Fact]
    public void ThePlanSaysNewNoChangeChangedQuietOrError()
    {
        var created = FilePlan.Decide(Facts(), 8);
        Assert.Equal((FileStatus.New, "new file · 12 objects", true), (created.Status, created.Summary, created.WillWrite));

        var same = FilePlan.Decide(Facts(V1, "m1", new ReviewCounts(0, 0, 0, 0, 12)), 8);
        Assert.Equal((FileStatus.NoChange, "no change · skipped", false), (same.Status, same.Summary, same.WillWrite));

        var changed = FilePlan.Decide(Facts(V1, "d1", new ReviewCounts(46, 12, 1131, 3, 18220)), 8);
        Assert.Equal(FileStatus.Changed, changed.Status);
        Assert.Equal("+46 −12 ~1,131 · 3 table events · 18,220 identical", changed.Summary);

        var quiet = FilePlan.Decide(Facts(V1, "d1", new ReviewCounts(0, 0, 0, 0, 12)) with { DifferingObjects = 3 }, 8);
        Assert.Equal(FileStatus.Quiet, quiet.Status);
        Assert.Equal("no reviewable change; 3 objects differ below tolerance or in ignored properties", quiet.Summary);
        Assert.True(quiet.WillWrite);

        var open = FilePlan.Decide(Facts(V1, "d1") with { Error = "open in Rhino: close it or write elsewhere" }, 8);
        Assert.Equal((FileStatus.Error, false), (open.Status, open.WillWrite));
    }

    [Fact]
    public void ThePlanNotesAnOlderFileAndANewFolder()
    {
        var older = FilePlan.Decide(Facts(V1, "d1", new ReviewCounts(1, 0, 0, 0, 1)) with { DiskArchiveVersion = 7 }, 8);
        Assert.Contains("file on disk is version 7; writing 8; set Version 7 to keep it", older.Notes);
        Assert.DoesNotContain(FilePlan.Decide(Facts(V1, "d1", new ReviewCounts(1, 0, 0, 0, 1)) with { DiskArchiveVersion = 7 }, 7).Notes, n => n.Contains("version"));
        Assert.Contains("creates its folder", FilePlan.Decide(Facts() with { CreatesFolder = true }, 8).Notes);
    }

    [Fact]
    public void ThePlanKeyBindsWhatWasReviewed()
    {
        var a = FilePlan.Decide(Facts(V1, "d1", new ReviewCounts(1, 0, 0, 0, 1)), 8);
        Assert.Equal(a.Key, FilePlan.Decide(Facts(V1, "d1", new ReviewCounts(1, 0, 0, 0, 1)), 8).Key);
        Assert.NotEqual(a.Key, FilePlan.Decide(Facts(new FileVersion(101, 1000), "d1", new ReviewCounts(1, 0, 0, 0, 1)), 8).Key);
        Assert.NotEqual(a.Key, FilePlan.Decide(Facts(V1, "d1", new ReviewCounts(1, 0, 0, 0, 1), model: "m2"), 8).Key);
    }

    [Fact]
    public void WriteIsBlockedWhileStaleGateFailingOrAFileHasAnError()
    {
        var changed = FilePlan.Decide(Facts(V1, "d1", new ReviewCounts(1, 0, 0, 0, 1)), 8);
        var created = FilePlan.Decide(Facts() with { Path = @"C:\out\b.3dm" }, 8);
        var ok = new WriteSummary([changed, created], Stale: false, HasGate: false);
        Assert.True(ok.CanWrite);
        Assert.Equal("Write 2 files", ok.Button);
        Assert.Equal("WRITE 2", ok.Verdict.Badge);
        Assert.Null(ok.Blocked);

        Assert.Contains("Model changed since this review", new WriteSummary([changed], true, false).Blocked);
        var failing = FilePlan.Decide(Facts(V1, "d1", new ReviewCounts(1, 0, 0, 0, 1)) with { GateFailure = "Structure::* changed" }, 8);
        var gate = new WriteSummary([failing, created], false, true);
        Assert.False(gate.CanWrite);
        Assert.Equal("FAIL", gate.Verdict.Badge);
        var error = FilePlan.Decide(Facts(V1, "d1") with { Error = "open in Rhino" }, 8);
        Assert.False(new WriteSummary([error, created], false, false).CanWrite);
        var none = new WriteSummary([FilePlan.Decide(Facts(V1, "m1"), 8)], false, false);
        Assert.Equal(("NO CHANGE", "Write"), (none.Verdict.Badge, none.Button));
        Assert.False(none.CanWrite);
        Assert.Contains("No model", new WriteSummary([], false, false).Blocked);
    }

    // ---- The fingerprint ----

    [Fact]
    public void TheFingerprintIgnoresEntryOrderButNotContent()
    {
        UInt128 H(string s) => new ExactHash("t").Add(s).Finish();
        var a = new Fingerprint().Add("object", "1", H("x")).Add("object", "2", H("y")).Add("layer", "L", H("z"));
        var b = new Fingerprint().Add("layer", "L", H("z")).Add("object", "2", H("y")).Add("object", "1", H("x"));
        Assert.Equal(a.Value, b.Value);
        Assert.NotEqual(a.Value, new Fingerprint().Add("object", "1", H("x")).Add("object", "2", H("Y")).Add("layer", "L", H("z")).Value);
        // The same entry under another section, or twice, is different.
        Assert.NotEqual(new Fingerprint().Add("object", "1", H("x")).Value, new Fingerprint().Add("layer", "1", H("x")).Value);
        Assert.NotEqual(new Fingerprint().Add("object", "1", H("x")).Value, new Fingerprint().Add("object", "1", H("x")).Add("object", "1", H("x")).Value);
        Assert.Equal(["2"], Fingerprint.Differing(a, new Fingerprint().Add("object", "1", H("x")).Add("object", "2", H("w")), "object"));
        Assert.Equal(2, a.Count("object"));
        Assert.Equal(["layer"], Fingerprint.DifferingSections(a, new Fingerprint().Add("object", "1", H("x")).Add("object", "2", H("y")).Add("layer", "L", H("q"))));
        var built = new Fingerprint.Builder().Add("object", "2", H("y")).Add("layer", "L", H("z")).Add("object", "1", H("x")).Build();
        Assert.Equal(a.Value, built.Value);
    }

    /// <summary>Sol's review, item 10: a fingerprint handed out never changes; adding to it makes another.</summary>
    [Fact]
    public void AFingerprintCantBeChanged()
    {
        UInt128 H(string s) => new ExactHash("t").Add(s).Finish();
        var a = new Fingerprint().Add("object", "1", H("x"));
        string before = a.Value;
        var b = a.Add("object", "2", H("y"));
        Assert.Equal(before, a.Value);
        Assert.Equal(1, a.Count("object"));
        Assert.NotEqual(before, b.Value);
        Assert.DoesNotContain(typeof(Fingerprint).GetMethods(), m => m.ReturnType == typeof(void) && m.DeclaringType == typeof(Fingerprint) && !m.IsStatic);
    }

    /// <summary>Sol's review, item 11: a quiet change says what differs, never "1 object differs" when none does.</summary>
    [Fact]
    public void AQuietChangeSaysWhatDiffers()
    {
        FilePlan Quiet(int objects, params string[] sections) => FilePlan.Decide(Facts(V1, "d1") with
        {
            Review = new ReviewCounts(0, 0, 0, 0, 10), DifferingObjects = objects, DifferingSections = sections,
        }, 8);
        var settings = Quiet(0, "settings");
        Assert.Equal(FileStatus.Quiet, settings.Status);
        Assert.Contains("settings changed", settings.Summary);
        Assert.DoesNotContain("object", settings.Summary);
        Assert.Contains("tables changed (layers, materials)", Quiet(0, "layer", "material").Summary);
        Assert.Contains("2 objects differ", Quiet(2, "object").Summary);
    }

    /// <summary>Round 3, item 11: a change of .3dm version alone says "file version changes", not "settings changed".</summary>
    [Fact]
    public void AVersionOnlyChangeSaysFileVersionChanges()
    {
        var plan = FilePlan.Decide(Facts(V1, "d1") with
        {
            Review = new ReviewCounts(0, 0, 0, 0, 10), DifferingSections = ["archive"], DiskArchiveVersion = 7, WriteVersion = 8,
        }, 8);
        Assert.Equal(FileStatus.Quiet, plan.Status);
        Assert.Contains("file version changes (7 → 8)", plan.Summary);
        Assert.DoesNotContain("settings", plan.Summary);
    }

    [Fact]
    public void ExactHashesArePrefixedAndUnsnapped()
    {
        UInt128 Parts(params string[] parts)
        {
            var h = new ExactHash("p");
            foreach (var p in parts) h.Add(p);
            return h.Finish();
        }
        Assert.NotEqual(Parts("ab", "c"), Parts("a", "bc"));
        Assert.NotEqual(new ExactHash("t").Add((string?)null).Finish(), new ExactHash("t").Add("").Finish());
        Assert.NotEqual(new ExactHash("t").Add(1.0).Finish(), new ExactHash("t").Add(1.0 + 1e-15).Finish());
        Assert.Equal(new ExactHash("t").Add(0.0).Finish(), new ExactHash("t").Add(-0.0).Finish());
        Assert.NotEqual(new ExactHash("t").Add(1L).Finish(), new ExactHash("t").Add(1.0).Finish());
    }

    [Fact]
    public void NameUuidsAreDeterministicVersion5Ids()
    {
        // The RFC's test vector: the DNS namespace and "www.example.com".
        var dns = new Guid("6ba7b810-9dad-11d1-80b4-00c04fd430c8");
        Assert.Equal(new Guid("2ed6657d-e927-568b-95e1-2665a8aea6a2"), NameUuid.FromBytes(dns, Encoding.UTF8.GetBytes("www.example.com")));
        var id = NameUuid.From("layer", "Structure::Columns");
        Assert.Equal(id, NameUuid.From("layer", "Structure::Columns"));
        Assert.Equal('5', id.ToString()[14]);
        Assert.NotEqual(NameUuid.From("ab", "c"), NameUuid.From("a", "bc"));
        Assert.NotEqual(NameUuid.From((string?)null), NameUuid.From(""));
    }
}
