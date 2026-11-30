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

/// <summary>
/// Run's loop guard, with no Rhino in it: a file written <see cref="Limit"/> times within <see cref="WindowMs"/> by Run
/// (a definition whose Run is driven by something the write changes) is paused for Run, and stays paused however long
/// passes (round 12: the pause is latched), until a press of Write for it (<see cref="Clear"/>). A press of Write is
/// never limited. (Write on every change, and its rules, were removed from v3a: see design.md.)
/// </summary>
public sealed class RunLimit
{
    public const int Limit = 5;
    public const long WindowMs = 60_000;

    private readonly Dictionary<string, List<long>> times = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> paused = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether another Run write of <paramref name="path"/> is within the limit. Reaching it pauses the file for Run until <see cref="Clear"/>.</summary>
    public bool Allows(string path, long nowMs)
    {
        if (paused.Contains(path)) return false;
        if (Recent(path, nowMs).Count < Limit) return true;
        paused.Add(path);
        return false;
    }

    /// <summary>Whether <paramref name="path"/> is paused for Run.</summary>
    public bool Paused(string path) => paused.Contains(path);

    /// <summary>A press of Write for <paramref name="path"/>: its pause and its history are gone, so Run writes it again at once.</summary>
    public void Clear(string path)
    {
        paused.Remove(path);
        times.Remove(path);
    }

    /// <summary>Run wrote <paramref name="path"/>.</summary>
    public void Wrote(string path, long nowMs) => Recent(path, nowMs).Add(nowMs);

    private List<long> Recent(string path, long nowMs)
    {
        if (!times.TryGetValue(path, out var list)) times[path] = list = [];
        list.RemoveAll(t => nowMs - t >= WindowMs);
        return list;
    }
}
