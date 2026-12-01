namespace DittoHopper.Core;

/// <summary>
/// The kinds of row a filter chip hides: rows that need a look, or rows by what they are (<see cref="Events"/> is the
/// Model chip: the whole Model section); a tally's rows are missing, doubled (in two parts), extra and changed.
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
/// What the panel shows of a <see cref="Review"/>: the filter chips, the tab, By change or By object, the collapsed
/// sections and sub-groups, the expanded rows, the focused and the isolated row, and whether unchanged objects are drawn;
/// from them the rows listed, the rows drawn and the verdict. No Rhino types, so it is unit tested without Rhino; Model
/// Diff owns one and saves the chips, tab, focus, grouping and the Unchanged toggle in the .gh file. Collapse, expansion
/// and isolation are transient. The focus is kept by the row's identity, so it survives a solve of the same change and a
/// new Scope.
/// </summary>
public sealed class PanelState
{
    private readonly HashSet<RowFilter> hidden = [];
    private readonly HashSet<string> collapsed = new(StringComparer.Ordinal);
    private readonly HashSet<string> expanded = new(StringComparer.Ordinal);
    // The rows of the current grouping, each top-level row followed by its children, with their keys and parents.
    private ReviewRow[] rows = [];
    private string[] keys = [];
    private Dictionary<string, int> index = new(StringComparer.Ordinal);
    private Dictionary<ReviewRow, int> rowIndex = new(ReferenceEqualityComparer.Instance);
    private Dictionary<ReviewRow, ReviewRow> parents = new(ReferenceEqualityComparer.Instance);
    private string? focus, isolated;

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

    /// <summary>The Objects section by change or by object. A focus or isolation on a row the other grouping hasn't goes.</summary>
    public ObjectGrouping Grouping
    {
        get => grouping;
        set
        {
            if (grouping == value) return;
            grouping = value;
            Revision++;
            Index();
        }
    }

    private ObjectGrouping grouping;

    /// <summary>The Unchanged chip: the viewport draws the unchanged objects too, as slate context.</summary>
    public bool ShowUnchanged
    {
        get => showUnchanged;
        set
        {
            if (showUnchanged == value) return;
            showUnchanged = value;
            Revision++;
        }
    }

    private bool showUnchanged;

    /// <summary>
    /// Counts every change to what is shown (a new review, a chip, the tab, the grouping, a collapse, the focus, the
    /// isolation), so a painted panel or a viewport drawing can tell that it is out of date.
    /// </summary>
    public int Revision { get; private set; }

    /// <summary>Shows <paramref name="review"/>, keeping the focus and the isolation when their rows are still there.</summary>
    public void Attach(Review review)
    {
        Review = review;
        Revision++;
        Index();
    }

    private void Index()
    {
        var list = new List<ReviewRow>();
        parents = new(ReferenceEqualityComparer.Instance);
        foreach (var row in Review?.RowsOf(grouping) ?? [])
        {
            list.Add(row);
            foreach (var child in row.Children)
            {
                list.Add(child);
                parents[child] = row;
            }
        }
        rows = [.. list];
        keys = new string[rows.Length];
        index = new Dictionary<string, int>(rows.Length, StringComparer.Ordinal);
        rowIndex = new Dictionary<ReviewRow, int>(rows.Length, ReferenceEqualityComparer.Instance);
        for (int i = 0; i < rows.Length; i++)
        {
            string key = Identity(rows[i]);
            // Two rows never share an identity in practice; if they do, the row id keeps them apart.
            if (index.ContainsKey(key)) key += "#" + rows[i].Id;
            keys[i] = key;
            index[key] = i;
            rowIndex[rows[i]] = i;
        }
        if (Review is null) return;
        if (focus is not null && !index.ContainsKey(focus)) focus = null;
        if (isolated is not null && !index.ContainsKey(isolated)) isolated = null;
    }

    /// <summary>Forgets the review (A went empty), keeping the chips, the tab and the focus for when it comes back.</summary>
    public void Detach()
    {
        if (Review is null) return;
        Review = null;
        Revision++;
        Index();
    }

    /// <summary>
    /// Which row it is, for the focus: its <see cref="ReviewRow.Key"/> when it has one (a user-text key, an object, a
    /// child); a table event's id; for a change set, its kind, the property it changed and its objects. Neither flags nor
    /// groups are part of it, so a new Scope keeps it.
    /// </summary>
    public static string Identity(ReviewRow row)
    {
        if (row.Key is { } key) return key;
        if (row.Event is { } e) return e.Id;
        var s = row.Set;
        var parts = new List<string?> { s?.Kind.ToString(), s?.Change?.Property.ToString(), s?.Change?.Key, row.Objects.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) };
        foreach (var p in row.Objects) parts.AddRange([p.A?.ToString("N"), p.B?.ToString("N")]);
        return StableId.From("row", [.. parts]);
    }

    /// <summary>A row's position in the current grouping's rows; -1 for a row of another review or grouping.</summary>
    private int IndexOf(ReviewRow row) => rowIndex.TryGetValue(row, out int i) ? i : -1;

    private static int IndexByReference(IReadOnlyList<ReviewRow> rows, ReviewRow row)
    {
        for (int i = 0; i < rows.Count; i++) if (ReferenceEquals(rows[i], row)) return i;
        return -1;
    }

    /// <summary>The key a row is focused by.</summary>
    public string? KeyOf(ReviewRow row) => IndexOf(row) is int i and >= 0 ? keys[i] : null;

    /// <summary>The row a child row is under; null for a top-level row.</summary>
    public ReviewRow? ParentOf(ReviewRow row) => parents.GetValueOrDefault(row);

    /// <summary>The top-level rows of the current grouping.</summary>
    public int Total => Review?.RowsOf(grouping).Count ?? 0;

    /// <summary>The chips switched off.</summary>
    public IReadOnlyCollection<RowFilter> Hidden => hidden;

    /// <summary>The focused row's key, for the .gh file.</summary>
    public string? FocusKey => focus;

    /// <summary>
    /// Restores saved state, replacing whatever was there; the next <see cref="Attach"/> drops a focus that no longer
    /// applies. Collapse, expansion and isolation are not saved: they start afresh.
    /// </summary>
    public void Restore(IEnumerable<RowFilter> savedHidden, ReviewTab savedTab, string? focusKey,
        ObjectGrouping savedGrouping = ObjectGrouping.ByChange, bool savedUnchanged = false)
    {
        hidden.Clear();
        hidden.UnionWith(savedHidden);
        Tab = savedTab;
        grouping = savedGrouping;
        showUnchanged = savedUnchanged;
        focus = string.IsNullOrEmpty(focusKey) ? null : focusKey;
        isolated = null;
        collapsed.Clear();
        expanded.Clear();
        Revision++;
        Index();
    }

    /// <summary>
    /// The chip a row belongs to by what it is: a Model row is the Model chip's (<see cref="RowFilter.Events"/>), a pairing
    /// to review a modified row; a tally's rows say theirs.
    /// </summary>
    public static RowFilter KindOf(ReviewRow row) => row.Filter ?? (row.Section == ReviewSection.Model ? RowFilter.Events : row.Status switch
    {
        ReviewStatus.Added => RowFilter.Added,
        ReviewStatus.Removed => RowFilter.Removed,
        ReviewStatus.Event => RowFilter.Events,
        _ => RowFilter.Modified,
    });

    /// <summary>The top-level rows each chip counts, in the current grouping: every row of that kind, or every row that needs a look.</summary>
    public int Count(RowFilter filter) => Review?.RowsOf(grouping).Count(r => Is(r, filter)) ?? 0;

    private static bool Is(ReviewRow row, RowFilter filter) => filter == RowFilter.NeedsLook ? row.NeedsLook : KindOf(row) == filter;

    public bool IsHidden(RowFilter filter) => hidden.Contains(filter);

    public void ToggleFilter(RowFilter filter)
    {
        if (!hidden.Remove(filter)) hidden.Add(filter);
        Revision++;
    }

    /// <summary>
    /// Whether the chips let a row through: its kind is on, and, if it needs a look, Needs a look is on. A child row goes
    /// with the row it is under.
    /// </summary>
    public bool IsVisible(ReviewRow row)
    {
        if (ParentOf(row) is { } parent) row = parent;
        return !hidden.Contains(KindOf(row)) && !(row.NeedsLook && hidden.Contains(RowFilter.NeedsLook));
    }

    /// <summary>
    /// The rows the chips let through, by change, in the review's order: what the Changes output passes on, whatever the
    /// grouping and the collapsed sections.
    /// </summary>
    public IReadOnlyList<ReviewRow> Visible => Review is { } r ? [.. r.Rows.Where(IsVisible)] : [];

    // ---- Collapsed sections and sub-groups, expanded rows. ----

    /// <summary>The key a section collapses by.</summary>
    public static string KeyOf(ReviewSection section) => section.ToString();

    /// <summary>The key a sub-group collapses by.</summary>
    public static string KeyOf(ReviewGroup group) => $"{group.Section}:{group.Kind}";

    public bool IsCollapsed(string key) => collapsed.Contains(key);

    /// <summary>Collapses or expands a section (<see cref="KeyOf(ReviewSection)"/>) or a sub-group (<see cref="KeyOf(ReviewGroup)"/>).</summary>
    public void ToggleCollapsed(string key)
    {
        if (!collapsed.Remove(key)) collapsed.Add(key);
        Revision++;
    }

    /// <summary>A row with children shows them.</summary>
    public bool IsExpanded(ReviewRow row) => KeyOf(row) is { } key && expanded.Contains(key);

    public void ToggleExpanded(ReviewRow row)
    {
        if (row.Children.Count == 0 || KeyOf(row) is not { } key) return;
        if (!expanded.Remove(key)) expanded.Add(key);
        Revision++;
    }

    /// <summary>
    /// The rows the list shows, in order: in each section and sub-group not collapsed, the rows the chips let through,
    /// each followed by its children when it is expanded. ▲ ▼ walk them.
    /// </summary>
    public IReadOnlyList<ReviewRow> Shown
    {
        get
        {
            var shown = new List<ReviewRow>();
            if (Review is not { } review) return shown;
            foreach (var g in review.GroupsOf(grouping))
            {
                if (collapsed.Contains(KeyOf(g.Section)) || collapsed.Contains(KeyOf(g))) continue;
                foreach (var row in g.Rows.Where(IsVisible))
                {
                    shown.Add(row);
                    if (IsExpanded(row)) shown.AddRange(row.Children);
                }
            }
            return shown;
        }
    }

    /// <summary>
    /// The rows the viewport draws: the top-level rows in sections and sub-groups not collapsed that the chips let
    /// through (a row's children are among its own objects).
    /// </summary>
    public IReadOnlyList<ReviewRow> Drawn => Review is not { } review ? [] : [.. review.GroupsOf(grouping)
        .Where(g => !collapsed.Contains(KeyOf(g.Section)) && !collapsed.Contains(KeyOf(g)))
        .SelectMany(g => g.Rows.Where(IsVisible))];

    // ---- Focus and isolation. ----

    /// <summary>The focused row, if it is still in the review. It may be hidden by a chip or a collapse: it stays focused.</summary>
    public ReviewRow? Focused => focus is not null && index.TryGetValue(focus, out int i) && Review is not null ? rows[i] : null;

    public void Focus(ReviewRow? row)
    {
        focus = row is null ? null : KeyOf(row);
        Revision++;
    }

    /// <summary>The isolated row: drawn bold, everything else faded. Transient, never saved.</summary>
    public ReviewRow? Isolated => isolated is not null && index.TryGetValue(isolated, out int i) && Review is not null ? rows[i] : null;

    /// <summary>
    /// Isolates a row (a double-click), and focuses it; the isolated row again, or null, exits isolation (a second
    /// double-click, Esc).
    /// </summary>
    public void Isolate(ReviewRow? row)
    {
        if (row is null || ReferenceEquals(row, Isolated)) isolated = null;
        else
        {
            isolated = KeyOf(row);
            focus = isolated;
        }
        Revision++;
    }

    /// <summary>
    /// ▲ and ▼: the previous or next row the list shows (children of expanded rows included). With nothing focused, ▼
    /// goes to the first row and ▲ to the last; a focus hidden by a chip or a collapse moves to the nearest shown row in
    /// that direction. While a row is isolated, the isolation moves with the focus.
    /// </summary>
    public ReviewRow? Move(int delta)
    {
        var shown = Shown;
        if (shown.Count == 0) return Focused;
        ReviewRow next;
        if (Focused is not { } current) next = delta > 0 ? shown[0] : shown[^1];
        else
        {
            int at = IndexByReference(shown, current);
            if (at >= 0) next = shown[Math.Clamp(at + Math.Sign(delta), 0, shown.Count - 1)];
            else
            {
                // Hidden: the nearest shown row after (or before) it in the review's order.
                int position = IndexOf(current);
                next = delta > 0
                    ? shown.FirstOrDefault(r => IndexOf(r) > position) ?? shown[^1]
                    : shown.LastOrDefault(r => IndexOf(r) < position) ?? shown[0];
            }
        }
        Focus(next);
        if (isolated is not null) isolated = focus;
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

    /// <summary>The footer's and the summary card's count line, in the current grouping: "7 changes · 2 need a look"; a tally's chips.</summary>
    public string Counts => Review?.TallyResult is { } t
        ? $"{Describe.Count(t.Accounted)} accounted · {Describe.Count(t.Missing.Count)} missing · {Describe.Count(t.Doubled.Count)} in two parts · {Describe.Count(t.Extra.Count)} extra"
            + (t.Changed.Count > 0 ? $" · {Describe.Count(t.Changed.Count)} changed" : "")
            + (t.Ambiguous.Count > 0 ? $" · {Describe.Count(t.Ambiguous.Count)} ambiguous" : "")
        : Describe.Plural(Total, "change") + (NeedsLookText is { Length: > 0 } needs ? " · " + needs : "");

    private static string Capital(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];
}
