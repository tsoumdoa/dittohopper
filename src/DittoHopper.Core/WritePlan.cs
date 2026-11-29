namespace DittoHopper.Core;

/// <summary>What Write Model will do with one file.</summary>
public enum FileStatus
{
    /// <summary>The file doesn't exist yet: it will be written.</summary>
    New,
    /// <summary>The file on disk has the model's exact fingerprint: it is skipped, never rewritten.</summary>
    NoChange,
    /// <summary>The review against the file on disk finds changes: it will be written.</summary>
    Changed,
    /// <summary>The fingerprints differ but the review finds no change (below tolerance, or ignored): it will be written.</summary>
    Quiet,
    /// <summary>It can't be written (open in Rhino, locked, unreadable): nothing is written while any file says this.</summary>
    Error,
}

/// <summary>The review's counts for one file: the diff of the file on disk (A) against the model (B).</summary>
public readonly record struct ReviewCounts(int Added, int Removed, int Modified, int Events, int Identical)
{
    public int Changes => Added + Removed + Modified + Events;

    /// <summary>"+46 −12 ~131 · 3 table events · 18,220 identical".</summary>
    public override string ToString()
    {
        var parts = new List<string>();
        if (Added + Removed + Modified > 0) parts.Add($"+{Describe.Count(Added)} −{Describe.Count(Removed)} ~{Describe.Count(Modified)}");
        if (Events > 0) parts.Add(Describe.Plural(Events, "table event"));
        parts.Add($"{Describe.Count(Identical)} identical");
        return string.Join(" · ", parts);
    }
}

/// <summary>What is known about one target when its plan is decided. Rhino-free, so the decision is unit tested.</summary>
public sealed record FileFacts
{
    public required string Path { get; init; }
    public required string ModelFingerprint { get; init; }
    public required int ModelObjects { get; init; }
    /// <summary>Null when the file doesn't exist.</summary>
    public FileVersion? Disk { get; init; }
    /// <summary>The file on disk, read as a model: its fingerprint. Null when missing or unreadable.</summary>
    public string? DiskFingerprint { get; init; }
    /// <summary>Why the file on disk couldn't be read, or why it can't be written: open in Rhino, a lock file beside it.</summary>
    public string? Error { get; init; }
    /// <summary>The review's counts, when the file was diffed.</summary>
    public ReviewCounts? Review { get; init; }
    /// <summary>Objects whose exact fingerprints differ between the file and the model.</summary>
    public int DifferingObjects { get; init; }
    /// <summary>The gate's first reason when this file's review fails it; null when it passes or there is no gate.</summary>
    public string? GateFailure { get; init; }
    /// <summary>The .3dm version of the file on disk (7, 8), when known.</summary>
    public int? DiskArchiveVersion { get; init; }
    /// <summary>The folder doesn't exist yet: it is created on write.</summary>
    public bool CreatesFolder { get; init; }
    /// <summary>The fingerprint sections that differ (settings, layer, material…), to say what a quiet change is.</summary>
    public IReadOnlyList<string>? DifferingSections { get; init; }
    /// <summary>The .3dm version the write would write.</summary>
    public int? WriteVersion { get; init; }
}

/// <summary>One file's plan: its status and the words its row shows.</summary>
public sealed record FilePlan(FileFacts Facts, FileStatus Status, string Summary, IReadOnlyList<string> Notes)
{
    public string Path => Facts.Path;

    /// <summary>The write would change the file: new, changed or quietly changed.</summary>
    public bool WillWrite => Status is FileStatus.New or FileStatus.Changed or FileStatus.Quiet;

    /// <summary>
    /// What the plan commits to, for "what you saw is what is written": the target, its status, the model's fingerprint
    /// and the version of the file that was diffed. Two plans with the same key write the same bytes to the same file.
    /// </summary>
    public string Key => $"{Path.ToUpperInvariant()}|{Status}|{Facts.ModelFingerprint}|{Facts.Disk?.Length}:{Facts.Disk?.WrittenTicks}";

    /// <summary>Decides a file's plan from what is known about it.</summary>
    public static FilePlan Decide(FileFacts f, int writeVersion)
    {
        var notes = new List<string>();
        if (f.CreatesFolder) notes.Add("creates its folder");
        if (f.DiskArchiveVersion is int v && v < writeVersion)
            notes.Add($"file on disk is version {v}; writing {writeVersion}; set Version {v} to keep it");
        if (f.Error is { } error) return new FilePlan(f, FileStatus.Error, error, notes);
        if (f.Disk is null) return new FilePlan(f, FileStatus.New, $"new file · {Describe.Plural(f.ModelObjects, "object")}", notes);
        if (f.DiskFingerprint is not null && f.DiskFingerprint == f.ModelFingerprint)
            return new FilePlan(f, FileStatus.NoChange, "no change · skipped", notes);
        if (f.GateFailure is { } gate) notes.Insert(0, "fails the gate: " + gate);
        if (f.Review is { Changes: 0 } quiet)
            return new FilePlan(f, FileStatus.Quiet, "no reviewable change; " + Quietly(f), notes);
        return new FilePlan(f, FileStatus.Changed, f.Review?.ToString() ?? "changed", notes);
    }

    /// <summary>What differs when the review sees no change: objects below tolerance, settings, tables, the version.</summary>
    private static string Quietly(FileFacts f)
    {
        var parts = new List<string>();
        if (f.DifferingObjects > 0)
            parts.Add($"{Describe.Plural(f.DifferingObjects, "object")} {(f.DifferingObjects == 1 ? "differs" : "differ")} below tolerance or in ignored properties");
        var sections = f.DifferingSections ?? [];
        if (sections.Contains("settings") || sections.Contains("cplane")) parts.Add("settings changed");
        var tables = sections.Select(s => s switch
        {
            "layer" => "layers", "material" => "materials", "linetype" => "linetypes", "dimstyle" => "dimension styles",
            "group" => "groups", "hatch-pattern" => "hatch patterns", "block" => "block definitions", "text" => "document user text",
            "view" => "views", "named-view" => "named views", "embedded" => "embedded files", "render" => "render content", "plug-in" => "plug-in data",
            _ => null,
        }).OfType<string>().ToList();
        if (tables.Count > 0) parts.Add($"tables changed ({string.Join(", ", tables)})");
        if (sections.Contains("archive"))
            parts.Add(f.DiskArchiveVersion is int v && f.WriteVersion is int w ? $"file version changes ({v} → {w})" : "file version changes");
        return parts.Count > 0 ? string.Join("; ", parts) : "the file differs in data the review doesn't compare";
    }
}

/// <summary>Why Write is disabled, or what it will do: the whole plan, for the Write button and the verdict line.</summary>
public sealed record WriteSummary(IReadOnlyList<FilePlan> Files, bool Stale, bool HasGate)
{
    public int ToWrite => Files.Count(f => f.WillWrite);

    public bool GateFails => Files.Any(f => f.Facts.GateFailure is not null && f.Status != FileStatus.NoChange);

    public bool AnyError => Files.Any(f => f.Status == FileStatus.Error);

    /// <summary>Write is enabled: something to write, current, no gate failure, no file with an error.</summary>
    public bool CanWrite => ToWrite > 0 && !Stale && !GateFails && !AnyError;

    /// <summary>Why Write is disabled; null while it is enabled.</summary>
    public string? Blocked =>
        Files.Count == 0 ? "No model to write."
        : Stale ? "Model changed since this review: Write waits for the next solution."
        : AnyError ? $"{Describe.Plural(Files.Count(f => f.Status == FileStatus.Error), "file")} can't be written: nothing is written until {(Files.Count(f => f.Status == FileStatus.Error) == 1 ? "it is" : "they are")} fixed."
        : GateFails ? "A file fails the gate, so nothing is written: an issue set is all or nothing."
        : ToWrite == 0 ? "Every file is up to date: nothing to write."
        : null;

    /// <summary>"Write", "Write 3 files".</summary>
    public string Button => ToWrite > 1 ? $"Write {ToWrite} files" : "Write";

    /// <summary>The verdict line: a badge and a sentence.</summary>
    public (VerdictTone Tone, string Badge, string Text) Verdict =>
        Files.Count == 0 ? (VerdictTone.NoGate, "NO MODEL", "Connect a Model and a Path.")
        : Stale ? (VerdictTone.Stale, "STALE", "Model changed since this review")
        : AnyError ? (VerdictTone.Fail, "BLOCKED", Files.First(f => f.Status == FileStatus.Error).Summary)
        : GateFails ? (VerdictTone.Fail, "FAIL", "Gate: " + Files.First(f => f.Facts.GateFailure is not null && f.Status != FileStatus.NoChange).Facts.GateFailure)
        : ToWrite == 0 ? (VerdictTone.Pass, "NO CHANGE", Files.Count == 1 ? "The file is up to date: nothing to write." : $"All {Files.Count} files are up to date: nothing to write.")
        : (HasGate ? VerdictTone.Pass : VerdictTone.NoGate, ToWrite == 1 ? "WRITE 1" : $"WRITE {ToWrite}",
            $"{Describe.Plural(ToWrite, "file")} to write" + (Files.Count > ToWrite ? $", {Describe.Count(Files.Count - ToWrite)} up to date" : ""));
}

/// <summary>One target the auto-write may write after a solution.</summary>
/// <param name="Path">The target's full path.</param>
/// <param name="Fingerprint">The model's exact fingerprint: what a write would put there.</param>
/// <param name="PlanKey">The file's <see cref="FilePlan.Key"/>: the auto-write acts only when it changes.</param>
/// <param name="ReadUpstream">The target is among its model's own sources (its provenance).</param>
/// <param name="WillWrite">The plan would write it.</param>
public readonly record struct AutoCandidate(string Path, string Fingerprint, string PlanKey, bool ReadUpstream, bool WillWrite);

/// <summary>What the auto-write does after one solution.</summary>
public sealed record AutoDecision(IReadOnlyList<string> Write, IReadOnlyList<string> Remarks, string? Warning);

/// <summary>
/// Write on every change (opt-in), with the loop rules, as a state machine with no Rhino in it:
/// <list type="bullet">
/// <item>it acts only after a solution that changed a file's plan;</item>
/// <item>a target read upstream (in its own model's provenance) is never auto-written: a remark says to press Write;</item>
/// <item>the solution started by a write's own refresh never auto-writes, so follow-ups never chain;</item>
/// <item>it never writes content it last wrote to that file (by fingerprint), and each target at most once per solution;</item>
/// <item>a target auto-written <see cref="Limit"/> times within <see cref="WindowMs"/> switches it off, with a warning.</item>
/// </list>
/// </summary>
public sealed class AutoWritePolicy
{
    public const int Limit = 5;
    public const long WindowMs = 60_000;

    private readonly Dictionary<string, string> written = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> seen = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<long>> times = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Opt-in; saved with the component. The safety net turns it off.</summary>
    public bool On
    {
        get => on;
        set
        {
            if (value && !on) seen.Clear(); // turning it on writes what is pending now
            on = value;
        }
    }

    private bool on;

    public AutoDecision Decide(IReadOnlyList<AutoCandidate> candidates, bool fromOwnRefresh, long nowMs)
    {
        var remarks = new List<string>();
        var write = new List<string>();
        foreach (var c in candidates.Where(c => c.ReadUpstream))
            remarks.Add($"{System.IO.Path.GetFileName(c.Path)} is read upstream, so it is never written automatically: press Write.");
        if (!On) return new AutoDecision([], [], null);
        // Plans this solution saw; only a change acts.
        var changed = candidates.Where(c => !seen.TryGetValue(c.Path, out var k) || k != c.PlanKey).ToList();
        foreach (var c in candidates) seen[c.Path] = c.PlanKey;
        if (fromOwnRefresh) return new AutoDecision([], remarks, null);
        foreach (var c in changed.DistinctBy(c => c.Path, StringComparer.OrdinalIgnoreCase))
        {
            if (!c.WillWrite || c.ReadUpstream) continue;
            if (written.TryGetValue(c.Path, out var last) && last == c.Fingerprint) continue;
            var recent = Recent(c.Path, nowMs);
            if (recent.Count >= Limit)
            {
                on = false;
                return new AutoDecision([], remarks,
                    $"Auto-write wrote {System.IO.Path.GetFileName(c.Path)} {Limit} times within a minute, so it is off now: look for a loop " +
                    "(another definition reading and writing these files, or a Pass that gates something upstream), then turn it on again.");
            }
            write.Add(c.Path);
        }
        return new AutoDecision(write, remarks, null);
    }

    /// <summary>Whether another Run or auto-write of <paramref name="path"/> is within the limit of <see cref="Limit"/> per <see cref="WindowMs"/>.</summary>
    public bool Allows(string path, long nowMs) => Recent(path, nowMs).Count < Limit;

    /// <summary>A write wrote <paramref name="path"/> with <paramref name="fingerprint"/>; <paramref name="auto"/> counts it towards the limit.</summary>
    public void Wrote(string path, string fingerprint, long nowMs, bool auto)
    {
        written[path] = fingerprint;
        if (auto) Recent(path, nowMs).Add(nowMs);
    }

    private List<long> Recent(string path, long nowMs)
    {
        if (!times.TryGetValue(path, out var list)) times[path] = list = [];
        list.RemoveAll(t => nowMs - t >= WindowMs);
        return list;
    }
}
