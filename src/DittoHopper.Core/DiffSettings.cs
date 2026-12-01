using System.Text.Json.Serialization;

namespace DittoHopper.Core;

public sealed record DiffSettings
{
    /// <summary>The key Stamp IDs writes. Always identity, never data, even when another <see cref="StableKey"/> is configured.</summary>
    public const string DefaultStableKey = "diff:uid";

    /// <summary>User-text key whose value is an object's own stable id (matching pass 1).</summary>
    public string StableKey { get; init; } = DefaultStableKey;

    /// <summary>True for user-text keys that are identity rather than data, so never reported as changes.</summary>
    public bool IsStableKey(string key) => key == StableKey || key == DefaultStableKey;

    /// <summary>Share of an A layer's matched objects that must sit on one new B layer to infer it is that layer.</summary>
    public double LayerInferShare { get; init; } = 0.60;

    /// <summary>
    /// The deviation, in A's units, below which a geometry difference is not a real change (Data-only, or a
    /// rigid fit's residual). Null = the comparison's absolute tolerance.
    /// </summary>
    public double? ShapeTolerance { get; init; }

    /// <summary>
    /// The nudge threshold is this many absolute tolerances (the comparison's, never <see cref="ShapeTolerance"/>): a
    /// move longer than the tolerance but shorter than the threshold is flagged as a possible slip (<see cref="Detectors.TinyNudge"/>).
    /// </summary>
    public double NudgeFactor { get; init; } = 10;

    /// <summary>The lowest score at which matching pass 5 pairs two objects. Such pairs need review.</summary>
    public double FuzzyThreshold { get; init; } = 0.75;

    /// <summary>
    /// "I meant to change": a layer path glob such as <c>Facade::*</c> (<c>*</c> is any text, <c>?</c> one
    /// character, case ignored). Changes on other layers are flagged <see cref="Detectors.OutsideScope"/>. Null = no scope.
    /// </summary>
    public string? ScopeGlob { get; init; }

    /// <summary>
    /// Several "I meant to change" patterns, any of which puts a layer in scope; when set, they replace
    /// <see cref="ScopeGlob"/>. Each item is one glob, so a layer name with a comma in it still matches literally.
    /// </summary>
    public IReadOnlyList<string>? ScopeGlobs { get; init; }

    /// <summary>The scope's patterns, blanks removed: <see cref="ScopeGlobs"/> when given, else <see cref="ScopeGlob"/>.</summary>
    [JsonIgnore]
    public IReadOnlyList<string> ScopePatterns =>
        ScopeGlobs is { } many ? [.. many.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim())]
        : string.IsNullOrWhiteSpace(ScopeGlob) ? [] : [ScopeGlob.Trim()];

    /// <summary>The scope for display, "Facade::*, Site"; null without one.</summary>
    [JsonIgnore]
    public string? ScopeText => ScopePatterns is { Count: > 0 } p ? string.Join(", ", p) : null;

    public PropertyToggles Toggles { get; init; } = new();
}

/// <summary>What counts as a change. Defaults follow the design doc.</summary>
public sealed record PropertyToggles
{
    /// <summary>Rigid moves of geometry, and instance transforms.</summary>
    public bool Placement { get; init; } = true;
    /// <summary>Any other geometry change.</summary>
    public bool Shape { get; init; } = true;
    public bool Layer { get; init; } = true;
    /// <summary>Which definition an instance uses, and definition content edits.</summary>
    public bool BlockDefinition { get; init; } = true;
    public bool GroupMembership { get; init; } = true;
    public bool DisplayOrder { get; init; }
    public bool Color { get; init; } = true;
    public bool Material { get; init; } = true;
    public bool Linetype { get; init; } = true;
    public bool PrintWidth { get; init; }
    public bool Name { get; init; } = true;
    /// <summary>Object user text, per key, and the document's user text.</summary>
    public bool UserText { get; init; } = true;
    /// <summary>A layer shown or hidden. Listed as ignorable, and never fails a gate.</summary>
    public bool Visibility { get; init; } = true;
    /// <summary>A layer locked or unlocked. Listed as ignorable, and never fails a gate.</summary>
    public bool Lock { get; init; } = true;
}
