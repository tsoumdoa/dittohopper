namespace DittoHopper.Core;

/// <summary>The kinds of row a filter chip hides: rows that need a look, or rows by what they are.</summary>
public enum RowFilter { NeedsLook, Modified, Added, Removed, Events }

/// <summary>The Review panel's two tabs.</summary>
public enum ReviewTab { Changes, Unchanged }

/// <summary>What the verdict badge says: the gate passed or failed, there is no gate, or the review is out of date.</summary>
public enum VerdictTone { Pass, Fail, NoGate, Stale }

/// <summary>
/// The verdict line: the badge, the text beside it (the gate and its first reason, or why the review is stale), and the
/// Ok output in words: "Ok = true", "Ok = false · 2 to check".
/// </summary>
public sealed record Verdict(VerdictTone Tone, string Badge, string Text, bool Ok, string OkText);

/// <summary>
/// The reviewer's side of a <see cref="Review"/>: which rows are ticked as checked, the filter chips, the tab and the
/// focused row, and from them the rows picked for output and the Ok verdict. No Rhino types, so it is unit tested
/// without Rhino; the Grasshopper Review component owns one and saves it in the .gh file.
/// <para>
/// A tick is stored as a row's <see cref="Identity"/> (which objects, which kind of change) with a
/// <see cref="Fingerprint"/> of what the change is. <see cref="Attach"/> keeps a tick only when a row with the same
/// identity and the same fingerprint is still there: a tick means "I checked this exact change", so it clears when the
/// change becomes a different one, and it is dropped when the row is gone.
/// </para>
/// </summary>
public sealed class ReviewChecklist
{
    private readonly Dictionary<string, string> ticks = new(StringComparer.Ordinal);
    private readonly HashSet<RowFilter> hidden = [];
    private string[] keys = [], prints = [];
    private Dictionary<string, int> index = new(StringComparer.Ordinal);
    private Dictionary<ReviewRow, int> rowIndex = new(ReferenceEqualityComparer.Instance);
    private string? focus;

    /// <summary>The review the rows come from; null until the first <see cref="Attach"/>.</summary>
    public Review? Review { get; private set; }

    public ReviewTab Tab { get; set; }

    /// <summary>
    /// Shows <paramref name="review"/>: keeps the ticks whose row is still there with the same change, drops the rest,
    /// and keeps the focus when its row is still there. Returns how many ticks were dropped or cleared.
    /// </summary>
    public int Attach(Review review)
    {
        Review = review;
        var rows = review.Rows;
        keys = new string[rows.Count];
        prints = new string[rows.Count];
        index = new Dictionary<string, int>(rows.Count, StringComparer.Ordinal);
        rowIndex = new Dictionary<ReviewRow, int>(rows.Count, ReferenceEqualityComparer.Instance);
        for (int i = 0; i < rows.Count; i++)
        {
            string key = Identity(rows[i]);
            // Two rows never share an identity in practice; if they do, the row id keeps them apart.
            if (index.ContainsKey(key)) key += "#" + rows[i].Id;
            keys[i] = key;
            prints[i] = Fingerprint(review, rows[i]);
            index[key] = i;
            rowIndex[rows[i]] = i;
        }
        int before = ticks.Count;
        foreach (var (key, print) in ticks.ToList())
            if (!index.TryGetValue(key, out int i) || prints[i] != print) ticks.Remove(key);
        if (focus is not null && !index.ContainsKey(focus)) focus = null;
        return before - ticks.Count;
    }

    /// <summary>
    /// Which change a row is, stable across solves: a table event's id (its table, kind and entries); for a change set,
    /// its kind, the property it changed and its objects. Neither flags nor groups are part of it, so a new Scope keeps
    /// the ticks.
    /// </summary>
    public static string Identity(ReviewRow row)
    {
        if (row.Event is { } e) return e.Id;
        var s = row.Set;
        var parts = new List<string?> { s?.Kind.ToString(), s?.Change?.Property.ToString(), s?.Change?.Key };
        parts.AddRange(row.Objects.Select(p => $"{p.A:N}>{p.B:N}"));
        return StableId.From("row", [.. parts]);
    }

    /// <summary>
    /// What the change is: the row's status and description (which say what changed, where, by how much and why),
    /// its objects, the values from → to and, for a shape change, the geometry ladder's verdict per object.
    /// </summary>
    public static string Fingerprint(Review review, ReviewRow row)
    {
        var parts = new List<string?> { row.Status.ToString(), row.Description };
        parts.AddRange(row.Objects.Select(p => $"{p.A:N}>{p.B:N}"));
        if (row.Set?.Change is { } c) parts.AddRange([c.From, c.To, c.FromSource?.ToString(), c.ToSource?.ToString()]);
        if (row.Event is { } e)
        {
            parts.AddRange([e.Label, e.From, e.To, e.AffectedObjects.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
            parts.AddRange(e.Shares.Select(x => $"{x.B:N}:{x.Objects}"));
        }
        foreach (var pair in row.Objects)
            if (review.Run.GeometryOf(pair) is { } g) parts.AddRange([g.Level.ToString(), g.Detail]);
        return StableId.From("print", [.. parts]);
    }

    /// <summary>A row's position in the attached review; -1 for a row of another review.</summary>
    private int IndexOf(ReviewRow row) => rowIndex.TryGetValue(row, out int i) ? i : -1;

    private static int IndexByReference(IReadOnlyList<ReviewRow> rows, ReviewRow row)
    {
        for (int i = 0; i < rows.Count; i++) if (ReferenceEquals(rows[i], row)) return i;
        return -1;
    }

    /// <summary>The key a row is ticked and focused by.</summary>
    public string? KeyOf(ReviewRow row) => IndexOf(row) is int i and >= 0 ? keys[i] : null;

    public bool IsTicked(ReviewRow row) => IndexOf(row) is int i and >= 0 && ticks.TryGetValue(keys[i], out var p) && p == prints[i];

    public void SetTicked(ReviewRow row, bool on)
    {
        int i = IndexOf(row);
        if (i < 0) return;
        if (on) ticks[keys[i]] = prints[i];
        else ticks.Remove(keys[i]);
    }

    public void Toggle(ReviewRow row) => SetTicked(row, !IsTicked(row));

    /// <summary>Ticked rows of the current review.</summary>
    public int Ticked => Review?.Rows.Count(IsTicked) ?? 0;

    public int Total => Review?.Rows.Count ?? 0;

    /// <summary>The stored ticks, identity → fingerprint: what the .gh file saves.</summary>
    public IReadOnlyDictionary<string, string> Ticks => ticks;

    /// <summary>The chips switched off.</summary>
    public IReadOnlyCollection<RowFilter> Hidden => hidden;

    /// <summary>The focused row's key, for the .gh file.</summary>
    public string? FocusKey => focus;

    /// <summary>
    /// Restores saved state before the first <see cref="Attach"/>, which then drops what no longer applies. Replaces
    /// whatever was there.
    /// </summary>
    public void Restore(IEnumerable<KeyValuePair<string, string>> savedTicks, IEnumerable<RowFilter> savedHidden, ReviewTab tab, string? focusKey)
    {
        ticks.Clear();
        foreach (var (k, v) in savedTicks) ticks[k] = v;
        hidden.Clear();
        hidden.UnionWith(savedHidden);
        Tab = tab;
        focus = string.IsNullOrEmpty(focusKey) ? null : focusKey;
        if (Review is { } review) Attach(review);
    }

    /// <summary>The chip a row belongs to by what it is: a pairing to review is a modified row, a table event an event.</summary>
    public static RowFilter KindOf(ReviewRow row) => row.Status switch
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
    }

    /// <summary>Whether the chips let a row through: its kind is on, and, if it needs a look, Needs a look is on.</summary>
    public bool IsVisible(ReviewRow row) =>
        !hidden.Contains(KindOf(row)) && !(row.Group == ReviewGroupKind.NeedsLook && hidden.Contains(RowFilter.NeedsLook));

    /// <summary>The rows the chips let through, in the review's order.</summary>
    public IReadOnlyList<ReviewRow> Visible => Review is { } r ? [.. r.Rows.Where(IsVisible)] : [];

    /// <summary>The focused row, if it is still in the review. It may be hidden by a chip: it stays focused.</summary>
    public ReviewRow? Focused => focus is not null && index.TryGetValue(focus, out int i) && Review is { } r ? r.Rows[i] : null;

    public void Focus(ReviewRow? row) => focus = row is null ? null : KeyOf(row);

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
    /// The rows the Changes output passes on: every ticked row (a tick is an explicit pick, so a chip doesn't hide it),
    /// or, when none is ticked, every visible row.
    /// </summary>
    public IReadOnlyList<ReviewRow> Picked
    {
        get
        {
            if (Review is not { } r) return [];
            var ticked = r.Rows.Where(IsTicked).ToList();
            return ticked.Count > 0 ? ticked : Visible;
        }
    }

    /// <summary>Rows that need a look and are not ticked yet.</summary>
    public int ToCheck => Review?.Rows.Count(r => r.Group == ReviewGroupKind.NeedsLook && !IsTicked(r)) ?? 0;

    /// <summary>
    /// The verdict: Ok is true only when the gate passes (no gate is no failure), every row that needs a look is ticked,
    /// and the review is not <paramref name="stale"/>. A stale review shows no PASS.
    /// </summary>
    public Verdict Verdict(bool stale)
    {
        var gate = Review?.Gate;
        int left = ToCheck;
        bool ok = Review is not null && !stale && gate is not { Pass: false } && left == 0;
        string okText = ok ? "Ok = true"
            : Review is null ? "Ok = false · no result"
            : stale ? "Ok = false · stale"
            : left > 0 ? $"Ok = false · {Describe.Count(left)} to check"
            : "Ok = false · gate";
        if (Review is null) return new(VerdictTone.NoGate, "—", "No result", false, okText);
        if (stale) return new(VerdictTone.Stale, "STALE", StaleText, false, okText);
        if (gate is null) return new(VerdictTone.NoGate, "NO GATE", "No gate: Ok needs every row that needs a look ticked", ok, okText);
        string reason = gate.Why.Count > 0 ? gate.Why[0] : "";
        return new(gate.Pass ? VerdictTone.Pass : VerdictTone.Fail, gate.Pass ? "PASS" : "FAIL", $"Gate {gate.Layers}: {reason}", ok, okText);
    }

    /// <summary>The verdict line's words for a stale review.</summary>
    public const string StaleText = "Model changed since this review";

    /// <summary>"2 of 7 ticked".</summary>
    public string Progress => $"{Describe.Count(Ticked)} of {Describe.Count(Total)} ticked";

    /// <summary>The zoomed-out panel's count line: "7 changes · 2 need a look".</summary>
    public string Counts
    {
        get
        {
            int needs = Count(RowFilter.NeedsLook);
            return Describe.Plural(Total, "change") + (needs > 0 ? $" · {Describe.Count(needs)} {(needs == 1 ? "needs" : "need")} a look" : "");
        }
    }
}
