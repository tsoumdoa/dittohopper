using System.Buffers.Binary;
using System.IO.Hashing;
using System.Text;

namespace DittoHopper.Core;

/// <summary>
/// An exact hash of one entry (an object, a layer, a setting): unlike <see cref="CanonicalHash"/>, coordinates are not
/// snapped, so any difference at all changes it. Every part is typed and length-prefixed, so two different part lists
/// can never encode the same bytes ("ab" + "c" is not "a" + "bc"). Doubles are hashed by their bits, with -0 and 0 the
/// same and every NaN the same.
/// </summary>
public sealed class ExactHash
{
    private const byte NumberTag = 1, IntTag = 2, TextTag = 3, NullTag = 4, BytesTag = 5, GuidTag = 6, BoolTag = 7;
    private readonly XxHash128 hash = new();
    private readonly byte[] buffer = new byte[17];

    public ExactHash(string tag) => Add(tag);

    public ExactHash Add(double value)
    {
        if (value == 0) value = 0; // -0 is 0
        long bits = double.IsNaN(value) ? long.MinValue : BitConverter.DoubleToInt64Bits(value);
        return Write(NumberTag, bits);
    }

    public ExactHash Add(long value) => Write(IntTag, value);

    public ExactHash Add(bool value) => Write(BoolTag, value ? 1 : 0);

    public ExactHash Add(Guid value)
    {
        buffer[0] = GuidTag;
        value.TryWriteBytes(buffer.AsSpan(1, 16));
        hash.Append(buffer.AsSpan(0, 17));
        return this;
    }

    /// <summary>Text exactly, length-prefixed; null and empty differ.</summary>
    public ExactHash Add(string? text) => text is null ? Write(NullTag, 0) : Add(TextTag, Encoding.UTF8.GetBytes(text));

    public ExactHash Add(ReadOnlySpan<byte> bytes) => Add(BytesTag, bytes);

    /// <summary>Another entry's hash, as one part.</summary>
    public ExactHash Add(UInt128 part) => Write(IntTag, (long)(ulong)(part >> 64)).Write(IntTag, (long)(ulong)part);

    public UInt128 Finish() => hash.GetCurrentHashAsUInt128();

    private ExactHash Add(byte tag, ReadOnlySpan<byte> bytes)
    {
        Write(tag, bytes.Length);
        hash.Append(bytes);
        return this;
    }

    private ExactHash Write(byte tag, long value)
    {
        buffer[0] = tag;
        BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(1, 8), value);
        hash.Append(buffer.AsSpan(0, 9));
        return this;
    }
}

/// <summary>
/// The exact content fingerprint of a whole model: Write Model's test for "no change" (the review diff tolerates and
/// ignores too much to decide whether a file can be skipped). Entries are added per section (objects, layers, settings…)
/// under a key (an id, a name); the fingerprint sorts them by section, then key, then hash, so the order in which a
/// model lists its entries doesn't matter, but every entry and every section does. An entry that occurs twice counts
/// twice. Immutable: <see cref="Add"/> returns a new fingerprint (a <see cref="Builder"/> collects many entries), so a
/// fingerprint handed out can never change, and its <see cref="Value"/> is computed once.
/// </summary>
public sealed class Fingerprint
{
    private readonly (string Section, string Key, UInt128 Hash)[] entries;
    private readonly Lazy<string> value;

    public Fingerprint() : this([]) { }

    private Fingerprint((string Section, string Key, UInt128 Hash)[] entries)
    {
        this.entries = entries;
        value = new Lazy<string>(Compute);
    }

    /// <summary>A new fingerprint with one more entry; this one is unchanged.</summary>
    public Fingerprint Add(string section, string key, UInt128 hash) => new([.. entries, (section, key, hash)]);

    /// <summary>Collects entries, then builds one fingerprint.</summary>
    public sealed class Builder
    {
        private readonly List<(string Section, string Key, UInt128 Hash)> entries = [];

        public Builder Add(string section, string key, UInt128 hash)
        {
            entries.Add((section, key, hash));
            return this;
        }

        public Fingerprint Build() => new([.. entries]);
    }

    /// <summary>How many entries a section holds.</summary>
    public int Count(string section) => entries.Count(e => e.Section == section);

    /// <summary>The sections with entries, in order.</summary>
    public IReadOnlyList<string> Sections => [.. entries.Select(e => e.Section).Distinct().Order(StringComparer.Ordinal)];

    /// <summary>The entry hashes of one section by key, for counting what differs between two fingerprints.</summary>
    public IReadOnlyDictionary<string, UInt128> Section(string section)
    {
        var map = new Dictionary<string, UInt128>(StringComparer.Ordinal);
        foreach (var e in entries.Where(e => e.Section == section))
            map[e.Key] = map.TryGetValue(e.Key, out var h) ? new ExactHash("dup").Add(h).Add(e.Hash).Finish() : e.Hash;
        return map;
    }

    /// <summary>The fingerprint as 32 hex digits.</summary>
    public string Value => value.Value;

    private string Compute()
    {
        var h = new ExactHash("dittohopper-model-fingerprint-1").Add((long)entries.Length);
        foreach (var e in entries.OrderBy(e => e.Section, StringComparer.Ordinal).ThenBy(e => e.Key, StringComparer.Ordinal).ThenBy(e => e.Hash))
            h.Add(e.Section).Add(e.Key).Add(e.Hash);
        return h.Finish().ToString("x32");
    }

    /// <summary>Keys whose entries differ (or exist on one side only) in one section of two fingerprints.</summary>
    public static IReadOnlyList<string> Differing(Fingerprint a, Fingerprint b, string section)
    {
        var (x, y) = (a.Section(section), b.Section(section));
        return [.. x.Keys.Union(y.Keys, StringComparer.Ordinal)
            .Where(k => !x.TryGetValue(k, out var hx) || !y.TryGetValue(k, out var hy) || hx != hy)
            .Order(StringComparer.Ordinal)];
    }

    /// <summary>The sections in which two fingerprints differ, in order.</summary>
    public static IReadOnlyList<string> DifferingSections(Fingerprint a, Fingerprint b) =>
        [.. a.Sections.Union(b.Sections, StringComparer.Ordinal).Where(s => Differing(a, b, s).Count > 0).Order(StringComparer.Ordinal)];
}

/// <summary>
/// Name-based UUIDs (RFC 9562 version 5: SHA-1 over a namespace and a name) in a fixed DittoHopper namespace. Every id a
/// DittoHopper component creates comes from here, derived from its inputs, so the same inputs give the same ids on every
/// run and an unchanged rerun writes nothing. Parts are length-prefixed, so ["ab", "c"] and ["a", "bc"] differ.
/// </summary>
public static class NameUuid
{
    /// <summary>The DittoHopper namespace. Never change it: every derived id would change with it.</summary>
    public static readonly Guid Namespace = new("8c9d3f2e-5b7a-4e61-9f0d-3a2b1c4d5e6f");

    public static Guid From(params string?[] parts) => From(Namespace, parts);

    public static Guid From(Guid space, params string?[] parts)
    {
        var name = new List<byte>();
        Span<byte> length = stackalloc byte[4];
        foreach (string? part in parts)
        {
            byte[] bytes = part is null ? [] : Encoding.UTF8.GetBytes(part);
            BinaryPrimitives.WriteInt32BigEndian(length, part is null ? -1 : bytes.Length);
            name.AddRange(length.ToArray());
            name.AddRange(bytes);
        }
        return FromBytes(space, [.. name]);
    }

    /// <summary>The RFC's version 5 UUID of a name's bytes in a namespace (the plain algorithm, for its test vectors).</summary>
    public static Guid FromBytes(Guid space, byte[] name)
    {
        Span<byte> ns = stackalloc byte[16];
        space.TryWriteBytes(ns, bigEndian: true, out _);
        byte[] input = [.. ns.ToArray(), .. name];
        byte[] sha = System.Security.Cryptography.SHA1.HashData(input);
        sha[6] = (byte)((sha[6] & 0x0F) | 0x50); // version 5
        sha[8] = (byte)((sha[8] & 0x3F) | 0x80); // RFC variant
        return new Guid(sha.AsSpan(0, 16), bigEndian: true);
    }
}
