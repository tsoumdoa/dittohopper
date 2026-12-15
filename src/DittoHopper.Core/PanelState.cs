namespace DittoHopper.Core;

/// <summary>
/// The kinds of row a filter chip hides: rows that need a look, or rows by what they are (<see cref="Events"/> is the
/// Model chip: the whole Model section); a tally's rows are missing, doubled (in two parts), extra and changed.
/// </summary>
public enum RowFilter { NeedsLook, Modified, Added, Removed, Events, Missing, Doubled, Extra, Changed, Ambiguous }

/// <summary>The panel's tabs: Changes, Unchanged, and Layers (high-level per-layer drill-down).</summary>
public enum ReviewTab { Changes, Unchanged, Layers }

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
    // The rows of the current grouping, each top-level row followed by its children, with lazy key and row indices.
    private ReviewRow[] rows = [];
    private string[]? keys;
    private Dictionary<string, int>? index;
    private Dictionary<ReviewRow, int>? rowIndex;
    private Dictionary<ReviewRow, ReviewRow>? parents;
    private readonly int[] filterCounts = new int[Enum.GetValues<RowFilter>().Length];
    private string? focus;
    private ReviewRow? focusedRow;
    private int shownRev = -1, drawnRev = -1, changesRev = -1;
    private IReadOnlyList<ReviewRow>? shownCache, drawnCache;
    private Dictionary<ReviewRow, int>? shownPos;
    private (IReadOnlyList<ChangeSet> Sets, IReadOnlyList<TableEvent> Events) changesCache;

    /// <summary>The review the rows come from; null before the first <see cref="Attach"/> and after <see cref="Detach"/>.</summary>
    public Review? Review { get; private set; }

    public ReviewTab Tab
    {
        get => tab;
        set
        {
            if (tab == value) return;
            tab = value;
            StructureRevision++;
            Revision++;
        }
    }

    private ReviewTab tab;

    /// <summary>
    /// The Objects section by change or by object. A Model row is in both, so its focus stays; an Objects row's focus (and
    /// isolation) moves to the first Objects row of the new grouping that holds its first object, preferring its sub-group.
    /// </summary>
    public ObjectGrouping Grouping
    {
        get => grouping;
        set
        {
            if (grouping == value) return;
            var focused = Focused;
            if (focused is not null && focus is null) focus = KeyOf(focused);
            grouping = value;
            StructureRevision++;
            Revision++;
            Index();
            // An Objects row the other grouping hasn't maps to the first row there that holds its first object (review
            // round 1, item 6); a Model row is in both, so it keeps its key.
            if (focused is not null && focusedRow is null)
            {
                int at = MapToIndex(focused);
                if (at >= 0)
                {
                    focusedRow = rows[at];
                    focus = null;
                }
            }
        }
    }

    /// <summary>
    /// The index of the first row of the current grouping (children included) that holds <paramref name="row"/>'s first object
    /// pair, preferring its sub-group (Attributes and Attributes only count as one); -1 when none does.
    /// </summary>
    private int MapToIndex(ReviewRow row)
    {
        if (row.Objects.Count == 0) return -1;
        // Its first object that shows, if any does: the focus stays on what is drawn and output.
        var shownPairs = ShownObjects(row);
        var pair = shownPairs.Count > 0 ? shownPairs[0] : row.Objects[0];
        static ReviewGroupKind Same(ReviewGroupKind g) => g == ReviewGroupKind.AttributesOnly ? ReviewGroupKind.Attributes : g;
        // Objects rows only (review round 2, item 5): an object's change never maps to a table event that reaches it.
        var holders = Enumerable.Range(0, rows.Length).Where(i => rows[i].Section == row.Section && rows[i].Objects.Contains(pair)).ToList();
        // A row that shows the object first (review round 4, item 3), then the sub-group: the focus stays on what is drawn.
        var shownHolders = holders.Where(i => ShownObjects(rows[i]).Contains(pair)).ToList();
        var pool = shownHolders.Count > 0 ? shownHolders : holders;
        return pool.Where(i => Same(rows[i].Group) == Same(row.Group)).DefaultIfEmpty(pool.Count > 0 ? pool[0] : -1).First();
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

    /// <summary>Optional active layer drill-down filter in the panel: null shows all layers.</summary>
    public string? LayerFilter { get; private set; }

    /// <summary>
    /// Filters the Changes list and viewport preview to rows touching <paramref name="layerPath"/> (or its sublayers),
    /// or clears the filter when null/empty. Setting a layer switches to the Changes tab for immediate drill-down.
    /// </summary>
    public void SetLayerFilter(string? layerPath, bool switchToChanges = true)
    {
        string? normalized = string.IsNullOrWhiteSpace(layerPath) ? null : layerPath.Trim();
        bool changed = !string.Equals(LayerFilter, normalized, StringComparison.OrdinalIgnoreCase);
        bool tabChanged = switchToChanges && normalized is not null && tab != ReviewTab.Changes;
        if (!changed && !tabChanged) return;
        LayerFilter = normalized;
        if (changed) FilterRevision++;
        if (tabChanged) tab = ReviewTab.Changes;
        shownMemo.Clear();
        shownCache = null;
        shownPos = null;
        drawnCache = null;
        StructureRevision++;
        Revision++;
    }

    /// <summary>
    /// Counts every change to what is shown (a new review, a chip, the tab, the grouping, a collapse, the focus, the
    /// isolation), so a painted panel or a viewport drawing can tell that it is out of date.
    /// </summary>
    public int Revision { get; private set; }

    /// <summary>Counts changes to the list's structure (review, chips, tab, grouping, collapse, expansion), never focus/isolation.</summary>
    public int StructureRevision { get; private set; }

    /// <summary>Counts changes to which rows/sets pass the filter chips (review, chips), never collapse/focus/isolation.</summary>
    public int FilterRevision { get; private set; }

    /// <summary>Shows <paramref name="review"/>, keeping the focus and the isolation when their rows are still there.</summary>
    public void Attach(Review review)
    {
        var before = Focused;
        bool child = before is not null && ParentOf(before) is not null;
        if (before is not null && focus is null) focus = KeyOf(before);
        Review = review;
        if (LayerFilter is not null && (review.TallyResult is not null || !review.Layers.Any(l => DiffIndex.IsUnder(l.Path, LayerFilter))))
            LayerFilter = null;
        if (tab == ReviewTab.Layers && review.TallyResult is not null) tab = ReviewTab.Changes;
        ResetRows();
        shownMemo.EnsureCapacity(review.Rows.Count);
        // A user-text child is split by whether it needs a look, so a new Scope can move its objects between children of
        // the same change (key, from, to): the focus stays on the child holding the object it was on, even when the old
        // child's key still exists (review rounds 2 and 3).
        if (child && before!.Sets.Count > 0 && before.Sets[0].Change is { Property: PropertyKind.UserText } change)
        {
            var same = Enumerable.Range(0, rows.Length).Where(i => parents is not null && parents.ContainsKey(rows[i]) && rows[i].Sets.Any(s => s.Change == change)).ToList();
            int at = same.Where(i => before.Objects.Count > 0 && rows[i].Objects.Contains(before.Objects[0])).DefaultIfEmpty(same.Count > 0 ? same[0] : -1).First();
            if (at >= 0)
            {
                focusedRow = rows[at];
                focus = keys is not null ? keys[at] : null;
            }
        }
    }

    private void Index()
    {
        Array.Clear(filterCounts);
        var topRows = Review?.RowsOf(grouping) ?? [];
        bool hasChildren = false;
        int totalCount = topRows.Count;
        for (int r = 0; r < topRows.Count; r++)
        {
            var row = topRows[r];
            if (row.NeedsLook) filterCounts[(int)RowFilter.NeedsLook]++;
            var kind = KindOf(row);
            if (kind != RowFilter.NeedsLook) filterCounts[(int)kind]++;
            int cCount = row.Children.Count;
            if (cCount > 0)
            {
                hasChildren = true;
                totalCount += cCount;
            }
        }
        rows = totalCount == 0 ? [] : new ReviewRow[totalCount];
        if (!hasChildren)
        {
            parents = null;
            for (int r = 0; r < topRows.Count; r++) rows[r] = topRows[r];
        }
        else
        {
            parents = new(ReferenceEqualityComparer.Instance);
            int k = 0;
            for (int r = 0; r < topRows.Count; r++)
            {
                var row = topRows[r];
                rows[k++] = row;
                var children = row.Children;
                for (int c = 0; c < children.Count; c++)
                {
                    var child = children[c];
                    rows[k++] = child;
                    parents[child] = row;
                }
            }
        }
        rowIndex = null;
        keys = null;
        index = null;
        if (Review is null)
        {
            focusedRow = null;
            return;
        }
        if (focus is not null)
        {
            EnsureKeyIndex();
            if (index!.TryGetValue(focus, out int fi)) focusedRow = rows[fi];
            else { focus = null; focusedRow = null; }
        }
        else focusedRow = null;
    }

    private void EnsureRowIndex()
    {
        if (rowIndex is not null) return;
        var map = new Dictionary<ReviewRow, int>(rows.Length, ReferenceEqualityComparer.Instance);
        for (int i = 0; i < rows.Length; i++) map[rows[i]] = i;
        rowIndex = map;
    }

    private void EnsureKeyIndex()
    {
        if (keys is not null && index is not null) return;
        var arr = new string[rows.Length];
        var map = new Dictionary<string, int>(rows.Length, StringComparer.Ordinal);
        System.IO.Hashing.XxHash64? hasher = null;
        for (int i = 0; i < rows.Length; i++)
        {
            string key = Identity(rows[i], ref hasher);
            // Two rows never share an identity in practice; if they do, the row id keeps them apart.
            if (map.ContainsKey(key)) key += "#" + rows[i].Id;
            arr[i] = key;
            map[key] = i;
        }
        keys = arr;
        index = map;
    }

    /// <summary>Forgets the review (A went empty), keeping the chips, the tab and the focus for when it comes back.</summary>
    public void Detach()
    {
        if (Review is null) return;
        if (focusedRow is not null && focus is null) focus = KeyOf(focusedRow);
        Review = null;
        ResetRows();
    }

    // A review or restored state can replace every row. Release references as well as invalidating revisions.
    private void ResetRows()
    {
        shownMemo.Clear();
        shownCache = null;
        shownPos = null;
        drawnCache = null;
        changesCache = default;
        changesRev = -1;
        FilterRevision++;
        StructureRevision++;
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
        return ComputeIdentity(row, new System.IO.Hashing.XxHash64());
    }

    private static string Identity(ReviewRow row, ref System.IO.Hashing.XxHash64? hash)
    {
        if (row.Key is { } key) return key;
        if (row.Event is { } e) return e.Id;
        if (hash is null) hash = new System.IO.Hashing.XxHash64();
        else hash.Reset();
        return ComputeIdentity(row, hash);
    }

    private static string ComputeIdentity(ReviewRow row, System.IO.Hashing.XxHash64 hash)
    {
        var s = row.Set;
        StableId.AppendPart(hash, s?.Kind.ToString());
        StableId.AppendPart(hash, s?.Change?.Property.ToString());
        StableId.AppendPart(hash, s?.Change?.Key);
        Span<char> countChars = stackalloc char[16];
        row.Objects.Count.TryFormat(countChars, out int countLen, provider: System.Globalization.CultureInfo.InvariantCulture);
        Span<byte> countBytes = stackalloc byte[20];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(countBytes, countLen);
        for (int i = 0; i < countLen; i++) countBytes[4 + i] = (byte)countChars[i];
        hash.Append(countBytes[..(4 + countLen)]);
        for (int i = 0; i < row.Objects.Count; i++)
        {
            var p = row.Objects[i];
            StableId.AppendGuidN(hash, p.A);
            StableId.AppendGuidN(hash, p.B);
        }
        return StableId.Finish("row", hash);
    }

    /// <summary>True when <paramref name="row"/> belongs to the current review and grouping.</summary>
    public bool Contains(ReviewRow row) => IndexOf(row) >= 0;

    /// <summary>A row's position in the current grouping's rows; -1 for a row of another review or grouping.</summary>
    private int IndexOf(ReviewRow row)
    {
        if (rows.Length == 0) return -1;
        EnsureRowIndex();
        return rowIndex!.TryGetValue(row, out int i) ? i : -1;
    }

    /// <summary>The key a row is focused by.</summary>
    public string? KeyOf(ReviewRow row)
    {
        int i = IndexOf(row);
        if (i < 0) return null;
        EnsureKeyIndex();
        return keys![i];
    }

    /// <summary>The row a child row is under; null for a top-level row.</summary>
    public ReviewRow? ParentOf(ReviewRow row) => parents is not null && parents.TryGetValue(row, out var p) ? p : null;

    /// <summary>The top-level rows of the current grouping.</summary>
    public int Total => Review?.RowsOf(grouping).Count ?? 0;

    /// <summary>The chips switched off.</summary>
    public IReadOnlyCollection<RowFilter> Hidden => hidden;

    /// <summary>The focused row's key, for the .gh file.</summary>
    public string? FocusKey => focus ??= (focusedRow is not null ? KeyOf(focusedRow) : null);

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
        focusedRow = null;
        Isolating = false;
        collapsed.Clear();
        expanded.Clear();
        ResetRows();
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
    public int Count(RowFilter filter) => filterCounts[(int)filter];

    public bool IsHidden(RowFilter filter) => hidden.Contains(filter);

    public void ToggleFilter(RowFilter filter)
    {
        if (!hidden.Remove(filter)) hidden.Add(filter);
        shownMemo.Clear();
        FilterRevision++;
        StructureRevision++;
        Revision++;
    }

    /// <summary>
    /// Whether the chips let a change set through: the Model chip for a Model row's (an edited block's instance changes),
    /// else its kind's chip; and, if it needs a look, Needs a look.
    /// </summary>
    private bool Passes(ReviewRow row, ChangeSet s) =>
        !(s.NeedsLook && hidden.Contains(RowFilter.NeedsLook))
        && !hidden.Contains(row.Section == ReviewSection.Model ? RowFilter.Events : s.Kind switch
        {
            ChangeKind.Added => RowFilter.Added,
            ChangeKind.Removed => RowFilter.Removed,
            _ => RowFilter.Modified,
        });

    private bool Passes(TableEvent e) => !hidden.Contains(RowFilter.Events) && !(e.NeedsLook && hidden.Contains(RowFilter.NeedsLook));

    /// <summary>
    /// The one place that decides what a row shows (review round 2, items 1 and 2): its object pairs after the chips,
    /// filtered change set by change set. An object counts when a change set of the row that holds it passes the chips, or,
    /// for an object the row has through its table event alone (an edited block's directly placed instances, a layer's
    /// objects), when the event passes. A tally's row shows its objects while its kind's chip is on. The list lays out, the
    /// viewport draws, Zoom frames and Focus outputs exactly these; a row with none can't be isolated or drawn bold.
    /// </summary>
    public IReadOnlyList<ObjectPair> ShownObjects(ReviewRow row)
    {
        // Memoized per review and chips (review round 3, item 6): the list, the viewport and Focus ask for the same rows.
        if (shownMemo.TryGetValue(row, out var known)) return known;
        return shownMemo[row] = Compute();

        IReadOnlyList<ObjectPair> Compute()
        {
            IReadOnlyList<ObjectPair> basePairs;
            if (row.Filter is not null) basePairs = IsVisible(row) ? row.Objects : [];
            else
            {
                bool eventPasses = AnyEventPasses(row);
                if (row.Sets.Count == 0) basePairs = eventPasses ? row.Objects : [];
                // One change set and no event: every object of the row is the set's; nothing to allocate.
                else if (row.Sets.Count == 1 && row.Events.Count == 0) basePairs = Passes(row, row.Sets[0]) ? row.Objects : [];
                else
                {
                    var passed = row.Sets.Where(s => Passes(row, s)).SelectMany(s => s.Objects).ToHashSet();
                    var bySets = row.Sets.SelectMany(s => s.Objects).ToHashSet();
                    basePairs = [.. row.Objects.Where(p => passed.Contains(p) || (eventPasses && !bySets.Contains(p)))];
                }
            }
            if (LayerFilter is null || basePairs.Count == 0 || Review is not { } rev) return basePairs;
            return [.. basePairs.Where(p => rev.PairTouchesLayer(p, LayerFilter))];
        }
    }

    /// <summary><see cref="ShownObjects"/> by row, for the attached review and chips: cleared when either changes.</summary>
    private readonly Dictionary<ReviewRow, IReadOnlyList<ObjectPair>> shownMemo = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// Whether the chips let a row through: a top-level row while any change set or table event under it passes (so a
    /// user-text key that needs a look for one object still shows its unflagged value changes with Needs a look off, and a
    /// document change, which has no objects, shows while its event passes); a child row while it shows an object
    /// (<see cref="ShownObjects"/>); a tally's row by its kind.
    /// </summary>
    public bool IsVisible(ReviewRow row)
    {
        if (LayerFilter is not null && Review is { } rev && !rev.RowTouchesLayer(row, LayerFilter)) return false;
        if (row.Filter is { } kind) return !hidden.Contains(kind) && !(row.NeedsLook && hidden.Contains(RowFilter.NeedsLook));
        if (ParentOf(row) is not null) return ShownObjects(row).Count > 0;
        if (hidden.Count == 0) return row.Sets.Count > 0 || row.Events.Count > 0;
        return AnySetPasses(row) || AnyEventPasses(row);
    }

    // Loops, not LINQ with closures: these run for every row on every pass (review round 3, item 6).
    private bool AnySetPasses(ReviewRow row)
    {
        for (int i = 0; i < row.Sets.Count; i++) if (Passes(row, row.Sets[i])) return true;
        return false;
    }

    private bool AnyEventPasses(ReviewRow row)
    {
        for (int i = 0; i < row.Events.Count; i++) if (Passes(row.Events[i])) return true;
        return false;
    }

    /// <summary>
    /// The rows the chips let through, by change, in the review's order (a tally's Changes passes these on).
    /// </summary>
    public IReadOnlyList<ReviewRow> Visible => Review is { } r ? [.. r.Rows.Where(IsVisible)] : [];

    /// <summary>
    /// What a diff's Changes output passes on: the change sets and table events the chips let through, from the rows by
    /// change, whatever the grouping and the collapsed sections.
    /// </summary>
    public (IReadOnlyList<ChangeSet> Sets, IReadOnlyList<TableEvent> Events) Changes
    {
        get
        {
            if (Review is not { } r) return ([], []);
            if (changesRev == FilterRevision) return changesCache;
            var all = r.Rows;
            var sets = new List<ChangeSet>();
            var events = new List<TableEvent>();
            for (int i = 0; i < all.Count; i++)
            {
                var x = all[i];
                if (LayerFilter is not null && !r.RowTouchesLayer(x, LayerFilter)) continue;
                foreach (var set in x.Sets)
                {
                    if (!Passes(x, set)) continue;
                    if (LayerFilter is null) { sets.Add(set); continue; }
                    var pairs = set.Objects.Where(p => r.PairTouchesLayer(p, LayerFilter)).ToList();
                    if (pairs.Count > 0) sets.Add(pairs.Count == set.Objects.Count ? set : set with { Objects = pairs });
                }
                for (int j = 0; j < x.Events.Count; j++)
                    if (Passes(x.Events[j])) events.Add(x.Events[j]);
            }
            changesRev = FilterRevision;
            return changesCache = (sets, events);
        }
    }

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
        StructureRevision++;
        Revision++;
    }

    /// <summary>A row with children shows them.</summary>
    public bool IsExpanded(ReviewRow row) => expanded.Count > 0 && KeyOf(row) is { } key && expanded.Contains(key);

    public void ToggleExpanded(ReviewRow row)
    {
        if (row.Children.Count == 0 || KeyOf(row) is not { } key) return;
        if (!expanded.Remove(key)) expanded.Add(key);
        StructureRevision++;
        Revision++;
    }

    /// <summary>
    /// The rows the list shows, in order: in each section and sub-group not collapsed, the rows the chips let through,
    /// each followed by those of its children they let through when it is expanded. ▲ ▼ walk them.
    /// </summary>
    public IReadOnlyList<ReviewRow> Shown
    {
        get
        {
            if (Review is not { } review) return [];
            if (shownCache is not null && shownRev == StructureRevision) return shownCache;
            shownPos = null;
            shownCache = expanded.Count == 0 ? Drawn : VisibleRows(review, includeChildren: true);
            shownRev = StructureRevision;
            return shownCache;
        }
    }

    /// <summary>
    /// The rows the viewport draws, each as its <see cref="ShownObjects"/>: the top-level rows in sections and sub-groups
    /// not collapsed that the chips let through.
    /// </summary>
    public IReadOnlyList<ReviewRow> Drawn
    {
        get
        {
            if (Review is not { } review) return [];
            if (drawnCache is not null && drawnRev == StructureRevision) return drawnCache;
            drawnCache = VisibleRows(review, includeChildren: false);
            drawnRev = StructureRevision;
            return drawnCache;
        }
    }

    private List<ReviewRow> VisibleRows(Review review, bool includeChildren)
    {
        var visible = new List<ReviewRow>(Total);
        var groups = review.GroupsOf(grouping);
        for (int gi = 0; gi < groups.Count; gi++)
        {
            var group = groups[gi];
            if (collapsed.Contains(KeyOf(group.Section)) || collapsed.Contains(KeyOf(group))) continue;
            var groupRows = group.Rows;
            for (int ri = 0; ri < groupRows.Count; ri++)
            {
                var row = groupRows[ri];
                if (!IsVisible(row)) continue;
                visible.Add(row);
                if (!includeChildren || row.Children.Count == 0 || !IsExpanded(row)) continue;
                var children = row.Children;
                for (int ci = 0; ci < children.Count; ci++)
                    if (IsVisible(children[ci])) visible.Add(children[ci]);
            }
        }
        return visible;
    }

    /// <summary>
    /// A row the viewport may draw bold: it shows an object and neither its section nor its sub-group is collapsed. A
    /// focused row that isn't gets no overlay (review round 1, item 5); isolating, nothing is washed out.
    /// </summary>
    public bool IsDrawn(ReviewRow row) =>
        ShownObjects(row).Count > 0 && !collapsed.Contains(KeyOf(row.Section)) && !collapsed.Contains($"{row.Section}:{row.Group}")
        // A child shows only while its parent is expanded (review round 4, item 2).
        && (ParentOf(row) is not { } parent || IsExpanded(parent));

    // ---- Focus and isolation. ----

    /// <summary>The focused row, if it is still in the review. It may be hidden by a chip or a collapse: it stays focused.</summary>
    public ReviewRow? Focused => Review is not null ? focusedRow : null;

    public void Focus(ReviewRow? row)
    {
        if (row is null || IndexOf(row) < 0)
        {
            focusedRow = null;
            focus = null;
        }
        else
        {
            focusedRow = row;
            focus = null;
        }
        Revision++;
    }

    /// <summary>
    /// Isolating: view state beside the focus (review round 3, coordinator decision). The isolated row is always the
    /// focused row: ▲ ▼ and clicks move the focus and the isolation follows it. Never saved. Whether anything is washed out
    /// in the viewport is decided each frame by the host from this, the focus and what it shows; nothing clears it but Esc,
    /// a second double-click, or another component isolating.
    /// </summary>
    public bool Isolating { get; private set; }

    /// <summary>The isolated row: the focused row while <see cref="Isolating"/>.</summary>
    public ReviewRow? Isolated => Isolating ? Focused : null;

    /// <summary>
    /// Isolates <paramref name="row"/>: focuses it and sets <see cref="Isolating"/>; null (Esc, or a double-click on the row
    /// that was focused and isolated when the gesture began) stops isolating. Never a toggle: the panel decides, from the
    /// focus as it was when the double-click started (review round 4, item 4). A row with nothing shown (a document change,
    /// or hidden by the chips or a collapse) can't start an isolation: false, and nothing changes.
    /// </summary>
    public bool Isolate(ReviewRow? row)
    {
        if (row is null) Isolating = false;
        else if (!IsDrawn(row)) return false;
        else
        {
            if (IndexOf(row) >= 0) focusedRow = row;
            else focusedRow = null;
            focus = null;
            Isolating = true;
        }
        Revision++;
        return true;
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
            if (shownPos is null)
            {
                shownPos = new Dictionary<ReviewRow, int>(shown.Count, ReferenceEqualityComparer.Instance);
                for (int i = 0; i < shown.Count; i++) shownPos.TryAdd(shown[i], i);
            }
            int at = shownPos.TryGetValue(current, out int pos) ? pos : -1;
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
