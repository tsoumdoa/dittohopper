namespace DittoHopper.Core;

/// <summary>
/// The kinds of row a filter chip hides: rows that need a look, or rows by what they are; a tally's rows are missing,
/// doubled (in two parts), extra and changed.
/// </summary>
public enum RowFilter { NeedsLook, Modified, Added, Removed, Events, Missing, Doubled, Extra, Changed, Ambiguous }

/// <summary>The panel's two tabs.</summary>
public enum ReviewTab { Changes, Unchanged }

/// <summary>What the verdict badge says: the gate passed or failed, there is no gate, or the diff is out of date.</summary>
public enum VerdictTone { Pass, Fail, NoGate, Stale }

/// <summary>
/// The verdict line: the badge, the text beside it (the gate and its first reason, or why the diff is stale), the Pass
/// it stands for (null without a gate), and a note for the right-hand side: "2 need a look", or empty.
/// </summary>
public sealed record Verdict(VerdictTone Tone, string Badge, string Text, bool? Pass, string Note);

/// <summary>
/// What the panel shows of a <see cref="Review"/>: the filter chips, the tab and the focused row, and from them the
/// visible rows and the verdict. No Rhino types, so it is unit tested without Rhino; Model Diff owns one and saves it in
/// the .gh file. The focus is kept by the row's identity, so it survives a solve of the same change and a new Scope.
/// </summary>
public sealed class PanelState
{
    private readonly HashSet<RowFilter> hidden = [];
    private string[] keys = [];
    private Dictionary<string, int> index = new(StringComparer.Ordinal);
    private Dictionary<ReviewRow, int> rowIndex = new(ReferenceEqualityComparer.Instance);
    private string? focus;

    /// <summary>The review the rows come from; null before the first <see cref="Attach"/> and after <see cref="Detach"/>.</summary>
    public Review? Review { get; private set; }

    public ReviewTab Tab
    {
        get => tab;
        set
        {
            if (tab == value) return;
            tab = value;
            Revision++;
        }
    }

    private ReviewTab tab;

    /// <summary>
    /// Counts every change to what is shown (a new review, a chip, the tab, the focus), so a painted panel can tell that
    /// what it painted is out of date.
    /// </summary>
    public int Revision { get; private set; }

    /// <summary>Shows <paramref name="review"/>, keeping the focus when its row is still there.</summary>
    public void Attach(Review review)
    {
        Review = review;
        Revision++;
        var rows = review.Rows;
        keys = new string[rows.Count];
        index = new Dictionary<string, int>(rows.Count, StringComparer.Ordinal);
        rowIndex = new Dictionary<ReviewRow, int>(rows.Count, ReferenceEqualityComparer.Instance);
        for (int i = 0; i < rows.Count; i++)
        {
            string key = Identity(rows[i]);
            // Two rows never share an identity in practice; if they do, the row id keeps them apart.
            if (index.ContainsKey(key)) key += "#" + rows[i].Id;
            keys[i] = key;
            index[key] = i;
            rowIndex[rows[i]] = i;
        }
        if (focus is not null && !index.ContainsKey(focus)) focus = null;
    }

    /// <summary>Forgets the review (A went empty), keeping the chips, the tab and the focus for when it comes back.</summary>
    public void Detach()
    {
        if (Review is null) return;
        Review = null;
        Revision++;
        keys = [];
        index = new(StringComparer.Ordinal);
        rowIndex = new(ReferenceEqualityComparer.Instance);
    }

    /// <summary>
    /// Which row it is, for the focus: a table event's id; for a change set, its kind, the property it changed and its
    /// objects. Neither flags nor groups are part of it, so a new Scope keeps it.
    /// </summary>
    public static string Identity(ReviewRow row)
    {
        if (row.Event is { } e) return e.Id;
        var s = row.Set;
        var parts = new List<string?> { s?.Kind.ToString(), s?.Change?.Property.ToString(), s?.Change?.Key, row.Objects.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) };
        foreach (var p in row.Objects) parts.AddRange([p.A?.ToString("N"), p.B?.ToString("N")]);
        return StableId.From("row", [.. parts]);
    }

    /// <summary>A row's position in the attached review; -1 for a row of another review.</summary>
    private int IndexOf(ReviewRow row) => rowIndex.TryGetValue(row, out int i) ? i : -1;

    private static int IndexByReference(IReadOnlyList<ReviewRow> rows, ReviewRow row)
    {
        for (int i = 0; i < rows.Count; i++) if (ReferenceEquals(rows[i], row)) return i;
        return -1;
    }

    /// <summary>The key a row is focused by.</summary>
    public string? KeyOf(ReviewRow row) => IndexOf(row) is int i and >= 0 ? keys[i] : null;

    public int Total => Review?.Rows.Count ?? 0;

    /// <summary>The chips switched off.</summary>
    public IReadOnlyCollection<RowFilter> Hidden => hidden;

    /// <summary>The focused row's key, for the .gh file.</summary>
    public string? FocusKey => focus;

    /// <summary>Restores saved state, replacing whatever was there; the next <see cref="Attach"/> drops a focus that no longer applies.</summary>
    public void Restore(IEnumerable<RowFilter> savedHidden, ReviewTab savedTab, string? focusKey)
    {
        hidden.Clear();
        hidden.UnionWith(savedHidden);
        Tab = savedTab;
        focus = string.IsNullOrEmpty(focusKey) ? null : focusKey;
        Revision++;
        if (Review is { } review) Attach(review);
    }

    /// <summary>The chip a row belongs to by what it is: a pairing to review is a modified row, a table event an event.</summary>
    public static RowFilter KindOf(ReviewRow row) => row.Filter ?? row.Status switch
    {
        ReviewStatus.Added => RowFilter.Added,
        ReviewStatus.Removed => RowFilter.Removed,
        ReviewStatus.Event => RowFilter.Events,
        _ => RowFilter.Modified,
    };

    /// <summary>The rows each chip counts: every row of that kind, or every row that needs a look.</summary>
    public int Count(RowFilter filter) => Review?.Rows.Count(r => Is(r, filter)) ?? 0;

    private static bool Is(ReviewRow row, RowFilter filter) =>
        filter == RowFilter.NeedsLook ? row.Group == ReviewGroupKind.NeedsLook : KindOf(row) == filter;

    public bool IsHidden(RowFilter filter) => hidden.Contains(filter);

    public void ToggleFilter(RowFilter filter)
    {
        if (!hidden.Remove(filter)) hidden.Add(filter);
        Revision++;
    }

    /// <summary>Whether the chips let a row through: its kind is on, and, if it needs a look, Needs a look is on.</summary>
    public bool IsVisible(ReviewRow row) =>
        !hidden.Contains(KindOf(row)) && !(row.Group == ReviewGroupKind.NeedsLook && hidden.Contains(RowFilter.NeedsLook));

    /// <summary>The rows the chips let through, in the review's order: what the Changes output passes on.</summary>
    public IReadOnlyList<ReviewRow> Visible => Review is { } r ? [.. r.Rows.Where(IsVisible)] : [];

    /// <summary>The focused row, if it is still in the review. It may be hidden by a chip: it stays focused.</summary>
    public ReviewRow? Focused => focus is not null && index.TryGetValue(focus, out int i) && Review is { } r ? r.Rows[i] : null;

    public void Focus(ReviewRow? row)
    {
        focus = row is null ? null : KeyOf(row);
        Revision++;
    }

    /// <summary>
    /// ▲ and ▼: the previous or next visible row. With nothing focused, ▼ goes to the first row and ▲ to the last;
    /// a focus hidden by a chip moves to the nearest visible row in that direction.
    /// </summary>
    public ReviewRow? Move(int delta)
    {
        var visible = Visible;
        if (visible.Count == 0) return Focused;
        ReviewRow next;
        if (Focused is not { } current) next = delta > 0 ? visible[0] : visible[^1];
        else
        {
            int at = IndexByReference(visible, current);
            if (at >= 0) next = visible[Math.Clamp(at + Math.Sign(delta), 0, visible.Count - 1)];
            else
            {
                // Hidden: the nearest visible row after (or before) it in the review's order.
                int position = IndexOf(current);
                next = delta > 0
                    ? visible.FirstOrDefault(r => IndexOf(r) > position) ?? visible[^1]
                    : visible.LastOrDefault(r => IndexOf(r) < position) ?? visible[0];
            }
        }
        Focus(next);
        return next;
    }

    /// <summary>
    /// The verdict: PASS or FAIL as the gate says, NO GATE without one, STALE when the diff no longer describes the model
    /// (never a PASS then). <see cref="Verdict.Pass"/> is what the Pass output says: null without a gate, False when stale.
    /// </summary>
    public Verdict Verdict(bool stale)
    {
        if (Review is null) return NoResult;
        // A tally always gives a Pass: the tally is the check.
        if (Review.TallyResult is { } t)
        {
            if (stale) return new(VerdictTone.Stale, "STALE", StaleText, false, "");
            string first = t.Why.Count > 0 ? t.Why[0] : $"every object in exactly one part ({Describe.Count(t.Accounted)} accounted)";
            return new(t.Pass ? VerdictTone.Pass : VerdictTone.Fail, t.Pass ? "TALLY PASS" : "TALLY FAIL", Capital(first), t.Pass, "");
        }
        var gate = Review.Gate;
        string note = NeedsLookText;
        if (stale) return new(VerdictTone.Stale, "STALE", StaleText, gate is null ? null : false, note);
        if (gate is null) return new(VerdictTone.NoGate, "NO GATE", "No gate: connect layers that must not change to Gate for a Pass", null, note);
        string reason = gate.Why.Count > 0 ? gate.Why[0] : "";
        return new(gate.Pass ? VerdictTone.Pass : VerdictTone.Fail, gate.Pass ? "PASS" : "FAIL", $"Gate {gate.Layers}: {reason}", gate.Pass, note);
    }

    /// <summary>The verdict with no result.</summary>
    public static Verdict NoResult { get; } = new(VerdictTone.NoGate, "—", "No result", null, "");

    /// <summary>The verdict line's words for a stale diff.</summary>
    public const string StaleText = "Model changed since this diff";

    /// <summary>"2 need a look", "1 needs a look", or empty when nothing does.</summary>
    public string NeedsLookText
    {
        get
        {
            int needs = Count(RowFilter.NeedsLook);
            return needs > 0 ? $"{Describe.Count(needs)} {(needs == 1 ? "needs" : "need")} a look" : "";
        }
    }

    /// <summary>The footer's and the summary card's count line: "7 changes · 2 need a look"; a tally's chips.</summary>
    public string Counts => Review?.TallyResult is { } t
        ? $"{Describe.Count(t.Accounted)} accounted · {Describe.Count(t.Missing.Count)} missing · {Describe.Count(t.Doubled.Count)} in two parts · {Describe.Count(t.Extra.Count)} extra"
            + (t.Changed.Count > 0 ? $" · {Describe.Count(t.Changed.Count)} changed" : "")
            + (t.Ambiguous.Count > 0 ? $" · {Describe.Count(t.Ambiguous.Count)} ambiguous" : "")
        : Describe.Plural(Total, "change") + (NeedsLookText is { Length: > 0 } needs ? " · " + needs : "");

    private static string Capital(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];
}
