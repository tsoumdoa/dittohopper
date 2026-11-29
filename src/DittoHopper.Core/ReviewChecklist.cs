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
/// One thing a tick acknowledges: one object of a change set, or one table event. <see cref="Key"/> says which (the
/// object pair, the kind of change and the property; or the event's id), <see cref="Print"/> what its change is.
/// </summary>
public readonly record struct ReviewMember(string Key, string Print);

/// <summary>
/// The reviewer's side of a <see cref="Review"/>: which changes are ticked as checked, the filter chips, the tab and the
/// focused row, and from them the rows picked for output and the Ok verdict. No Rhino types, so it is unit tested
/// without Rhino; the Grasshopper Review component owns one and saves it in the .gh file.
/// <para>
/// A tick acknowledges each of a row's <see cref="Members"/>: its objects (or its table event), each with a
/// fingerprint of its change built from the snapshots' structured values (geometry hashes, transforms, attributes,
/// table entries), not from display text. A row is ticked when every member is acknowledged with the print it has
/// now. So a tick means "I checked this exact change": it clears when the change becomes a different one (an added
/// object's geometry edited in place, a move of another distance), it is dropped when the object or event is gone, and
/// it survives a new Scope that splits or joins rows, since its members stay the same.
/// </para>
/// </summary>
public sealed class ReviewChecklist
{
    private readonly Dictionary<string, string> acks = new(StringComparer.Ordinal);
    private readonly HashSet<RowFilter> hidden = [];
    private string[] keys = [];
    private ReviewMember[][] members = [];
    private bool[] ticked = [];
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
    /// Counts every change to what is shown (a new review, a tick, a chip, the focus), so a painted panel can tell that
    /// what it painted is out of date.
    /// </summary>
    public int Revision { get; private set; }

    /// <summary>
    /// Shows <paramref name="review"/>: keeps the acknowledgements whose object or event is still there with the same
    /// change, drops the rest, and keeps the focus when its row is still there. Returns how many were dropped.
    /// </summary>
    public int Attach(Review review)
    {
        Review = review;
        Revision++;
        var rows = review.Rows;
        keys = new string[rows.Count];
        members = new ReviewMember[rows.Count][];
        index = new Dictionary<string, int>(rows.Count, StringComparer.Ordinal);
        rowIndex = new Dictionary<ReviewRow, int>(rows.Count, ReferenceEqualityComparer.Instance);
        var live = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 0; i < rows.Count; i++)
        {
            string key = Identity(rows[i]);
            // Two rows never share an identity in practice; if they do, the row id keeps them apart.
            if (index.ContainsKey(key)) key += "#" + rows[i].Id;
            keys[i] = key;
            index[key] = i;
            rowIndex[rows[i]] = i;
            members[i] = [.. Members(review, rows[i])];
            foreach (var m in members[i]) live[m.Key] = m.Print;
        }
        int before = acks.Count;
        foreach (var (key, print) in acks.ToList())
            if (!live.TryGetValue(key, out var now) || now != print) acks.Remove(key);
        if (focus is not null && !index.ContainsKey(focus)) focus = null;
        Refresh();
        return before - acks.Count;
    }

    /// <summary>Forgets the review (its input went empty), keeping the acknowledgements for when it comes back.</summary>
    public void Detach()
    {
        if (Review is null) return;
        Review = null;
        Revision++;
        keys = [];
        members = [];
        ticked = [];
        index = new(StringComparer.Ordinal);
        rowIndex = new(ReferenceEqualityComparer.Instance);
    }

    private void Refresh()
    {
        ticked = new bool[members.Length];
        for (int i = 0; i < members.Length; i++)
            ticked[i] = members[i].Length > 0 && members[i].All(m => acks.TryGetValue(m.Key, out var p) && p == m.Print);
    }

    /// <summary>
    /// Which row it is, for the focus: a table event's id; for a change set, its kind, the property it changed and its
    /// objects. Neither flags nor groups are part of it.
    /// </summary>
    public static string Identity(ReviewRow row)
    {
        if (row.Event is { } e) return e.Id;
        var s = row.Set;
        var parts = new List<string?> { s?.Kind.ToString(), s?.Change?.Property.ToString(), s?.Change?.Key };
        parts.AddRange(row.Objects.Select(p => $"{p.A:N}>{p.B:N}"));
        return StableId.From("row", [.. parts]);
    }

    /// <summary>What a tick on <paramref name="row"/> acknowledges: its table event, or each of its objects' change.</summary>
    public static IEnumerable<ReviewMember> Members(Review review, ReviewRow row)
    {
        var run = review.Run;
        if (row.Event is { } e)
        {
            yield return new ReviewMember(e.Id, EventPrint(run, e));
            yield break;
        }
        if (row.Set is not { } s) yield break;
        foreach (var pair in s.Objects)
            yield return new ReviewMember(
                StableId.From("member", s.Kind.ToString(), s.Change?.Property.ToString(), s.Change?.Key, $"{pair.A:N}", $"{pair.B:N}"),
                PairPrint(run, s, pair));
    }

    /// <summary>
    /// One object's change, from structured values: an added or removed object whole (geometry hash, representation,
    /// placement, layer path and every attribute); a modified one by the changed property's values on both sides, the
    /// change's from → to and the geometry ladder's verdict; a pairing by how it was matched.
    /// </summary>
    private static string PairPrint(DiffIndex run, ChangeSet s, ObjectPair pair)
    {
        var a = pair.A is Guid ia ? run.ObjectA(ia) : null;
        var b = pair.B is Guid ib ? run.ObjectB(ib) : null;
        string? pathA = pair.A is Guid la ? run.LayerOfA(la) : null, pathB = pair.B is Guid lb ? run.LayerOfB(lb) : null;
        var parts = new List<string?> { s.Kind.ToString() };
        if (s.Kind != ChangeKind.Modified)
        {
            parts.Add(Whole(a, pathA, run.ModelA));
            parts.Add(Whole(b, pathB, run.ModelB));
        }
        else if (s.Change is { } c)
        {
            parts.AddRange([c.Property.ToString(), c.Key, c.From, c.To, c.FromSource?.ToString(), c.ToSource?.ToString()]);
            parts.Add(Slice(a, pathA, run.ModelA, c));
            parts.Add(Slice(b, pathB, run.ModelB, c));
            if (run.GeometryOf(pair) is { } g)
                parts.AddRange([g.Level.ToString(), g.Detail, Num(g.MaxDeviation), Num(g.MeanDeviation), g.Rigid is { } r ? Matrix(r) : null]);
            if (c.Property == PropertyKind.Pairing && pair.A is Guid m && run.MatchOfA(m) is { } match)
                parts.AddRange([match.By.ToString(), Num(match.Confidence)]);
        }
        return StableId.From("print", [.. parts]);
    }

    /// <summary>Everything a snapshot holds about an object.</summary>
    private static string? Whole(ObjectRecord? o, string? path, ModelSnapshot model) => o is null ? null : string.Join("|",
        o.Kind, Geometry(o), path, o.Name, Num(o.Color.Value), o.Color.Source, o.Material.Value, o.Material.Source,
        o.Linetype.Value, o.Linetype.Source, Num(o.PrintWidth.Value), o.PrintWidth.Source, o.DisplayOrder,
        string.Join(",", o.GroupIds.Order()), string.Join(",", o.UserText.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => kv.Key + "=" + kv.Value)),
        o.BlockDefinitionId, Block(model, o.BlockDefinitionId), o.InstanceXform is { } x ? Matrix(x) : null);

    /// <summary>What a snapshot holds about the property a change is about.</summary>
    private static string? Slice(ObjectRecord? o, string? path, ModelSnapshot model, PropertyChange c) => o is null ? null : c.Property switch
    {
        PropertyKind.Transform or PropertyKind.Geometry => Geometry(o) + "|" + (o.InstanceXform is { } x ? Matrix(x) : ""),
        PropertyKind.Layer => path,
        PropertyKind.Block or PropertyKind.BlockContent => $"{o.BlockDefinitionId}|{Block(model, o.BlockDefinitionId)}",
        PropertyKind.Color => $"{Num(o.Color.Value)}|{o.Color.Source}",
        PropertyKind.Material => $"{o.Material.Value}|{o.Material.Source}",
        PropertyKind.Linetype => $"{o.Linetype.Value}|{o.Linetype.Source}",
        PropertyKind.PrintWidth => $"{Num(o.PrintWidth.Value)}|{o.PrintWidth.Source}",
        PropertyKind.Name => o.Name,
        PropertyKind.DisplayOrder => Num(o.DisplayOrder),
        PropertyKind.Groups => string.Join(",", o.GroupIds.Order()),
        PropertyKind.UserText => c.Key is { } k && o.UserText.TryGetValue(k, out var v) ? v : null,
        _ => Geometry(o),
    };

    private static string Geometry(ObjectRecord o) => $"{o.Geometry.Hash:x16}:{o.Geometry.Representation:x16}";

    private static string? Block(ModelSnapshot model, Guid? id) =>
        id is Guid b && model.Blocks.FirstOrDefault(x => x.Id == b) is { } r
            ? $"{r.ContentHash:x16}:{string.Join(",", r.Nested.Select(n => $"{n.DefinitionId:N}@{n.PlacementHash:x16}").Order())}"
            : null;

    /// <summary>A table event, with the table entry's values on both sides.</summary>
    private static string EventPrint(DiffIndex run, TableEvent e)
    {
        var parts = new List<string?>
        {
            e.Table.ToString(), e.Kind.ToString(), e.Property?.ToString(), e.Label, e.From, e.To, Num(e.AffectedObjects), e.Inferred.ToString(), Num(e.Confidence),
        };
        parts.AddRange(e.Shares.Select(x => $"{x.B:N}:{x.Objects}"));
        parts.Add(Entry(run.ModelA, run.LayerPathsA, e.Table, e.A));
        parts.Add(Entry(run.ModelB, run.LayerPathsB, e.Table, e.B));
        return StableId.From("print", [.. parts]);
    }

    private static string? Entry(ModelSnapshot m, IReadOnlyDictionary<Guid, string> paths, TableKind table, Guid? id)
    {
        if (id is not Guid g) return null;
        return table switch
        {
            TableKind.Layer => m.Layers.FirstOrDefault(l => l.Id == g) is { } l
                ? string.Join("|", paths.GetValueOrDefault(g), Num(l.Color), l.LinetypeId, l.MaterialId, Num(l.PrintWidth), l.Visible, l.Locked)
                : null,
            TableKind.Block => m.Blocks.FirstOrDefault(b => b.Id == g) is { } b
                ? $"{b.Name}|{Block(m, g)}|{string.Join(",", b.Members.Select(x => $"{x.Hash:x16}@{x.LayerId:N}").Order())}"
                : null,
            TableKind.Material => m.Materials.FirstOrDefault(x => x.Id == g) is { } t ? $"{t.Name}|{t.ContentHash:x16}" : null,
            TableKind.Linetype => m.Linetypes.FirstOrDefault(x => x.Id == g) is { } t ? $"{t.Name}|{t.ContentHash:x16}" : null,
            TableKind.Group => m.Groups.FirstOrDefault(x => x.Id == g)?.Name,
            _ => null,
        };
    }

    private static string Matrix(Xform x) => string.Join(",", x.Values.Select(v => Num(v)));

    private static string? Num(double? v) => v?.ToString("R", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>A row's position in the attached review; -1 for a row of another review.</summary>
    private int IndexOf(ReviewRow row) => rowIndex.TryGetValue(row, out int i) ? i : -1;

    private static int IndexByReference(IReadOnlyList<ReviewRow> rows, ReviewRow row)
    {
        for (int i = 0; i < rows.Count; i++) if (ReferenceEquals(rows[i], row)) return i;
        return -1;
    }

    /// <summary>The key a row is ticked and focused by.</summary>
    public string? KeyOf(ReviewRow row) => IndexOf(row) is int i and >= 0 ? keys[i] : null;

    /// <summary>True when every one of the row's members is acknowledged with the change it has now.</summary>
    public bool IsTicked(ReviewRow row) => IndexOf(row) is int i and >= 0 && ticked[i];

    /// <summary>Ticking a row acknowledges each of its members; unticking withdraws them.</summary>
    public void SetTicked(ReviewRow row, bool on)
    {
        int i = IndexOf(row);
        if (i < 0) return;
        foreach (var m in members[i])
            if (on) acks[m.Key] = m.Print;
            else acks.Remove(m.Key);
        Revision++;
        Refresh();
    }

    public void Toggle(ReviewRow row) => SetTicked(row, !IsTicked(row));

    /// <summary>Ticked rows of the current review.</summary>
    public int Ticked => ticked.Count(t => t);

    public int Total => Review?.Rows.Count ?? 0;

    /// <summary>The stored acknowledgements, member key → fingerprint: what the .gh file saves.</summary>
    public IReadOnlyDictionary<string, string> Ticks => acks;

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
        acks.Clear();
        foreach (var (k, v) in savedTicks)
            if (!string.IsNullOrEmpty(k) && v is not null) acks[k] = v;
        hidden.Clear();
        hidden.UnionWith(savedHidden);
        Tab = tab;
        focus = string.IsNullOrEmpty(focusKey) ? null : focusKey;
        Revision++;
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
        Revision++;
    }

    /// <summary>Whether the chips let a row through: its kind is on, and, if it needs a look, Needs a look is on.</summary>
    public bool IsVisible(ReviewRow row) =>
        !hidden.Contains(KindOf(row)) && !(row.Group == ReviewGroupKind.NeedsLook && hidden.Contains(RowFilter.NeedsLook));

    /// <summary>The rows the chips let through, in the review's order.</summary>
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

    /// <summary>The verdict with no result to review.</summary>
    public static Verdict NoResult { get; } = new(VerdictTone.NoGate, "—", "No result", false, "Ok = false · no result");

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
