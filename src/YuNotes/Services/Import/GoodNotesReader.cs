using System;
using System.Collections.Generic;
using System.IO.Compression;
using System.Linq;
using YuNotes.Models;

namespace YuNotes.Services.Import;

/// <summary>
/// Reads a GoodNotes notebook (.goodnotes). The file is a zip: the PDFs and pictures a
/// notebook was built from are stored as they are (under attachments/), but the
/// handwriting is kept in GoodNotes' own compressed records (notes/), whose format
/// GoodNotes hasn't published. So the pages and pictures come through, and the user is
/// told how to bring the handwriting too: export from GoodNotes as PDF, which YuNotes
/// opens with every stroke.
/// </summary>
internal static class GoodNotesReader
{
    public const string HandwritingNotice =
        "GoodNotes keeps handwriting in a private format that YuNotes can't read, so this import has the " +
        "notebook's pages and pictures without your writing.\n\nTo bring the handwriting too, open the notebook " +
        "in GoodNotes, choose Share ▸ Export ▸ PDF, and open that PDF in YuNotes.";

    public static ForeignImportResult Read(ZipArchive zip)
    {
        var doc = new Document();
        int pdfs = 0, pictures = 0;

        // Attachments first, in the order the package lists them; then any PDF stored
        // elsewhere (older GoodNotes versions) that isn't a thumbnail or the ink records.
        var entries = zip.Entries
            .Where(e => e.Length > 0 && e.Name.Length > 0 && !IsInkOrThumb(e.FullName))
            .OrderBy(e => IsAttachment(e.FullName) ? 0 : 1)
            .ToList();

        foreach (var e in entries)
        {
            byte[] data;
            try { data = ForeignNotes.ReadAll(e); } catch { continue; }
            if (ForeignNotes.IsPdf(data))
            {
                List<ForeignNotes.RenderedPage> pages;
                try { pages = ForeignNotes.RenderPdf(data); } catch { continue; }
                foreach (var p in pages)
                    doc.Pages.Add(new NotePage { Width = p.Width, Height = p.Height, BackgroundPng = p.Jpeg });
                pdfs++;
            }
            else if (IsAttachment(e.FullName) && ForeignNotes.IsPicture(data)
                     && ForeignNotes.ToPng(data) is { } png)
            {
                doc.Pages.Add(ForeignNotes.PictureAsPage(png.Png, png.Width, png.Height));
                pictures++;
            }
        }

        if (doc.Pages.Count == 0)
            throw new ForeignImportException(
                "This GoodNotes notebook has only handwriting, which is stored in a private format YuNotes can't read.\n\n" +
                "To open it in YuNotes, open the notebook in GoodNotes, choose Share ▸ Export ▸ PDF, " +
                "and open that PDF in YuNotes: your handwriting comes along.");

        return new ForeignImportResult(doc, HandwritingNotice);
    }

    private static bool IsAttachment(string path)
        => path.Replace('\\', '/').StartsWith("attachments/", StringComparison.OrdinalIgnoreCase)
           || path.Replace('\\', '/').Contains("/attachments/", StringComparison.OrdinalIgnoreCase);

    private static bool IsInkOrThumb(string path)
    {
        var p = path.Replace('\\', '/');
        return p.StartsWith("notes/", StringComparison.OrdinalIgnoreCase)
            || p.StartsWith("thumbnails/", StringComparison.OrdinalIgnoreCase)
            || p.Contains("thumbnail", StringComparison.OrdinalIgnoreCase)
            || p.EndsWith(".pb", StringComparison.OrdinalIgnoreCase);
    }
}
