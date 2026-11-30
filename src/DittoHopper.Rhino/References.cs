using System.Text.RegularExpressions;
using Rhino.DocObjects;
using Rhino.Geometry;

namespace DittoHopper.Rhino;

/// <summary>
/// The id-valued references a Model's entries make to other entries, beyond layers, materials, linetypes, groups and
/// instances' definitions (v3b review, item 7): what Split must carry and Merge must remap or list.
/// <list type="bullet">
/// <item>A dimension style's arrow blocks (<c>ArrowBlockId1</c>, <c>ArrowBlockId2</c>, <c>LeaderArrowBlockId</c>) and its parent style (<c>ParentId</c>).</item>
/// <item>An annotation's style (<c>DimensionStyleId</c>), a leader's and a centre mark's own arrow blocks, and arrow blocks an annotation overrides.</item>
/// <item>Object ids in a text's fields (<c>%&lt;ObjectName("…")&gt;%</c>, read through <c>PlainTextWithFields</c>).</item>
/// <item>A clipping plane's participation lists (object ids and layer indices).</item>
/// </list>
/// </summary>
internal static class References
{
    private static readonly Regex Guids = new(@"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}", RegexOptions.CultureInvariant);

    /// <summary>The blocks a style draws as arrows.</summary>
    public static IEnumerable<Guid> ArrowBlocks(DimensionStyle d) =>
        new[] { d.ArrowBlockId1, d.ArrowBlockId2, d.LeaderArrowBlockId }.Where(g => g != Guid.Empty);

    /// <summary>The arrow fields of a style that hold block ids.</summary>
    public static readonly DimensionStyle.Field[] ArrowFields =
        [DimensionStyle.Field.ArrowBlockId1, DimensionStyle.Field.ArrowBlockId2, DimensionStyle.Field.LeaderArrowBlock];

    /// <summary>
    /// The blocks a piece of geometry uses as arrows: a leader's and a centre mark's own, and any arrow block an annotation
    /// overrides on its style (<paramref name="style"/> finds the style by id).
    /// </summary>
    public static IEnumerable<Guid> ArrowBlocks(GeometryBase g, Func<Guid, DimensionStyle?> style)
    {
        var found = new List<Guid>();
        if (g is Leader l && l.LeaderArrowBlockId != Guid.Empty) found.Add(l.LeaderArrowBlockId);
        if (g is Centermark c)
        {
            if (c.ArrowBlockId1 != Guid.Empty) found.Add(c.ArrowBlockId1);
            if (c.ArrowBlockId2 != Guid.Empty) found.Add(c.ArrowBlockId2);
        }
        if (g is AnnotationBase a && OverriddenArrows(a).Any() && style(a.DimensionStyleId) is { } parent && a.GetDimensionStyle(parent) is { } effective)
            found.AddRange(ArrowBlocks(effective));
        return found.Distinct();
    }

    /// <summary>The arrow fields an annotation overrides on its style.</summary>
    public static IEnumerable<DimensionStyle.Field> OverriddenArrows(AnnotationBase a) =>
        a.HasPropertyOverrides ? ArrowFields.Where(a.IsPropertyOverridden) : [];

    /// <summary>The object ids a text's fields name (<c>%&lt;ObjectName("…")&gt;%</c>, area and the like).</summary>
    public static IReadOnlyList<Guid> FieldIds(GeometryBase g)
    {
        if (g is not AnnotationBase a) return [];
        string text;
        try { text = a.PlainTextWithFields ?? ""; }
        catch (Exception ex) when (ex is InvalidOperationException or NullReferenceException) { return []; }
        if (!text.Contains("%<", StringComparison.Ordinal)) return [];
        return [.. Guids.Matches(text).Select(m => Guid.Parse(m.Value)).Distinct()];
    }

    /// <summary>A clipping plane's participation lists: the objects and layer indices it clips (or doesn't), when it has them.</summary>
    public static (IReadOnlyList<Guid> Objects, IReadOnlyList<int> Layers, bool Exclusion)? Participation(GeometryBase g)
    {
        if (g is not ClippingPlaneSurface c || !c.ParticipationListsEnabled) return null;
        c.GetClipParticipation(out var objects, out var layers, out bool exclusion);
        return ([.. objects ?? []], [.. layers ?? []], exclusion);
    }

    /// <summary>
    /// A dimension style field that is a length: how to read and set it, and the factor a merge into other units converts
    /// it by. Model lengths scale with the model; a roundoff is in its style's display units, so it scales only when those
    /// are the model's units.
    /// </summary>
    public sealed record Length(Func<DimensionStyle, double> Get, Action<DimensionStyle, double> Set, Func<DimensionStyle, double, double> Factor);

    private static Length Model(Func<DimensionStyle, double> get, Action<DimensionStyle, double> set) => new(get, set, (_, s) => s);

    /// <summary>
    /// Every dimension style field that is a length (RhinoCommon 8.20's <see cref="DimensionStyle.Field"/>, audited, round 3):
    /// what Merge converts in an annotation's overrides, and checks by value after. The rest are not lengths: flags, colours,
    /// enums, text, ids, angles, ratios (length factors, dimension scale, tolerance and stack height scales), resolutions
    /// (digits), and plot weights (in millimetres whatever the model's units).
    /// </summary>
    public static readonly IReadOnlyDictionary<DimensionStyle.Field, Length> Lengths = new Dictionary<DimensionStyle.Field, Length>
    {
        [DimensionStyle.Field.ExtensionLineExtension] = Model(d => d.ExtensionLineExtension, (d, v) => d.ExtensionLineExtension = v),
        [DimensionStyle.Field.ExtensionLineOffset] = Model(d => d.ExtensionLineOffset, (d, v) => d.ExtensionLineOffset = v),
        [DimensionStyle.Field.Arrowsize] = Model(d => d.ArrowLength, (d, v) => d.ArrowLength = v),
        [DimensionStyle.Field.LeaderArrowsize] = Model(d => d.LeaderArrowLength, (d, v) => d.LeaderArrowLength = v),
        [DimensionStyle.Field.Centermark] = Model(d => d.CentermarkSize, (d, v) => d.CentermarkSize = v),
        [DimensionStyle.Field.TextGap] = Model(d => d.TextGap, (d, v) => d.TextGap = v),
        [DimensionStyle.Field.TextHeight] = Model(d => d.TextHeight, (d, v) => d.TextHeight = v),
        [DimensionStyle.Field.DimensionLineExtension] = Model(d => d.DimensionLineExtension, (d, v) => d.DimensionLineExtension = v),
        [DimensionStyle.Field.ToleranceUpperValue] = Model(d => d.ToleranceUpperValue, (d, v) => d.ToleranceUpperValue = v),
        [DimensionStyle.Field.ToleranceLowerValue] = Model(d => d.ToleranceLowerValue, (d, v) => d.ToleranceLowerValue = v),
        [DimensionStyle.Field.BaselineSpacing] = Model(d => d.BaselineSpacing, (d, v) => d.BaselineSpacing = v),
        [DimensionStyle.Field.MaskBorder] = Model(d => d.MaskOffset, (d, v) => d.MaskOffset = v),
        [DimensionStyle.Field.FixedExtensionLength] = Model(d => d.FixedExtensionLength, (d, v) => d.FixedExtensionLength = v),
        [DimensionStyle.Field.LeaderLandingLength] = Model(d => d.LeaderLandingLength, (d, v) => d.LeaderLandingLength = v),
        [DimensionStyle.Field.Round] = new(d => d.Roundoff, (d, v) => d.Roundoff = v,
            (d, s) => d.DimensionLengthDisplay == DimensionStyle.LengthDisplay.ModelUnits ? s : 1),
        [DimensionStyle.Field.AltRound] = new(d => d.AlternateRoundoff, (d, v) => d.AlternateRoundoff = v,
            (d, s) => d.AlternateDimensionLengthDisplay == DimensionStyle.LengthDisplay.ModelUnits ? s : 1),
    };
}
