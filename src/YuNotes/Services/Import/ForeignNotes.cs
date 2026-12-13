using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Threading.Tasks;
using PDFtoImage;
using SkiaSharp;
using YuNotes.Models;

namespace YuNotes.Services.Import;

/// <summary>A note read from another app, and anything the user should know about what came through.</summary>
public sealed record ForeignImportResult(Document Document, string? Notice);

/// <summary>Thrown when a file can't be imported; the message is written for the user.</summary>
public sealed class ForeignImportException : Exception
{
    public ForeignImportException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>
/// Opens notes from other note apps — GoodNotes (.goodnotes) and Notability (.note) —
/// as YuNotes documents. Both are zip packages from iPad apps with no published format,
/// so each reader takes what it can recognise; see <see cref="NotabilityReader"/> and
/// <see cref="GoodNotesReader"/>.
/// </summary>
public static class ForeignNotes
{
    public const string GoodNotesExtension  = ".goodnotes";
    public const string NotabilityExtension = ".note";

    public static readonly string[] Extensions = { GoodNotesExtension, NotabilityExtension };

    public static bool IsForeign(string path)
    {
        var ext = Path.GetExtension(path);
        return ext.Equals(GoodNotesExtension, StringComparison.OrdinalIgnoreCase)
            || ext.Equals(NotabilityExtension, StringComparison.OrdinalIgnoreCase);
    }

    public static string AppName(string path)
        => Path.GetExtension(path).Equals(GoodNotesExtension, StringComparison.OrdinalIgnoreCase)
            ? "GoodNotes" : "Notability";

    /// <summary>Reads the file into a new document titled after it. Throws <see cref="ForeignImportException"/>.</summary>
    public static ForeignImportResult Read(string path)
    {
        ZipArchive zip;
        try { zip = ZipFile.OpenRead(path); }
        catch (InvalidDataException ex)
        {
            throw new ForeignImportException(
                $"“{Path.GetFileName(path)}” isn't a {AppName(path)} notebook YuNotes can read (it isn't a package).", ex);
        }
        using (zip)
        {
            ForeignImportResult result;
            try
            {
                result = Path.GetExtension(path).Equals(GoodNotesExtension, StringComparison.OrdinalIgnoreCase)
                    ? GoodNotesReader.Read(zip)
                    : NotabilityReader.Read(zip);
            }
            catch (ForeignImportException) { throw; }
            catch (Exception ex)
            {
                throw new ForeignImportException(
                    $"“{Path.GetFileName(path)}” couldn't be read: {ex.Message}", ex);
            }
            result.Document.Info.Title = Path.GetFileNameWithoutExtension(path);
            return result;
        }
    }

    // ── Shared helpers ──────────────────────────────────────────────────────

    // Page coordinates are 150 per inch (see PdfImportService); backgrounds are
    // rendered at twice that so zooming in stays sharp.
    internal const double CoordDpi = 150.0;
    private const int BitmapDpi = 300;

    /// <summary>A rendered PDF page: its image and its size in page coordinates.</summary>
    internal sealed record RenderedPage(byte[] Jpeg, double Width, double Height);

    internal static List<RenderedPage> RenderPdf(byte[] pdf)
    {
        int count = Conversion.GetPageCount(pdf);
        var pages = new RenderedPage[count];
        double scale = BitmapDpi / CoordDpi;
        Parallel.For(0, count, new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount }, i =>
        {
            using var bmp = Conversion.ToImage(pdf, page: (Index)i, options: new RenderOptions { Dpi = BitmapDpi });
            using var ms = new MemoryStream();
            bmp.Encode(ms, SKEncodedImageFormat.Jpeg, 90);
            pages[i] = new RenderedPage(ms.ToArray(), bmp.Width / scale, bmp.Height / scale);
        });
        return new List<RenderedPage>(pages);
    }

    /// <summary>Decodes any picture (PNG, JPEG, HEIC where Windows can) to PNG with its pixel size; null if unreadable.</summary>
    internal static (byte[] Png, int Width, int Height)? ToPng(byte[] data)
    {
        try
        {
            using var bmp = SKBitmap.Decode(data);
            if (bmp is null || bmp.Width <= 0 || bmp.Height <= 0) return null;
            using var img = SKImage.FromBitmap(bmp);
            using var png = img.Encode(SKEncodedImageFormat.Png, 100);
            return (png.ToArray(), bmp.Width, bmp.Height);
        }
        catch { return null; }
    }

    /// <summary>A page holding just this picture, fitted inside the margins.</summary>
    internal static NotePage PictureAsPage(byte[] png, int pxWidth, int pxHeight)
    {
        var page = new NotePage();
        double margin = 60;
        double maxW = page.Width - 2 * margin, maxH = page.Height - 2 * margin;
        double s = Math.Min(1.0, Math.Min(maxW / pxWidth, maxH / pxHeight));
        double w = pxWidth * s, h = pxHeight * s;
        page.Images.Add(new ImageElement
        {
            X = (page.Width - w) / 2, Y = margin, Width = w, Height = h, PngData = png
        });
        return page;
    }

    internal static byte[] ReadAll(ZipArchiveEntry e)
    {
        using var s = e.Open();
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    internal static bool IsPdf(byte[] d) => d.Length > 5 && d[0] == '%' && d[1] == 'P' && d[2] == 'D' && d[3] == 'F';

    internal static bool IsPicture(byte[] d)
        => d.Length > 8 && ((d[0] == 0x89 && d[1] == 'P' && d[2] == 'N' && d[3] == 'G')   // PNG
                         || (d[0] == 0xFF && d[1] == 0xD8)                                 // JPEG
                         || (d[4] == 'f' && d[5] == 't' && d[6] == 'y' && d[7] == 'p')     // HEIC
                         || (d[0] == 'G' && d[1] == 'I' && d[2] == 'F'));
}
