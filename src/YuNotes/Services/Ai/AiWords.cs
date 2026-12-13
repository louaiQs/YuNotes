using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using YuNotes.Tools;

namespace YuNotes.Services.Ai;

/// <summary>A word on a page with the number the AI refers to it by. Line
/// counts the lines of writing from the top of the page.</summary>
public sealed record AiWord(int Number, int Page, int Line, string Text, Bbox Box);

/// <summary>
/// Numbers everything written on a page, in reading order. The AI answers with
/// these numbers instead of positions on the picture, so tape and highlights
/// always land on real writing, never slightly beside it.
/// </summary>
public static class AiWords
{
    /// <summary>Stands in for writing Windows couldn't read (mostly formulas):
    /// the AI sees on the picture what it says.</summary>
    public const string Unread = "?";
    private const int MaxPerPage = 700;

    /// <param name="words">Recognized, PDF and typed words.</param>
    /// <param name="strokes">Bounds of every pen stroke; the ones no word accounts for are grouped into "?" words.</param>
    /// <param name="tape">Bounds of the tape on the page. Words under it are left out.</param>
    public static List<AiWord> Build(int page, IEnumerable<TextBox> words, IEnumerable<Bbox> strokes, IReadOnlyList<Bbox> tape, int firstNumber)
    {
        // A PDF builds tall brackets from pieces that are no readable characters.
        var items = words.Where(w => w.W > 0 && w.H > 0 && !w.T.All(c => char.IsWhiteSpace(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.PrivateUse))
                         .Select(w => (Text: w.T.Trim(), Box: new Bbox(w.X, w.Y, w.W, w.H), Kind: w.K)).ToList();
        // Windows sometimes puts far-apart strokes into one word, whose box then
        // reaches over half the page. Its strokes are grouped again below instead.
        var written = items.Where(i => i.Kind == TextSource.Handwriting).Select(i => i.Box.H).ToList();
        if (written.Count >= 5)
        {
            float em = Median(written);
            items.RemoveAll(i => i.Kind == TextSource.Handwriting && i.Box.H > em * 2.5f && i.Box.W > em * 2.5f);
        }
        items.AddRange(GroupUnread(strokes, items.Where(i => i.Kind == TextSource.Handwriting).Select(i => i.Box).ToList()).Select(b => (Unread, b, TextSource.Handwriting)));
        items.RemoveAll(i => tape.Any(t => Share(i.Box, t) > 0.4f));

        var result = new List<AiWord>();
        int line = 0;
        // Writing next to or between printed text is a line of its own.
        foreach (var row in items.GroupBy(i => i.Kind).SelectMany(k => Lines(k, i => i.Box)).OrderBy(r => r.Min(i => i.Box.Y)))
        {
            foreach (var (text, box, _) in row.OrderBy(i => i.Box.X))
            {
                if (result.Count >= MaxPerPage) return result;
                result.Add(new AiWord(firstNumber + result.Count, page, line, text, box));
            }
            line++;
        }
        return result;
    }

    private static float Median(IEnumerable<float> values)
    {
        var v = values.OrderBy(x => x).ToList();
        return v.Count == 0 ? 0 : v[v.Count / 2];
    }

    /// <summary>Things side by side that share at least half their height form a
    /// line, so the rows of a matrix belong to the line its brackets stand in.
    /// A wide gap starts another line. Lines come top to bottom.</summary>
    internal static List<List<T>> Lines<T>(IEnumerable<T> items, Func<T, Bbox> box)
    {
        var all = items.ToList();
        if (all.Count == 0) return new();
        float em = Median(all.Select(i => box(i).H));
        // Dots, minus signs and accents reach into the line above or below. They
        // never join two lines, and go to the nearest one afterwards.
        var big = all.Where(i => box(i).H >= em * 0.45f).OrderBy(i => box(i).X).ToList();
        var lines = new List<List<T>>();
        foreach (var i in big)
        {
            var b = box(i);
            var joined = lines.Where(l => l.Any(o => Beside(box(o), b))).ToList();
            var line = new List<T> { i };
            foreach (var l in joined) { line.AddRange(l); lines.Remove(l); }
            lines.Add(line);
        }
        foreach (var i in all.Where(i => box(i).H < em * 0.45f))
        {
            var b = box(i);
            var near = lines.Select(l => (Line: l, Far: l.Min(o => Distance(box(o), b)))).OrderBy(x => x.Far).FirstOrDefault();
            if (near.Line is not null && near.Far <= em * 1.5f) near.Line.Add(i);
            else lines.Add(new List<T> { i });
        }
        return lines.OrderBy(l => l.Min(i => box(i).Y)).ToList();

        bool Beside(Bbox a, Bbox b)
        {
            float shared = Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Y, b.Y), low = Math.Min(a.H, b.H);
            if (shared < low * 0.5f) return false;
            // A tall sign, like an integral, only counts for what is right next to it.
            float reach = Math.Max(a.H, b.H) > em * 2 ? em * 1.6f : em * 3;
            return Math.Max(a.X, b.X) - Math.Min(a.Right, b.Right) <= reach;
        }
        // Up and down counts more: a minus belongs to the words beside it.
        static float Distance(Bbox a, Bbox b)
        {
            float dx = Math.Max(0, Math.Max(a.X, b.X) - Math.Min(a.Right, b.Right)), dy = Math.Max(0, Math.Max(a.Y, b.Y) - Math.Min(a.Bottom, b.Bottom));
            return dx + dy * 3 + Math.Abs(a.Center.Y - b.Center.Y) * 0.25f;
        }
    }

    /// <summary>The lines of writing with the box around each.</summary>
    public static List<(int Line, Bbox Box)> LineBoxes(IEnumerable<AiWord> words) =>
        words.GroupBy(w => w.Line).Select(l => (l.Key, l.Select(w => w.Box).Aggregate(Bbox.Union))).ToList();

    // Strokes outside every recognized word, joined with their neighbours.
    // Drawings (much taller than the writing) and stray dots are left out.
    private static List<Bbox> GroupUnread(IEnumerable<Bbox> strokes, List<Bbox> words)
    {
        var left = strokes.Where(s => !words.Any(w => Share(s, w) > 0.5f || w.Contains(s.Center.X, s.Center.Y))).ToList();
        if (left.Count == 0 || left.Count > 4000) return new();
        var heights = (words.Count >= 3 ? words.Select(w => w.H) : left.Select(s => s.H).Where(h => h > 6)).OrderBy(h => h).ToList();
        float em = heights.Count == 0 ? 30f : Math.Clamp(heights[heights.Count / 2], 14f, 90f);
        float gapX = em * 0.55f, gapY = em * 0.2f;

        var groups = new List<Bbox>();
        foreach (var s in left.OrderBy(s => s.X))
        {
            var g = s;
            // Joining two groups can bring a third within reach: repeat until settled.
            for (int i = groups.FindIndex(o => Near(o, g)); i >= 0; i = groups.FindIndex(o => Near(o, g)))
            {
                g = Bbox.Union(g, groups[i]);
                groups.RemoveAt(i);
            }
            groups.Add(g);
        }
        return groups.Where(g => g.H <= em * 5 && (g.W >= em * 0.4f || g.H >= em * 0.6f)).ToList();

        bool Near(Bbox a, Bbox b) =>
            a.X - gapX <= b.Right && b.X - gapX <= a.Right && a.Y - gapY <= b.Bottom && b.Y - gapY <= a.Bottom;
    }

    /// <summary>How much of `a` lies inside `b`, 0 to 1.</summary>
    internal static float Share(Bbox a, Bbox b)
    {
        float w = Math.Min(a.Right, b.Right) - Math.Max(a.X, b.X), h = Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Y, b.Y);
        return w <= 0 || h <= 0 ? 0 : w * h / Math.Max(1f, a.W * a.H);
    }

    /// <summary>What each line says, after the line number it is cited by.</summary>
    public static string DescribeLines(IEnumerable<AiWord> words) =>
        string.Join('\n', words.GroupBy(w => w.Line).Select(l =>
            $"{l.Key + 1}: {string.Join(' ', l.Select(w => w.Text)).Replace('\n', ' ').Replace('\r', ' ')}"));

    /// <summary>The words as the AI gets them: one line of writing per line,
    /// each word with its number.</summary>
    public static string Describe(IEnumerable<AiWord> words)
    {
        var sb = new StringBuilder();
        int line = -1;
        foreach (var w in words)
        {
            if (line >= 0) sb.Append(w.Line == line ? ' ' : '\n');
            line = w.Line;
            sb.Append(w.Number).Append(':').Append(w.Text.Replace('\n', ' ').Replace('\r', ' '));
        }
        return sb.ToString();
    }

    /// <summary>Boxes that cover words `first` to `last`: one per line, split
    /// where there is a wide gap so nothing in between (another column, a
    /// drawing) is covered. Empty when the numbers make no sense.</summary>
    public static List<Bbox> Cover(IReadOnlyList<AiWord> words, int first, int last)
    {
        var picked = words.Where(w => w.Number >= first && w.Number <= last).ToList();
        var result = new List<Bbox>();
        if (picked.Count == 0 || picked.Any(w => w.Page != picked[0].Page)) return result;
        foreach (var line in picked.GroupBy(w => w.Line))
        {
            // As tall as the rest of the line, so dots, apostrophes and letters
            // that stick out of a word's own box are covered too. Only so far: on
            // a slanting line the far end can be much higher.
            var row = words.Where(w => w.Page == picked[0].Page && w.Line == line.Key).Select(w => w.Box).ToList();
            float top = row.Min(b => b.Y), bottom = row.Max(b => b.Bottom), tall = Median(row.Select(b => b.H));
            Bbox Full(Bbox b)
            {
                float y0 = Math.Max(top, b.Y - tall * 0.5f), y1 = Math.Min(bottom, b.Bottom + tall * 0.5f);
                return new Bbox(b.X, y0, b.W, y1 - y0);
            }
            Bbox? run = null;
            foreach (var w in line.OrderBy(w => w.Box.X))
            {
                if (run is { } r && w.Box.X - r.Right <= Math.Max(r.H, w.Box.H) * 2f) { run = Bbox.Union(r, w.Box); continue; }
                if (run is { } done) result.Add(Full(done));
                run = w.Box;
            }
            if (run is { } final) result.Add(Full(final));
        }
        return result;
    }
}
