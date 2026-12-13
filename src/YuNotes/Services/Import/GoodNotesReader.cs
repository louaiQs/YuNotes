using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using Windows.UI;
using YuNotes.Models;

namespace YuNotes.Services.Import;

/// <summary>
/// Reads a GoodNotes notebook (.goodnotes). GoodNotes doesn't publish the format; what
/// is here follows community notes on it, checked against sample notebooks. It is a zip
/// of protobuf streams (see <see cref="ProtoMessage"/>):
///   index.events.pb      — the notebook's history: pages added, moved, deleted, and the
///                          paper each is on (a PDF attachment, a page in it, a size);
///   index.notes.pb       — the pages and their files;
///   index.attachments.pb — attachment ids and their files;
///   notes/               — a file per page, two messages per object: a header, then the
///                          object itself in a field whose number is its kind;
///   attachments/         — paper PDFs and pictures.
/// Ink, shapes and pictures come through. Text does not yet; the user is told.
/// </summary>
internal static class GoodNotesReader
{
    // Object kinds (the body's field number).
    private const int Picture = 1, Ink = 7, TextBox = 8, Fill = 9, TextDocument = 12,
                      Sticky = 20, TextBoxNew = 21, Connector = 22;

    private const string ExportHint =
        "To bring everything, open the notebook in GoodNotes, choose Share ▸ Export ▸ PDF, and open that PDF in YuNotes.";

    public static ForeignImportResult Read(ZipArchive zip)
    {
        List<PageRef> pages;
        try { pages = ReadPages(zip); }
        catch (InvalidDataException) { pages = new(); }
        if (pages.Count == 0) return AttachmentsOnly(zip);

        var files = new Attachments(zip);
        var doc = new Document();
        var lost = new Losses();
        foreach (var p in pages)
        {
            var page = NewPage(p, files);
            var objects = new List<ProtoMessage>();
            try
            {
                if (zip.GetEntry(p.File) is { } e) objects = ProtoMessage.ParseStream(ForeignNotes.ReadAll(e));
                else lost.Pages++;
            }
            catch (InvalidDataException) { lost.Pages++; }
            AddObjects(page, objects, files, lost);
            doc.Pages.Add(page);
        }
        return new ForeignImportResult(doc, lost.Notice());
    }

    // What couldn't come through, for the message after the import.
    private sealed class Losses
    {
        public int Text, Connectors, Unread, Pages;

        public string? Notice()
        {
            var parts = new List<string>();
            void Add(int n, string one, string many) { if (n > 0) parts.Add(n == 1 ? "1 " + one : $"{n} {many}"); }
            Add(Text, "text box or sticky note", "text boxes or sticky notes");
            Add(Connectors, "connector line", "connector lines");
            Add(Unread, "item YuNotes couldn't read", "items YuNotes couldn't read");
            Add(Pages, "page whose contents couldn't be read", "pages whose contents couldn't be read");
            if (parts.Count == 0) return null;
            return "Left out of this import: " + string.Join(", ", parts) + ".\n\n" + ExportHint;
        }
    }

    // ── Pages ───────────────────────────────────────────────────────────────

    private sealed record Paper(string? Attachment, int PdfPage, float Width, float Height);
    private sealed record PageRef(string File, Paper? Paper);

    // A value that can be changed later carries a version; the newest wins.
    private sealed class Latest
    {
        public string? Value { get; private set; }
        private ulong _version;

        public void Offer(ProtoMessage? register)
        {
            if (register?.Text(1) is not { } v) return;
            ulong version = register.Message(2)?.Number(1) ?? 0;
            if (Value is not null && version < _version) return;
            (Value, _version) = (v, version);
        }
    }

    private sealed class PageEvents
    {
        public readonly Latest Paper = new(), Position = new();
        public bool Deleted;
        public ulong DeletedVersion;
    }

    // Page ids in the history and in file names differ in their last digit.
    private static string Key(string id) => id.Length > 32 ? id[..32] : id;

    private static List<PageRef> ReadPages(ZipArchive zip)
    {
        var papers = new Dictionary<string, Paper>(StringComparer.OrdinalIgnoreCase);
        var events = new Dictionary<string, PageEvents>(StringComparer.OrdinalIgnoreCase);

        foreach (var m in Stream(zip, "index.events.pb"))
        {
            if (m.Message(2) is { } info && info.Text(2) is { } paperId)
            {
                var size = info.Message(8);
                papers[paperId] = new Paper(info.Text(4), (int)Math.Clamp(info.Number(5), 1, int.MaxValue) - 1,
                                            size?.Float(1) ?? 0, size?.Float(2) ?? 0);
                continue;
            }
            // 54 adds a page, 3 changes its paper, 55 moves it, 56 deletes or restores it.
            foreach (int op in new[] { 54, 3, 55, 56 })
            {
                if (m.Message(op) is not { } body || body.Text(2) is not { } id) continue;
                if (!events.TryGetValue(Key(id), out var page)) events[Key(id)] = page = new PageEvents();
                if (op is 54 or 3) page.Paper.Offer(body.Message(3));
                if (op == 54) page.Position.Offer(body.Message(4));
                if (op == 55) page.Position.Offer(body.Message(3));
                if (op == 56 && body.Message(3) is { } gone)
                {
                    ulong version = gone.Message(2)?.Number(1) ?? 0;
                    if (version >= page.DeletedVersion) (page.Deleted, page.DeletedVersion) = (gone.Number(1) != 0, version);
                }
            }
        }

        // Position is a text key made to sort by its bytes; a page without one stays
        // behind the others in the index's order.
        return Stream(zip, "index.notes.pb")
            .Select(m => (Id: m.Text(1), File: m.Text(2)))
            .Where(p => p.Id is not null && p.File is not null)
            .Select(p => (p.File, Events: events.GetValueOrDefault(Key(p.Id!))))
            .Where(p => p.Events is not { Deleted: true })
            .OrderBy(p => p.Events?.Position.Value is null)
            .ThenBy(p => p.Events?.Position.Value, StringComparer.Ordinal)
            .Select(p => new PageRef(p.File!,
                p.Events?.Paper.Value is { } paper ? papers.GetValueOrDefault(paper) : null))
            .ToList();
    }

    private static List<ProtoMessage> Stream(ZipArchive zip, string name)
        => zip.GetEntry(name) is { } e ? ProtoMessage.ParseStream(ForeignNotes.ReadAll(e)) : new();

    private static NotePage NewPage(PageRef p, Attachments files)
    {
        var page = new NotePage();   // A4 unless the paper says otherwise
        ForeignNotes.RenderedPage? pdf = p.Paper?.Attachment is { } id ? files.PdfPage(id, p.Paper.PdfPage) : null;
        if (p.Paper is { Width: > 50 and < 20000, Height: > 50 and < 20000 } paper)
        {
            page.Width = paper.Width * GoodNotesInk.Scale;
            page.Height = paper.Height * GoodNotesInk.Scale;
        }
        else if (pdf is not null)
        {
            page.Width = pdf.Width;
            page.Height = pdf.Height;
        }
        page.BackgroundPng = pdf?.Jpeg;
        return page;
    }

    // ── Objects on a page ───────────────────────────────────────────────────

    private sealed record Item(int Kind, ulong Order, ProtoMessage Body);

    private static void AddObjects(NotePage page, List<ProtoMessage> messages, Attachments files, Losses lost)
    {
        var items = new List<Item>();
        ProtoMessage? header = null;
        foreach (var m in messages)
        {
            // An object is a message with nothing but one sub-message; what comes before
            // it is its header, with the stacking order and whether it was deleted.
            if (m.Count != 1 || m.Bytes(m.FirstNumber) is null) { header = m; continue; }
            var h = header;
            header = null;
            if (h?.Number(3) == 1) continue;
            try
            {
                var body = m.Message(m.FirstNumber)!;
                if (body.Number(14) != 1) items.Add(new Item(m.FirstNumber, h?.Number(9) ?? 0, body));
            }
            catch (InvalidDataException) { lost.Unread++; }
        }

        // A shape's tint is an object of its own that names the shape.
        var fills = new Dictionary<string, Color>(StringComparer.OrdinalIgnoreCase);
        foreach (var i in items.Where(i => i.Kind == Fill))
        {
            try { if (i.Body.Text(5) is { } shape && i.Body.Message(7) is { } c) fills[shape] = ToColor(c); }
            catch (InvalidDataException) { lost.Unread++; }
        }

        foreach (var i in items.OrderBy(i => i.Order))
        {
            try
            {
                switch (i.Kind)
                {
                    case Ink: AddInk(page, i.Body, fills); break;
                    case Picture: if (!AddPicture(page, i.Body, files)) lost.Unread++; break;
                    case TextBox or TextDocument or Sticky or TextBoxNew: lost.Text++; break;
                    case Connector: lost.Connectors++; break;
                    case Fill: break;
                    default: lost.Unread++; break;
                }
            }
            catch (InvalidDataException) { lost.Unread++; }
        }
    }

    private static Color ToColor(ProtoMessage? c)
    {
        if (c is null) return Color.FromArgb(255, 0, 0, 0);
        static byte B(float v) => (byte)Math.Round(Math.Clamp(float.IsFinite(v) ? v : 0, 0f, 1f) * 255);
        return Color.FromArgb(c.Has(4) ? B(c.Float(4)) : (byte)255, B(c.Float(1)), B(c.Float(2)), B(c.Float(3)));
    }

    private static void AddInk(NotePage page, ProtoMessage body, Dictionary<string, Color> fills)
    {
        var color = ToColor(body.Message(4));
        bool highlighter = body.Number(5) == 1;
        // Moving a stroke leaves its points alone and records the shift here.
        var move = body.Message(6);
        float dx = move?.Float(1) ?? 0, dy = move?.Float(2) ?? 0;

        if (body.Bytes(2) is { } packed && AppleLz4.IsStream(packed.Span))
        {
            var strokes = GoodNotesInk.Decode(packed.Span, color, highlighter, dx, dy);
            bool tape = body.Bytes(20) is { IsEmpty: false };
            if (tape) page.Shapes.AddRange(strokes.Select(ToTape));
            else page.Strokes.AddRange(strokes);
        }
        if (body.Message(9) is { Count: > 0 } shape)
            AddShape(page, shape, color, highlighter, dx, dy,
                     body.Text(1) is { } id && fills.TryGetValue(id, out var f) ? f : null);
    }

    // GoodNotes' tape is a wide flat-ended stroke that hides what is under it until it is
    // tapped. YuNotes' tape does the same as a box, laid here along the stroke.
    private static ShapeElement ToTape(Stroke s)
    {
        InkPoint a = s.Points[0], b = s.Points[^1];
        float length = MathF.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Y - a.Y) * (b.Y - a.Y));
        var (ux, uy) = length > 0 ? ((b.X - a.X) / length, (b.Y - a.Y) / length) : (1f, 0f);
        float Along(InkPoint p) => (p.X - a.X) * ux + (p.Y - a.Y) * uy;
        float Across(InkPoint p) => (p.Y - a.Y) * ux - (p.X - a.X) * uy;
        float from = s.Points.Min(Along), to = s.Points.Max(Along);
        float top = s.Points.Min(Across) - s.Width / 2, bottom = s.Points.Max(Across) + s.Width / 2;
        float u = (from + to) / 2, v = (top + bottom) / 2;
        float cx = a.X + u * ux - v * uy, cy = a.Y + u * uy + v * ux;
        float w = MathF.Max(to - from, 4) / 2, h = (bottom - top) / 2;
        return new ShapeElement
        {
            Kind = ShapeKind.Tape, Color = s.Color, Filled = true, StrokeWidth = 0,
            X1 = cx - w, Y1 = cy - h, X2 = cx + w, Y2 = cy + h,
            Rotation = (float)ShapeGeometry.NormalizeDeg(MathF.Atan2(uy, ux) * 180 / MathF.PI),
        };
    }

    private static void AddShape(NotePage page, ProtoMessage shape, Color color, bool highlighter,
                                 float dx, float dy, Color? fill)
    {
        float width = shape.Float(15) * GoodNotesInk.PenWidth * GoodNotesInk.Scale;
        if (!float.IsFinite(width)) throw new InvalidDataException("GoodNotes shape has an impossible width.");
        width = MathF.Max(0.3f, width);

        (float X, float Y) Point(ProtoMessage? p)
        {
            float x = ((p?.Float(1) ?? 0) + dx) * GoodNotesInk.Scale, y = ((p?.Float(2) ?? 0) + dy) * GoodNotesInk.Scale;
            return float.IsFinite(x) && float.IsFinite(y) ? (x, y)
                : throw new InvalidDataException("GoodNotes shape has impossible coordinates.");
        }

        var box = shape.Message(3);
        if ((box ?? shape.Message(4)) is { } b)
        {
            // Center, then a rectangle's full size or an ellipse's radii, then the turn.
            var (cx, cy) = Point(b.Message(1));
            var size = b.Message(2);
            float half = (box is null ? 1f : 0.5f) * GoodNotesInk.Scale;
            float rx = (size?.Float(1) ?? 0) * half, ry = (size?.Float(2) ?? 0) * half, turn = b.Float(3);
            if (!float.IsFinite(rx) || !float.IsFinite(ry) || !float.IsFinite(turn))
                throw new InvalidDataException("GoodNotes shape has an impossible size.");
            ShapeElement Make(Color c, float w, bool filled) => new()
            {
                Kind = box is null ? ShapeKind.Ellipse : ShapeKind.Rectangle,
                X1 = cx - rx, Y1 = cy - ry, X2 = cx + rx, Y2 = cy + ry,
                Rotation = (float)ShapeGeometry.NormalizeDeg(turn * 180 / Math.PI),
                Color = c, StrokeWidth = w, Filled = filled
            };
            if (fill is { } tint) page.Shapes.Add(Make(tint, 0, true));
            page.Shapes.Add(Make(color, width, false));
            return;
        }

        var points = new List<(float X, float Y)>();
        bool smooth = false;
        if (shape.Message(1) is { } line) points = line.Messages(1).Select(Point).ToList();
        else if (shape.Message(2) is { } arc)
        {
            var (a, c, e) = (Point(arc.Message(1)), Point(arc.Message(2)), Point(arc.Message(3)));
            const int steps = 24;
            for (int i = 0; i <= steps; i++)
            {
                float t = (float)i / steps, u = 1 - t;
                points.Add((u * u * a.X + 2 * u * t * c.X + t * t * e.X, u * u * a.Y + 2 * u * t * c.Y + t * t * e.Y));
            }
            smooth = true;
        }
        if (points.Count < 2) throw new InvalidDataException("Unknown GoodNotes shape.");

        bool closed = points.Count > 3 && points[0] == points[^1];
        if (closed && fill is { } inside)
            for (int i = 1; i + 2 < points.Count; i++)
                page.Shapes.Add(Triangle(points[0], points[i], points[i + 1], inside, 0, true));

        if (points.Count == 2 && !highlighter)
            page.Shapes.Add(new ShapeElement
            {
                Kind = ShapeKind.Line, Color = color, StrokeWidth = width,
                X1 = points[0].X, Y1 = points[0].Y, X2 = points[1].X, Y2 = points[1].Y
            });
        else if (closed && points.Count == 4 && !highlighter)
            page.Shapes.Add(Triangle(points[0], points[1], points[2], color, width, false));
        else
        {
            // Pressure mode keeps corners: an even-width stroke would be rounded through them.
            var s = new Stroke
            {
                Kind = highlighter ? StrokeKind.Highlighter : StrokeKind.Pen,
                Color = color, Width = width, PressureMode = !smooth
            };
            for (int i = 0; i < points.Count; i++)
            {
                // A pressure stroke narrows toward a sharp turn; a point right beside
                // each corner keeps the sides at full width.
                if (!smooth && i > 0) s.Points.Add(Beside(points[i], points[i - 1]));
                s.Points.Add(new InkPoint(points[i].X, points[i].Y, 1f));
                if (!smooth && i < points.Count - 1) s.Points.Add(Beside(points[i], points[i + 1]));
            }
            page.Strokes.Add(s);
        }
    }

    private static InkPoint Beside((float X, float Y) corner, (float X, float Y) toward)
    {
        float dx = toward.X - corner.X, dy = toward.Y - corner.Y, length = MathF.Sqrt(dx * dx + dy * dy);
        float t = length > 0 ? MathF.Min(0.05f / length, 0.5f) : 0;
        return new InkPoint(corner.X + dx * t, corner.Y + dy * t, 1f);
    }

    private static ShapeElement Triangle((float X, float Y) a, (float X, float Y) b, (float X, float Y) c,
                                         Color color, float width, bool filled) => new()
    {
        Kind = ShapeKind.Triangle, Color = color, StrokeWidth = width, Filled = filled,
        X1 = a.X, Y1 = a.Y, X2 = b.X, Y2 = b.Y, X3 = c.X, Y3 = c.Y
    };

    private static bool AddPicture(NotePage page, ProtoMessage body, Attachments files)
    {
        if (body.Text(4) is not { } id || files.Picture(id) is not { } png) return false;
        var place = body.Message(3);
        var center = place?.Message(1);
        var size = place?.Message(2);
        if (center is null || size is null) return false;
        double w = size.Float(1) * GoodNotesInk.Scale, h = size.Float(2) * GoodNotesInk.Scale;
        double x = center.Float(1) * GoodNotesInk.Scale - w / 2, y = center.Float(2) * GoodNotesInk.Scale - h / 2;
        double turn = place!.Float(3) * 180 / Math.PI;
        if (!double.IsFinite(x + y + w + h + turn) || w <= 0 || h <= 0) return false;
        page.Images.Add(new ImageElement { X = x, Y = y, Width = w, Height = h, Rotation = turn, PngData = png });
        return true;
    }

    // ── Attachments ─────────────────────────────────────────────────────────

    private sealed class Attachments
    {
        private readonly ZipArchive _zip;
        private readonly Dictionary<string, string> _files = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, List<ForeignNotes.RenderedPage>?> _pdfs = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, byte[]?> _pictures = new(StringComparer.OrdinalIgnoreCase);

        public Attachments(ZipArchive zip)
        {
            _zip = zip;
            try
            {
                foreach (var m in Stream(zip, "index.attachments.pb"))
                    if (m.Text(1) is { } id && m.Text(2) is { } file) _files[id] = file;
            }
            catch (InvalidDataException) { }   // files are normally named after their id anyway
        }

        private byte[]? Read(string id)
            => _zip.GetEntry(_files.GetValueOrDefault(id) ?? "attachments/" + id) is { } e ? ForeignNotes.ReadAll(e) : null;

        public ForeignNotes.RenderedPage? PdfPage(string id, int index)
        {
            if (!_pdfs.TryGetValue(id, out var pages))
            {
                try { pages = Read(id) is { } d && ForeignNotes.IsPdf(d) ? ForeignNotes.RenderPdf(d) : null; }
                catch (Exception ex) { App.LogError(ex, "GoodNotes paper"); }
                _pdfs[id] = pages;
            }
            return pages is not null && index < pages.Count ? pages[index] : null;
        }

        public byte[]? Picture(string id)
        {
            if (!_pictures.TryGetValue(id, out var png))
            {
                var d = Read(id);
                // Some stickers are PDFs.
                if (d is not null && ForeignNotes.IsPdf(d)) d = PdfPage(id, 0)?.Jpeg;
                _pictures[id] = png = d is null ? null : ForeignNotes.ToPng(d)?.Png;
            }
            return png;
        }
    }

    // ── Fallback ────────────────────────────────────────────────────────────

    // Notebooks whose page list can't be read (GoodNotes 4, or a later format): what is
    // stored as ordinary PDFs and pictures, one after the other.
    private static ForeignImportResult AttachmentsOnly(ZipArchive zip)
    {
        var doc = new Document();
        foreach (var e in zip.Entries.Where(e => e.Length > 0 && e.Name.Length > 0 && !IsInkOrThumb(e.FullName))
                                     .OrderBy(e => IsAttachment(e.FullName) ? 0 : 1))
        {
            byte[] data;
            try { data = ForeignNotes.ReadAll(e); } catch { continue; }
            if (ForeignNotes.IsPdf(data))
            {
                try
                {
                    foreach (var p in ForeignNotes.RenderPdf(data))
                        doc.Pages.Add(new NotePage { Width = p.Width, Height = p.Height, BackgroundPng = p.Jpeg });
                }
                catch (Exception ex) { App.LogError(ex, "GoodNotes attachment"); }
            }
            else if (IsAttachment(e.FullName) && ForeignNotes.IsPicture(data) && ForeignNotes.ToPng(data) is { } png)
                doc.Pages.Add(ForeignNotes.PictureAsPage(png.Png, png.Width, png.Height));
        }

        if (doc.Pages.Count == 0)
            throw new ForeignImportException(
                "YuNotes can't read this GoodNotes notebook: its version may be too old or too new.\n\n" + ExportHint);
        return new ForeignImportResult(doc,
            "YuNotes couldn't read this notebook's handwriting, so only its PDFs and pictures were imported. " +
            "Its GoodNotes version may be too old or too new.\n\n" + ExportHint);
    }

    private static bool IsAttachment(string path)
        => ("/" + path.Replace('\\', '/')).Contains("/attachments/", StringComparison.OrdinalIgnoreCase);

    private static bool IsInkOrThumb(string path)
    {
        var p = path.Replace('\\', '/');
        return p.StartsWith("notes/", StringComparison.OrdinalIgnoreCase)
            || p.Contains("thumbnail", StringComparison.OrdinalIgnoreCase)
            || p.EndsWith(".pb", StringComparison.OrdinalIgnoreCase);
    }
}
