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
    /// The dimension style fields that are lengths: an annotation that overrides one of these (other than the text height,
    /// which Merge scales) can't be scaled into other units, and is listed.
    /// </summary>
    public static readonly DimensionStyle.Field[] LengthFields =
    [
        DimensionStyle.Field.ExtensionLineExtension, DimensionStyle.Field.ExtensionLineOffset, DimensionStyle.Field.Arrowsize,
        DimensionStyle.Field.LeaderArrowsize, DimensionStyle.Field.Centermark, DimensionStyle.Field.TextGap,
        DimensionStyle.Field.DimensionLineExtension, DimensionStyle.Field.BaselineSpacing, DimensionStyle.Field.FixedExtensionLength,
        DimensionStyle.Field.LeaderLandingLength, DimensionStyle.Field.MaskBorder, DimensionStyle.Field.ToleranceUpperValue,
        DimensionStyle.Field.ToleranceLowerValue, DimensionStyle.Field.Round, DimensionStyle.Field.AltRound,
    ];
}
