using System.Text;
using DittoHopper.Core;
using Xunit;

namespace DittoHopper.Core.Tests;

/// <summary>
/// v3a's Rhino-free parts: the path template's tokens, path sanitising and collisions, the per-file plan (new, no change,
/// changed, blocked), the exact fingerprint's ordering, name-based ids, and the auto-write loop rules as a state machine.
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
            Collide(@"\\?\" + file, "a \\\\?\\ prefix");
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
            // A file that doesn't exist yet resolves through the folder that does.
            Assert.True(PathIdentity.Same(Path.Combine(root, "new.3dm"), @"\\?\" + Path.Combine(root, "new.3dm")));
        }
        finally
        {
            Directory.Delete(root, true);
        }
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

    /// <summary>An object with user data, as opennurbs writes it, with a copy count and CRCs of our choosing.</summary>
    private static byte[] Object(int copyCount, uint crc, string userText)
    {
        byte[] Crc(byte[] body) => [.. body, .. BitConverter.GetBytes(crc)];
        var header = Crc([.. Guid.Parse("11111111-1111-1111-1111-111111111111").ToByteArray(), .. Guid.Parse("22222222-2222-2222-2222-222222222222").ToByteArray(),
            .. BitConverter.GetBytes(copyCount), .. new byte[128]]);
        var userData = Chunk(ArchiveNormaliser.UserData, [0x22, .. Chunk(ArchiveNormaliser.UserDataHeader, header), .. Chunk(0x40008000, Crc(Encoding.UTF8.GetBytes(userText)))]);
        return Chunk(ArchiveNormaliser.ClassChunk, [.. Chunk(ArchiveNormaliser.ClassId, Crc(new byte[16])), .. Chunk(ArchiveNormaliser.ClassData, Crc([1, 2, 3])), .. userData]);
    }

    [Fact]
    public void TheNormaliserZeroesOnlyCopyCountsAndCrcs()
    {
        var a = ArchiveNormaliser.Normalise(Object(3, 0xAAAAAAAA, "Mark=W-01"));
        var b = ArchiveNormaliser.Normalise(Object(5, 0xBBBBBBBB, "Mark=W-01"));
        var c = ArchiveNormaliser.Normalise(Object(3, 0xAAAAAAAA, "Mark=W-02"));
        Assert.Equal(a, b); // the copy count and the CRCs don't count
        Assert.NotEqual(a, c); // the user data does
        Assert.Equal(Object(3, 0xAAAAAAAA, "x").Length, ArchiveNormaliser.Normalise(Object(3, 0xAAAAAAAA, "x")).Length);
        // Bytes that aren't chunks are kept as they are.
        byte[] raw = [1, 2, 3, 4, 5];
        Assert.Equal(raw, ArchiveNormaliser.Normalise(raw));
        // Volatile ids are zeroed wherever they occur, and only they.
        var id = Guid.NewGuid();
        byte[] withId = [9, .. id.ToByteArray(), 9];
        Assert.Equal([9, .. new byte[16], 9], ArchiveNormaliser.ZeroIds(withId, [id]));
        Assert.Equal(withId, ArchiveNormaliser.ZeroIds(withId, [Guid.NewGuid()]));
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

    // ---- Auto-write: the loop rules ----

    private static AutoCandidate Target(string path, string print, bool upstream = false, bool write = true) =>
        new(path, print, $"{path}|{print}|{write}", upstream, write);

    [Fact]
    public void AutoWriteIsOffByDefaultAndWritesOnlyAChangedPlan()
    {
        var policy = new AutoWritePolicy();
        Assert.Empty(policy.Decide([Target("a.3dm", "1")], false, 0).Write);
        policy.On = true;
        Assert.Equal(["a.3dm"], policy.Decide([Target("a.3dm", "1")], false, 0).Write);
        policy.Wrote("a.3dm", "1", 0, auto: true);
        // The same plan again: nothing to do. Content it last wrote is never written again.
        Assert.Empty(policy.Decide([Target("a.3dm", "1")], false, 1000).Write);
        Assert.Empty(policy.Decide([Target("a.3dm", "1", write: false)], false, 2000).Write);
        Assert.Empty(policy.Decide([Target("a.3dm", "1")], false, 3000).Write);
        Assert.Equal(["a.3dm"], policy.Decide([Target("a.3dm", "2")], false, 4000).Write);
    }

    [Fact]
    public void AutoWriteNeverWritesATargetReadUpstreamAndSaysSo()
    {
        var policy = new AutoWritePolicy { On = true };
        var d = policy.Decide([Target(@"out\a.3dm", "1", upstream: true), Target(@"out\b.3dm", "1")], false, 0);
        Assert.Equal([@"out\b.3dm"], d.Write);
        Assert.Contains("a.3dm is read upstream", Assert.Single(d.Remarks));
    }

    [Fact]
    public void TheSolutionAWriteStartedNeverAutoWrites()
    {
        var policy = new AutoWritePolicy { On = true };
        Assert.Empty(policy.Decide([Target("a.3dm", "1")], fromOwnRefresh: true, 0).Write);
        // Its plan counts as seen: the next solution acts only if the plan changes again.
        Assert.Empty(policy.Decide([Target("a.3dm", "1")], false, 1).Write);
        Assert.Equal(["a.3dm"], policy.Decide([Target("a.3dm", "2")], false, 2).Write);
    }

    [Fact]
    public void FiveAutoWritesOfOneTargetWithinAMinuteTurnItOff()
    {
        var policy = new AutoWritePolicy { On = true };
        long t = 0;
        for (int i = 0; i < AutoWritePolicy.Limit; i++, t += 1000)
        {
            Assert.Equal(["a.3dm"], policy.Decide([Target("a.3dm", i.ToString())], false, t).Write);
            policy.Wrote("a.3dm", i.ToString(), t, auto: true);
        }
        var d = policy.Decide([Target("a.3dm", "again")], false, t);
        Assert.Empty(d.Write);
        Assert.Contains("5 times within a minute", d.Warning);
        Assert.False(policy.On);
        // Manual writes don't count, and a minute later the window is clear again.
        policy.On = true;
        policy.Wrote("a.3dm", "m", t, auto: false);
        Assert.Equal(["a.3dm"], policy.Decide([Target("a.3dm", "later")], false, t + AutoWritePolicy.WindowMs).Write);
    }
}
