using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using DittoHopper.Core;

namespace DittoHopper.Grasshopper;

/// <summary>
/// Lays out and paints Model Diff's body with GDI+, in canvas units, as docs/mocks/v2-gh-panel.html shows it: header
/// and verdict, summary, filter chips, tabs, the grouped rows with the focused row's card, and the counts with ▲ ▼. Each
/// paint records its clickable parts (<see cref="Hits"/>), in canvas units, so hit tests work at any canvas zoom. Below
/// <see cref="DetailZoom"/> (and in Compact) only the verdict and the counts are drawn. Every word comes from Core's
/// <see cref="Review"/> and <see cref="PanelState"/>.
/// </summary>
public sealed class ReviewPanel
{
    /// <summary>Below this canvas zoom the panel draws only its verdict and counts.</summary>
    public const float DetailZoom = 0.6f;

    public enum Part { None, Chip, Tab, Row, Zoom, Select, Prev, Next, Thumb, Track, Grip, Verdict, Message, File, Write, Open, Back, CleanUp, Section, Grouping, Twisty, Isolate, Unchanged }

    /// <summary>
    /// A clickable part: a chip's <see cref="RowFilter"/> or a tab's <see cref="ReviewTab"/> as <see cref="Index"/>; for a
    /// row, its twisty or its card's buttons, the row as painted; a section's or sub-group's header, its collapse key in
    /// <see cref="Key"/>; the By change / By object switch, the <see cref="ObjectGrouping"/>. A row hit is only acted on while
    /// <see cref="PaintedRevision"/> is still the component's revision.
    /// </summary>
    public readonly record struct Hit(Part Part, RectangleF Rect, int Index, ReviewRow? Row = null, string? Key = null);

    /// <summary>Everything the panel paints, read from the component once per paint.</summary>
    /// <param name="Source">"A.3dm → this document"; empty without a result.</param>
    /// <param name="CanSelect">B is the open document, so Select in Rhino can act.</param>
    /// <param name="Revision">The component's <see cref="ModelDiffComponent.PanelRevision"/>.</param>
    public sealed record View(Review? Review, PanelState State, Verdict Verdict, string Source, bool CanSelect, string? Status, int Revision)
    {
        /// <summary>The component's state for the card's border and message strip.</summary>
        public Frame Frame { get; init; }

        /// <summary>The Compact card: the summary only, at its own small size, with no resize grip.</summary>
        public bool Compact { get; init; }

        /// <summary>The title beside the logo.</summary>
        public string Title { get; init; } = "Model Diff";

        /// <summary>Write Model's files and its Write bar; null for Model Diff.</summary>
        public FileList? Files { get; init; }

        /// <summary>The row the host's isolation can draw, for the "isolated" tag: never one that can't (review round 3).</summary>
        public ReviewRow? Isolated { get; init; }

        /// <summary>The host draws the shown rows in the viewport (Model Diff): the card offers Isolate, and the Unchanged chip toggles.</summary>
        public bool Preview { get; init; }

        /// <summary>The zoomed-out summary's counts line, instead of the review's.</summary>
        public string? SummaryCounts { get; init; }
    }

    /// <summary>One file of Write Model's body: its name and folder, what the write will do, notes, and the last write's outcome.</summary>
    /// <param name="Reviewable">It has a review against the file on disk, so it expands into the full panel.</param>
    /// <param name="CanCleanUp">An interrupted write left DittoHopper's own files here that Clean up can safely resolve: the row shows the button.</param>
    public sealed record FileRow(string Name, string Folder, FileStatus Status, string Summary, IReadOnlyList<string> Notes, string? Outcome, bool Reviewable,
        bool CanCleanUp = false);

    /// <summary>The Write button (its words and whether it can act) and the line beside it.</summary>
    public sealed record WriteBar(string Button, bool Enabled, string Note, string? Status)
    {
        /// <summary>The status reports a write that wrote every file: drawn in the added colour, not as a warning.</summary>
        public bool Good { get; init; }
    }

    /// <summary>Write Model's files; <see cref="Expanded"/> names the file whose review the panel shows, or null for the list.</summary>
    public sealed record FileList(IReadOnlyList<FileRow> Rows, WriteBar Bar, int? Expanded);

    /// <summary>
    /// The state GH's capsule would show, now on the card: the border's colour (empty: neutral) and width, a faded
    /// card for a disabled component, the warning or error message (a one-line strip under the header), and a quiet
    /// note when the component's preview is off.
    /// </summary>
    public readonly record struct Frame(Color Border, float Width, bool Faded, string? Message, bool Error, bool PreviewOff);

    private static readonly Color Edge = Rgb(0xb4, 0xb8, 0xbf), WarnBack = Rgb(0xff, 0xf1, 0xdb), WarnInk = Rgb(0x8a, 0x4b, 0x08);
    private static readonly Color ErrorBack = Rgb(0xfd, 0xe4, 0xe1), ErrorInk = Rgb(0x9b, 0x2c, 0x2c);

    // The mock's palette.
    public static readonly Color Paper = Rgb(0xfb, 0xfb, 0xfa), Ink = Rgb(0x1f, 0x23, 0x28), Muted = Rgb(0x6b, 0x72, 0x80), Line = Rgb(0xd9, 0xdc, 0xe1);
    public static readonly Color Modified = Rgb(0xe8, 0xa3, 0x3d), Added = Rgb(0x2e, 0x9e, 0x5b), Removed = Rgb(0xd0, 0x45, 0x3a);
    public static readonly Color Event = Rgb(0x4b, 0x7b, 0xd8), Unchanged = Rgb(0x9c, 0xa3, 0xaf), Look = Rgb(0xb4, 0x53, 0x09);
    private static readonly Color Body = Rgb(0x37, 0x41, 0x51), Desc = Rgb(0x4b, 0x55, 0x63), Hover = Rgb(0xf1, 0xf3, 0xf5), Focused = Rgb(0xff, 0xf4, 0xdf);
    private static readonly Color FlagBack = Rgb(0xfd, 0xec, 0xd3), FlagInk = Rgb(0x8a, 0x4b, 0x08);
    // Unchanged context in the viewport (#374151), the "isolated" tag, and the grey "ignorable" tag; section headers' band.
    public static readonly Color Slate = Rgb(0x37, 0x41, 0x51);
    private static readonly Color IgnoreBack = Rgb(0xee, 0xf0, 0xf3), Band = Rgb(0xf3, 0xf4, 0xf6), SegBorder = Rgb(0xc7, 0xcb, 0xd1);
    private static readonly Color CardBorder = Rgb(0xf0, 0xd9, 0xae), CardBack = Rgb(0xff, 0xfa, 0xf0), From = Rgb(0x9b, 0x2c, 0x2c), To = Rgb(0x1d, 0x6b, 0x3f);
    private static readonly Color ButtonBorder = Rgb(0xd8, 0xc5, 0x9e), Soft = Rgb(0xee, 0xf0, 0xf3), Track = Rgb(0xe5, 0xe7, 0xeb), Thumb = Rgb(0xc4, 0xc8, 0xce);

    private static readonly Font Title = Make(12, FontStyle.Bold), Text11 = Make(11), Small = Make(10), Tiny = Make(9.5f), Caps = Make(9.5f, FontStyle.Bold);
    private static readonly Font Name = Make(11.5f, FontStyle.Bold), DescFont = Make(10.5f), Strike = Make(10.5f, FontStyle.Strikeout);
    private static readonly Font BadgeFont = Make(9.5f, FontStyle.Bold), TabOn = Make(11, FontStyle.Bold), Big = Make(40, FontStyle.Bold), Mid = Make(26);
    // The Compact card's summary: the same lines, sized to a small card read at an ordinary zoom.
    private static readonly Font SmallBig = Make(22, FontStyle.Bold), SmallMid = Make(13.5f);
    private static readonly StringFormat Typo = MakeFormat();
    private static Bitmap? logo;

    private static Font Make(float px, FontStyle style = FontStyle.Regular) => new("Segoe UI", px, style, GraphicsUnit.Pixel);

    private static StringFormat MakeFormat()
    {
        var f = (StringFormat)StringFormat.GenericTypographic.Clone();
        f.FormatFlags |= StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces;
        return f;
    }

    public static Color Rgb(int r, int g, int b) => Color.FromArgb(r, g, b);

    /// <summary>A tally chip's count: the objects of that kind, or the table events.</summary>
    private static int TallyCount(TallyResult t, RowFilter f) => f switch
    {
        RowFilter.Missing => t.Missing.Count,
        RowFilter.Doubled => t.Doubled.Count,
        RowFilter.Extra => t.Extra.Count,
        RowFilter.Changed => t.Changed.Count,
        RowFilter.Ambiguous => t.Ambiguous.Count,
        RowFilter.Events => t.Events.Count,
        _ => 0,
    };

    public static Color ColorOf(ReviewStatus s) => s switch
    {
        ReviewStatus.Added => Added,
        ReviewStatus.Removed => Removed,
        ReviewStatus.Event => Event,
        _ => Modified,
    };

    private static Color ColorOf(RowFilter f) => f switch
    {
        RowFilter.NeedsLook => Look,
        RowFilter.Added or RowFilter.Extra => Added,
        RowFilter.Removed or RowFilter.Missing => Removed,
        RowFilter.Events => Event,
        _ => Modified,
    };

    private static string Label(RowFilter f) => f switch
    {
        RowFilter.NeedsLook => "Needs a look",
        RowFilter.Events => "Model",
        RowFilter.Doubled => "In two parts",
        _ => f.ToString(),
    };

    public List<Hit> Hits { get; } = [];
    /// <summary>The revision of what the last paint showed; a click on a row is ignored once it differs.</summary>
    public int PaintedRevision { get; private set; } = -1;
    /// <summary>The scrolling list's area and its content height, from the last paint.</summary>
    public RectangleF ListArea { get; private set; }
    public float ContentHeight { get; private set; }
    /// <summary>The scrollbar's track and thumb, from the last paint; empty when everything fits.</summary>
    public RectangleF TrackArea { get; private set; }
    public RectangleF ThumbArea { get; private set; }
    /// <summary>The focused row and its card in content coordinates (before scrolling), from the last paint.</summary>
    public RectangleF FocusExtent { get; private set; }
    /// <summary>True when the last paint drew the zoomed-out summary only.</summary>
    public bool Summary { get; private set; }

    /// <summary>The most the list scrolls, from the last paint.</summary>
    public float MaxScroll => Math.Max(0, ContentHeight - ListArea.Height);

    /// <summary>The part at a canvas point, from the last paint; the topmost one when parts overlap.</summary>
    public Hit HitAt(PointF p)
    {
        for (int i = Hits.Count - 1; i >= 0; i--)
            if (Hits[i].Rect.Contains(p)) return Hits[i];
        return default;
    }

    // Row heights by width: measuring wrapped text is the slow part. The list's layout is kept per revision and width,
    // so a repaint with nothing changed (hover, scrolling, panning the canvas) draws and hit-tests only the visible rows.
    private readonly Dictionary<ReviewRow, (float Width, float Height)> rowHeights = new(ReferenceEqualityComparer.Instance);
    private Review? measured;
    private (int Revision, float Width, Review? Review, ReviewRow? Isolated) layoutKey = (-1, 0, null, null);
    private List<Item> layout = [];

    /// <summary>
    /// Paints the panel into <paramref name="body"/> (canvas units). <paramref name="scroll"/> is the list's scroll offset,
    /// clamped here; <paramref name="hover"/> the row under the mouse. <paramref name="zoom"/> is the canvas zoom.
    /// </summary>
    public void Paint(Graphics g, RectangleF body, View c, ref float scroll, ReviewRow? hover, float zoom)
    {
        Hits.Clear();
        PaintedRevision = c.Revision;
        var state = g.Save();
        try
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            // Unhinted text measures the same at every zoom, so the layout and the hit regions don't shift.
            g.TextRenderingHint = TextRenderingHint.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            var frame = c.Frame;
            // A faint shadow, so the card sits on the canvas without a frame around it.
            using (var shadow = Round(new RectangleF(body.X + 0.5f, body.Y + 2, body.Width, body.Height), 6))
            using (var soft = new SolidBrush(Color.FromArgb(28, 0, 0, 0)))
                g.FillPath(soft, shadow);
            using (var path = Round(body, 6)) using (var fill = new SolidBrush(Paper)) g.FillPath(fill, path);
            var inner = g.Save();
            using (var clip = Round(body, 6)) g.SetClip(clip, CombineMode.Intersect);
            Summary = zoom < DetailZoom || c.Compact;
            if (Summary) PaintSummary(g, body, c);
            else if (c.Files is { Expanded: null } files) PaintFiles(g, body, c, files, ref scroll, hover);
            else PaintFull(g, body, c, ref scroll, hover);
            if (frame.Faded)
                using (var veil = new SolidBrush(Color.FromArgb(150, Paper))) g.FillRectangle(veil, body);
            g.Restore(inner);
            // The border last, over everything: thin and neutral, or the state's colour.
            float bw = Math.Max(1, frame.Width);
            using (var path = Round(RectangleF.Inflate(body, -bw / 2 + 0.5f, -bw / 2 + 0.5f), 6))
            using (var pen = new Pen(frame.Border.IsEmpty ? Edge : frame.Border, bw))
                g.DrawPath(pen, path);
        }
        finally { g.Restore(state); }
    }

    private void PaintSummary(Graphics g, RectangleF body, View c)
    {
        var v = c.Verdict;
        var list = c.State;
        // Zoomed out: large type, so it reads at a glance. Compact: the same lines at the card's own size.
        float k = c.Compact ? 0.55f : 1;
        var (big, mid) = c.Compact ? (SmallBig, SmallMid) : (Big, Mid);
        float x = body.X + 24 * k + (c.Compact ? 4 : 0), w = body.Width - 2 * (x - body.X);
        // The block is about 96 units tall (scaled): centred, so it reads wherever the eye lands.
        float y = body.Y + Math.Max(24 * k, (body.Height - 96 * k) / 2);
        string badge = c.Review is null && c.Files is null ? "No result" : v.Badge;
        var badgeColor = ToneColor(v.Tone);
        Fill(g, badgeColor, new RectangleF(x, y + 6 * k, 12 * k, 40 * k), 3 * k);
        // The verdict's tooltip (the gate's reasons) works on the summary too: Compact has no other place for them.
        Hits.Add(new Hit(Part.Verdict, new RectangleF(x, y - 2 * k, w, 54 * k), 0));
        Draw(g, badge, big, badgeColor, x + 24 * k, y - 2 * k);
        float bw = Width(g, badge, big);
        if (c.Review?.Gate is { } gate && v.Tone is VerdictTone.Pass or VerdictTone.Fail)
            Clip(g, gate.Layers, mid, Muted, x + 38 * k + bw, y + 14 * k, w - bw - 38 * k);
        y += 62 * k;
        string counts = c.SummaryCounts ?? (c.Review is not null ? list.Counts : "Connect a model to A");
        Clip(g, counts, mid, c.Review is not null || c.SummaryCounts is not null ? Ink : Muted, x, y, w);
        if (!c.Compact) Grip(g, body);
    }

    private void PaintFull(Graphics g, RectangleF body, View c, ref float scroll, ReviewRow? hover)
    {
        var review = c.Review;
        var list = c.State;
        float x = body.X, w = body.Width, right = body.Right;
        float y = body.Y + 8;

        // Header: the mark, the title and where A and B came from; Write Model's expanded file has a way back to its list.
        y = Header(g, c, x, right, y);

        // The verdict: the badge, the gate and its first reason (or why the diff is stale), and how many need a look.
        var v = c.Verdict;
        float noteWidth = v.Note.Length == 0 ? 0 : Width(g, v.Note, Small);
        float bwidth = Badge(g, v.Badge, ToneColor(v.Tone), x + 10, y);
        Hits.Add(new Hit(Part.Verdict, new RectangleF(x + 10, y - 2, w - 20, 18), 0));
        Clip(g, v.Text, Text11, v.Tone == VerdictTone.Stale ? Look : Ink, x + 18 + bwidth, y, right - 10 - noteWidth - (noteWidth > 0 ? 12 : 0) - (x + 18 + bwidth));
        if (noteWidth > 0) Draw(g, v.Note, Small, Look, right - 10 - noteWidth, y + 1);
        y += 21;

        // The summary sentence.
        if (review is not null)
            y = Wrapped(g, review.Sentence, Text11, Body, x + 10, y, w - 20, maxLines: 2) + 6;
        else
            y = Wrapped(g, "Connect a Model or a .3dm path to A. Leave B empty for the open document.", Text11, Muted, x + 10, y, w - 20) + 6;
        if (c.Frame.Message is { } message)
        {
            var strip = new RectangleF(x, y, w, 18);
            Fill(g, c.Frame.Error ? ErrorBack : WarnBack, strip, 0);
            Clip(g, (c.Frame.Error ? "Error: " : "Warning: ") + message, Small, c.Frame.Error ? ErrorInk : WarnInk, x + 10, y + 3, w - 20);
            Hits.Add(new Hit(Part.Message, strip, 0));
            y += 18;
        }
        Rule(g, x, right, y);

        // Filter chips.
        y += 7;
        float cx = x + 10;
        float chipH = 18;
        foreach (var f in review?.Filters ?? Review.DiffFilters)
        {
            // A tally's chips count objects, as its verdict and footer do; a diff's count rows.
            string text = Label(f), count = Describe.Count(review is null ? 0 : review.TallyResult is { } t ? TallyCount(t, f) : list.Count(f));
            float cw = 6 + 8 + 5 + Width(g, text, Small) + 4 + Width(g, count, Caps) + 8;
            if (cx > x + 10 && cx + cw > right - 10) { cx = x + 10; y += chipH + 5; }
            var rect = new RectangleF(cx, y, cw, chipH);
            Chip(g, rect, ColorOf(f), text, count, off: list.IsHidden(f));
            Hits.Add(new Hit(Part.Chip, rect, (int)f));
            cx += cw + 5;
        }
        {
            // The dashed chip: with a preview, a toggle that draws the unchanged objects as slate context (off by default).
            bool toggle = c.Preview && review is { TallyResult: null };
            string text = (review?.UnchangedLabel ?? "Unchanged") + (toggle ? list.ShowUnchanged ? " · shown" : " · hidden" : "");
            string count = Describe.Count(review?.UnchangedCount ?? 0);
            float cw = 6 + 8 + 5 + Width(g, text, Small) + 4 + Width(g, count, Caps) + 8;
            if (cx > x + 10 && cx + cw > right - 10) { cx = x + 10; y += chipH + 5; }
            var rect = new RectangleF(cx, y, cw, chipH);
            Chip(g, rect, Slate, text, count, off: false, dashed: !(toggle && list.ShowUnchanged), on: toggle && list.ShowUnchanged);
            if (toggle) Hits.Add(new Hit(Part.Unchanged, rect, 0));
        }
        y += chipH + 7;
        Rule(g, x, right, y);

        // Tabs.
        float tx = x + 8;
        foreach (var (tab, text, n) in new[] { (ReviewTab.Changes, review?.TallyResult is null ? "Changes" : "Rows", review is null ? 0 : list.Total), (ReviewTab.Unchanged, review?.UnchangedLabel ?? "Unchanged", review?.UnchangedCount ?? 0) })
        {
            bool on = list.Tab == tab;
            var font = on ? TabOn : Text11;
            string count = Describe.Count(n);
            float tw = 8 + Width(g, text, font) + 5 + Width(g, count, Tiny) + 10 + 8;
            var rect = new RectangleF(tx, y, tw, 24);
            Draw(g, text, font, on ? Ink : Muted, tx + 8, y + 5);
            var pill = new RectangleF(tx + 8 + Width(g, text, font) + 5, y + 7, Width(g, count, Tiny) + 10, 13);
            Fill(g, Soft, pill, 6);
            Draw(g, count, Tiny, Muted, pill.X + 5, pill.Y + 0.5f);
            if (on) Fill(g, Ink, new RectangleF(tx + 2, y + 22, tw - 4, 2), 0);
            Hits.Add(new Hit(Part.Tab, rect, (int)tab));
            tx += tw + 2;
        }
        y += 24;
        Rule(g, x, right, y);

        // Footer: the counts and ▲ ▼; Write Model's Write bar above it.
        float footer = body.Bottom - 26;
        Rule(g, x, right, footer);
        PaintFooter(g, x, right, footer, review is null ? null : list);
        if (c.Files is { } files)
        {
            footer -= BarHeight;
            Rule(g, x, right, footer);
            PaintBar(g, files.Bar, x, right, footer);
        }

        // The list, scrolled and clipped.
        var area = new RectangleF(x, y + 1, w, footer - y - 1);
        ListArea = area;
        if (!ReferenceEquals(measured, review)) { rowHeights.Clear(); measured = review; }
        var key = (c.Revision, area.Width, review, c.Isolated);
        if (layoutKey != key)
        {
            layout = list.Tab == ReviewTab.Changes ? ChangesItems(g, c, area.Width - 10) : UnchangedItems(g, review, area.Width - 10);
            layoutKey = key;
        }
        var items = layout;
        ContentHeight = items.Count == 0 ? 0 : items[^1].Bottom + 8;
        scroll = Math.Clamp(scroll, 0, MaxScroll);
        // Items are in order and don't overlap: find the first one that reaches the view, draw until one starts below it.
        int first = FirstVisible(items, scroll);
        var state = g.Save();
        g.SetClip(area, CombineMode.Intersect);
        for (int i = first; i < items.Count && items[i].Top - scroll <= area.Height; i++)
            items[i].Paint(g, area.X, area.Y + items[i].Top - scroll, hover);
        g.Restore(state);
        // Hits inside the list only where the list shows them.
        for (int i = first; i < items.Count && items[i].Top - scroll <= area.Height; i++)
            foreach (var hit in items[i].Hits)
            {
                var r = hit.Rect;
                r.Offset(area.X, area.Y - scroll);
                r.Intersect(area);
                if (r.Height > 1) Hits.Add(hit with { Rect = r });
            }

        // Scrollbar: drag the thumb; click the track to page.
        if (MaxScroll > 0)
        {
            var track = new RectangleF(right - 9, area.Y + 4, 6, area.Height - 8);
            float h = Math.Max(24, track.Height * area.Height / ContentHeight);
            var thumb = new RectangleF(track.X, track.Y + (track.Height - h) * scroll / MaxScroll, track.Width, h);
            Fill(g, Track, track, 3);
            Fill(g, Thumb, thumb, 3);
            TrackArea = RectangleF.Inflate(track, 3, 0);
            ThumbArea = RectangleF.Inflate(thumb, 3, 0);
            Hits.Add(new Hit(Part.Track, TrackArea, 0));
            Hits.Add(new Hit(Part.Thumb, ThumbArea, 0));
        }
        else TrackArea = ThumbArea = RectangleF.Empty;
        Grip(g, body);
    }

    /// <summary>The logo, the title, "preview off", and the source on the right; with Write Model's expanded file, "‹ Files" first.</summary>
    private float Header(Graphics g, View c, float x, float right, float y)
    {
        var mark = logo ??= Icons.Logo(64);
        g.DrawImage(mark, new RectangleF(x + 10, y, 16, 16));
        float tx = x + 32;
        if (c.Files is { Expanded: not null })
        {
            const string back = "‹ Files";
            var rect = new RectangleF(tx, y - 0.5f, Width(g, back, Small) + 12, 17);
            Button(g, rect, back, Line, Color.White, Ink, Small);
            Hits.Add(new Hit(Part.Back, RectangleF.Inflate(rect, 2, 2), 0));
            tx = rect.Right + 8;
        }
        Draw(g, c.Title, Title, Ink, tx, y);
        float titleRight = tx + Width(g, c.Title, Title) + 12;
        if (c.Frame.PreviewOff)
        {
            Draw(g, "preview off", Tiny, Muted, titleRight - 4, y + 2.5f);
            titleRight += Width(g, "preview off", Tiny) + 8;
        }
        if (c.Source.Length > 0) ClipRight(g, c.Source, Small, Muted, right - 10, y + 2, right - 10 - titleRight);
        return y + 22;
    }

    /// <summary>The Write bar's height.</summary>
    private const float BarHeight = 30;

    /// <summary>The Write button (dark when it can act, grey when not), "Open panel…" in the file list, and the note beside them.</summary>
    private void PaintBar(Graphics g, WriteBar bar, float x, float right, float y, bool open = false)
    {
        float bx = x + 10, by = y + 6;
        var write = new RectangleF(bx, by, Width(g, bar.Button, TabOn) + 18, 19);
        using (var path = Round(write, 4))
        using (var fill = new SolidBrush(bar.Enabled ? Ink : Soft))
        using (var pen = new Pen(bar.Enabled ? Ink : Line, 1))
        {
            g.FillPath(fill, path);
            g.DrawPath(pen, path);
        }
        Draw(g, bar.Button, TabOn, bar.Enabled ? Color.White : Unchanged, write.X + 9, write.Y + 2.5f);
        Hits.Add(new Hit(Part.Write, write, 0));
        bx = write.Right + 6;
        if (open)
        {
            const string text = "Open panel…";
            var rect = new RectangleF(bx, by, Width(g, text, Small) + 14, 19);
            Button(g, rect, text, Line, Color.White, Ink, Small);
            Hits.Add(new Hit(Part.Open, rect, 0));
            bx = rect.Right + 8;
        }
        Clip(g, bar.Status ?? bar.Note, Tiny, bar.Status is null ? Muted : bar.Good ? To : Look, bx + 2, by + 4, right - 10 - bx);
    }

    private static Color ColorOf(FileStatus s) => s switch
    {
        FileStatus.New => Added,
        FileStatus.Changed or FileStatus.Quiet => Modified,
        FileStatus.Error => Removed,
        _ => Unchanged,
    };

    private static string Pill(FileStatus s) => s switch
    {
        FileStatus.New => "new file",
        FileStatus.Changed => "changed",
        FileStatus.Quiet => "changed",
        FileStatus.NoChange => "no change",
        _ => "can't write",
    };

    /// <summary>
    /// Write Model's body, collapsed: the header, the verdict (what the write will do), one row per file (its path and what
    /// the write does to it, against the file on disk now), the Write bar and the counts. A reviewed file's row expands
    /// into the full review.
    /// </summary>
    private void PaintFiles(Graphics g, RectangleF body, View c, FileList files, ref float scroll, ReviewRow? hover)
    {
        float x = body.X, w = body.Width, right = body.Right;
        float y = Header(g, c, x, right, body.Y + 8);
        var v = c.Verdict;
        float noteWidth = v.Note.Length == 0 ? 0 : Width(g, v.Note, Small);
        float bwidth = Badge(g, v.Badge, ToneColor(v.Tone), x + 10, y);
        Hits.Add(new Hit(Part.Verdict, new RectangleF(x + 10, y - 2, w - 20, 18), 0));
        Clip(g, v.Text, Text11, v.Tone == VerdictTone.Stale ? Look : Ink, x + 18 + bwidth, y, right - 10 - noteWidth - (noteWidth > 0 ? 12 : 0) - (x + 18 + bwidth));
        if (noteWidth > 0) Draw(g, v.Note, Small, Look, right - 10 - noteWidth, y + 1);
        y += 21;
        if (c.Frame.Message is { } message)
        {
            var strip = new RectangleF(x, y, w, 18);
            Fill(g, c.Frame.Error ? ErrorBack : WarnBack, strip, 0);
            Clip(g, (c.Frame.Error ? "Error: " : "Warning: ") + message, Small, c.Frame.Error ? ErrorInk : WarnInk, x + 10, y + 3, w - 20);
            Hits.Add(new Hit(Part.Message, strip, 0));
            y += 18;
        }
        Rule(g, x, right, y);

        float footer = body.Bottom - 26;
        Rule(g, x, right, footer);
        int toWrite = files.Rows.Count(r => r.Status is FileStatus.New or FileStatus.Changed or FileStatus.Quiet);
        Clip(g, files.Rows.Count == 0 ? "No files" : $"{Describe.Plural(files.Rows.Count, "file")} · {Describe.Count(toWrite)} to write",
            Small, Muted, x + 10, footer + 7, w - 40);
        float bar = footer - BarHeight;
        Rule(g, x, right, bar);
        PaintBar(g, files.Bar, x, right, bar, open: files.Rows.Any(r => r.Reviewable));

        // The rows, scrolled and clipped. Few enough to lay out on every paint.
        var area = new RectangleF(x, y + 1, w, bar - y - 1);
        ListArea = area;
        var rows = new List<(float Top, float Height, int Index)>();
        float cy = 4;
        float inner = w - 20 - 22;
        for (int i = 0; i < files.Rows.Count; i++)
        {
            var row = files.Rows[i];
            float h = FileRowHeight(g, row, inner);
            rows.Add((cy, h, i));
            cy += h;
        }
        if (files.Rows.Count == 0)
            cy = Wrapped(g, "No models in, so nothing is written. Files already on disk are left alone.", Text11, Muted, x + 10, area.Y + 8, w - 20) - area.Y + 8;
        ContentHeight = cy + 6;
        scroll = Math.Clamp(scroll, 0, MaxScroll);
        var state = g.Save();
        g.SetClip(area, CombineMode.Intersect);
        foreach (var (top, h, i) in rows)
        {
            float ry = area.Y + top - scroll;
            if (ry > area.Bottom || ry + h < area.Y) continue;
            PaintFileRow(g, files.Rows[i], x, ry, w, h, inner);
            var r = new RectangleF(x, ry, w - 10, h);
            r.Intersect(area);
            if (r.Height > 1) Hits.Add(new Hit(Part.File, r, i));
            if (files.Rows[i].CanCleanUp)
            {
                // "Clean up" sits at the row's foot, its hit region added after the row's, so it wins (topmost).
                const string text = "Clean up";
                var button = new RectangleF(x + RowText, ry + h - 25, Width(g, text, Small) + 14, 18);
                Button(g, button, text, Line, Color.White, Ink, Small);
                var hit = button;
                hit.Intersect(area);
                if (hit.Height > 1) Hits.Add(new Hit(Part.CleanUp, hit, i));
            }
        }
        g.Restore(state);
        if (MaxScroll > 0)
        {
            var track = new RectangleF(right - 9, area.Y + 4, 6, area.Height - 8);
            float th = Math.Max(24, track.Height * area.Height / ContentHeight);
            var thumb = new RectangleF(track.X, track.Y + (track.Height - th) * scroll / MaxScroll, track.Width, th);
            Fill(g, Track, track, 3);
            Fill(g, Thumb, thumb, 3);
            TrackArea = RectangleF.Inflate(track, 3, 0);
            ThumbArea = RectangleF.Inflate(thumb, 3, 0);
            Hits.Add(new Hit(Part.Track, TrackArea, 0));
            Hits.Add(new Hit(Part.Thumb, ThumbArea, 0));
        }
        else TrackArea = ThumbArea = RectangleF.Empty;
        _ = hover;
        Grip(g, body);
    }

    private static float FileRowHeight(Graphics g, FileRow row, float width) => FileRowLayout(g, null, row, 0, 0, width);

    private static void PaintFileRow(Graphics g, FileRow row, float x, float y, float w, float h, float inner)
    {
        Fill(g, ColorOf(row.Status), new RectangleF(x + 10, y + 5, 4, h - 10), 2);
        FileRowLayout(g, g, row, x + RowText, y, inner);
    }

    /// <summary>A file's row: its name and pill, its folder, what the write does, notes (warnings in amber) and the last outcome.</summary>
    private static float FileRowLayout(Graphics m, Graphics? d, FileRow row, float x, float y, float width)
    {
        float top = y;
        y += 5;
        string pill = Pill(row.Status);
        float pw = Width(m, pill, BadgeFont) + 12;
        if (d is not null)
        {
            Clip(d, row.Name, Name, Ink, x, y, width - pw - 8);
            var rect = new RectangleF(x + width - pw, y + 0.5f, pw, 14);
            Fill(d, Color.FromArgb(40, ColorOf(row.Status)), rect, 7);
            Draw(d, pill, BadgeFont, row.Status == FileStatus.NoChange ? Muted : ColorOf(row.Status) == Modified ? FlagInk : ColorOf(row.Status), rect.X + 6, rect.Y + 1);
        }
        y += 15;
        if (row.Folder.Length > 0)
        {
            if (d is not null) Clip(d, row.Folder, Tiny, Muted, x, y, width);
            y += 13;
        }
        y = Wrapped(d ?? m, row.Summary, DescFont, row.Status == FileStatus.Error ? ErrorInk : Desc, x, y, width, maxLines: 2, draw: d is not null);
        foreach (var note in row.Notes.Take(4))
            y = Wrapped(d ?? m, note, Tiny, Look, x, y + 1, width, maxLines: 2, draw: d is not null);
        if (row.Notes.Count > 4) y = Wrapped(d ?? m, $"and {row.Notes.Count - 4} more (tooltip)", Tiny, Look, x, y + 1, width, maxLines: 1, draw: d is not null);
        if (row.Outcome is { } outcome) y = Wrapped(d ?? m, outcome, Tiny, Muted, x, y + 1, width, maxLines: 2, draw: d is not null);
        if (row.CanCleanUp) y += 24; // the Clean up button, painted by the list
        return y + 7 - top;
    }

    private void PaintFooter(Graphics g, float x, float right, float y, PanelState? list)
    {
        // Prev ▲ ▼ Next, right-aligned, clear of the grip; the counts in what is left.
        float nx = right - 18;
        string next = "Next";
        nx -= Width(g, next, Small);
        Draw(g, next, Small, Muted, nx, y + 7);
        var down = new RectangleF(nx - 4 - 17, y + 5, 17, 16);
        var up = new RectangleF(down.X - 3 - 17, y + 5, 17, 16);
        string prev = "Prev";
        float pw = Width(g, prev, Small);
        Draw(g, prev, Small, Muted, up.X - 4 - pw, y + 7);
        foreach (var (rect, glyph, part) in new[] { (up, "▲", Part.Prev), (down, "▼", Part.Next) })
        {
            Button(g, rect, glyph, Line, Color.White, Ink, Tiny);
            Hits.Add(new Hit(part, RectangleF.Inflate(rect, 2, 3), 0));
        }
        Clip(g, list?.Counts ?? "No result", Small, Muted, x + 10, y + 7, up.X - 4 - pw - 10 - (x + 10));
    }

    private static int FirstVisible(List<Item> items, float scroll)
    {
        int lo = 0, hi = items.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (items[mid].Bottom < scroll) lo = mid + 1; else hi = mid;
        }
        return lo;
    }

    /// <summary>One thing in the scrolling list, at <see cref="Top"/> in content coordinates.</summary>
    private sealed class Item
    {
        public float Top, Height;
        public float Bottom => Top + Height;
        public required Action<Graphics, float, float, ReviewRow?> Draw;
        public List<Hit> Hits = [];
        public void Paint(Graphics g, float x, float y, ReviewRow? hover) => Draw(g, x, y, hover);
    }

    /// <summary>
    /// The Changes tab: two collapsible sections, Model and Objects (with the By change / By object switch), each with
    /// collapsible sub-groups; rows that need a look first in each; a row with children has a twisty and shows them
    /// indented when expanded; the focused row expands into its card.
    /// </summary>
    private List<Item> ChangesItems(Graphics g, View c, float width)
    {
        var items = new List<Item>();
        var list = c.State;
        var review = c.Review;
        float y = 2;
        if (review is null) return items;
        if (review.Rows.Count == 0)
        {
            items.Add(Message(g, review.TallyResult is null
                ? "Nothing changed: every object and table entry in A is in B, identical."
                : "Nothing to report: every object of the whole is in exactly one part, unchanged, and no part has an extra one.", width, ref y));
            return items;
        }
        var focused = list.Focused;
        var isolated = c.Isolated;
        FocusExtent = RectangleF.Empty;
        int shown = 0;
        var groups = review.GroupsOf(list.Grouping);
        foreach (var section in new[] { ReviewSection.Model, ReviewSection.Objects })
        {
            var visible = groups.Where(gr => gr.Section == section).Select(gr => (Group: gr, Rows: gr.Rows.Where(list.IsVisible).ToList())).Where(x => x.Rows.Count > 0).ToList();
            // Objects keeps its header (and its switch) while it has rows in either grouping; Model only while it has rows shown.
            if (visible.Count == 0 && (section == ReviewSection.Model || review.ObjectGroups(list.Grouping).Count == 0)) continue;
            string key = PanelState.KeyOf(section);
            bool open = !list.IsCollapsed(key);
            items.Add(SectionHeader(g, section, visible.Sum(x => x.Rows.Count), open, key, section == ReviewSection.Objects && review.Groupable ? list.Grouping : null, width, ref y));
            if (!open) continue;
            foreach (var (group, rows) in visible)
            {
                string gkey = PanelState.KeyOf(group);
                bool gopen = !list.IsCollapsed(gkey);
                items.Add(GroupHeader(group.Label, rows.Count, rows.Count(r => r.NeedsLook), gopen, gkey, width, ref y));
                if (!gopen) continue;
                foreach (var row in rows)
                {
                    AddRow(row, child: false);
                    shown++;
                    if (list.IsExpanded(row))
                        // Only the children that show an object (PanelState.ShownObjects): no layout, no hit region otherwise.
                        foreach (var kid in row.Children.Where(list.IsVisible)) AddRow(kid, child: true);
                }
            }
        }
        if (shown == 0 && items.Count > 0 && groups.Any(gr => gr.Rows.Any(list.IsVisible)))
            items.Add(Message(g, "Every section is collapsed. Click a section's name to open it.", width, ref y));
        else if (shown == 0) items.Add(Message(g, "Every row is hidden by the chips above. Click a chip to show its rows again.", width, ref y));
        return items;

        void AddRow(ReviewRow row, bool child)
        {
            bool isFocused = ReferenceEquals(row, focused);
            var tags = Tags(row, ReferenceEquals(row, isolated));
            float h = RowHeight(g, row, width, child, tags);
            float rowTop = y;
            bool open = list.IsExpanded(row);
            var item = new Item { Top = rowTop, Height = h, Draw = (gg, x, yy, hover) => PaintRow(gg, row, x, yy, width, h, isFocused, ReferenceEquals(row, hover), child, open, tags) };
            item.Hits.Add(new Hit(Part.Row, new RectangleF(0, rowTop, width, h), 0, row));
            // The twisty after the row, so it wins where they overlap (topmost).
            if (row.Children.Count > 0) item.Hits.Add(new Hit(Part.Twisty, new RectangleF(0, rowTop, Indent(child) + 2, h), 0, row));
            items.Add(item);
            y += h;
            if (isFocused)
            {
                var card = Card(g, c, row, width, child, ref y);
                items.Add(card);
                FocusExtent = new RectangleF(0, rowTop, width, card.Bottom - rowTop);
            }
        }
    }

    /// <summary>A section's header: ▾ MODEL 3, in a band; Objects' carries the By change / By object switch on the right.</summary>
    private static Item SectionHeader(Graphics g, ReviewSection section, int count, bool open, string key, ObjectGrouping? grouping, float width, ref float y)
    {
        float top = y + (y > 4 ? 4 : 0);
        const float h = 22;
        string label = (open ? "▾ " : "▸ ") + section.ToString().ToUpperInvariant();
        string n = Describe.Count(count);
        var hits = new List<Hit> { new(Part.Section, new RectangleF(0, top, width, h), (int)section, null, key) };
        // The switch's two halves, laid out at x = 0 in content coordinates like every hit in the list.
        var segments = new List<(ObjectGrouping Mode, string Text, RectangleF Rect)>();
        if (grouping is not null)
        {
            float sx = width - 6;
            foreach (var (mode, text) in new[] { (ObjectGrouping.ByObject, "By object"), (ObjectGrouping.ByChange, "By change") })
            {
                float sw = Width(g, text, Tiny) + 12;
                sx -= sw;
                var rect = new RectangleF(sx, top + 4, sw, 15);
                segments.Insert(0, (mode, text, rect));
                hits.Add(new Hit(Part.Grouping, rect, (int)mode));
            }
        }
        y = top + h;
        return new Item
        {
            Top = top,
            Height = h,
            Hits = hits,
            Draw = (gg, x, yy, _) =>
            {
                Fill(gg, Band, new RectangleF(x, yy, width + 10, h), 0);
                Rule(gg, x, x + width + 10, yy);
                Draw(gg, label, Caps, Ink, x + 10, yy + 6);
                Draw(gg, n, Caps, Muted, x + 10 + Width(gg, label, Caps) + 6, yy + 6);
                if (grouping is not { } current) return;
                foreach (var (mode, text, r) in segments)
                {
                    var rect = new RectangleF(x + r.X, yy + (r.Y - top), r.Width, r.Height);
                    bool on = mode == current;
                    Fill(gg, on ? Slate : Color.White, rect, 0);
                    using (var pen = new Pen(SegBorder, 1)) gg.DrawRectangle(pen, rect.X, rect.Y, rect.Width, rect.Height);
                    Draw(gg, text, Tiny, on ? Color.White : Muted, rect.X + 6, rect.Y + 1.5f);
                }
            },
        };
    }

    /// <summary>A sub-group's header: ▾ LAYERS · 2, amber when some of its rows need a look.</summary>
    private static Item GroupHeader(string label, int count, int look, bool open, string key, float width, ref float y)
    {
        float top = y;
        const float h = 19;
        string text = (open ? "▾ " : "▸ ") + label.ToUpperInvariant() + " · " + Describe.Count(count);
        string note = look > 0 ? $"{Describe.Count(look)} {(look == 1 ? "needs" : "need")} a look" : "";
        y = top + h;
        return new Item
        {
            Top = top,
            Height = h,
            Hits = [new Hit(Part.Section, new RectangleF(0, top, width, h), -1, null, key)],
            Draw = (gg, x, yy, _) =>
            {
                Clip(gg, text, Tiny, Muted, x + 14, yy + 5, width - 30 - (note.Length > 0 ? Width(gg, note, Tiny) + 8 : 0));
                if (note.Length > 0) Draw(gg, note, Tiny, Look, x + width - 4 - Width(gg, note, Tiny), yy + 5);
            },
        };
    }

    private static Item Message(Graphics g, string text, float width, ref float y)
    {
        float top = y + 8;
        float h = Wrapped(g, text, Text11, Muted, 0, 0, width - 20, draw: false) + 8;
        y = top + h;
        return new Item { Top = top, Height = h, Draw = (gg, x, yy, _) => Wrapped(gg, text, Text11, Muted, x + 10, yy, width - 20) };
    }

    /// <summary>A row's tags: its flags, "ignorable", "isolated".</summary>
    private static List<(string Text, Color Back, Color Ink)> Tags(ReviewRow row, bool isolated)
    {
        var tags = row.Flags.Select(f => (f, FlagBack, FlagInk)).ToList();
        if (row.Ignorable) tags.Add(("ignorable", IgnoreBack, Muted));
        if (isolated) tags.Add(("isolated", Slate, Color.White));
        return tags;
    }

    private float RowHeight(Graphics g, ReviewRow row, float width, bool child, List<(string, Color, Color)> tags)
    {
        // Tags change the height (isolated comes and goes), so they are part of what a known height was measured with.
        int key = tags.Count;
        if (rowHeights.TryGetValue(row, out var known) && known.Width == width + key * 1e-3f) return known.Height;
        float h = LayoutRow(g, null, row, 0, 0, width, child, tags);
        rowHeights[row] = (width + key * 1e-3f, h);
        return h;
    }

    /// <summary>Where a row's stripe sits: in the left padding, further in for a child row.</summary>
    private static float Indent(bool child) => child ? 26 : 10;

    private static void PaintRow(Graphics g, ReviewRow row, float x, float y, float width, float h, bool focused, bool hover, bool child, bool open,
        List<(string, Color, Color)> tags)
    {
        if (focused) Fill(g, Focused, new RectangleF(x, y, width, h), 0);
        else if (hover) Fill(g, Hover, new RectangleF(x, y, width, h), 0);
        float stripe = x + Indent(child);
        // The twisty left of the stripe, then the stripe, then the row's text.
        if (row.Children.Count > 0) Draw(g, open ? "▾" : "▸", Small, Muted, stripe - 9, y + 5);
        Fill(g, ColorOf(row.Status), new RectangleF(stripe, y + 5, 4, h - 10), 2);
        LayoutRow(g, g, row, x, y, width, child, tags);
    }

    /// <summary>Where a row's text starts, past its status stripe.</summary>
    private const float RowText = 22;

    /// <summary>A row's name, description (two lines at most), tags and layer. Draws when <paramref name="draw"/> is given; returns the height.</summary>
    private static float LayoutRow(Graphics measure, Graphics? draw, ReviewRow row, float x, float y, float width, bool child,
        List<(string, Color, Color)> tags)
    {
        string where = row.Layer;
        float layer = Math.Min(Width(measure, where, Tiny), width * 0.3f);
        float left = x + RowText + (child ? 16 : 0);
        float content = width - (left - x) - layer - 18;
        float top = y;
        y += 5;
        if (draw is not null)
        {
            Clip(draw, row.Name, Name, Ink, left, y, content);
            Clip(draw, where, Tiny, Muted, x + width - 10 - layer, y + 2, layer);
        }
        y += 15;
        y = Wrapped(draw ?? measure, row.Description, DescFont, Desc, left, y, content, maxLines: 2, draw: draw is not null);
        if (tags.Count > 0) y = Tags(measure, draw, tags, left, y + 3, content);
        return y + 6 - top;
    }

    private static float Tags(Graphics measure, Graphics? draw, List<(string Text, Color Back, Color Ink)> tags, float x, float y, float width)
    {
        float fx = x, h = 14;
        foreach (var (text, back, ink) in tags)
        {
            float fw = Math.Min(Width(measure, text, Tiny) + 8, width);
            if (fx > x && fx + fw > x + width) { fx = x; y += h + 3; }
            if (draw is not null)
            {
                Fill(draw, back, new RectangleF(fx, y, fw, h), 3);
                Clip(draw, text, Tiny, ink, fx + 4, y + 1, fw - 8);
            }
            fx += fw + 4;
        }
        return y + h;
    }

    private static readonly Font Mono = new("Consolas", 10.5f, FontStyle.Regular, GraphicsUnit.Pixel);

    /// <summary>
    /// The focused row's card: from → to, the notes' changed lines, why it is flagged, how it was matched, and its buttons:
    /// Zoom (Z), Isolate or Exit isolate (Esc) with a preview, and Select in Rhino.
    /// </summary>
    private static Item Card(Graphics g, View c, ReviewRow row, float width, bool child, ref float y)
    {
        var review = c.Review!;
        var card = review.Card(row);
        float left = RowText - 12 + (child ? 16 : 0), cardWidth = width - left - 10, inner = cardWidth - 16;
        float top = y;
        var hits = new List<Hit>();
        bool canSelect = c.CanSelect;
        string? status = c.Status;
        // The button acts on the isolation (on the focused row), whether or not it can draw now.
        bool isolated = c.State.Isolating && ReferenceEquals(row, c.State.Focused);
        var buttons = new List<(string Text, Part Part, bool Enabled)> { ("Zoom (Z)", Part.Zoom, true) };
        // A row with nothing to draw can't be isolated (a document change, or everything hidden by the chips).
        if (c.Preview && (isolated || c.State.IsDrawn(row))) buttons.Add((isolated ? "Exit isolate (Esc)" : "Isolate", Part.Isolate, true));
        buttons.Add(("Select in Rhino", Part.Select, canSelect));

        // Measures and draws with the Graphics of the paint that calls it (m), never the one the layout was first built
        // with: the cached item outlives that paint, and its Graphics is disposed after it.
        float Layout(Graphics m, Graphics? d, float x0, float y0)
        {
            float cy = y0 + 6, px = x0 + left + 8, key = Math.Min(92, inner * 0.3f), vx = px + key, vw = inner - key;
            foreach (var change in card.Changed)
            {
                float a = Wrapped(m, change.Property, Small, Muted, px, cy, key - 6, draw: d is not null);
                float b = Value(m, d, change, vx, cy, vw);
                cy = Math.Max(a, b) + 2;
            }
            foreach (var line in card.Diff)
            {
                if (d is not null) Clip(d, line.ToString(), Mono, line.Kind < 0 ? From : line.Kind > 0 ? To : Muted, px, cy, inner);
                cy += 13;
            }
            foreach (var why in card.Why.Take(3))
                cy = Wrapped(m, why, Tiny, Look, px, cy + 1, inner, maxLines: 2, draw: d is not null);
            cy = Wrapped(m, "Matched by " + card.Badge + " · " + card.Meta, Tiny, Muted, px, cy + 3, inner, maxLines: 2, draw: d is not null);
            if (status is not null) cy = Wrapped(m, status, Tiny, Look, px, cy + 2, inner, maxLines: 3, draw: d is not null);
            cy += 5;
            float bx = px;
            foreach (var (text, part, enabled) in buttons)
            {
                float bw = Width(m, text, Small) + 14;
                if (bx > px && bx + bw > px + inner) { bx = px; cy += 21; }
                var rect = new RectangleF(bx, cy, bw, 17);
                if (d is not null) Button(d, rect, text, ButtonBorder, part == Part.Isolate && isolated ? Track : Color.White, enabled ? Ink : Unchanged, Small);
                else hits.Add(new Hit(part, rect, 0, row));
                bx += bw + 6;
            }
            return cy + 17 + 7 - y0;
        }

        float h = Layout(g, null, 0, top) + 4;
        // Hits were laid out at x = 0 in content coordinates, so they are already where the list expects them.
        y = top + h;
        return new Item
        {
            Top = top,
            Height = h,
            Hits = hits,
            Draw = (gg, x, yy, _) =>
            {
                var rect = new RectangleF(x + left, yy, cardWidth, h - 6);
                using (var path = Round(rect, 4)) using (var fill = new SolidBrush(CardBack)) using (var pen = new Pen(CardBorder, 1)) { gg.FillPath(fill, path); gg.DrawPath(pen, path); }
                Layout(gg, gg, x, yy);
            },
        };
    }

    /// <summary>A card line's value: from (struck through) → to, on one line when it fits, else wrapped; or the described change.</summary>
    private static float Value(Graphics measure, Graphics? d, CardChange c, float x, float y, float width)
    {
        if (c.Text is { } text) return Wrapped(d ?? measure, text, DescFont, Ink, x, y, width, maxLines: 3, draw: d is not null);
        string from = c.From ?? "none", to = c.To ?? "none";
        float arrow = Width(measure, " → ", DescFont), fw = Width(measure, from, Strike), tw = Width(measure, to, DescFont);
        if (fw + arrow + tw <= width)
        {
            if (d is not null)
            {
                Draw(d, from, Strike, c.From is null ? Muted : From, x, y);
                Draw(d, " → ", DescFont, Muted, x + fw, y);
                Draw(d, to, DescFont, c.To is null ? Muted : To, x + fw + arrow, y);
            }
            return y + 14;
        }
        y = Wrapped(d ?? measure, from, Strike, c.From is null ? Muted : From, x, y, width, maxLines: 2, draw: d is not null);
        if (d is not null) Draw(d, "→", DescFont, Muted, x, y);
        return Wrapped(d ?? measure, to, DescFont, c.To is null ? Muted : To, x + arrow, y, width - arrow, maxLines: 2, draw: d is not null);
    }

    private static List<Item> UnchangedItems(Graphics g, Review? review, float width)
    {
        var items = new List<Item>();
        if (review is null) return items;
        float y = 2;
        bool tally = review.TallyResult is not null;
        string heading = tally ? "ACCOUNTED BY PART" : "UNCHANGED BY LAYER", word = tally ? "accounted" : "identical";
        items.Add(new Item { Top = y, Height = 20, Draw = (gg, x, yy, _) => Draw(gg, heading, Caps, Muted, x + 10, yy + 6) });
        y += 20;
        string summary = review.UnchangedSummary;
        float sh = Wrapped(g, summary, Small, Muted, 0, 0, width - 20, maxLines: 4, draw: false);
        float stop = y;
        items.Add(new Item { Top = stop, Height = sh + 4, Draw = (gg, x, yy, _) => Wrapped(gg, summary, Small, Muted, x + 10, yy, width - 20, maxLines: 4) });
        y += sh + 6;
        foreach (var layer in review.Unchanged)
        {
            string count = layer.Identical == layer.Objects ? $"{Describe.Count(layer.Identical)} {word}" : $"{Describe.Count(layer.Identical)} of {Describe.Count(layer.Objects)} {word}";
            string? through = layer.ThroughTables > 0 ? $"{Describe.Count(layer.ThroughTables)} look different only through a layer, block, material or linetype they use" : null;
            float h = 5 + 15 + 13 + (through is null ? 0 : 13) + 4;
            float top = y;
            items.Add(new Item
            {
                Top = top,
                Height = h,
                Draw = (gg, x, yy, _) =>
                {
                    Fill(gg, Unchanged, new RectangleF(x + 12, yy + 5, 4, h - 10), 2);
                    float cw = Width(gg, count, Tiny);
                    Clip(gg, layer.Path, TabOn, Ink, x + 24, yy + 4, width - 24 - cw - 20);
                    Draw(gg, count, Tiny, Muted, x + width - 10 - cw, yy + 6);
                    Clip(gg, layer.Names, Tiny, Muted, x + 24, yy + 20, width - 34);
                    if (through is not null) Clip(gg, through, Tiny, Event, x + 24, yy + 33, width - 34);
                },
            });
            y += h;
        }
        if (review.Unchanged.Count == 0)
            items.Add(Message(g, tally ? "No part." : "No object came through identical.", width, ref y));
        return items;
    }

    private static Color ToneColor(VerdictTone t) => t switch
    {
        VerdictTone.Pass => Added,
        VerdictTone.Fail => Removed,
        VerdictTone.Stale => Look,
        _ => Unchanged,
    };

    // ---- Drawing helpers, all in canvas units. ----

    private static float Width(Graphics g, string s, Font f) => s.Length == 0 ? 0 : g.MeasureString(s, f, PointF.Empty, Typo).Width;

    private static void Draw(Graphics g, string s, Font f, Color c, float x, float y)
    {
        using var brush = new SolidBrush(c);
        g.DrawString(s, f, brush, x, y, Typo);
    }

    /// <summary>One line, cut with an ellipsis to <paramref name="width"/>.</summary>
    private static void Clip(Graphics g, string s, Font f, Color c, float x, float y, float width)
    {
        if (width <= 4 || s.Length == 0) return;
        Draw(g, Fit(g, s, f, width), f, c, x, y);
    }

    /// <summary>One line ending at <paramref name="right"/>, cut at its start side with an ellipsis to fit.</summary>
    private static void ClipRight(Graphics g, string s, Font f, Color c, float right, float y, float width)
    {
        if (width <= 4) return;
        s = Fit(g, s, f, width);
        Draw(g, s, f, c, right - Width(g, s, f), y);
    }

    private static string Fit(Graphics g, string s, Font f, float width)
    {
        if (Width(g, s, f) <= width) return s;
        int lo = 0, hi = s.Length;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) / 2;
            if (Width(g, s[..mid].TrimEnd() + "…", f) <= width) lo = mid; else hi = mid - 1;
        }
        return lo == 0 ? "…" : s[..lo].TrimEnd() + "…";
    }

    /// <summary>Word-wrapped text, cut with an ellipsis after <paramref name="maxLines"/>; returns the y below it.</summary>
    private static float Wrapped(Graphics g, string s, Font f, Color c, float x, float y, float width, int maxLines = int.MaxValue, bool draw = true)
    {
        width = Math.Max(width, 20);
        var lines = new List<string>();
        string line = "";
        foreach (var word in s.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            string next = line.Length == 0 ? word : line + " " + word;
            if (line.Length > 0 && Width(g, next, f) > width)
            {
                lines.Add(line);
                line = word;
            }
            else line = next;
        }
        if (line.Length > 0) lines.Add(line);
        if (lines.Count > maxLines)
        {
            lines = lines.Take(maxLines).ToList();
            lines[^1] = Fit(g, lines[^1] + " …", f, width);
            if (!lines[^1].EndsWith('…')) lines[^1] = lines[^1].TrimEnd(' ', '…') + "…";
        }
        float lh = (float)Math.Ceiling(f.GetHeight(g) * 1.02);
        foreach (var l in lines)
        {
            if (draw) Draw(g, Fit(g, l, f, width), f, c, x, y);
            y += lh;
        }
        return y;
    }

    private static GraphicsPath Round(RectangleF r, float radius)
    {
        var path = new GraphicsPath();
        float d = Math.Min(2 * radius, Math.Min(r.Width, r.Height));
        if (d <= 0.5f)
        {
            path.AddRectangle(r);
            return path;
        }
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    private static void Fill(Graphics g, Color c, RectangleF r, float radius)
    {
        using var brush = new SolidBrush(c);
        if (radius <= 0) g.FillRectangle(brush, r);
        else using (var path = Round(r, radius)) g.FillPath(brush, path);
    }

    private static void Rule(Graphics g, float x0, float x1, float y)
    {
        using var pen = new Pen(Line, 1);
        g.DrawLine(pen, x0, y, x1, y);
    }

    /// <summary>A rounded badge with white bold text; returns its width.</summary>
    private static float Badge(Graphics g, string text, Color fill, float x, float y)
    {
        float w = Width(g, text, BadgeFont) + 14;
        Fill(g, fill, new RectangleF(x, y, w, 15), 7.5f);
        Draw(g, text, BadgeFont, Color.White, x + 7, y + 1.5f);
        return w;
    }

    private static void Chip(Graphics g, RectangleF r, Color dot, string text, string count, bool off, bool dashed = false, bool on = false)
    {
        int alpha = off ? 110 : 255;
        using (var path = Round(r, r.Height / 2))
        using (var fill = new SolidBrush(on ? Track : off ? Color.FromArgb(alpha, Color.White) : Color.White))
        using (var pen = new Pen(on ? Slate : Color.FromArgb(alpha, dashed ? Unchanged : Line), 1))
        {
            if (dashed) pen.DashPattern = [3, 2];
            g.FillPath(fill, path);
            g.DrawPath(pen, path);
        }
        Fill(g, Color.FromArgb(alpha, dot), new RectangleF(r.X + 7, r.Y + 5, 8, 8), 4);
        Draw(g, text, Small, Color.FromArgb(alpha, Ink), r.X + 19, r.Y + 3);
        Draw(g, count, Caps, Color.FromArgb(alpha, Ink), r.X + 19 + Width(g, text, Small) + 4, r.Y + 3.5f);
        if (off)
        {
            // Off: struck through as well as faded, so it reads at a glance.
            using var pen = new Pen(Color.FromArgb(150, Muted), 1);
            g.DrawLine(pen, r.X + 6, r.Y + r.Height / 2, r.Right - 6, r.Y + r.Height / 2);
        }
    }

    private static void Button(Graphics g, RectangleF r, string text, Color border, Color back, Color ink, Font font)
    {
        using (var path = Round(r, 3)) using (var fill = new SolidBrush(back)) using (var pen = new Pen(border, 1)) { g.FillPath(fill, path); g.DrawPath(pen, path); }
        float tw = Width(g, text, font);
        Draw(g, text, font, ink, r.X + (r.Width - tw) / 2, r.Y + (r.Height - font.GetHeight(g)) / 2);
    }

    /// <summary>The resize grip: three diagonal strokes in the body's bottom-right corner.</summary>
    private void Grip(Graphics g, RectangleF body)
    {
        var r = new RectangleF(body.Right - 14, body.Bottom - 14, 13, 13);
        using var pen = new Pen(Rgb(0x8b, 0x8b, 0x8b), 1.2f);
        for (int i = 0; i < 3; i++)
        {
            float o = 3 + i * 3.5f;
            g.DrawLine(pen, r.Right - o, r.Bottom - 1, r.Right - 1, r.Bottom - o);
        }
        Hits.Add(new Hit(Part.Grip, RectangleF.Inflate(r, 3, 3), 0));
    }
}
