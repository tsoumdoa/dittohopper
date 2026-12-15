using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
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

    public enum Part { None, Chip, Tab, Row, Zoom, Select, Prev, Next, Thumb, Track, Grip, Verdict, Message, File, Write, Open, Back, CleanUp, Section, Grouping, Twisty, Isolate, Unchanged, LayerRow, ClearLayer, LiveToggle, CancelRun }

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

        /// <summary>True when A is ready, B is unconnected, and live open-doc comparison is not enabled yet.</summary>
        public bool NeedsB { get; init; }

        /// <summary>True when comparing an unconnected B against the open Rhino document live.</summary>
        public bool CompareWithOpenDoc { get; init; }

        /// <summary>Non-null while an async background diff is running (e.g. "Reading A.3dm…").</summary>
        public string? Progress { get; init; }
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

    // Row heights by width: measuring wrapped text is the slow part. Structure layout is built per StructureRevision and
    // keeps only lightweight entries + a Fenwick height index; off-screen rows use fast estimates and only visible rows
    // are measured and painted. Plain float/string caches are keyed by DPI and never retain a Graphics handle.
    private readonly Dictionary<ReviewRow, (float Width, int TagCount, bool Child, float DpiX, float DpiY, float Height)> rowHeights = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<float> measuredWidths = [];
    private Review? measured;
    private (Review? Review, ReviewTab Tab, int StructureRevision) structureKey = (null, ReviewTab.Changes, -1);
    private float layoutWidth;
    private (float DpiX, float DpiY) layoutDpi;
    private ReviewRow? lastIsolatedRow;
    private List<ListEntry> entries = [];
    private Dictionary<ReviewRow, int>? rowToEntry;
    private readonly HeightIndex heightIndex = new();
    private MeasureCache? measureCache;
    private (Review? Review, float Width, ReviewRow? Row, int StructureRevision, bool Isolating, bool Preview, bool CanSelect, string? Status, float DpiX, float DpiY) cardKey;
    private CardLayout? cachedCard;

    private readonly record struct PanelCacheKey(
        Review? Review, int Revision, Verdict Verdict, Frame Frame, string Title, string Source,
        bool CanSelect, string? Status, ReviewRow? Isolated, bool Preview, bool Compact,
        string? SummaryCounts, bool NeedsB, bool CompareWithOpenDoc, string? Progress,
        float Width, float Height, float Scroll, ReviewRow? Hover,
        float Zoom, float DpiX, float DpiY);

    private Bitmap? panelCache;
    private PanelCacheKey panelCacheKey, lastDirectKey;
    private bool hasPanelCache, hasLastDirectKey;
    private PointF cachedOrigin;
    private float cachedClampedScroll, cachedContentHeight;
    private RectangleF cachedListArea, cachedTrackArea, cachedThumbArea, cachedFocusExtent;
    private readonly List<Hit> cachedHits = [];

    private void ReleaseBitmapCache()
    {
        panelCache?.Dispose();
        panelCache = null;
        panelCacheKey = default;
        lastDirectKey = default;
        hasPanelCache = false;
        hasLastDirectKey = false;
        cachedHits.Clear();
    }

    /// <summary>Releases any cached offscreen panel bitmap and review layout caches.</summary>
    public void ReleaseCache()
    {
        ReleaseBitmapCache();
        InvalidateReviewCaches(null);
        Hits.Clear();
    }

    private void InvalidateReviewCaches(Review? review)
    {
        if (ReferenceEquals(measured, review)) return;
        measured = review;
        rowHeights.Clear();
        measuredWidths.Clear();
        cachedCard = null;
        cardKey = default;
        if (structureKey.Review is not null && !ReferenceEquals(structureKey.Review, review))
        {
            structureKey = (null, ReviewTab.Changes, -1);
            entries.Clear();
            rowToEntry = null;
            lastIsolatedRow = null;
            heightIndex.Build([]);
        }
    }

    /// <summary>
    /// Paints the panel into <paramref name="body"/> (canvas units). <paramref name="scroll"/> is the list's scroll offset,
    /// clamped here; <paramref name="hover"/> the row under the mouse. <paramref name="zoom"/> is the canvas zoom.
    /// </summary>
    public void Paint(Graphics g, RectangleF body, View c, ref float scroll, ReviewRow? hover, float zoom)
    {
        Hits.Clear();
        PaintedRevision = c.Revision;
        Summary = zoom < DetailZoom || c.Compact;

        const float CachePad = 4f;
        bool eligible = !Summary && c.Files is null && zoom > 0f && TryGetAxisAlignedScale(g, zoom);
        int pxW = 0, pxH = 0;
        if (eligible)
        {
            pxW = (int)Math.Ceiling((body.Width + 2 * CachePad) * zoom);
            pxH = (int)Math.Ceiling((body.Height + 2 * CachePad) * zoom);
            if (pxW <= 0 || pxH <= 0 || (long)pxW * pxH > 2_000_000) eligible = false;
        }

        if (!eligible)
        {
            if (hasPanelCache || hasLastDirectKey) ReleaseBitmapCache();
            PaintDirect(g, body, c, ref scroll, hover, zoom);
            return;
        }

        var key = new PanelCacheKey(
            c.Review, c.Revision, c.Verdict, c.Frame, c.Title, c.Source,
            c.CanSelect, c.Status, c.Isolated, c.Preview, c.Compact,
            c.SummaryCounts, c.NeedsB, c.CompareWithOpenDoc, c.Progress,
            body.Width, body.Height, scroll, hover, zoom, g.DpiX, g.DpiY);

        if (hasPanelCache && panelCache is not null && panelCacheKey == key)
        {
            BlitCache(g, body, CachePad, zoom, ref scroll);
            return;
        }

        if (hasLastDirectKey && lastDirectKey == key)
        {
            panelCache?.Dispose();
            panelCache = null;
            panelCacheKey = default;
            hasPanelCache = false;
            var bmp = new Bitmap(pxW, pxH, PixelFormat.Format32bppPArgb);
            try
            {
                bmp.SetResolution(g.DpiX, g.DpiY);
                float rawScroll = scroll;
                using (var bg = Graphics.FromImage(bmp))
                {
                    bg.Clear(Color.Transparent);
                    bg.ScaleTransform(zoom, zoom);
                    bg.TranslateTransform(CachePad - body.X, CachePad - body.Y);
                    PaintDirect(bg, body, c, ref scroll, hover, zoom);
                }
                panelCache = bmp;
                bmp = null;
                cachedHits.Clear();
                cachedHits.AddRange(Hits);
                cachedOrigin = body.Location;
                cachedClampedScroll = scroll;
                cachedListArea = ListArea;
                cachedTrackArea = TrackArea;
                cachedThumbArea = ThumbArea;
                cachedFocusExtent = FocusExtent;
                cachedContentHeight = ContentHeight;
                panelCacheKey = rawScroll == scroll ? key : key with { Scroll = scroll };
                hasPanelCache = true;
                Blit(g, panelCache, body, CachePad, zoom);
                return;
            }
            finally { bmp?.Dispose(); }
        }

        if (hasPanelCache)
        {
            panelCache?.Dispose();
            panelCache = null;
            panelCacheKey = default;
            hasPanelCache = false;
            cachedHits.Clear();
        }
        lastDirectKey = default;
        hasLastDirectKey = false;
        PaintDirect(g, body, c, ref scroll, hover, zoom);
        lastDirectKey = key with { Scroll = scroll };
        hasLastDirectKey = true;
    }

    private static bool TryGetAxisAlignedScale(Graphics g, float expectedZoom)
    {
        using var m = g.Transform;
        var e = m.Elements;
        return Math.Abs(e[1]) < 1e-4f && Math.Abs(e[2]) < 1e-4f
            && e[0] > 0f && e[3] > 0f
            && Math.Abs(e[0] - e[3]) < 1e-4f
            && Math.Abs(e[0] - expectedZoom) < 1e-3f;
    }

    private static RectangleF OffsetRect(RectangleF r, float dx, float dy) =>
        r.IsEmpty ? RectangleF.Empty : new RectangleF(r.X + dx, r.Y + dy, r.Width, r.Height);

    private static void Blit(Graphics g, Bitmap bmp, RectangleF body, float pad, float zoom)
    {
        var state = g.Save();
        try
        {
            g.InterpolationMode = InterpolationMode.Bilinear;
            g.DrawImage(bmp,
                new RectangleF(body.X - pad, body.Y - pad, bmp.Width / zoom, bmp.Height / zoom),
                new RectangleF(0, 0, bmp.Width, bmp.Height),
                GraphicsUnit.Pixel);
        }
        finally { g.Restore(state); }
    }

    private void BlitCache(Graphics g, RectangleF body, float pad, float zoom, ref float scroll)
    {
        Blit(g, panelCache!, body, pad, zoom);
        float dx = body.X - cachedOrigin.X;
        float dy = body.Y - cachedOrigin.Y;
        if (dx == 0f && dy == 0f)
        {
            Hits.AddRange(cachedHits);
            ListArea = cachedListArea;
            TrackArea = cachedTrackArea;
            ThumbArea = cachedThumbArea;
        }
        else
        {
            Hits.EnsureCapacity(cachedHits.Count);
            for (int i = 0; i < cachedHits.Count; i++)
            {
                var h = cachedHits[i];
                var r = h.Rect;
                r.Offset(dx, dy);
                Hits.Add(h with { Rect = r });
            }
            ListArea = OffsetRect(cachedListArea, dx, dy);
            TrackArea = OffsetRect(cachedTrackArea, dx, dy);
            ThumbArea = OffsetRect(cachedThumbArea, dx, dy);
        }
        ContentHeight = cachedContentHeight;
        FocusExtent = cachedFocusExtent;
        scroll = cachedClampedScroll;
    }

    private void PaintDirect(Graphics g, RectangleF body, View c, ref float scroll, ReviewRow? hover, float zoom)
    {
        InvalidateReviewCaches(c.Review);
        var state = g.Save();
        using var res = new PaintResources();
        try
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            // Unhinted text measures the same at every zoom, so the layout and the hit regions don't shift.
            g.TextRenderingHint = TextRenderingHint.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            var frame = c.Frame;
            // A faint shadow, so the card sits on the canvas without a frame around it.
            using (var shadow = Round(new RectangleF(body.X + 0.5f, body.Y + 2, body.Width, body.Height), 6))
                g.FillPath(res.Brush(Color.FromArgb(28, 0, 0, 0)), shadow);
            using (var path = Round(body, 6)) g.FillPath(res.Brush(Paper), path);
            var inner = g.Save();
            using (var clip = Round(body, 6)) g.SetClip(clip, CombineMode.Intersect);
            Summary = zoom < DetailZoom || c.Compact;
            if (Summary) PaintSummary(g, body, c, res);
            else if (c.Files is { Expanded: null } files) PaintFiles(g, body, c, files, ref scroll, res);
            else PaintFull(g, body, c, ref scroll, hover, res);
            if (frame.Faded) g.FillRectangle(res.Brush(Color.FromArgb(150, Paper)), body);
            g.Restore(inner);
            // The border last, over everything: thin and neutral, or the state's colour.
            float bw = Math.Max(1, frame.Width);
            using (var path = Round(RectangleF.Inflate(body, -bw / 2 + 0.5f, -bw / 2 + 0.5f), 6))
                g.DrawPath(res.Pen(frame.Border.IsEmpty ? Edge : frame.Border, bw), path);
        }
        finally { g.Restore(state); }
    }

    private void PaintSummary(Graphics g, RectangleF body, View c, PaintResources res)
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
        Fill(g, badgeColor, new RectangleF(x, y + 6 * k, 12 * k, 40 * k), 3 * k, res);
        // The verdict's tooltip (the gate's reasons) works on the summary too: Compact has no other place for them.
        Hits.Add(new Hit(Part.Verdict, new RectangleF(x, y - 2 * k, w, 54 * k), 0));
        Draw(g, badge, big, badgeColor, x + 24 * k, y - 2 * k, res);
        float bw = Width(g, badge, big);
        if (c.Review?.Gate is { } gate && v.Tone is VerdictTone.Pass or VerdictTone.Fail)
            Clip(g, gate.Layers, mid, Muted, x + 38 * k + bw, y + 14 * k, w - bw - 38 * k, res);
        y += 62 * k;
        string counts = c.SummaryCounts ?? (c.Review is not null ? list.Counts : "Connect a model to A");
        Clip(g, counts, mid, c.Review is not null || c.SummaryCounts is not null ? Ink : Muted, x, y, w, res);
        if (!c.Compact) Grip(g, body, res);
    }

    private void PaintFull(Graphics g, RectangleF body, View c, ref float scroll, ReviewRow? hover, PaintResources res)
    {
        var review = c.Review;
        var list = c.State;
        float x = body.X, w = body.Width, right = body.Right;
        float y = body.Y + 8;
        var mc = GetMeasureCache(g);

        // Header: the mark, the title and where A and B came from; Write Model's expanded file has a way back to its list.
        y = Header(g, c, x, right, y, res, mc);

        // The verdict: the badge, the gate and its first reason (or why the diff is stale), and how many need a look.
        var v = c.Verdict;
        float noteWidth = v.Note.Length == 0 ? 0 : Width(g, v.Note, Small, mc);
        float bwidth = Badge(g, v.Badge, ToneColor(v.Tone), x + 10, y, res, mc);
        Hits.Add(new Hit(Part.Verdict, new RectangleF(x + 10, y - 2, w - 20, 18), 0));
        Clip(g, v.Text, Text11, v.Tone == VerdictTone.Stale ? Look : Ink, x + 18 + bwidth, y, right - 10 - noteWidth - (noteWidth > 0 ? 12 : 0) - (x + 18 + bwidth), res, mc);
        if (noteWidth > 0) Draw(g, v.Note, Small, Look, right - 10 - noteWidth, y + 1, res);
        y += 21;

        // The summary sentence (or waiting/progress state).
        if (c.Progress is { } progress)
        {
            const string cancelText = "Cancel";
            float cw = Width(g, cancelText, Small, mc) + 14;
            var strip = new RectangleF(x + 10, y, w - 20, 24);
            Fill(g, Band, strip, 4, res);
            Clip(g, progress, Text11, Ink, strip.X + 8, strip.Y + 5, strip.Width - cw - 20, res, mc);
            var cancelRect = new RectangleF(strip.Right - cw - 4, strip.Y + 3, cw, 18);
            Button(g, cancelRect, cancelText, Line, Color.White, Ink, Small, res, mc);
            Hits.Add(new Hit(Part.CancelRun, cancelRect, 0));
            y += 30;
        }
        else if (review is not null)
            y = Wrapped(g, review.Sentence, Text11, Body, x + 10, y, w - 20, maxLines: 2, res: res, mc: mc) + 6;
        else if (c.NeedsB)
        {
            y = Wrapped(g, "A is ready. Connect a Model or .3dm path to B, or compare with the open Rhino document.", Text11, Body, x + 10, y, w - 20, maxLines: 2, res: res, mc: mc) + 6;
            const string liveText = "Compare with open doc";
            var btn = new RectangleF(x + 10, y, Width(g, liveText, TabOn, mc) + 18, 22);
            using (var path = Round(btn, 4))
            {
                g.FillPath(res.Brush(Ink), path);
                g.DrawPath(res.Pen(Ink, 1), path);
            }
            Draw(g, liveText, TabOn, Color.White, btn.X + 9, btn.Y + 4, res);
            Hits.Add(new Hit(Part.LiveToggle, btn, 0));
            y += 28;
        }
        else
            y = Wrapped(g, "Connect a Model or a .3dm path to A and B (or enable Compare with open doc).", Text11, Muted, x + 10, y, w - 20, res: res, mc: mc) + 6;
        if (c.Frame.Message is { } message)
        {
            var strip = new RectangleF(x, y, w, 18);
            Fill(g, c.Frame.Error ? ErrorBack : WarnBack, strip, 0, res);
            Clip(g, (c.Frame.Error ? "Error: " : "Warning: ") + message, Small, c.Frame.Error ? ErrorInk : WarnInk, x + 10, y + 3, w - 20, res, mc);
            Hits.Add(new Hit(Part.Message, strip, 0));
            y += 18;
        }
        Rule(g, x, right, y, res);

        // Filter chips.
        y += 7;
        float cx = x + 10;
        float chipH = 18;
        var filters = review?.Filters ?? Review.DiffFilters;
        for (int fi = 0; fi < filters.Count; fi++)
        {
            var f = filters[fi];
            // A tally's chips count objects, as its verdict and footer do; a diff's count rows.
            string text = Label(f), count = Describe.Count(review is null ? 0 : review.TallyResult is { } t ? TallyCount(t, f) : list.Count(f));
            float textW = Width(g, text, Small, mc), countW = Width(g, count, Caps, mc);
            float cw = 6 + 8 + 5 + textW + 4 + countW + 8;
            if (cx > x + 10 && cx + cw > right - 10) { cx = x + 10; y += chipH + 5; }
            var rect = new RectangleF(cx, y, cw, chipH);
            Chip(g, rect, ColorOf(f), text, textW, count, off: list.IsHidden(f), res: res);
            Hits.Add(new Hit(Part.Chip, rect, (int)f));
            cx += cw + 5;
        }
        {
            // The dashed chip: with a preview, a toggle that draws the unchanged objects as slate context (off by default).
            bool toggle = c.Preview && review is { TallyResult: null };
            string text = (review?.UnchangedLabel ?? "Unchanged") + (toggle ? list.ShowUnchanged ? " · shown" : " · hidden" : "");
            string count = Describe.Count(review?.UnchangedCount ?? 0);
            float textW = Width(g, text, Small, mc), countW = Width(g, count, Caps, mc);
            float cw = 6 + 8 + 5 + textW + 4 + countW + 8;
            if (cx > x + 10 && cx + cw > right - 10) { cx = x + 10; y += chipH + 5; }
            var rect = new RectangleF(cx, y, cw, chipH);
            Chip(g, rect, Slate, text, textW, count, off: false, dashed: !(toggle && list.ShowUnchanged), on: toggle && list.ShowUnchanged, res: res);
            if (toggle) Hits.Add(new Hit(Part.Unchanged, rect, 0));
        }
        y += chipH + 7;
        Rule(g, x, right, y, res);

        // Tabs.
        float tx = x + 8;
        bool hasLayersTab = review is null || review.TallyResult is null;
        ReadOnlySpan<ReviewTab> tabs = hasLayersTab
            ? [ReviewTab.Changes, ReviewTab.Layers, ReviewTab.Unchanged]
            : [ReviewTab.Changes, ReviewTab.Unchanged];
        for (int ti = 0; ti < tabs.Length; ti++)
        {
            var tab = tabs[ti];
            string text = tab switch
            {
                ReviewTab.Changes => review?.TallyResult is null ? "Changes" : "Rows",
                ReviewTab.Layers => "Layers",
                _ => review?.UnchangedLabel ?? "Unchanged",
            };
            int n = tab switch
            {
                ReviewTab.Changes => review is null ? 0 : list.Total,
                ReviewTab.Layers => review is null ? 0 : review.Layers.Count(l => l.Touched) is int touched and > 0 ? touched : review.Layers.Count,
                _ => review?.UnchangedCount ?? 0,
            };
            bool on = list.Tab == tab;
            var font = on ? TabOn : Text11;
            string count = Describe.Count(n);
            float textW = Width(g, text, font, mc), countW = Width(g, count, Tiny, mc);
            float tw = 8 + textW + 5 + countW + 10 + 8;
            var rect = new RectangleF(tx, y, tw, 24);
            Draw(g, text, font, on ? Ink : Muted, tx + 8, y + 5, res);
            var pill = new RectangleF(tx + 8 + textW + 5, y + 7, countW + 10, 13);
            Fill(g, Soft, pill, 6, res);
            Draw(g, count, Tiny, Muted, pill.X + 5, pill.Y + 0.5f, res);
            if (on) Fill(g, Ink, new RectangleF(tx + 2, y + 22, tw - 4, 2), 0, res);
            Hits.Add(new Hit(Part.Tab, rect, (int)tab));
            tx += tw + 2;
        }
        y += 24;
        Rule(g, x, right, y, res);

        if (list.LayerFilter is { } activeLayer && review is not null)
        {
            var bar = new RectangleF(x, y + 1, w, 22);
            Fill(g, Band, bar, 0, res);
            const string clearLabel = "× All layers";
            float clearW = Width(g, clearLabel, Tiny, mc) + 12;
            var clearRect = new RectangleF(right - 10 - clearW, y + 4, clearW, 16);
            Button(g, clearRect, clearLabel, Line, Color.White, Ink, Tiny, res, mc);
            Hits.Add(new Hit(Part.ClearLayer, clearRect, 0));
            Clip(g, "Layer: " + activeLayer, Small, Ink, x + 10, y + 5, clearRect.X - 8 - (x + 10), res, mc);
            y += 23;
            Rule(g, x, right, y, res);
        }

        // Footer: the counts and ▲ ▼; Write Model's Write bar above it.
        float footer = body.Bottom - 26;
        Rule(g, x, right, footer, res);
        PaintFooter(g, x, right, footer, review is null ? null : list, res, mc);
        if (c.Files is { } files)
        {
            footer -= BarHeight;
            Rule(g, x, right, footer, res);
            PaintBar(g, files.Bar, x, right, footer, res: res, mc: mc);
        }

        // The list, scrolled and clipped.
        var area = new RectangleF(x, y + 1, w, footer - y - 1);
        ListArea = area;
        float listWidth = area.Width - 10;
        var sKey = (review, list.Tab, list.StructureRevision);
        bool dpiChanged = layoutDpi.DpiX != mc.DpiX || layoutDpi.DpiY != mc.DpiY;
        if (dpiChanged) measuredWidths.Clear();
        if (structureKey != sKey)
        {
            BuildEntries(g, c, listWidth, mc);
            structureKey = sKey;
            layoutWidth = listWidth;
            layoutDpi = (mc.DpiX, mc.DpiY);
            lastIsolatedRow = c.Isolated;
        }
        else if (layoutWidth != listWidth || dpiChanged)
        {
            RefreshEntryHeights(g, c, listWidth, mc, dpiChanged);
            layoutWidth = listWidth;
            layoutDpi = (mc.DpiX, mc.DpiY);
            lastIsolatedRow = c.Isolated;
        }
        else if (list.Tab == ReviewTab.Changes && !ReferenceEquals(lastIsolatedRow, c.Isolated))
        {
            UpdateIsolatedRowHeight(g, lastIsolatedRow, listWidth, isolated: false, mc);
            UpdateIsolatedRowHeight(g, c.Isolated, listWidth, isolated: true, mc);
            lastIsolatedRow = c.Isolated;
        }

        // The focused row's card (Changes tab only).
        int focusedEntryIndex = -1;
        CardLayout? card = null;
        float cardHeight = 0;
        if (list.Tab == ReviewTab.Changes && review is not null && list.Focused is { } focusedRow
            && FindEntryIndex(focusedRow) is int fiIdx and >= 0)
        {
            focusedEntryIndex = fiIdx;
            EnsureEntryMeasured(g, focusedEntryIndex, listWidth, ReferenceEquals(focusedRow, c.Isolated), mc);
            var cKey = (review, listWidth, focusedRow, list.StructureRevision, list.Isolating, c.Preview, c.CanSelect, c.Status, mc.DpiX, mc.DpiY);
            if (cachedCard is null || cardKey != cKey)
            {
                cachedCard = BuildCardLayout(g, c, focusedRow, listWidth, entries[focusedEntryIndex].Kind == EntryKind.ChildRow, mc);
                cardKey = cKey;
            }
            card = cachedCard;
            cardHeight = card.Height;
        }

        const float baseTop = 2f;
        float cardTop = 0f;
        ContentHeight = entries.Count == 0 ? 0 : baseTop + (float)heightIndex.Total + cardHeight + 8f;
        bool atBottom = MaxScroll > 0 && scroll >= MaxScroll;
        scroll = Math.Clamp(scroll, 0, MaxScroll);

        // Measure only the rows actually visible in the viewport before painting (up to 3 passes when clamping/anchoring shifts view).
        for (int pass = 0; pass < 3; pass++)
        {
            if (focusedEntryIndex >= 0)
                cardTop = baseTop + (float)heightIndex.TopOf(focusedEntryIndex) + entries[focusedEntryIndex].Height;
            bool changed = EnsureVisibleMeasured(g, c, listWidth, area.Height, ref scroll, focusedEntryIndex, ref cardTop, cardHeight, mc, out _);
            ContentHeight = entries.Count == 0 ? 0 : baseTop + (float)heightIndex.Total + cardHeight + 8f;
            if (atBottom && MaxScroll > 0) scroll = MaxScroll;
            float clamped = Math.Clamp(scroll, 0, MaxScroll);
            bool scrollClamped = clamped != scroll;
            scroll = clamped;
            if (!changed && !scrollClamped) break;
        }
        if (focusedEntryIndex >= 0)
        {
            float fTop = baseTop + (float)heightIndex.TopOf(focusedEntryIndex);
            cardTop = fTop + entries[focusedEntryIndex].Height;
            FocusExtent = new RectangleF(0, fTop, listWidth, entries[focusedEntryIndex].Height + cardHeight);
        }
        else FocusExtent = RectangleF.Empty;
        int first = FirstVisibleEntry(scroll, focusedEntryIndex, cardTop, cardHeight);

        // Paint only the visible entries (and the card if visible).
        var span = CollectionsMarshal.AsSpan(entries);
        var state = g.Save();
        g.SetClip(area, CombineMode.Intersect);
        float cardBottom = cardTop + cardHeight;
        bool cardVisible = card is not null && cardBottom >= scroll && cardTop - scroll <= area.Height;
        if (cardVisible && first > focusedEntryIndex)
            PaintCard(g, res, mc, card!, area.X, area.Y + cardTop - scroll, listWidth, span[focusedEntryIndex].Kind == EntryKind.ChildRow);
        for (int i = first; i < span.Length; i++)
        {
            float top = VisualTop(i, focusedEntryIndex, cardHeight);
            if (top - scroll > area.Height) break;
            PaintEntry(g, res, mc, in span[i], area.X, area.Y + top - scroll, listWidth, focusedEntryIndex == i, hover, c.Isolated, list);
            if (cardVisible && i == focusedEntryIndex)
                PaintCard(g, res, mc, card!, area.X, area.Y + cardTop - scroll, listWidth, span[focusedEntryIndex].Kind == EntryKind.ChildRow);
        }
        g.Restore(state);

        // Hits inside the list only where the list shows them, in the same Z-order.
        if (cardVisible && first > focusedEntryIndex)
            EmitCardHits(card!, area, cardTop, scroll);
        for (int i = first; i < span.Length; i++)
        {
            float top = VisualTop(i, focusedEntryIndex, cardHeight);
            if (top - scroll > area.Height) break;
            EmitEntryHits(in span[i], area, top, listWidth, scroll, mc);
            if (cardVisible && i == focusedEntryIndex)
                EmitCardHits(card!, area, cardTop, scroll);
        }

        PaintScrollbar(g, area, right, scroll, res);
        Grip(g, body, res);
    }

    // Drag the thumb or click the track to page, in either the review or the file list.
    private void PaintScrollbar(Graphics g, RectangleF area, float right, float scroll, PaintResources res)
    {
        if (MaxScroll > 0)
        {
            var track = new RectangleF(right - 9, area.Y + 4, 6, area.Height - 8);
            float h = Math.Max(24, track.Height * area.Height / ContentHeight);
            var thumb = new RectangleF(track.X, track.Y + (track.Height - h) * scroll / MaxScroll, track.Width, h);
            Fill(g, Track, track, 3, res);
            Fill(g, Thumb, thumb, 3, res);
            TrackArea = RectangleF.Inflate(track, 3, 0);
            ThumbArea = RectangleF.Inflate(thumb, 3, 0);
            Hits.Add(new Hit(Part.Track, TrackArea, 0));
            Hits.Add(new Hit(Part.Thumb, ThumbArea, 0));
        }
        else TrackArea = ThumbArea = RectangleF.Empty;
    }

    /// <summary>The logo, the title, "preview off", and the source on the right; with Write Model's expanded file, "‹ Files" first.</summary>
    private float Header(Graphics g, View c, float x, float right, float y, PaintResources res, MeasureCache? mc = null)
    {
        var mark = logo ??= Icons.Logo(64);
        g.DrawImage(mark, new RectangleF(x + 10, y, 16, 16));
        float tx = x + 32;
        if (c.Files is { Expanded: not null })
        {
            const string back = "‹ Files";
            var rect = new RectangleF(tx, y - 0.5f, Width(g, back, Small, mc) + 12, 17);
            Button(g, rect, back, Line, Color.White, Ink, Small, res, mc);
            Hits.Add(new Hit(Part.Back, RectangleF.Inflate(rect, 2, 2), 0));
            tx = rect.Right + 8;
        }
        Draw(g, c.Title, Title, Ink, tx, y, res);
        float titleRight = tx + Width(g, c.Title, Title, mc) + 12;
        if (c.Frame.PreviewOff)
        {
            Draw(g, "preview off", Tiny, Muted, titleRight - 4, y + 2.5f, res);
            titleRight += Width(g, "preview off", Tiny, mc) + 8;
        }
        if (c.Source.Length > 0) ClipRight(g, c.Source, Small, Muted, right - 10, y + 2, right - 10 - titleRight, res, mc);
        return y + 22;
    }

    /// <summary>The Write bar's height.</summary>
    private const float BarHeight = 30;

    /// <summary>The Write button (dark when it can act, grey when not), "Open panel…" in the file list, and the note beside them.</summary>
    private void PaintBar(Graphics g, WriteBar bar, float x, float right, float y, bool open = false, PaintResources? res = null, MeasureCache? mc = null)
    {
        float bx = x + 10, by = y + 6;
        var write = new RectangleF(bx, by, Width(g, bar.Button, TabOn, mc) + 18, 19);
        using (var path = Round(write, 4))
        {
            var fillColor = bar.Enabled ? Ink : Soft;
            if (res is not null) g.FillPath(res.Brush(fillColor), path);
            else { using var fill = new SolidBrush(fillColor); g.FillPath(fill, path); }
            var penColor = bar.Enabled ? Ink : Line;
            if (res is not null) g.DrawPath(res.Pen(penColor, 1), path);
            else { using var pen = new Pen(penColor, 1); g.DrawPath(pen, path); }
        }
        Draw(g, bar.Button, TabOn, bar.Enabled ? Color.White : Unchanged, write.X + 9, write.Y + 2.5f, res);
        Hits.Add(new Hit(Part.Write, write, 0));
        bx = write.Right + 6;
        if (open)
        {
            const string text = "Open panel…";
            var rect = new RectangleF(bx, by, Width(g, text, Small, mc) + 14, 19);
            Button(g, rect, text, Line, Color.White, Ink, Small, res, mc);
            Hits.Add(new Hit(Part.Open, rect, 0));
            bx = rect.Right + 8;
        }
        Clip(g, bar.Status ?? bar.Note, Tiny, bar.Status is null ? Muted : bar.Good ? To : Look, bx + 2, by + 4, right - 10 - bx, res, mc);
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
    private void PaintFiles(Graphics g, RectangleF body, View c, FileList files, ref float scroll, PaintResources res)
    {
        float x = body.X, w = body.Width, right = body.Right;
        float y = Header(g, c, x, right, body.Y + 8, res);
        var v = c.Verdict;
        float noteWidth = v.Note.Length == 0 ? 0 : Width(g, v.Note, Small);
        float bwidth = Badge(g, v.Badge, ToneColor(v.Tone), x + 10, y, res);
        Hits.Add(new Hit(Part.Verdict, new RectangleF(x + 10, y - 2, w - 20, 18), 0));
        Clip(g, v.Text, Text11, v.Tone == VerdictTone.Stale ? Look : Ink, x + 18 + bwidth, y, right - 10 - noteWidth - (noteWidth > 0 ? 12 : 0) - (x + 18 + bwidth), res);
        if (noteWidth > 0) Draw(g, v.Note, Small, Look, right - 10 - noteWidth, y + 1, res);
        y += 21;
        if (c.Frame.Message is { } message)
        {
            var strip = new RectangleF(x, y, w, 18);
            Fill(g, c.Frame.Error ? ErrorBack : WarnBack, strip, 0, res);
            Clip(g, (c.Frame.Error ? "Error: " : "Warning: ") + message, Small, c.Frame.Error ? ErrorInk : WarnInk, x + 10, y + 3, w - 20, res);
            Hits.Add(new Hit(Part.Message, strip, 0));
            y += 18;
        }
        Rule(g, x, right, y, res);

        float footer = body.Bottom - 26;
        Rule(g, x, right, footer, res);
        int toWrite = files.Rows.Count(r => r.Status is FileStatus.New or FileStatus.Changed or FileStatus.Quiet);
        Clip(g, files.Rows.Count == 0 ? "No files" : $"{Describe.Plural(files.Rows.Count, "file")} · {Describe.Count(toWrite)} to write",
            Small, Muted, x + 10, footer + 7, w - 40, res);
        float bar = footer - BarHeight;
        Rule(g, x, right, bar, res);
        PaintBar(g, files.Bar, x, right, bar, open: files.Rows.Any(r => r.Reviewable), res: res);

        // The rows, scrolled and clipped. Few enough to lay out on every paint.
        var area = new RectangleF(x, y + 1, w, bar - y - 1);
        ListArea = area;
        var rows = new List<(float Top, float Height, int Index)>();
        float cy = 4;
        float inner = w - 20 - 22;
        for (int i = 0; i < files.Rows.Count; i++)
        {
            var row = files.Rows[i];
            float h = FileRowHeight(g, row, inner, res);
            rows.Add((cy, h, i));
            cy += h;
        }
        if (files.Rows.Count == 0)
            cy = Wrapped(g, "No models in, so nothing is written. Files already on disk are left alone.", Text11, Muted, x + 10, area.Y + 8, w - 20, res: res) - area.Y + 8;
        ContentHeight = cy + 6;
        scroll = Math.Clamp(scroll, 0, MaxScroll);
        var state = g.Save();
        g.SetClip(area, CombineMode.Intersect);
        foreach (var (top, h, i) in rows)
        {
            float ry = area.Y + top - scroll;
            if (ry > area.Bottom || ry + h < area.Y) continue;
            PaintFileRow(g, files.Rows[i], x, ry, h, inner, res);
            var r = new RectangleF(x, ry, w - 10, h);
            r.Intersect(area);
            if (r.Height > 1) Hits.Add(new Hit(Part.File, r, i));
            if (files.Rows[i].CanCleanUp)
            {
                // "Clean up" sits at the row's foot, its hit region added after the row's, so it wins (topmost).
                const string text = "Clean up";
                var button = new RectangleF(x + RowText, ry + h - 25, Width(g, text, Small) + 14, 18);
                Button(g, button, text, Line, Color.White, Ink, Small, res);
                var hit = button;
                hit.Intersect(area);
                if (hit.Height > 1) Hits.Add(new Hit(Part.CleanUp, hit, i));
            }
        }
        g.Restore(state);
        PaintScrollbar(g, area, right, scroll, res);
        Grip(g, body, res);
    }

    private static float FileRowHeight(Graphics g, FileRow row, float width, PaintResources? res = null) => FileRowLayout(g, null, row, 0, 0, width, res);

    private static void PaintFileRow(Graphics g, FileRow row, float x, float y, float h, float inner, PaintResources? res = null)
    {
        Fill(g, ColorOf(row.Status), new RectangleF(x + 10, y + 5, 4, h - 10), 2, res);
        FileRowLayout(g, g, row, x + RowText, y, inner, res);
    }

    /// <summary>A file's row: its name and pill, its folder, what the write does, notes (warnings in amber) and the last outcome.</summary>
    private static float FileRowLayout(Graphics m, Graphics? d, FileRow row, float x, float y, float width, PaintResources? res = null)
    {
        float top = y;
        y += 5;
        string pill = Pill(row.Status);
        float pw = Width(m, pill, BadgeFont) + 12;
        if (d is not null)
        {
            Clip(d, row.Name, Name, Ink, x, y, width - pw - 8, res);
            var rect = new RectangleF(x + width - pw, y + 0.5f, pw, 14);
            Fill(d, Color.FromArgb(40, ColorOf(row.Status)), rect, 7, res);
            Draw(d, pill, BadgeFont, row.Status == FileStatus.NoChange ? Muted : ColorOf(row.Status) == Modified ? FlagInk : ColorOf(row.Status), rect.X + 6, rect.Y + 1, res);
        }
        y += 15;
        if (row.Folder.Length > 0)
        {
            if (d is not null) Clip(d, row.Folder, Tiny, Muted, x, y, width, res);
            y += 13;
        }
        y = Wrapped(d ?? m, row.Summary, DescFont, row.Status == FileStatus.Error ? ErrorInk : Desc, x, y, width, maxLines: 2, draw: d is not null, res: res);
        foreach (var note in row.Notes.Take(4))
            y = Wrapped(d ?? m, note, Tiny, Look, x, y + 1, width, maxLines: 2, draw: d is not null, res: res);
        if (row.Notes.Count > 4) y = Wrapped(d ?? m, $"and {row.Notes.Count - 4} more (tooltip)", Tiny, Look, x, y + 1, width, maxLines: 1, draw: d is not null, res: res);
        if (row.Outcome is { } outcome) y = Wrapped(d ?? m, outcome, Tiny, Muted, x, y + 1, width, maxLines: 2, draw: d is not null, res: res);
        if (row.CanCleanUp) y += 24; // the Clean up button, painted by the list
        return y + 7 - top;
    }

    private void PaintFooter(Graphics g, float x, float right, float y, PanelState? list, PaintResources? res = null, MeasureCache? mc = null)
    {
        // Prev ▲ ▼ Next, right-aligned, clear of the grip; the counts in what is left.
        float nx = right - 18;
        string next = "Next";
        nx -= Width(g, next, Small, mc);
        Draw(g, next, Small, Muted, nx, y + 7, res);
        var down = new RectangleF(nx - 4 - 17, y + 5, 17, 16);
        var up = new RectangleF(down.X - 3 - 17, y + 5, 17, 16);
        string prev = "Prev";
        float pw = Width(g, prev, Small, mc);
        Draw(g, prev, Small, Muted, up.X - 4 - pw, y + 7, res);
        foreach (var (rect, glyph, part) in new[] { (up, "▲", Part.Prev), (down, "▼", Part.Next) })
        {
            Button(g, rect, glyph, Line, Color.White, Ink, Tiny, res, mc);
            Hits.Add(new Hit(part, RectangleF.Inflate(rect, 2, 3), 0));
        }
        Clip(g, list?.Counts ?? "No result", Small, Muted, x + 10, y + 7, up.X - 4 - pw - 10 - (x + 10), res, mc);
    }

    private enum EntryKind { SectionHeader, GroupHeader, Row, ChildRow, Message, UnchangedHeader, UnchangedSummary, UnchangedLayer, LayerOverview }

    private const byte FlagLayerExact = 1, FlagDescAllKnownClean = 2, FlagDescAllKnown = 4, FlagDescEmpty = 8;

    private struct ListEntry
    {
        public EntryKind Kind;
        public float Height;
        public float TopGap;
        public float LayerRawWidth;
        public float DescEstWidth;
        public bool Measured;
        public bool Open;
        public byte RowFlags;
        public int BaseTagCount;
        public ReviewSection Section;
        public int Count;
        public int LookCount;
        public string? Text;
        public string? Extra;
        public string? Key;
        public ObjectGrouping? Grouping;
        public ReviewRow? Row;
    }

    private sealed class PaintResources : IDisposable
    {
        private readonly Dictionary<int, SolidBrush> brushes = new(24);
        private readonly Dictionary<(int Argb, int WidthTenths, bool Dashed), Pen> pens = new(16);
        private readonly Dictionary<Font, float> fontHeights = new(12);
        private readonly Dictionary<Font, float> lineHeights = new(12);
        private Pen? linePen, segPen;

        public SolidBrush Brush(Color c)
        {
            int argb = c.ToArgb();
            if (!brushes.TryGetValue(argb, out var b)) brushes[argb] = b = new SolidBrush(c);
            return b;
        }

        public Pen Pen(Color c, float width = 1f, bool dashed = false)
        {
            var key = (c.ToArgb(), (int)MathF.Round(width * 10f), dashed);
            if (!pens.TryGetValue(key, out var p))
            {
                p = new Pen(c, width);
                if (dashed) p.DashPattern = [3, 2];
                pens[key] = p;
            }
            return p;
        }

        public Pen LinePen => linePen ??= new Pen(Line, 1);
        public Pen SegPen => segPen ??= new Pen(SegBorder, 1);

        public float FontHeight(Graphics g, Font f)
        {
            if (!fontHeights.TryGetValue(f, out float h)) fontHeights[f] = h = f.GetHeight(g);
            return h;
        }

        public float LineHeight(Graphics g, Font f)
        {
            if (!lineHeights.TryGetValue(f, out float lh)) lineHeights[f] = lh = (float)Math.Ceiling(FontHeight(g, f) * 1.02);
            return lh;
        }

        public void Dispose()
        {
            foreach (var b in brushes.Values) b.Dispose();
            foreach (var p in pens.Values) p.Dispose();
            linePen?.Dispose();
            segPen?.Dispose();
        }
    }

    private sealed class FontMetrics
    {
        private static readonly object CacheLock = new();
        private static readonly Dictionary<(float DpiX, float DpiY), FontMetrics> ByDpi = [];

        public readonly float DpiX, DpiY;
        public readonly float DescLineHeight;
        public readonly float ByObjectWidth, ByChangeWidth;
        public readonly float[] DescAscii = new float[95];
        public readonly float[] TinyAscii = new float[95];
        public readonly float DescArrow, DescDot, DescMinus, DescEllipsis, DescTimes, DescDown, DescRight;
        public readonly float TinyArrow, TinyDot, TinyMinus, TinyEllipsis, TinyTimes, TinyDown, TinyRight;

        private FontMetrics(Graphics g)
        {
            DpiX = g.DpiX;
            DpiY = g.DpiY;
            DescLineHeight = (float)Math.Ceiling(DescFont.GetHeight(g) * 1.02);
            ByObjectWidth = Width(g, "By object", Tiny) + 12;
            ByChangeWidth = Width(g, "By change", Tiny) + 12;
            for (int i = 0; i < 95; i++)
            {
                string ch = ((char)(32 + i)).ToString();
                DescAscii[i] = Width(g, ch, DescFont);
                TinyAscii[i] = Width(g, ch, Tiny);
            }
            DescArrow = Width(g, "→", DescFont);
            DescDot = Width(g, "·", DescFont);
            DescMinus = Width(g, "−", DescFont);
            DescEllipsis = Width(g, "…", DescFont);
            DescTimes = Width(g, "×", DescFont);
            DescDown = Width(g, "▾", DescFont);
            DescRight = Width(g, "▸", DescFont);
            TinyArrow = Width(g, "→", Tiny);
            TinyDot = Width(g, "·", Tiny);
            TinyMinus = Width(g, "−", Tiny);
            TinyEllipsis = Width(g, "…", Tiny);
            TinyTimes = Width(g, "×", Tiny);
            TinyDown = Width(g, "▾", Tiny);
            TinyRight = Width(g, "▸", Tiny);
        }

        public static FontMetrics For(Graphics g)
        {
            var key = (g.DpiX, g.DpiY);
            lock (CacheLock)
            {
                if (!ByDpi.TryGetValue(key, out var m))
                    ByDpi[key] = m = new FontMetrics(g);
                return m;
            }
        }

        public float EstimateWidth(string s, bool tiny, out bool allKnown)
        {
            allKnown = true;
            float sum = 0;
            var ascii = tiny ? TinyAscii : DescAscii;
            for (int i = 0; i < s.Length; i++)
            {
                char ch = s[i];
                if (ch is >= ' ' and <= '~') sum += ascii[ch - 32];
                else
                {
                    float w = ch switch
                    {
                        '→' => tiny ? TinyArrow : DescArrow,
                        '·' => tiny ? TinyDot : DescDot,
                        '−' => tiny ? TinyMinus : DescMinus,
                        '…' => tiny ? TinyEllipsis : DescEllipsis,
                        '×' => tiny ? TinyTimes : DescTimes,
                        '▾' => tiny ? TinyDown : DescDown,
                        '▸' => tiny ? TinyRight : DescRight,
                        _ => -1f,
                    };
                    if (w < 0) { allKnown = false; sum += ascii['m' - 32]; }
                    else sum += w;
                }
            }
            return sum;
        }
    }

    private sealed class MeasureCache(FontMetrics metrics)
    {
        public float DpiX => metrics.DpiX;
        public float DpiY => metrics.DpiY;
        public float DescLineHeight => metrics.DescLineHeight;
        public float ByObjectWidth => metrics.ByObjectWidth;
        public float ByChangeWidth => metrics.ByChangeWidth;
        public readonly Dictionary<string, float> LayerWidths = new(StringComparer.Ordinal);
        public readonly Dictionary<string, float> TagWidths = new(StringComparer.Ordinal);
        private readonly Dictionary<(Font Font, string Text), float> widths = new(512);
        private readonly Dictionary<(Font Font, string Text, int QuarterPx), string> fits = new(256);

        public float EstimateWidth(string s, bool tiny, out bool allKnown) => metrics.EstimateWidth(s, tiny, out allKnown);

        public float Width(Graphics g, string s, Font f)
        {
            if (s.Length == 0) return 0;
            var key = (f, s);
            if (widths.TryGetValue(key, out float w)) return w;
            w = g.MeasureString(s, f, PointF.Empty, Typo).Width;
            if (widths.Count >= 2048) widths.Clear();
            widths[key] = w;
            return w;
        }

        public string Fit(Graphics g, string s, Font f, float width)
        {
            if (s.Length == 0) return s;
            if (Width(g, s, f) <= width) return s;
            int qpx = (int)MathF.Floor(width * 4f);
            var key = (f, s, qpx);
            if (fits.TryGetValue(key, out var cached)) return cached;
            float maxProbe = qpx / 4f;
            int lo = 0, hi = s.Length;
            while (lo < hi)
            {
                int mid = (lo + hi + 1) / 2;
                if (g.MeasureString(s[..mid].TrimEnd() + "…", f, PointF.Empty, Typo).Width <= maxProbe) lo = mid;
                else hi = mid - 1;
            }
            string res = lo == 0 ? "…" : s[..lo].TrimEnd() + "…";
            if (fits.Count >= 512) fits.Clear();
            fits[key] = res;
            return res;
        }
    }

    private sealed class HeightIndex
    {
        private double[] bit = [];
        private double[] vals = [];
        private int count;
        public double Total { get; private set; }

        public void Build(ReadOnlySpan<ListEntry> entries)
        {
            count = entries.Length;
            if (bit.Length < count + 1)
            {
                bit = new double[count + 1];
                vals = new double[count];
            }
            Array.Clear(bit, 0, count + 1);
            double total = 0;
            for (int i = 0; i < count; i++)
            {
                double h = entries[i].Height;
                vals[i] = h;
                total += h;
                int idx = i + 1;
                bit[idx] += h;
                int parent = idx + (idx & -idx);
                if (parent <= count) bit[parent] += bit[idx];
            }
            Total = total;
        }

        public void Update(int index, double newHeight)
        {
            double delta = newHeight - vals[index];
            if (delta == 0) return;
            vals[index] = newHeight;
            Total += delta;
            for (int idx = index + 1; idx <= count; idx += idx & -idx)
                bit[idx] += delta;
        }

        /// <summary>Sum of heights for entries [0..index), in O(log N).</summary>
        public double TopOf(int index)
        {
            double sum = 0;
            for (int idx = index; idx > 0; idx -= idx & -idx)
                sum += bit[idx];
            return sum;
        }

        /// <summary>Smallest index i in [0..count] whose cumulative sum (0..i inclusive) >= target.</summary>
        public int LowerBoundBottom(double target)
        {
            if (target <= 0 || count == 0) return 0;
            int pos = 0;
            double acc = 0;
            int step = 1;
            while ((step << 1) <= count) step <<= 1;
            for (; step > 0; step >>= 1)
            {
                int next = pos + step;
                if (next <= count && acc + bit[next] < target)
                {
                    pos = next;
                    acc += bit[next];
                }
            }
            return pos;
        }
    }

    private sealed record CardLayout(
        ReviewCard Card, ReviewRow Row, float Height, bool Isolated, bool CanSelect, string? Status,
        List<(string Text, Part Part, bool Enabled)> Buttons, List<Hit> Hits);

    private MeasureCache GetMeasureCache(Graphics g)
    {
        if (measureCache is null || measureCache.DpiX != g.DpiX || measureCache.DpiY != g.DpiY)
            measureCache = new MeasureCache(FontMetrics.For(g));
        return measureCache;
    }

    private int FindEntryIndex(ReviewRow? row)
    {
        if (row is null || entries.Count == 0) return -1;
        if (rowToEntry is null)
        {
            var map = new Dictionary<ReviewRow, int>(entries.Count, ReferenceEqualityComparer.Instance);
            for (int i = 0; i < entries.Count; i++)
                if (entries[i].Row is { } r) map[r] = i;
            rowToEntry = map;
        }
        return rowToEntry.TryGetValue(row, out int idx) ? idx : -1;
    }

    private void BuildEntries(Graphics g, View c, float width, MeasureCache mc)
    {
        entries.Clear();
        rowToEntry = null;
        var list = c.State;
        var review = c.Review;
        if (review is null)
        {
            heightIndex.Build(CollectionsMarshal.AsSpan(entries));
            return;
        }
        int layerBudget = 512;
        bool checkExactCache = rowHeights.Count > 0 && measuredWidths.Contains(width);
        if (list.Tab == ReviewTab.Changes)
        {
            if (review.Rows.Count == 0)
            {
                string msg = review.TallyResult is null
                    ? "Nothing changed: every object and table entry in A is in B, identical."
                    : "Nothing to report: every object of the whole is in exactly one part, unchanged, and no part has an extra one.";
                entries.Add(MakeMessageEntry(g, msg, width));
                heightIndex.Build(CollectionsMarshal.AsSpan(entries));
                return;
            }
            int shown = 0;
            bool anyVisible = false;
            var groups = review.GroupsOf(list.Grouping);
            entries.EnsureCapacity(review.Rows.Count + groups.Count + 4);
            for (int sIdx = 0; sIdx < 2; sIdx++)
            {
                var section = sIdx == 0 ? ReviewSection.Model : ReviewSection.Objects;
                string key = PanelState.KeyOf(section);
                bool open = !list.IsCollapsed(key);
                int sectionCount = 0;
                // Reserve headers before their rows, then fill in counts or discard empty groups.
                int sectionIdx = entries.Count;
                entries.Add(default);
                for (int gi = 0; gi < groups.Count; gi++)
                {
                    var group = groups[gi];
                    if (group.Section != section) continue;
                    string groupKey = PanelState.KeyOf(group);
                    bool groupOpen = open && !list.IsCollapsed(groupKey);
                    int groupIdx = entries.Count;
                    if (open) entries.Add(default);
                    int count = 0, look = 0;
                    var rows = group.Rows;
                    for (int ri = 0; ri < rows.Count; ri++)
                    {
                        var row = rows[ri];
                        if (!list.IsVisible(row)) continue;
                        count++;
                        if (row.NeedsLook) look++;
                        if (!groupOpen) continue;
                        AddRowEntry(row, child: false);
                        shown++;
                        if (row.Children.Count == 0 || !list.IsExpanded(row)) continue;
                        var children = row.Children;
                        for (int ci = 0; ci < children.Count; ci++)
                            if (list.IsVisible(children[ci])) AddRowEntry(children[ci], child: true);
                    }
                    sectionCount += count;
                    if (!open) continue;
                    if (count == 0) entries.RemoveAt(groupIdx);
                    else entries[groupIdx] = new ListEntry
                    {
                        Kind = EntryKind.GroupHeader,
                        Height = 19f,
                        Measured = true,
                        Open = groupOpen,
                        Count = count,
                        LookCount = look,
                        Text = group.Label,
                        Key = groupKey,
                    };
                }
                if (sectionCount > 0) anyVisible = true;
                // Keep the grouping switch available even when the chips hide every object.
                else if (section != ReviewSection.Objects || review.ObjectGroups(list.Grouping).Count == 0)
                {
                    entries.RemoveAt(sectionIdx);
                    continue;
                }
                float topGap = sectionIdx > 0 ? 4f : 0f;
                entries[sectionIdx] = new ListEntry
                {
                    Kind = EntryKind.SectionHeader,
                    TopGap = topGap,
                    Height = topGap + 22f,
                    Measured = true,
                    Open = open,
                    Section = section,
                    Count = sectionCount,
                    Key = key,
                    Grouping = section == ReviewSection.Objects && review.Groupable ? list.Grouping : null,
                };
            }
            if (shown == 0 && entries.Count > 0 && anyVisible)
                entries.Add(MakeMessageEntry(g, "Every section is collapsed. Click a section's name to open it.", width));
            else if (shown == 0 && list.LayerFilter is not null)
                entries.Add(MakeMessageEntry(g, $"No visible changes on layer '{list.LayerFilter}'. Click '× All layers' above to see every layer.", width));
            else if (shown == 0)
                entries.Add(MakeMessageEntry(g, "Every row is hidden by the chips above. Click a chip to show its rows again.", width));
        }
        else if (list.Tab == ReviewTab.Layers)
        {
            int touched = review.Layers.Count(l => l.Touched);
            string heading = touched > 0
                ? $"LAYERS · {Describe.Count(touched)} CHANGED OF {Describe.Count(review.Layers.Count)}"
                : $"LAYERS · {Describe.Count(review.Layers.Count)} UNTOUCHED";
            entries.Add(new ListEntry { Kind = EntryKind.UnchangedHeader, Height = 20f, Measured = true, Text = heading });
            for (int i = 0; i < review.Layers.Count; i++)
            {
                var l = review.Layers[i];
                string summary = LayerSummaryText(l);
                string count = Describe.Plural(l.Objects, "object");
                entries.Add(new ListEntry
                {
                    Kind = EntryKind.LayerOverview,
                    Height = 36f,
                    Measured = true,
                    Text = l.Path,
                    Extra = summary,
                    Key = count,
                    Count = l.Touched ? (l.Added > 0 && l.Modified == 0 && l.Removed == 0 && l.Events == 0 ? 1 : l.Removed > 0 && l.Modified == 0 && l.Added == 0 && l.Events == 0 ? 2 : l.Events > 0 && l.Modified == 0 && l.Added == 0 && l.Removed == 0 ? 3 : 4) : 0,
                    LookCount = l.NeedsLook,
                });
            }
            if (review.Layers.Count == 0)
                entries.Add(MakeMessageEntry(g, "No layers in this diff.", width));
        }
        else
        {
            bool tally = review.TallyResult is not null;
            string heading = tally ? "ACCOUNTED BY PART" : "UNCHANGED BY LAYER", word = tally ? "accounted" : "identical";
            entries.Add(new ListEntry { Kind = EntryKind.UnchangedHeader, Height = 20f, Measured = true, Text = heading });
            string summary = review.UnchangedSummary;
            float sh = Wrapped(g, summary, Small, Muted, 0, 0, width - 20, maxLines: 4, draw: false, mc: mc);
            entries.Add(new ListEntry { Kind = EntryKind.UnchangedSummary, Height = sh + 6f, Measured = true, Text = summary });
            for (int i = 0; i < review.Unchanged.Count; i++)
            {
                var layer = review.Unchanged[i];
                string count = layer.Identical == layer.Objects ? $"{Describe.Count(layer.Identical)} {word}" : $"{Describe.Count(layer.Identical)} of {Describe.Count(layer.Objects)} {word}";
                string? through = layer.ThroughTables > 0 ? $"{Describe.Count(layer.ThroughTables)} look different only through a layer, block, material or linetype they use" : null;
                float h = 5 + 15 + 13 + (through is null ? 0 : 13) + 4;
                entries.Add(new ListEntry
                {
                    Kind = EntryKind.UnchangedLayer,
                    Height = h,
                    Measured = true,
                    Text = layer.Path,
                    Extra = count,
                    Key = layer.Names,
                    Count = layer.ThroughTables,
                });
            }
            if (review.Unchanged.Count == 0)
                entries.Add(MakeMessageEntry(g, tally ? "No part." : "No object came through identical.", width));
        }
        heightIndex.Build(CollectionsMarshal.AsSpan(entries));

        void AddRowEntry(ReviewRow row, bool child)
        {
            var e = new ListEntry
            {
                Kind = child ? EntryKind.ChildRow : EntryKind.Row,
                Open = list.IsExpanded(row),
                Row = row,
            };
            PopulateRowMetrics(g, ref e, mc, ref layerBudget);
            e.Height = EstimateHeightFromMetrics(g, ref e, width, ReferenceEquals(row, c.Isolated), mc, checkExactCache, out bool exact);
            e.Measured = exact;
            entries.Add(e);
        }
    }

    private void RefreshEntryHeights(Graphics g, View c, float width, MeasureCache mc, bool dpiChanged)
    {
        int layerBudget = 512;
        bool checkExactCache = rowHeights.Count > 0 && measuredWidths.Contains(width);
        var span = CollectionsMarshal.AsSpan(entries);
        var isolatedRow = c.Isolated;
        for (int i = 0; i < span.Length; i++)
        {
            ref var e = ref span[i];
            switch (e.Kind)
            {
                case EntryKind.Row or EntryKind.ChildRow:
                    if (dpiChanged) PopulateRowMetrics(g, ref e, mc, ref layerBudget);
                    e.Height = EstimateHeightFromMetrics(g, ref e, width, ReferenceEquals(e.Row, isolatedRow), mc, checkExactCache, out bool exact);
                    e.Measured = exact;
                    break;
                case EntryKind.Message:
                    e.Height = 8f + Wrapped(g, e.Text!, Text11, Muted, 0, 0, width - 20, draw: false, mc: mc) + 8f;
                    break;
                case EntryKind.UnchangedSummary:
                    e.Height = Wrapped(g, e.Text!, Small, Muted, 0, 0, width - 20, maxLines: 4, draw: false, mc: mc) + 6f;
                    break;
            }
        }
        heightIndex.Build(span);
    }

    private void UpdateIsolatedRowHeight(Graphics g, ReviewRow? row, float width, bool isolated, MeasureCache mc)
    {
        int idx = FindEntryIndex(row);
        if (idx < 0) return;
        var span = CollectionsMarshal.AsSpan(entries);
        ref var e = ref span[idx];
        bool checkExactCache = rowHeights.Count > 0 && measuredWidths.Contains(width);
        e.Height = EstimateHeightFromMetrics(g, ref e, width, isolated, mc, checkExactCache, out bool exact);
        e.Measured = exact;
        heightIndex.Update(idx, e.Height);
    }

    private void EnsureEntryMeasured(Graphics g, int idx, float width, bool isolated, MeasureCache mc)
    {
        var e = entries[idx];
        if (e.Measured || e.Row is null) return;
        bool child = e.Kind == EntryKind.ChildRow;
        float exactH = MeasureExactRowHeight(g, e.Row, width, child, isolated, mc);
        e.Height = exactH;
        e.Measured = true;
        entries[idx] = e;
        heightIndex.Update(idx, exactH);
    }

    private bool EnsureVisibleMeasured(Graphics g, View c, float width, float viewHeight, ref float scroll,
        int focusedEntryIndex, ref float cardTop, float cardHeight, MeasureCache mc, out int first)
    {
        first = FirstVisibleEntry(scroll, focusedEntryIndex, cardTop, cardHeight);
        bool anyChanged = false;
        for (int i = first; i < entries.Count; i++)
        {
            float top = VisualTop(i, focusedEntryIndex, cardHeight);
            if (top - scroll > viewHeight) break;
            var e = entries[i];
            if (!e.Measured && e.Row is { } row)
            {
                bool child = e.Kind == EntryKind.ChildRow;
                bool isolated = ReferenceEquals(row, c.Isolated);
                float oldH = e.Height;
                float newH = MeasureExactRowHeight(g, row, width, child, isolated, mc);
                e.Height = newH;
                e.Measured = true;
                entries[i] = e;
                float delta = newH - oldH;
                if (delta != 0)
                {
                    heightIndex.Update(i, newH);
                    anyChanged = true;
                    if (i == first && top < scroll)
                        scroll = Math.Max(0, scroll + delta);
                    if (focusedEntryIndex >= 0 && i < focusedEntryIndex)
                        cardTop += delta;
                }
            }
        }
        return anyChanged;
    }

    private int FirstVisibleEntry(float scroll, int focusedEntryIndex, float cardTop, float cardHeight)
    {
        const double baseTop = 2.0;
        if (focusedEntryIndex < 0 || scroll <= cardTop)
            return heightIndex.LowerBoundBottom(scroll - baseTop);
        if (scroll <= cardTop + cardHeight)
            return focusedEntryIndex + 1;
        return heightIndex.LowerBoundBottom(scroll - baseTop - cardHeight);
    }

    private float VisualTop(int i, int focusedEntryIndex, float cardHeight)
    {
        float t = 2f + (float)heightIndex.TopOf(i);
        return focusedEntryIndex >= 0 && i > focusedEntryIndex ? t + cardHeight : t;
    }

    private static ListEntry MakeMessageEntry(Graphics g, string text, float width)
    {
        float h = Wrapped(g, text, Text11, Muted, 0, 0, width - 20, draw: false) + 8;
        return new ListEntry { Kind = EntryKind.Message, TopGap = 8f, Height = 8f + h, Measured = true, Text = text };
    }

    private static void PopulateRowMetrics(Graphics g, ref ListEntry e, MeasureCache mc, ref int layerBudget)
    {
        var row = e.Row!;
        byte flags = 0;
        string where = row.Layer;
        float layerW;
        if (where.Length == 0)
        {
            layerW = 0;
            flags |= FlagLayerExact;
        }
        else if (mc.LayerWidths.TryGetValue(where, out layerW))
        {
            flags |= FlagLayerExact;
        }
        else if (layerBudget > 0)
        {
            layerBudget--;
            layerW = Width(g, where, Tiny);
            if (mc.LayerWidths.Count < 4096) mc.LayerWidths[where] = layerW;
            flags |= FlagLayerExact;
        }
        else
        {
            layerW = mc.EstimateWidth(where, tiny: true, out _);
        }
        e.LayerRawWidth = layerW;

        string desc = row.Description;
        if (desc.Length == 0)
        {
            e.DescEstWidth = 0;
            flags |= FlagDescEmpty | FlagDescAllKnown | FlagDescAllKnownClean;
        }
        else
        {
            float sum = mc.EstimateWidth(desc, tiny: false, out bool allKnown);
            e.DescEstWidth = sum;
            if (allKnown)
            {
                flags |= FlagDescAllKnown;
                if (desc[0] != ' ' && desc[^1] != ' ' && !desc.Contains("  ", StringComparison.Ordinal))
                    flags |= FlagDescAllKnownClean;
            }
        }
        e.RowFlags = flags;
        e.BaseTagCount = row.Flags.Count + (row.Ignorable ? 1 : 0);
    }

    private float EstimateHeightFromMetrics(Graphics g, ref ListEntry e, float width, bool isolated, MeasureCache mc, bool checkExactCache, out bool exact)
    {
        var row = e.Row!;
        bool child = e.Kind == EntryKind.ChildRow;
        int tagCount = e.BaseTagCount + (isolated ? 1 : 0);
        if (checkExactCache && rowHeights.TryGetValue(row, out var known)
            && known.Width == width && known.TagCount == tagCount && known.Child == child
            && known.DpiX == mc.DpiX && known.DpiY == mc.DpiY)
        {
            exact = true;
            return known.Height;
        }

        byte flags = e.RowFlags;
        bool layerExact = (flags & FlagLayerExact) != 0;
        float layerW = Math.Min(e.LayerRawWidth, width * 0.3f);
        float left = RowText + (child ? 16 : 0);
        float content = Math.Max(width - left - layerW - 18, 20);

        bool descExact;
        int descLines;
        if ((flags & FlagDescEmpty) != 0)
        {
            descLines = 0;
            descExact = true;
        }
        else
        {
            float sum = e.DescEstWidth;
            if ((flags & FlagDescAllKnownClean) != 0 && sum * 1.08f <= content)
            {
                descLines = 1;
                descExact = true;
            }
            else
            {
                descLines = (flags & FlagDescAllKnown) != 0 && sum * 0.92f <= content ? 1 : 2;
                descExact = false;
            }
        }

        bool tagsExact = true;
        float tagsH = 0;
        if (tagCount == 1)
        {
            tagsH = 3 + 14;
        }
        else if (tagCount > 1)
        {
            if (!layerExact) tagsExact = false;
            float fx = 0;
            int tagRows = 1;
            void AddTag(string text)
            {
                if (!mc.TagWidths.TryGetValue(text, out float tw))
                {
                    tw = Width(g, text, Tiny);
                    if (mc.TagWidths.Count < 256) mc.TagWidths[text] = tw;
                }
                float fw = Math.Min(tw + 8, content);
                if (fx > 0 && fx + fw > content) { fx = 0; tagRows++; }
                fx += fw + 4;
            }
            for (int i = 0; i < row.Flags.Count; i++) AddTag(row.Flags[i]);
            if (row.Ignorable) AddTag("ignorable");
            if (isolated) AddTag("isolated");
            tagsH = 3 + tagRows * 14 + (tagRows - 1) * 3;
        }

        exact = layerExact && descExact && tagsExact;
        return 5 + 15 + descLines * mc.DescLineHeight + tagsH + 6;
    }

    private float MeasureExactRowHeight(Graphics g, ReviewRow row, float width, bool child, bool isolated, MeasureCache mc)
    {
        int tagCount = row.Flags.Count + (row.Ignorable ? 1 : 0) + (isolated ? 1 : 0);
        if (rowHeights.TryGetValue(row, out var known)
            && known.Width == width && known.TagCount == tagCount && known.Child == child
            && known.DpiX == mc.DpiX && known.DpiY == mc.DpiY)
            return known.Height;
        float h = LayoutRow(g, null, mc, null, row, 0, 0, width, child, isolated);
        rowHeights[row] = (width, tagCount, child, mc.DpiX, mc.DpiY, h);
        measuredWidths.Add(width);
        return h;
    }

    private static void PaintEntry(Graphics g, PaintResources res, MeasureCache mc, in ListEntry e, float x, float yy, float width,
        bool isFocused, ReviewRow? hover, ReviewRow? isolatedRow, PanelState state)
    {
        switch (e.Kind)
        {
            case EntryKind.SectionHeader:
            {
                float sy = yy + e.TopGap;
                Fill(g, Band, new RectangleF(x, sy, width + 10, 22), 0, res);
                Rule(g, x, x + width + 10, sy, res);
                string label = (e.Open ? "▾ " : "▸ ") + e.Section.ToString().ToUpperInvariant();
                string n = Describe.Count(e.Count);
                Draw(g, label, Caps, Ink, x + 10, sy + 6, res);
                Draw(g, n, Caps, Muted, x + 10 + Width(g, label, Caps, mc) + 6, sy + 6, res);
                if (e.Grouping is { } current)
                {
                    float sx = x + width - 6;
                    for (int m = 0; m < 2; m++)
                    {
                        var mode = m == 0 ? ObjectGrouping.ByObject : ObjectGrouping.ByChange;
                        string text = m == 0 ? "By object" : "By change";
                        float sw = m == 0 ? mc.ByObjectWidth : mc.ByChangeWidth;
                        sx -= sw;
                        var rect = new RectangleF(sx, sy + 4, sw, 15);
                        bool on = mode == current;
                        Fill(g, on ? Slate : Color.White, rect, 0, res);
                        g.DrawRectangle(res.SegPen, rect.X, rect.Y, rect.Width, rect.Height);
                        Draw(g, text, Tiny, on ? Color.White : Muted, rect.X + 6, rect.Y + 1.5f, res);
                    }
                }
                break;
            }
            case EntryKind.GroupHeader:
            {
                string text = (e.Open ? "▾ " : "▸ ") + e.Text!.ToUpperInvariant() + " · " + Describe.Count(e.Count);
                string note = e.LookCount > 0 ? $"{Describe.Count(e.LookCount)} {(e.LookCount == 1 ? "needs" : "need")} a look" : "";
                float noteW = note.Length > 0 ? Width(g, note, Tiny, mc) : 0;
                Clip(g, text, Tiny, Muted, x + 14, yy + 5, width - 30 - (noteW > 0 ? noteW + 8 : 0), res, mc);
                if (noteW > 0) Draw(g, note, Tiny, Look, x + width - 4 - noteW, yy + 5, res);
                break;
            }
            case EntryKind.Row or EntryKind.ChildRow:
            {
                var row = e.Row!;
                bool child = e.Kind == EntryKind.ChildRow;
                bool open = row.Children.Count > 0 && state.IsExpanded(row);
                bool isolated = ReferenceEquals(row, isolatedRow);
                if (isFocused) Fill(g, Focused, new RectangleF(x, yy, width, e.Height), 0, res);
                else if (ReferenceEquals(row, hover)) Fill(g, Hover, new RectangleF(x, yy, width, e.Height), 0, res);
                float stripe = x + Indent(child);
                if (row.Children.Count > 0) Draw(g, open ? "▾" : "▸", Small, Muted, stripe - 9, yy + 5, res);
                Fill(g, ColorOf(row.Status), new RectangleF(stripe, yy + 5, 4, e.Height - 10), 2, res);
                LayoutRow(g, g, mc, res, row, x, yy, width, child, isolated);
                break;
            }
            case EntryKind.Message:
                Wrapped(g, e.Text!, Text11, Muted, x + 10, yy + e.TopGap, width - 20, res: res, mc: mc);
                break;
            case EntryKind.UnchangedHeader:
                Draw(g, e.Text!, Caps, Muted, x + 10, yy + 6, res);
                break;
            case EntryKind.UnchangedSummary:
                Wrapped(g, e.Text!, Small, Muted, x + 10, yy, width - 20, maxLines: 4, res: res, mc: mc);
                break;
            case EntryKind.UnchangedLayer:
            {
                Fill(g, Unchanged, new RectangleF(x + 12, yy + 5, 4, e.Height - 10), 2, res);
                float cw = Width(g, e.Extra!, Tiny, mc);
                Clip(g, e.Text!, TabOn, Ink, x + 24, yy + 4, width - 24 - cw - 20, res, mc);
                Draw(g, e.Extra!, Tiny, Muted, x + width - 10 - cw, yy + 6, res);
                Clip(g, e.Key!, Tiny, Muted, x + 24, yy + 20, width - 34, res, mc);
                if (e.Count > 0)
                {
                    string through = $"{Describe.Count(e.Count)} look different only through a layer, block, material or linetype they use";
                    Clip(g, through, Tiny, Event, x + 24, yy + 33, width - 34, res, mc);
                }
                break;
            }
            case EntryKind.LayerOverview:
            {
                Color stripe = e.Count switch
                {
                    1 => Added,
                    2 => Removed,
                    3 => Event,
                    4 => Modified,
                    _ => Unchanged,
                };
                bool active = state.LayerFilter is not null && string.Equals(state.LayerFilter, e.Text, StringComparison.OrdinalIgnoreCase);
                if (active) Fill(g, Focused, new RectangleF(x, yy, width, e.Height), 0, res);
                Fill(g, stripe, new RectangleF(x + 12, yy + 5, 4, e.Height - 10), 2, res);
                float cw = Width(g, e.Key!, Tiny, mc);
                Clip(g, e.Text!, TabOn, Ink, x + 24, yy + 4, width - 24 - cw - 20, res, mc);
                Draw(g, e.Key!, Tiny, Muted, x + width - 10 - cw, yy + 6, res);
                string lookText = e.LookCount > 0 ? $"{Describe.Count(e.LookCount)} {(e.LookCount == 1 ? "needs" : "need")} a look" : "";
                float lw = lookText.Length > 0 ? Width(g, lookText, Tiny, mc) : 0;
                Clip(g, e.Extra!, Tiny, e.Count == 0 ? Muted : Desc, x + 24, yy + 20, width - 34 - (lw > 0 ? lw + 8 : 0), res, mc);
                if (lw > 0) Draw(g, lookText, Tiny, Look, x + width - 10 - lw, yy + 20, res);
                break;
            }
        }
    }

    private static string LayerSummaryText(LayerOverview l)
    {
        if (!l.Touched) return "Unchanged · click to filter";
        var parts = new List<string>(4);
        if (l.Modified > 0) parts.Add($"{Describe.Count(l.Modified)} modified");
        if (l.Added > 0) parts.Add($"{Describe.Count(l.Added)} added");
        if (l.Removed > 0) parts.Add($"{Describe.Count(l.Removed)} removed");
        if (l.Events > 0) parts.Add(Describe.Plural(l.Events, "event"));
        return parts.Count > 0 ? string.Join(" · ", parts) + " · click to inspect" : "Changed · click to inspect";
    }

    private void EmitEntryHits(in ListEntry e, RectangleF area, float top, float width, float scroll, MeasureCache mc)
    {
        float ry = area.Y + top - scroll;
        switch (e.Kind)
        {
            case EntryKind.SectionHeader:
            {
                float sy = ry + e.TopGap;
                var sec = new RectangleF(area.X, sy, width, 22);
                sec.Intersect(area);
                if (sec.Height > 1) Hits.Add(new Hit(Part.Section, sec, (int)e.Section, null, e.Key));
                if (e.Grouping is not null)
                {
                    float sx = area.X + width - 6 - mc.ByObjectWidth;
                    var rObj = new RectangleF(sx, sy + 4, mc.ByObjectWidth, 15);
                    rObj.Intersect(area);
                    if (rObj.Height > 1) Hits.Add(new Hit(Part.Grouping, rObj, (int)ObjectGrouping.ByObject));
                    sx -= mc.ByChangeWidth;
                    var rChg = new RectangleF(sx, sy + 4, mc.ByChangeWidth, 15);
                    rChg.Intersect(area);
                    if (rChg.Height > 1) Hits.Add(new Hit(Part.Grouping, rChg, (int)ObjectGrouping.ByChange));
                }
                break;
            }
            case EntryKind.GroupHeader:
            {
                var r = new RectangleF(area.X, ry, width, 19);
                r.Intersect(area);
                if (r.Height > 1) Hits.Add(new Hit(Part.Section, r, -1, null, e.Key));
                break;
            }
            case EntryKind.Row or EntryKind.ChildRow:
            {
                var row = e.Row!;
                var r = new RectangleF(area.X, ry, width, e.Height);
                r.Intersect(area);
                if (r.Height > 1) Hits.Add(new Hit(Part.Row, r, 0, row));
                if (row.Children.Count > 0)
                {
                    var tr = new RectangleF(area.X, ry, Indent(e.Kind == EntryKind.ChildRow) + 2, e.Height);
                    tr.Intersect(area);
                    if (tr.Height > 1) Hits.Add(new Hit(Part.Twisty, tr, 0, row));
                }
                break;
            }
            case EntryKind.LayerOverview:
            {
                var r = new RectangleF(area.X, ry, width, e.Height);
                r.Intersect(area);
                if (r.Height > 1) Hits.Add(new Hit(Part.LayerRow, r, 0, null, e.Text));
                break;
            }
        }
    }

    private void EmitCardHits(CardLayout card, RectangleF area, float cardTop, float scroll)
    {
        for (int i = 0; i < card.Hits.Count; i++)
        {
            var hit = card.Hits[i];
            var r = hit.Rect;
            r.Offset(area.X, area.Y + cardTop - scroll);
            r.Intersect(area);
            if (r.Height > 1) Hits.Add(hit with { Rect = r });
        }
    }

    /// <summary>Where a row's stripe sits: in the left padding, further in for a child row.</summary>
    private static float Indent(bool child) => child ? 26 : 10;

    /// <summary>Where a row's text starts, past its status stripe.</summary>
    private const float RowText = 22;

    /// <summary>A row's name, description (two lines at most), tags and layer. Draws when <paramref name="draw"/> is given; returns the height.</summary>
    private static float LayoutRow(Graphics measure, Graphics? draw, MeasureCache mc, PaintResources? res, ReviewRow row,
        float x, float y, float width, bool child, bool isolated)
    {
        string where = row.Layer;
        float layer;
        if (where.Length == 0) layer = 0;
        else if (!mc.LayerWidths.TryGetValue(where, out layer))
        {
            layer = Width(measure, where, Tiny);
            if (mc.LayerWidths.Count < 4096) mc.LayerWidths[where] = layer;
        }
        layer = Math.Min(layer, width * 0.3f);
        float left = x + RowText + (child ? 16 : 0);
        float content = width - (left - x) - layer - 18;
        float top = y;
        y += 5;
        if (draw is not null)
        {
            Clip(draw, row.Name, Name, Ink, left, y, content, res, mc);
            Clip(draw, where, Tiny, Muted, x + width - 10 - layer, y + 2, layer, res, mc);
        }
        y += 15;
        y = Wrapped(draw ?? measure, row.Description, DescFont, Desc, left, y, content, maxLines: 2, draw: draw is not null, res: res, mc: mc);
        if (row.Flags.Count > 0 || row.Ignorable || isolated)
            y = PaintOrMeasureTags(measure, draw, mc, res, row, isolated, left, y + 3, content);
        return y + 6 - top;
    }

    private static float PaintOrMeasureTags(Graphics measure, Graphics? draw, MeasureCache mc, PaintResources? res,
        ReviewRow row, bool isolated, float x, float y, float width)
    {
        float fx = x;
        const float h = 14;
        void EmitTag(string text, Color back, Color ink)
        {
            if (!mc.TagWidths.TryGetValue(text, out float tw))
            {
                tw = Width(measure, text, Tiny);
                if (mc.TagWidths.Count < 256) mc.TagWidths[text] = tw;
            }
            float fw = Math.Min(tw + 8, width);
            if (fx > x && fx + fw > x + width) { fx = x; y += h + 3; }
            if (draw is not null)
            {
                Fill(draw, back, new RectangleF(fx, y, fw, h), 3, res);
                Clip(draw, text, Tiny, ink, fx + 4, y + 1, fw - 8, res, mc);
            }
            fx += fw + 4;
        }
        for (int i = 0; i < row.Flags.Count; i++) EmitTag(row.Flags[i], FlagBack, FlagInk);
        if (row.Ignorable) EmitTag("ignorable", IgnoreBack, Muted);
        if (isolated) EmitTag("isolated", Slate, Color.White);
        return y + h;
    }

    private static readonly Font Mono = new("Consolas", 10.5f, FontStyle.Regular, GraphicsUnit.Pixel);

    /// <summary>
    /// The focused row's card: from → to, the notes' changed lines, why it is flagged, how it was matched, and its buttons:
    /// Zoom (Z), Isolate or Exit isolate (Esc) with a preview, and Select in Rhino.
    /// </summary>
    private static CardLayout BuildCardLayout(Graphics g, View c, ReviewRow row, float width, bool child, MeasureCache? mc = null)
    {
        var review = c.Review!;
        var card = review.Card(row);
        float left = RowText - 12 + (child ? 16 : 0), cardWidth = width - left - 10, inner = cardWidth - 16;
        var hits = new List<Hit>();
        bool canSelect = c.CanSelect;
        string? status = c.Status;
        // The button acts on the isolation (on the focused row), whether or not it can draw now.
        bool isolated = c.State.Isolating && ReferenceEquals(row, c.State.Focused);
        var buttons = new List<(string Text, Part Part, bool Enabled)>(3) { ("Zoom (Z)", Part.Zoom, true) };
        // A row with nothing to draw can't be isolated (a document change, or everything hidden by the chips).
        if (c.Preview && (isolated || c.State.IsDrawn(row))) buttons.Add((isolated ? "Exit isolate (Esc)" : "Isolate", Part.Isolate, true));
        buttons.Add(("Select in Rhino", Part.Select, canSelect));
        float h = LayoutCard(g, null, null, mc, card, row, status, buttons, isolated, left, inner, hits) + 4;
        return new CardLayout(card, row, h, isolated, canSelect, status, buttons, hits);
    }

    private static void PaintCard(Graphics g, PaintResources res, MeasureCache mc, CardLayout layout, float x, float yy, float width, bool child)
    {
        float left = RowText - 12 + (child ? 16 : 0), cardWidth = width - left - 10, inner = cardWidth - 16;
        var rect = new RectangleF(x + left, yy, cardWidth, layout.Height - 6);
        using (var path = Round(rect, 4))
        {
            g.FillPath(res.Brush(CardBack), path);
            g.DrawPath(res.Pen(CardBorder, 1), path);
        }
        LayoutCard(g, g, res, mc, layout.Card, layout.Row, layout.Status, layout.Buttons, layout.Isolated, x + left, inner, null, yy);
    }

    // Measures and draws with the Graphics of the paint that calls it (m), never the one the layout was first built
    // with: the cached item outlives that paint, and its Graphics is disposed after it.
    private static float LayoutCard(Graphics m, Graphics? d, PaintResources? res, MeasureCache? mc, ReviewCard card, ReviewRow row, string? status,
        List<(string Text, Part Part, bool Enabled)> buttons, bool isolated, float cardX, float inner, List<Hit>? hits, float y0 = 0)
    {
        float cy = y0 + 6, px = cardX + 8, key = Math.Min(92, inner * 0.3f), vx = px + key, vw = inner - key;
        for (int i = 0; i < card.Changed.Count; i++)
        {
            var change = card.Changed[i];
            float a = Wrapped(m, change.Property, Small, Muted, px, cy, key - 6, draw: d is not null, res: res, mc: mc);
            float b = Value(m, d, res, mc, change, vx, cy, vw);
            cy = Math.Max(a, b) + 2;
        }
        for (int i = 0; i < card.Diff.Count; i++)
        {
            var line = card.Diff[i];
            if (d is not null) Clip(d, line.ToString(), Mono, line.Kind < 0 ? From : line.Kind > 0 ? To : Muted, px, cy, inner, res, mc);
            cy += 13;
        }
        int whyCount = Math.Min(3, card.Why.Count);
        for (int i = 0; i < whyCount; i++)
            cy = Wrapped(m, card.Why[i], Tiny, Look, px, cy + 1, inner, maxLines: 2, draw: d is not null, res: res, mc: mc);
        cy = Wrapped(m, "Matched by " + card.Badge + " · " + card.Meta, Tiny, Muted, px, cy + 3, inner, maxLines: 2, draw: d is not null, res: res, mc: mc);
        if (status is not null) cy = Wrapped(m, status, Tiny, Look, px, cy + 2, inner, maxLines: 3, draw: d is not null, res: res, mc: mc);
        cy += 5;
        float bx = px;
        for (int i = 0; i < buttons.Count; i++)
        {
            var (text, part, enabled) = buttons[i];
            float bw = Width(m, text, Small, mc) + 14;
            if (bx > px && bx + bw > px + inner) { bx = px; cy += 21; }
            var rect = new RectangleF(bx, cy, bw, 17);
            if (d is not null) Button(d, rect, text, ButtonBorder, part == Part.Isolate && isolated ? Track : Color.White, enabled ? Ink : Unchanged, Small, res, mc);
            else hits?.Add(new Hit(part, rect, 0, row));
            bx += bw + 6;
        }
        return cy + 17 + 7 - y0;
    }

    /// <summary>A card line's value: from (struck through) → to, on one line when it fits, else wrapped; or the described change.</summary>
    private static float Value(Graphics measure, Graphics? d, PaintResources? res, MeasureCache? mc, CardChange c, float x, float y, float width)
    {
        if (c.Text is { } text) return Wrapped(d ?? measure, text, DescFont, Ink, x, y, width, maxLines: 3, draw: d is not null, res: res, mc: mc);
        string from = c.From ?? "none", to = c.To ?? "none";
        float arrow = Width(measure, " → ", DescFont, mc), fw = Width(measure, from, Strike, mc), tw = Width(measure, to, DescFont, mc);
        if (fw + arrow + tw <= width)
        {
            if (d is not null)
            {
                Draw(d, from, Strike, c.From is null ? Muted : From, x, y, res);
                Draw(d, " → ", DescFont, Muted, x + fw, y, res);
                Draw(d, to, DescFont, c.To is null ? Muted : To, x + fw + arrow, y, res);
            }
            return y + 14;
        }
        y = Wrapped(d ?? measure, from, Strike, c.From is null ? Muted : From, x, y, width, maxLines: 2, draw: d is not null, res: res, mc: mc);
        if (d is not null) Draw(d, "→", DescFont, Muted, x, y, res);
        return Wrapped(d ?? measure, to, DescFont, c.To is null ? Muted : To, x + arrow, y, width - arrow, maxLines: 2, draw: d is not null, res: res, mc: mc);
    }

    private static Color ToneColor(VerdictTone t) => t switch
    {
        VerdictTone.Pass => Added,
        VerdictTone.Fail => Removed,
        VerdictTone.Stale => Look,
        _ => Unchanged,
    };

    // ---- Drawing helpers, all in canvas units. ----

    private static float Width(Graphics g, string s, Font f, MeasureCache? mc = null) =>
        mc is not null ? mc.Width(g, s, f) : s.Length == 0 ? 0 : g.MeasureString(s, f, PointF.Empty, Typo).Width;

    private static void Draw(Graphics g, string s, Font f, Color c, float x, float y, PaintResources? res = null)
    {
        if (res is not null) { g.DrawString(s, f, res.Brush(c), x, y, Typo); return; }
        using var brush = new SolidBrush(c);
        g.DrawString(s, f, brush, x, y, Typo);
    }

    /// <summary>One line, cut with an ellipsis to <paramref name="width"/>.</summary>
    private static void Clip(Graphics g, string s, Font f, Color c, float x, float y, float width, PaintResources? res = null, MeasureCache? mc = null)
    {
        if (width <= 4 || s.Length == 0) return;
        Draw(g, Fit(g, s, f, width, mc), f, c, x, y, res);
    }

    /// <summary>One line ending at <paramref name="right"/>, cut at its start side with an ellipsis to fit.</summary>
    private static void ClipRight(Graphics g, string s, Font f, Color c, float right, float y, float width, PaintResources? res = null, MeasureCache? mc = null)
    {
        if (width <= 4) return;
        s = Fit(g, s, f, width, mc);
        Draw(g, s, f, c, right - Width(g, s, f, mc), y, res);
    }

    private static string Fit(Graphics g, string s, Font f, float width, MeasureCache? mc = null)
    {
        if (mc is not null) return mc.Fit(g, s, f, width);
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
    private static float Wrapped(Graphics g, string s, Font f, Color c, float x, float y, float width, int maxLines = int.MaxValue, bool draw = true, PaintResources? res = null, MeasureCache? mc = null)
    {
        if (s.Length == 0) return y;
        width = Math.Max(width, 20);
        float lh = res?.LineHeight(g, f) ?? (float)Math.Ceiling(f.GetHeight(g) * 1.02);
        if (s[0] != ' ' && s[^1] != ' ' && !s.Contains("  ", StringComparison.Ordinal) && Width(g, s, f, mc) <= width)
        {
            if (draw) Draw(g, s, f, c, x, y, res);
            return y + lh;
        }
        var lines = new List<string>();
        string line = "";
        foreach (var word in s.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            string next = line.Length == 0 ? word : line + " " + word;
            if (line.Length > 0 && Width(g, next, f, mc) > width)
            {
                lines.Add(line);
                if (!draw && lines.Count >= maxLines)
                    return y + maxLines * lh;
                line = word;
            }
            else line = next;
        }
        if (line.Length > 0) lines.Add(line);
        if (lines.Count > maxLines)
        {
            lines.RemoveRange(maxLines, lines.Count - maxLines);
            lines[^1] = Fit(g, lines[^1] + " …", f, width, mc);
            if (!lines[^1].EndsWith('…')) lines[^1] = lines[^1].TrimEnd(' ', '…') + "…";
        }
        if (draw)
        {
            for (int i = 0; i < lines.Count; i++)
                Draw(g, Fit(g, lines[i], f, width, mc), f, c, x, y + i * lh, res);
        }
        return y + lines.Count * lh;
    }

    internal static GraphicsPath Round(RectangleF r, float radius)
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

    private static void Fill(Graphics g, Color c, RectangleF r, float radius, PaintResources? res = null)
    {
        var brush = res?.Brush(c);
        if (brush is not null)
        {
            if (radius <= 0) g.FillRectangle(brush, r);
            else using (var path = Round(r, radius)) g.FillPath(brush, path);
            return;
        }
        using var owned = new SolidBrush(c);
        if (radius <= 0) g.FillRectangle(owned, r);
        else using (var path = Round(r, radius)) g.FillPath(owned, path);
    }

    private static void Rule(Graphics g, float x0, float x1, float y, PaintResources? res = null)
    {
        if (res is not null) { g.DrawLine(res.LinePen, x0, y, x1, y); return; }
        using var pen = new Pen(Line, 1);
        g.DrawLine(pen, x0, y, x1, y);
    }

    /// <summary>A rounded badge with white bold text; returns its width.</summary>
    private static float Badge(Graphics g, string text, Color fill, float x, float y, PaintResources? res = null, MeasureCache? mc = null)
    {
        float w = Width(g, text, BadgeFont, mc) + 14;
        Fill(g, fill, new RectangleF(x, y, w, 15), 7.5f, res);
        Draw(g, text, BadgeFont, Color.White, x + 7, y + 1.5f, res);
        return w;
    }

    private static void Chip(Graphics g, RectangleF r, Color dot, string text, float textW, string count, bool off, bool dashed = false, bool on = false, PaintResources? res = null)
    {
        int alpha = off ? 110 : 255;
        using (var path = Round(r, r.Height / 2))
        {
            var penColor = on ? Slate : Color.FromArgb(alpha, dashed ? Unchanged : Line);
            var back = on ? Track : off ? Color.FromArgb(alpha, Color.White) : Color.White;
            if (res is not null)
            {
                g.FillPath(res.Brush(back), path);
                g.DrawPath(res.Pen(penColor, 1, dashed), path);
            }
            else
            {
                using var fill = new SolidBrush(back);
                using var pen = new Pen(penColor, 1);
                if (dashed) pen.DashPattern = [3, 2];
                g.FillPath(fill, path);
                g.DrawPath(pen, path);
            }
        }
        Fill(g, Color.FromArgb(alpha, dot), new RectangleF(r.X + 7, r.Y + 5, 8, 8), 4, res);
        Draw(g, text, Small, Color.FromArgb(alpha, Ink), r.X + 19, r.Y + 3, res);
        Draw(g, count, Caps, Color.FromArgb(alpha, Ink), r.X + 19 + textW + 4, r.Y + 3.5f, res);
        if (off)
        {
            // Off: struck through as well as faded, so it reads at a glance.
            var strikeColor = Color.FromArgb(150, Muted);
            if (res is not null) g.DrawLine(res.Pen(strikeColor, 1), r.X + 6, r.Y + r.Height / 2, r.Right - 6, r.Y + r.Height / 2);
            else { using var pen = new Pen(strikeColor, 1); g.DrawLine(pen, r.X + 6, r.Y + r.Height / 2, r.Right - 6, r.Y + r.Height / 2); }
        }
    }

    private static void Button(Graphics g, RectangleF r, string text, Color border, Color back, Color ink, Font font, PaintResources? res = null, MeasureCache? mc = null)
    {
        using (var path = Round(r, 3))
        {
            if (res is not null)
            {
                g.FillPath(res.Brush(back), path);
                g.DrawPath(res.Pen(border, 1), path);
            }
            else
            {
                using var fill = new SolidBrush(back);
                using var pen = new Pen(border, 1);
                g.FillPath(fill, path);
                g.DrawPath(pen, path);
            }
        }
        float tw = Width(g, text, font, mc);
        float fh = res?.FontHeight(g, font) ?? font.GetHeight(g);
        Draw(g, text, font, ink, r.X + (r.Width - tw) / 2, r.Y + (r.Height - fh) / 2, res);
    }

    /// <summary>The resize grip: three diagonal strokes in the body's bottom-right corner.</summary>
    private void Grip(Graphics g, RectangleF body, PaintResources? res = null)
    {
        var r = new RectangleF(body.Right - 14, body.Bottom - 14, 13, 13);
        var pen = res?.Pen(Rgb(0x8b, 0x8b, 0x8b), 1.2f) ?? new Pen(Rgb(0x8b, 0x8b, 0x8b), 1.2f);
        try
        {
            for (int i = 0; i < 3; i++)
            {
                float o = 3 + i * 3.5f;
                g.DrawLine(pen, r.Right - o, r.Bottom - 1, r.Right - 1, r.Bottom - o);
            }
        }
        finally
        {
            if (res is null) pen.Dispose();
        }
        Hits.Add(new Hit(Part.Grip, RectangleF.Inflate(r, 3, 3), 0));
    }
}
