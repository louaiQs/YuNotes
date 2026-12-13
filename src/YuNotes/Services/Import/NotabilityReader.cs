using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO.Compression;
using System.Linq;
using Windows.UI;
using YuNotes.Models;

namespace YuNotes.Services.Import;

/// <summary>
/// Reads a Notability note (.note). The file is a zip holding a folder named after the
/// note with:
///   Session.plist — an NSKeyedArchiver binary plist; the handwriting is in the object
///                   with the keys curvespoints (float32 x,y pairs, all strokes in a row),
///                   curvesnumpoints (int32 points per stroke), curveswidth (float32 per
///                   stroke) and curvescolors (RGBA bytes per stroke);
///   PDFs/         — PDFs the note was written on;
///   Images/       — pictures added to the note.
/// Notability's canvas is one long scroll in points, about 574 wide, cut into
/// letter-shaped pages (or the PDF's pages). Strokes are placed on the page their
/// first point falls on, scaled to YuNotes' page size.
/// </summary>
internal static class NotabilityReader
{
    // Notability's default paper is 574 × 742.5 points (US Letter shrunk to the iPad's width).
    private const double PaperWidth = 574;
    private const double LetterAspect = 742.5 / 574;

    // One stroke as stored, in Notability canvas units.
    internal sealed record Curve(float[] Xs, float[] Ys, float Width, Color Color);

    public static ForeignImportResult Read(ZipArchive zip)
    {
        var session = zip.Entries
            .Where(e => e.Name.Equals("Session.plist", StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => e.FullName.Count(c => c == '/'))
            .FirstOrDefault()
            ?? throw new ForeignImportException(
                "This .note file isn't a Notability note (it has no Session.plist inside).");

        var curves = ReadCurves(ForeignNotes.ReadAll(session));

        var pdfPages = new List<ForeignNotes.RenderedPage>();
        foreach (var e in zip.Entries
                     .Where(e => InFolder(e, "PDFs") && e.Name.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                     .OrderBy(e => e.FullName, StringComparer.OrdinalIgnoreCase))
        {
            var bytes = ForeignNotes.ReadAll(e);
            if (ForeignNotes.IsPdf(bytes)) pdfPages.AddRange(ForeignNotes.RenderPdf(bytes));
        }

        var pictures = new List<(byte[] Png, int W, int H)>();
        foreach (var e in zip.Entries.Where(e => InFolder(e, "Images") && e.Length > 0)
                                     .OrderBy(e => e.FullName, StringComparer.OrdinalIgnoreCase))
        {
            if (ForeignNotes.ToPng(ForeignNotes.ReadAll(e)) is { } png) pictures.Add(png);
        }

        var doc = Build(curves, pdfPages);

        string? notice = null;
        if (pictures.Count > 0)
        {
            foreach (var (png, w, h) in pictures)
                doc.Pages.Add(ForeignNotes.PictureAsPage(png, w, h));
            notice = pictures.Count == 1
                ? "The picture in this note is on the last page: Notability doesn't say where it sat on the page."
                : $"The {pictures.Count} pictures in this note are on the last pages, one per page: Notability doesn't say where they sat.";
        }
        if (curves.Count == 0 && pdfPages.Count == 0 && pictures.Count == 0)
            notice = "No handwriting, PDF or pictures were found in this note. Typed text from Notability isn't imported yet.";
        return new ForeignImportResult(doc, notice);
    }

    private static bool InFolder(ZipArchiveEntry e, string folder)
    {
        var parts = e.FullName.Replace('\\', '/').Split('/');
        return parts.Length >= 2 && parts[..^1].Any(p => p.Equals(folder, StringComparison.OrdinalIgnoreCase))
               && e.Name.Length > 0;
    }

    /// <summary>Lays the strokes onto pages. Public to the tests through InternalsVisibleTo.</summary>
    internal static Document Build(List<Curve> curves, List<ForeignNotes.RenderedPage> pdfPages)
    {
        // The paper is normally 574 wide; a note with ink further right was wider.
        double paperW = PaperWidth;
        float maxX = 0;
        foreach (var c in curves) foreach (var x in c.Xs) if (x > maxX) maxX = x;
        if (maxX > paperW * 1.02) paperW = maxX * 1.02;

        var doc = new Document();
        var tops = new List<double>();      // page tops in Notability units
        var heights = new List<double>();   // page heights in Notability units

        void AddPage(ForeignNotes.RenderedPage? pdf)
        {
            var page = new NotePage();
            if (pdf is not null)
            {
                page.Width = pdf.Width;
                page.Height = pdf.Height;
                page.BackgroundPng = pdf.Jpeg;
            }
            else
            {
                page.Height = Math.Round(page.Width * LetterAspect);
            }
            double top = tops.Count == 0 ? 0 : tops[^1] + heights[^1];
            tops.Add(top);
            heights.Add(paperW * page.Height / page.Width);
            doc.Pages.Add(page);
        }

        foreach (var p in pdfPages) AddPage(p);
        if (doc.Pages.Count == 0) AddPage(null);

        foreach (var c in curves)
        {
            if (c.Xs.Length == 0) continue;
            double y0 = Math.Max(0, c.Ys[0]);
            while (y0 >= tops[^1] + heights[^1]) AddPage(null);
            int k = tops.Count - 1;
            while (k > 0 && y0 < tops[k]) k--;

            var page = doc.Pages[k];
            double s = page.Width / paperW;
            bool highlighter = c.Color.A < 200;
            var stroke = new Stroke
            {
                Kind = highlighter ? StrokeKind.Highlighter : StrokeKind.Pen,
                Color = c.Color,
                Width = (float)Math.Max(0.5, c.Width * s),
            };
            for (int i = 0; i < c.Xs.Length; i++)
                stroke.Points.Add(new InkPoint((float)(c.Xs[i] * s), (float)((c.Ys[i] - tops[k]) * s), 1f));
            page.Strokes.Add(stroke);
        }
        return doc;
    }

    /// <summary>Every stroke in a Session.plist.</summary>
    internal static List<Curve> ReadCurves(byte[] sessionPlist)
    {
        var root = BinaryPlist.Parse(sessionPlist) as Dictionary<string, object?>
                   ?? throw new ForeignImportException("This Notability note's Session.plist is damaged.");
        var objects = root.TryGetValue("$objects", out var o) ? o as List<object?> : null;
        var curves = new List<Curve>();
        if (objects is null) return curves;

        // The handwriting object sat at index 8 in the notes people have looked at, but
        // that's not guaranteed: take every object that carries curve data.
        foreach (var obj in objects)
        {
            if (obj is not Dictionary<string, object?> d || !d.ContainsKey("curvespoints")) continue;
            var points = Bytes(d, "curvespoints", objects);
            var counts = Bytes(d, "curvesnumpoints", objects);
            if (points is null || counts is null) continue;
            var widths = Bytes(d, "curveswidth", objects);
            var colors = Bytes(d, "curvescolors", objects);
            Decode(points, counts, widths, colors, curves);
        }
        return curves;
    }

    internal static void Decode(byte[] points, byte[] counts, byte[]? widths, byte[]? colors, List<Curve> into)
    {
        int totalPoints = points.Length / 8;
        int curveCount = counts.Length / 4;
        int at = 0;
        for (int i = 0; i < curveCount && at < totalPoints; i++)
        {
            int n = BinaryPrimitives.ReadInt32LittleEndian(counts.AsSpan(i * 4));
            if (n <= 0) continue;
            n = Math.Min(n, totalPoints - at);
            var xs = new float[n];
            var ys = new float[n];
            for (int j = 0; j < n; j++)
            {
                xs[j] = BinaryPrimitives.ReadSingleLittleEndian(points.AsSpan((at + j) * 8));
                ys[j] = BinaryPrimitives.ReadSingleLittleEndian(points.AsSpan((at + j) * 8 + 4));
            }
            at += n;
            if (xs.Any(v => !float.IsFinite(v)) || ys.Any(v => !float.IsFinite(v))) continue;

            float width = widths is not null && widths.Length >= (i + 1) * 4
                ? BinaryPrimitives.ReadSingleLittleEndian(widths.AsSpan(i * 4)) : 1.5f;
            if (!float.IsFinite(width) || width <= 0 || width > 200) width = 1.5f;

            var color = colors is not null && colors.Length >= (i + 1) * 4
                ? Color.FromArgb(colors[i * 4 + 3], colors[i * 4], colors[i * 4 + 1], colors[i * 4 + 2])
                : Color.FromArgb(255, 0, 0, 0);
            if (color.A == 0) color = Color.FromArgb(255, color.R, color.G, color.B);

            into.Add(new Curve(xs, ys, width, color));
        }
    }

    // A value may be stored inline, behind a UID into $objects, or wrapped as NSData.
    private static byte[]? Bytes(Dictionary<string, object?> d, string key, List<object?> objects)
    {
        if (!d.TryGetValue(key, out var v)) return null;
        for (int hop = 0; hop < 4; hop++)
        {
            if (v is PlistUid u && u.Index >= 0 && u.Index < objects.Count) v = objects[u.Index];
            else if (v is Dictionary<string, object?> w && w.TryGetValue("NS.data", out var inner)) v = inner;
            else break;
        }
        return v as byte[];
    }
}
