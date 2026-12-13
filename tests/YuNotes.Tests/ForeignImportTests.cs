using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Microsoft.Data.Sqlite;
using PdfSharp.Pdf;
using Xunit;
using YuNotes.Services;
using YuNotes.Services.Import;

namespace YuNotes.Tests;

// Importing notes from GoodNotes (.goodnotes) and Notability (.note): the packages
// here are built by hand in the layout those apps use, then read with the real
// readers and written as YuNotes PDFs that must reopen with the same content.
public sealed class ForeignImportTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "yunotes-import-tests-" + Guid.NewGuid().ToString("N"));

    public ForeignImportTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    // ── Binary plist ────────────────────────────────────────────────────────

    [Fact]
    public void BinaryPlist_ReadsNestedValues()
    {
        var bytes = PlistWriter.Write(new Dictionary<string, object>
        {
            ["name"] = "Héllo",
            ["n"] = 300L,
            ["list"] = new List<object> { "a", new byte[] { 1, 2, 3 }, new PlistUid(7) },
            ["f"] = 1.5,
            ["yes"] = true,
        });
        var root = Assert.IsType<Dictionary<string, object?>>(BinaryPlist.Parse(bytes));
        Assert.Equal("Héllo", root["name"]);
        Assert.Equal(300L, root["n"]);
        Assert.Equal(1.5, root["f"]);
        Assert.Equal(true, root["yes"]);
        var list = Assert.IsType<List<object?>>(root["list"]);
        Assert.Equal("a", list[0]);
        Assert.Equal(new byte[] { 1, 2, 3 }, list[1]);
        Assert.Equal(new PlistUid(7), list[2]);
    }

    [Fact]
    public void BinaryPlist_RejectsGarbage()
    {
        Assert.Throws<FormatException>(() => BinaryPlist.Parse(Encoding.ASCII.GetBytes("not a plist at all, really not")));
        var damaged = PlistWriter.Write(new Dictionary<string, object> { ["a"] = "b" });
        damaged[^1] = 0xFF;   // offset table points past the end
        Assert.ThrowsAny<FormatException>(() => BinaryPlist.Parse(damaged));
    }

    // ── Notability ──────────────────────────────────────────────────────────

    [Fact]
    public void Notability_StrokesLandOnTheRightPages()
    {
        // Two strokes on page 1, one 800 points down (page 2 of a 742.5-tall paper).
        var path = MakeNotabilityNote("Lecture 3", new[]
        {
            (new[] { (10f, 10f), (100f, 20f), (200f, 40f) }, 2f, (byte)255, (byte)0, (byte)0, (byte)255),
            (new[] { (50f, 300f), (60f, 310f) }, 1.5f, (byte)0, (byte)0, (byte)0, (byte)255),
            (new[] { (20f, 800f), (40f, 810f) }, 8f, (byte)255, (byte)230, (byte)0, (byte)100),
        });

        var result = ForeignNotes.Read(path);
        var doc = result.Document;
        Assert.Equal("Lecture 3", doc.Info.Title);
        Assert.Equal(2, doc.Pages.Count);
        Assert.Equal(2, doc.Pages[0].Strokes.Count);
        Assert.Single(doc.Pages[1].Strokes);

        double s = doc.Pages[0].Width / 574.0;
        var red = doc.Pages[0].Strokes[0];
        Assert.Equal(3, red.Points.Count);
        Assert.Equal(255, red.Color.R);
        Assert.Equal(0, red.Color.G);
        Assert.Equal(100 * s, red.Points[1].X, 3);
        Assert.Equal(20 * s, red.Points[1].Y, 3);
        Assert.Equal(2 * s, red.Width, 3);

        // The see-through yellow stroke is a highlighter, measured from page 2's top.
        var hl = doc.Pages[1].Strokes[0];
        Assert.Equal(Models.StrokeKind.Highlighter, hl.Kind);
        Assert.Equal((800 - 742.5) * s, hl.Points[0].Y, 2);
    }

    [Fact]
    public void Notability_ImportWritesAPdfThatReopensWithTheInk()
    {
        var path = MakeNotabilityNote("Ink", new[]
        {
            (new[] { (10f, 10f), (100f, 20f) }, 2f, (byte)0, (byte)0, (byte)255, (byte)255),
        });
        var result = ForeignNotes.Read(path);
        var dest = Path.Combine(_dir, "Ink.pdf");
        var container = new PdfContainerService();
        new DocumentService().CreatePdfFrom(result.Document, dest, container);

        Assert.True(File.Exists(dest));
        var reopened = new DocumentService().OpenPdfContainer(dest, container, new PdfImportService());
        Assert.Equal("Ink", reopened.Info.Title);
        var stroke = Assert.Single(reopened.Pages[0].Strokes);
        Assert.Equal(2, stroke.Points.Count);
        Assert.Equal(255, stroke.Color.B);
    }

    [Fact]
    public void Notability_WithoutSessionPlist_IsRefused()
    {
        var path = Path.Combine(_dir, "other.note");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
            Write(zip, "Something/readme.txt", Encoding.UTF8.GetBytes("hi"));
        var ex = Assert.Throws<ForeignImportException>(() => ForeignNotes.Read(path));
        Assert.Contains("Session.plist", ex.Message);
    }

    [Fact]
    public void NotAZip_IsRefusedWithAMessage()
    {
        var path = Path.Combine(_dir, "plain.note");
        File.WriteAllText(path, "just some text");
        var ex = Assert.Throws<ForeignImportException>(() => ForeignNotes.Read(path));
        Assert.Contains("Notability", ex.Message);
    }

    // ── GoodNotes ───────────────────────────────────────────────────────────

    [Fact]
    public void GoodNotes_AttachedPdfBecomesPages()
    {
        var path = Path.Combine(_dir, "Biology.goodnotes");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            Write(zip, "schema.pb", new byte[] { 8, 1 });
            Write(zip, "notes/0A1B2C", new byte[] { 1, 2, 3, 4 });
            Write(zip, "attachments/3F9E", TwoPagePdf());
        }

        var result = ForeignNotes.Read(path);
        Assert.Equal("Biology", result.Document.Info.Title);
        Assert.Equal(2, result.Document.Pages.Count);
        Assert.All(result.Document.Pages, p => Assert.NotNull(p.BackgroundPng));
        // A4 at 150 per inch: 595 pt wide → about 1240.
        Assert.InRange(result.Document.Pages[0].Width, 1230, 1250);
        Assert.Contains("Export", result.Notice);   // says how to bring the handwriting
    }

    [Fact]
    public void GoodNotes_HandwritingOnly_ExplainsHowToExport()
    {
        var path = Path.Combine(_dir, "Ink only.goodnotes");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            Write(zip, "notes/0A1B2C", new byte[] { 1, 2, 3, 4 });
            Write(zip, "thumbnail.jpg", new byte[] { 0xFF, 0xD8, 0, 0, 0, 0, 0, 0, 0, 0 });
        }
        var ex = Assert.Throws<ForeignImportException>(() => ForeignNotes.Read(path));
        Assert.Contains("PDF", ex.Message);
    }

    [Theory]
    [InlineData("a.goodnotes", true)]
    [InlineData("a.NOTE", true)]
    [InlineData("a.pdf", false)]
    [InlineData("a.notes", false)]
    public void IsForeign_ByExtension(string name, bool expected)
        => Assert.Equal(expected, ForeignNotes.IsForeign(name));

    // ── Builders ────────────────────────────────────────────────────────────

    private string MakeNotabilityNote(string name,
        (ValueTuple<float, float>[] Pts, float Width, byte R, byte G, byte B, byte A)[] curves)
    {
        var pts = new List<byte>();
        var counts = new List<byte>();
        var widths = new List<byte>();
        var colors = new List<byte>();
        foreach (var c in curves)
        {
            foreach (var (x, y) in c.Pts) { pts.AddRange(BitConverter.GetBytes(x)); pts.AddRange(BitConverter.GetBytes(y)); }
            counts.AddRange(BitConverter.GetBytes(c.Pts.Length));
            widths.AddRange(BitConverter.GetBytes(c.Width));
            colors.AddRange(new[] { c.R, c.G, c.B, c.A });
        }
        // NSKeyedArchiver shape: the points sit behind a UID, like Notability stores them.
        var plist = PlistWriter.Write(new Dictionary<string, object>
        {
            ["$archiver"] = "NSKeyedArchiver",
            ["$objects"] = new List<object>
            {
                "$null",
                new Dictionary<string, object>
                {
                    ["curvespoints"]    = new PlistUid(2),
                    ["curvesnumpoints"] = counts.ToArray(),
                    ["curveswidth"]     = widths.ToArray(),
                    ["curvescolors"]    = colors.ToArray(),
                    ["numcurves"]       = (long)curves.Length,
                },
                pts.ToArray(),
            },
        });

        var path = Path.Combine(_dir, name + ".note");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        Write(zip, $"{name}/Session.plist", plist);
        Write(zip, $"{name}/metadata.plist", PlistWriter.Write(new Dictionary<string, object> { ["k"] = "v" }));
        return path;
    }

    private static void Write(ZipArchive zip, string name, byte[] data)
    {
        using var s = zip.CreateEntry(name).Open();
        s.Write(data);
    }

    private static byte[] TwoPagePdf()
    {
        using var doc = new PdfDocument();
        for (int i = 0; i < 2; i++)
        {
            var page = doc.AddPage();
            page.Width = PdfSharp.Drawing.XUnit.FromPoint(595);
            page.Height = PdfSharp.Drawing.XUnit.FromPoint(842);
            using var g = PdfSharp.Drawing.XGraphics.FromPdfPage(page);
            g.DrawRectangle(PdfSharp.Drawing.XBrushes.LightBlue, 50, 50, 200, 100);
        }
        using var ms = new MemoryStream();
        doc.Save(ms);
        return ms.ToArray();
    }

    // A small bplist00 writer, enough for the tests: dicts, arrays, strings,
    // ints, doubles, bools, data and UIDs.
    private static class PlistWriter
    {
        public static byte[] Write(object root)
        {
            var objects = new List<byte[]>();
            int Add(object o)
            {
                int index = objects.Count;
                objects.Add(Array.Empty<byte>());
                objects[index] = Encode(o, Add);
                return index;
            }
            Add(root);
            if (objects.Count > 255) throw new InvalidOperationException("Test plist too big for 1-byte refs.");

            var ms = new MemoryStream();
            ms.Write(Encoding.ASCII.GetBytes("bplist00"));
            var offsets = new List<long>();
            foreach (var o in objects) { offsets.Add(ms.Position); ms.Write(o); }
            long table = ms.Position;
            foreach (var off in offsets) ms.Write(BigEndian((ulong)off, 4));
            ms.Write(new byte[6]);
            ms.WriteByte(4);   // offset size
            ms.WriteByte(1);   // ref size
            ms.Write(BigEndian((ulong)objects.Count, 8));
            ms.Write(BigEndian(0, 8));
            ms.Write(BigEndian((ulong)table, 8));
            return ms.ToArray();
        }

        private static byte[] Encode(object o, Func<object, int> add)
        {
            var ms = new MemoryStream();
            switch (o)
            {
                case bool b: ms.WriteByte(b ? (byte)0x09 : (byte)0x08); break;
                case long l: ms.WriteByte(0x13); ms.Write(BigEndian((ulong)l, 8)); break;
                case double d: ms.WriteByte(0x23); ms.Write(BigEndian((ulong)BitConverter.DoubleToInt64Bits(d), 8)); break;
                case PlistUid u: ms.WriteByte(0x80); ms.WriteByte((byte)u.Index); break;
                case byte[] data: Header(ms, 0x4, data.Length); ms.Write(data); break;
                case string s when s.All(c => c < 128):
                    Header(ms, 0x5, s.Length); ms.Write(Encoding.ASCII.GetBytes(s)); break;
                case string s:
                    Header(ms, 0x6, s.Length); ms.Write(Encoding.BigEndianUnicode.GetBytes(s)); break;
                case List<object> list:
                {
                    var refs = list.Select(add).ToList();
                    Header(ms, 0xA, refs.Count);
                    foreach (var r in refs) ms.WriteByte((byte)r);
                    break;
                }
                case Dictionary<string, object> dict:
                {
                    var keys = dict.Keys.Select(k => add(k)).ToList();
                    var vals = dict.Values.Select(add).ToList();
                    Header(ms, 0xD, keys.Count);
                    foreach (var r in keys) ms.WriteByte((byte)r);
                    foreach (var r in vals) ms.WriteByte((byte)r);
                    break;
                }
                default: throw new NotSupportedException(o.GetType().Name);
            }
            return ms.ToArray();
        }

        private static void Header(Stream ms, int type, int len)
        {
            if (len < 15) { ms.WriteByte((byte)((type << 4) | len)); return; }
            ms.WriteByte((byte)((type << 4) | 0xF));
            ms.WriteByte(0x12);   // 4-byte int follows
            ms.Write(BigEndian((ulong)len, 4));
        }

        private static byte[] BigEndian(ulong v, int size)
        {
            var b = new byte[size];
            for (int i = size - 1; i >= 0; i--) { b[i] = (byte)v; v >>= 8; }
            return b;
        }
    }
}
