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

    [Fact]
    public void GoodNotes_Notebook_ImportsInkOnTheRightPages()
    {
        const string first = "AAAAAAAA-0000-0000-0000-00000000", second = "BBBBBBBB-0000-0000-0000-00000000",
                     gone = "CCCCCCCC-0000-0000-0000-00000000";
        var ink = Blob("vuA(v)A(S(uu))A(S(uuuu))", (ushort)1, 12f, new ushort[] { 0, 1, 0 },
                       2, new[] { 132f, 264f, 10f, 10f }, 1, new[] { 198f, 264f, 264f, 264f });

        var path = Path.Combine(_dir, "Physics.goodnotes");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            Write(zip, "attachments/PAPER", TwoPagePdf());
            Write(zip, "index.attachments.pb", Records(Pb((1, "PAPER"), (2, "attachments/PAPER"))));
            Write(zip, "index.notes.pb", Records(
                Pb((1, first + "0001"), (2, "notes/1")), Pb((1, second + "0001"), (2, "notes/2")), Pb((1, gone + "0001"), (2, "notes/3"))));
            byte[] Add(string id, string position) => Pb((54, Pb((2, id + "0002"),
                (3, Pb((1, "paper"), (2, Pb((1, 1)))) ), (4, Pb((1, position), (2, Pb((1, 1))))))));
            Write(zip, "index.events.pb", Records(
                Pb((2, Pb((2, "paper"), (4, "PAPER"), (5, 2), (8, Pb((1, 1320f), (2, 660f)))))),
                Add(first, "M"), Add(second, "P"), Add(gone, "Q"),
                // The second page was dragged to the front, the third one deleted.
                Pb((55, Pb((2, second + "0002"), (3, Pb((1, "A"), (2, Pb((1, 5)))))))),
                Pb((56, Pb((2, gone + "0002"), (3, Pb((1, 1), (2, Pb((1, 2))))))))));
            Write(zip, "notes/1", Records(
                Pb((1, "a"), (9, 1)), Pb((7, Pb((1, "a"), (2, ink), (4, Pb((1, 1f), (4, 1f))), (6, Pb((1, 132f)))))),
                Pb((1, "b"), (3, 1)), Pb((7, Pb((1, "b"), (2, ink)))),         // deleted
                Pb((1, "c"), (9, 2)), Pb((8, Pb((1, "c")))),                    // text
                Pb((1, "d"), (9, 3)), Pb((7, Pb((1, "d"), (4, Pb((4, 1f))), (9, Pb(
                    (4, Pb((1, Pb((1, 264f), (2, 264f))), (2, Pb((1, 132f), (2, 66f))), (3, MathF.PI / 2))), (15, 12f))))))));
            // A tape going straight down.
            var tape = Blob("vA(v)A(u)A(u)A(v)A(v)", (ushort)1, new ushort[] { 0, 1 },
                3, new[] { 132f, 132f, 22f }, 6, new[] { 132f, 198f, 22f, 132f, 264f, 22f });
            Write(zip, "notes/2", Records(Pb((1, "t")), Pb((7, Pb((1, "t"), (2, tape), (20, Pb((1, ""))))))));
        }

        var result = ForeignNotes.Read(path);
        Assert.Equal(2, result.Document.Pages.Count);
        // The page dragged to the front, with the tape: 150 long, 50 wide, centered on 150, 225.
        Assert.Empty(result.Document.Pages[0].Strokes);
        var strip = Assert.Single(result.Document.Pages[0].Shapes);
        Assert.Equal(YuNotes.Models.ShapeKind.Tape, strip.Kind);
        Assert.Equal((75f, 200f, 225f, 250f), (strip.X1, strip.Y1, strip.X2, strip.Y2));
        Assert.Equal(90, Math.Abs(strip.Rotation), 1);
        var page = result.Document.Pages[1];
        Assert.Equal(1500, page.Width, 1);
        Assert.Equal(750, page.Height, 1);
        Assert.NotNull(page.BackgroundPng);

        Assert.Equal(2, page.Strokes.Count);              // a line and a dot
        var line = page.Strokes[0];
        Assert.False(line.PressureMode);
        Assert.Equal(12.5f, line.Width, 2);
        Assert.Equal((255, 0, 0), (line.Color.R, line.Color.G, line.Color.B));
        Assert.Equal((300f, 300f), (line.Points[0].X, line.Points[0].Y));   // moved by 1 inch
        Assert.Equal((450f, 300f), (line.Points[^1].X, line.Points[^1].Y));
        Assert.Single(page.Strokes[1].Points);

        var ellipse = Assert.Single(page.Shapes);
        Assert.Equal((150f, 225f, 450f, 375f), (ellipse.X1, ellipse.Y1, ellipse.X2, ellipse.Y2));
        Assert.Equal(90, Math.Abs(ellipse.Rotation), 1);
        Assert.Contains("1 text box", result.Notice);
    }

    [Fact]
    public void GoodNotesInk_PressurePens()
    {
        var black = Windows.UI.Color.FromArgb(255, 0, 0, 0);
        // Older: x, y, half-width per node; bit 2 of a flag adds values to skip.
        var old = Blob("vA(v)A(u)A(u)A(v)A(v)", (ushort)1, new ushort[] { 4, 5, 1 },
            4, new[] { 0f, 0f, 1f, 9f }, 15, new[] { 5f, 0f, 2f, 10f, 0f, 3f, 9f, 9f, 9f, 15f, 0f, 4f, 20f, 0f, 4f });
        var s = Assert.Single(GoodNotesInk.Decode(old, black, false, 0, 0));
        Assert.True(s.PressureMode);
        Assert.Equal(8 * GoodNotesInk.Scale, s.Width, 3);
        Assert.Equal(new[] { 0.25f, 0.75f, 1f }, s.Points.Select(p => p.Pressure));
        Assert.Equal(20 * GoodNotesInk.Scale, s.Points[^1].X, 3);

        // Newer: half-widths come last and only where bit 1 is set.
        var recent = Blob("vuA(v)A(u)A(u)A(v)A(v)A(u)A(u)A(u)A(u)A(v)", (ushort)1, -1f, new ushort[] { 2, 3 },
            3, new[] { 0f, 0f, 1f }, 6, new[] { 5f, 0f, 10f, 0f, 2f, 2f },
            new ushort[0], new ushort[0], 0, new float[0], 0, new float[0], 0, new float[0], 0, new float[0], new ushort[0]);
        s = Assert.Single(GoodNotesInk.Decode(recent, black, false, 0, 0));
        Assert.Equal(new[] { 0.5f, 1f }, s.Points.Select(p => p.Pressure));
        Assert.Equal(10 * GoodNotesInk.Scale, s.Points[^1].X, 3);
    }

    [Fact]
    public void GoodNotesInk_ErasedCurve_StaysInsideWhatIsLeft()
    {
        // A curve from x 0 to 100 whose outline was cut down to the box 0..40 by ±5;
        // the half-width stored with it (30) no longer means anything.
        var box = new[] { 40f, -5f, 40f, 5f, 0f, 5f, 0f, -5f };
        var cubics = Enumerable.Range(0, 4).SelectMany(i =>
        {
            float x = box[i * 2], y = box[i * 2 + 1];
            float px = i == 0 ? 0 : box[i * 2 - 2], py = i == 0 ? -5 : box[i * 2 - 1];
            return new[] { px, py, x, y, x, y };
        }).ToArray();
        var blob = Blob("vuA(v)A(u)A(u)A(v)A(v)A(u)A(u)A(u)A(u)A(v)", (ushort)1, -1f, new ushort[] { 2, 3 },
            3, new[] { 0f, 0f, 30f }, 6, new[] { 50f, 0f, 100f, 0f, 30f, 30f },
            new ushort[] { 5 }, new ushort[] { 2, 4, 4, 4, 4 },
            2, new[] { 0f, -5f }, 0, new float[0], 24, cubics, 0, new float[0], new ushort[0]);
        var s = Assert.Single(GoodNotesInk.Decode(blob, Windows.UI.Color.FromArgb(255, 0, 0, 0), false, 0, 0));
        Assert.InRange(s.Width / GoodNotesInk.Scale, 9, 10.01f);
        Assert.All(s.Points, p => Assert.InRange(p.X / GoodNotesInk.Scale, 0, 40));
    }

    [Fact]
    public void AppleLz4_MatchesReachIntoEarlierBlocks()
    {
        var data = new List<byte>();
        void Add(params byte[] b) => data.AddRange(b);
        Add("bv4-"u8.ToArray()); Add(4, 0, 0, 0); Add("abcd"u8.ToArray());
        // One literal, then eight bytes copied from five back; the block ends on literals.
        var packed = new byte[] { 0x14, (byte)'-', 5, 0, 0x10, (byte)'!' };
        Add("bv41"u8.ToArray()); Add(10, 0, 0, 0); Add((byte)packed.Length, 0, 0, 0); Add(packed); Add("bv4$"u8.ToArray());
        Assert.Equal("abcd-abcd-abc!", Encoding.ASCII.GetString(AppleLz4.Decompress(data.ToArray())));
        Assert.Throws<InvalidDataException>(() => AppleLz4.Decompress(data.Take(20).ToArray()));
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

    // Protobuf: strings and byte arrays length-prefixed, floats fixed, the rest varints.
    private static byte[] Pb(params (int Field, object Value)[] fields)
    {
        var o = new List<byte>();
        foreach (var (field, value) in fields)
        {
            void Bytes(byte[] b) { Varint(o, field << 3 | 2); Varint(o, b.Length); o.AddRange(b); }
            switch (value)
            {
                case string t: Bytes(Encoding.UTF8.GetBytes(t)); break;
                case byte[] b: Bytes(b); break;
                case float f: Varint(o, field << 3 | 5); o.AddRange(BitConverter.GetBytes(f)); break;
                default: Varint(o, field << 3); Varint(o, (int)value); break;
            }
        }
        return o.ToArray();
    }

    private static byte[] Records(params byte[][] messages)
    {
        var o = new List<byte>();
        foreach (var m in messages) { Varint(o, m.Length); o.AddRange(m); }
        return o.ToArray();
    }

    private static void Varint(List<byte> o, int v)
    {
        for (; v > 127; v >>= 7) o.Add((byte)(v & 127 | 128));
        o.Add((byte)v);
    }

    // A GoodNotes stroke in an uncompressed LZ4 block. An int is the count of the float
    // array after it; ushort arrays bring their own.
    private static byte[] Blob(string signature, params object[] values)
    {
        var o = new List<byte>("tpl\0"u8.ToArray());
        o.AddRange(new byte[4]);
        o.AddRange(Encoding.ASCII.GetBytes(signature + "\0"));
        foreach (var v in values)
            switch (v)
            {
                case ushort n: o.AddRange(BitConverter.GetBytes(n)); break;
                case float f: o.AddRange(BitConverter.GetBytes(f)); break;
                case int n: o.AddRange(BitConverter.GetBytes(n)); break;
                case ushort[] a:
                    o.AddRange(BitConverter.GetBytes(a.Length));
                    foreach (var n in a) o.AddRange(BitConverter.GetBytes(n));
                    break;
                case float[] a: foreach (var f in a) o.AddRange(BitConverter.GetBytes(f)); break;
            }
        return "bv4-"u8.ToArray().Concat(BitConverter.GetBytes(o.Count)).Concat(o).Concat("bv4$"u8.ToArray()).ToArray();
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
