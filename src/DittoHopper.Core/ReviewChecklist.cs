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
        var parts = new Parts();
        parts.Add(s?.Kind.ToString(), s?.Change?.Property.ToString(), s?.Change?.Key);
        parts.List(row.Objects, (x, p) => x.Add(Id(p.A), Id(p.B)));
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
                StableId.From("member", s.Kind.ToString(), s.Change?.Property.ToString(), s.Change?.Key, Id(pair.A), Id(pair.B)),
                PairPrint(run, s, pair));
    }

    /// <summary>
    /// The parts of a fingerprint. Every field is its own part, and every list is its count then its items, so the
    /// length-prefixed hash (<see cref="StableId"/>) can never read two different values as the same bytes: user text
    /// {a: "b,c=d"} and {a: "b", c: "d"} differ.
    /// </summary>
    private sealed class Parts : List<string?>
    {
        public void Add(params string?[] values) => AddRange(values);

        public void List<T>(IEnumerable<T> items, Action<Parts, T> each)
        {
            var list = items.ToList();
            Add(Num(list.Count));
            foreach (var item in list) each(this, item);
        }
    }

    /// <summary>
    /// One object's change, from structured values: an added or removed object whole (geometry hash, representation,
    /// placement, layer path and every attribute); a modified one by the changed property's values on both sides, the
    /// change's from → to and the geometry ladder's verdict; a pairing by how it was matched. A change with a root cause
    /// (a nested block edited inside, at any depth) also carries that event's fingerprint.
    /// </summary>
    private static string PairPrint(DiffIndex run, ChangeSet s, ObjectPair pair)
    {
        var a = pair.A is Guid ia ? run.ObjectA(ia) : null;
        var b = pair.B is Guid ib ? run.ObjectB(ib) : null;
        string? pathA = pair.A is Guid la ? run.LayerOfA(la) : null, pathB = pair.B is Guid lb ? run.LayerOfB(lb) : null;
        var parts = new Parts();
        parts.Add(s.Kind.ToString());
        if (s.Kind != ChangeKind.Modified)
        {
            Whole(parts, a, pathA, run.ModelA);
            Whole(parts, b, pathB, run.ModelB);
        }
        else if (s.Change is { } c)
        {
            parts.Add(c.Property.ToString(), c.Key, c.From, c.To, c.FromSource?.ToString(), c.ToSource?.ToString());
            Slice(parts, a, pathA, run.ModelA, c);
            Slice(parts, b, pathB, run.ModelB, c);
            if (run.GeometryOf(pair) is { } g)
            {
                parts.Add(g.Level.ToString(), g.Detail, Num(g.MaxDeviation), Num(g.MeanDeviation));
                Matrix(parts, g.Rigid);
            }
            if (c.Property == PropertyKind.Pairing && pair.A is Guid m && run.MatchOfA(m) is { } match)
                parts.Add(match.By.ToString(), Num(match.Confidence));
        }
        parts.Add(s.RootCauseEventId);
        if (s.RootCauseEventId is { } cause && run.Result.TableEvents.FirstOrDefault(e => e.Id == cause) is { } root)
            parts.Add(EventPrint(run, root));
        return StableId.From("print", [.. parts]);
    }

    /// <summary>Everything a snapshot holds about an object.</summary>
    private static void Whole(Parts parts, ObjectRecord? o, string? path, ModelSnapshot model)
    {
        parts.Add(o is null ? "absent" : "present");
        if (o is null) return;
        parts.Add(o.Kind.ToString());
        Geometry(parts, o);
        parts.Add(path, o.Name, Num(o.Color.Value), o.Color.Source.ToString(), Id(o.Material.Value), o.Material.Source.ToString(),
            Id(o.Linetype.Value), o.Linetype.Source.ToString(), Num(o.PrintWidth.Value), o.PrintWidth.Source.ToString(), Num(o.DisplayOrder));
        parts.List(o.GroupIds.Order(), (x, g) => x.Add(Id(g)));
        parts.List(o.UserText.OrderBy(kv => kv.Key, StringComparer.Ordinal), (x, kv) => x.Add(kv.Key, kv.Value));
        parts.Add(Id(o.BlockDefinitionId));
        Block(parts, model, o.BlockDefinitionId);
        Matrix(parts, o.InstanceXform);
    }

    /// <summary>What a snapshot holds about the property a change is about.</summary>
    private static void Slice(Parts parts, ObjectRecord? o, string? path, ModelSnapshot model, PropertyChange c)
    {
        parts.Add(o is null ? "absent" : "present");
        if (o is null) return;
        switch (c.Property)
        {
            case PropertyKind.Transform or PropertyKind.Geometry:
                Geometry(parts, o);
                Matrix(parts, o.InstanceXform);
                break;
            case PropertyKind.Layer: parts.Add(path); break;
            case PropertyKind.Block or PropertyKind.BlockContent:
                parts.Add(Id(o.BlockDefinitionId));
                Block(parts, model, o.BlockDefinitionId);
                break;
            case PropertyKind.Color: parts.Add(Num(o.Color.Value), o.Color.Source.ToString()); break;
            case PropertyKind.Material: parts.Add(Id(o.Material.Value), o.Material.Source.ToString()); break;
            case PropertyKind.Linetype: parts.Add(Id(o.Linetype.Value), o.Linetype.Source.ToString()); break;
            case PropertyKind.PrintWidth: parts.Add(Num(o.PrintWidth.Value), o.PrintWidth.Source.ToString()); break;
            case PropertyKind.Name: parts.Add(o.Name); break;
            case PropertyKind.DisplayOrder: parts.Add(Num(o.DisplayOrder)); break;
            case PropertyKind.Groups: parts.List(o.GroupIds.Order(), (x, g) => x.Add(Id(g))); break;
            case PropertyKind.UserText: parts.Add(c.Key is { } k && o.UserText.TryGetValue(k, out var v) ? v : null); break;
            default: Geometry(parts, o); break;
        }
    }

    private static void Geometry(Parts parts, ObjectRecord o) =>
        parts.Add(o.Geometry.Hash.ToString("x16", Inv), o.Geometry.Representation.ToString("x16", Inv));

    /// <summary>A block definition: its digest over everything reachable from it (<see cref="BlockDigest"/>).</summary>
    private static void Block(Parts parts, ModelSnapshot model, Guid? id) => parts.Add(id is Guid b ? BlockDigest(model, b) : "none");

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ModelSnapshot, Dictionary<Guid, string>> Digests = new();

    /// <summary>
    /// A digest of a block definition and every definition reachable from it, at any depth: each one's content hash and
    /// members, and each nested placement with the digest of the definition it places. A cycle (a definition that
    /// reaches itself) is marked, not followed. Cached per snapshot and root definition, so a model's many instances of
    /// one block reuse the work; lists are sorted and numbers invariant, so the same model always gives the same digest.
    /// </summary>
    private static string BlockDigest(ModelSnapshot model, Guid root)
    {
        var cache = Digests.GetValue(model, _ => []);
        lock (cache)
        {
            if (cache.TryGetValue(root, out var known)) return known;
            var blocks = model.Blocks.GroupBy(x => x.Id).ToDictionary(g => g.Key, g => g.First());
            var memo = new Dictionary<Guid, string>();
            var visiting = new HashSet<Guid>();
            string Digest(Guid id)
            {
                if (memo.TryGetValue(id, out var done)) return done;
                if (!blocks.TryGetValue(id, out var record)) return "missing:" + id.ToString("N");
                if (!visiting.Add(id)) return "cycle:" + id.ToString("N");
                var parts = new Parts();
                parts.Add(id.ToString("N"), record.ContentHash.ToString("x16", Inv));
                parts.List(record.Members.Select(m => (m.Hash, m.LayerId)).Order(), (x, m) => x.Add(m.Hash.ToString("x16", Inv), Id(m.LayerId)));
                parts.List(record.Nested.Select(n => (n.DefinitionId, n.PlacementHash)).Order(), (x, n) =>
                    x.Add(Id(n.DefinitionId), n.PlacementHash.ToString("x16", Inv), Digest(n.DefinitionId)));
                visiting.Remove(id);
                // A digest that met a cycle depends on where the walk entered it: keep it for this root only.
                string digest = StableId.From("block", [.. parts]);
                memo[id] = digest;
                return digest;
            }
            var result = Digest(root);
            cache[root] = result;
            return result;
        }
    }

    /// <summary>A table event, with the table entry's values on both sides.</summary>
    private static string EventPrint(DiffIndex run, TableEvent e)
    {
        var parts = new Parts();
        parts.Add(e.Table.ToString(), e.Kind.ToString(), e.Property?.ToString(), e.Label, e.From, e.To, Num(e.AffectedObjects), e.Inferred.ToString(), Num(e.Confidence));
        parts.List(e.Shares, (x, share) => x.Add(Id(share.B), share.Label, Num(share.Objects), Num(share.Share)));
        Entry(parts, run.ModelA, run.LayerPathsA, e.Table, e.A);
        Entry(parts, run.ModelB, run.LayerPathsB, e.Table, e.B);
        return StableId.From("print", [.. parts]);
    }

    private static void Entry(Parts parts, ModelSnapshot m, IReadOnlyDictionary<Guid, string> paths, TableKind table, Guid? id)
    {
        parts.Add(Id(id));
        if (id is not Guid g) return;
        switch (table)
        {
            case TableKind.Layer when m.Layers.FirstOrDefault(l => l.Id == g) is { } l:
                parts.Add(paths.GetValueOrDefault(g), Num(l.Color), Id(l.LinetypeId), Id(l.MaterialId), Num(l.PrintWidth), l.Visible.ToString(), l.Locked.ToString());
                break;
            case TableKind.Block when m.Blocks.FirstOrDefault(b => b.Id == g) is { } b:
                parts.Add(b.Name);
                Block(parts, m, g);
                break;
            case TableKind.Material when m.Materials.FirstOrDefault(x => x.Id == g) is { } t:
                parts.Add(t.Name, t.ContentHash.ToString("x16", Inv));
                break;
            case TableKind.Linetype when m.Linetypes.FirstOrDefault(x => x.Id == g) is { } t:
                parts.Add(t.Name, t.ContentHash.ToString("x16", Inv));
                break;
            case TableKind.Group:
                parts.Add(m.Groups.FirstOrDefault(x => x.Id == g)?.Name);
                break;
            default:
                parts.Add("missing");
                break;
        }
    }

    private static void Matrix(Parts parts, Xform? x)
    {
        parts.Add(x is null ? "none" : "xform");
        if (x is not null) foreach (var v in x.Values) parts.Add(Num(v));
    }

    private static string? Id(Guid? id) => id?.ToString("N");

    private static readonly System.Globalization.CultureInfo Inv = System.Globalization.CultureInfo.InvariantCulture;

    private static string? Num(double? v) => v?.ToString("R", Inv);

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
