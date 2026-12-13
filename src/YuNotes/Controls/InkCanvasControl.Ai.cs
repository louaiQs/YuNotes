using System;
using System.Collections.Generic;
using System.Linq;
using YuNotes.Models;
using YuNotes.Rendering;
using YuNotes.Services.Ai;
using YuNotes.Tools;

namespace YuNotes.Controls;

public sealed partial class InkCanvasControl
{
    /// <param name="numbers">Draw the number of each line left of it.</param>
    public IReadOnlyList<byte[]> RenderPageForAi(int page, AiTape tape, IEnumerable<AiWord> words, bool numbers = false) =>
        page >= 0 && page < _pageCanvases.Count
            ? _pageCanvases[page].RenderPageForAi(tape, AiWords.LineBoxes(words), numbers) : Array.Empty<byte[]>();

    public byte[]? RenderRegionForAi(int page, Bbox region, AiTape tape, IReadOnlyList<(int Line, Bbox Box)>? lines = null) =>
        page >= 0 && page < _pageCanvases.Count ? _pageCanvases[page].RenderForAi(region, tape, lines) : null;

    /// <summary>What the user lassoed: the page and the area, with a little air
    /// around it. Over an imported PDF this also works with nothing selected,
    /// using the area that was drawn.</summary>
    public bool TryGetAiSelection(out int page, out Bbox region)
    {
        page = -1;
        region = default;
        if (!ResolveStickerRegion(HasSelection, includeBackground: true, out var pc, out var r, out _)) return false;
        page = _pageCanvases.IndexOf(pc);
        region = new Bbox(r.X - 10, r.Y - 10, r.W + 20, r.H + 20);
        return page >= 0;
    }

    /// <summary>Puts new strips of tape on one or more pages, as one undo step.</summary>
    public void AddTape(IReadOnlyList<(int Page, ShapeElement Tape)> strips)
    {
        var pages = strips.Where(s => s.Page >= 0 && s.Page < _pageCanvases.Count).GroupBy(s => s.Page).ToList();
        if (pages.Count == 0) return;
        foreach (var g in pages)
        {
            _pageCanvases[g.Key].Page.Shapes.AddRange(g.Select(s => s.Tape));
            _pageCanvases[g.Key].RequestRedraw();
        }
        // Several pages changed: record the whole note, so one undo takes it all back.
        DocumentMutated?.Invoke(this, pages.Count == 1 ? _pageCanvases[pages[0].Key].Page : null);
    }

    /// <summary>Adds an AI answer near `beside`, in free space if there is any:
    /// its text as text boxes, and formulas on a line of their own typeset.</summary>
    public void AddAnswerNear(int page, Bbox beside, string answer)
    {
        if (page < 0 || page >= _pageCanvases.Count) return;
        var pc = _pageCanvases[page];
        var p = pc.Page;
        float size = (float)Math.Clamp(20 * p.Width / 1240, 9, 28);
        double width = Math.Clamp(beside.W, p.Width * 0.35, p.Width * 0.6), gap = size * 0.5, height = 0;
        var texts = new List<TextElement>();
        var formulas = new List<ImageElement>();
        var words = new System.Text.StringBuilder();
        void Flush()
        {
            var text = words.ToString().Trim();
            words.Clear();
            if (text.Length == 0) return;
            var t = new TextElement { Text = text, FontSize = size, Width = width, Y = height };
            t.Height = Math.Max(PageRenderer.MeasureTextHeight(t) + 8, size * 1.5);
            texts.Add(t);
            height += t.Height + gap;
        }
        foreach (var (latex, text) in AiText.Pieces(answer))
        {
            if (latex is null || MathPicture.Make(latex, size, width) is not { } f) { words.Append(text).Append("\n\n"); continue; }
            Flush();
            f.Y = height;
            formulas.Add(f);
            height += f.Height + gap;
        }
        Flush();
        if (texts.Count + formulas.Count == 0) return;
        height -= gap;
        var taken = p.Strokes.Select(Bbox.Of).Concat(p.Shapes.Select(Bbox.Of)).Concat(p.Texts.Select(Bbox.Of))
                     .Concat(p.Images.Select(Bbox.Of))
                     .Concat(p.TextRuns.Select(r => new Bbox((float)r.X, (float)r.Y, (float)r.Width, (float)r.Height))).ToList();
        var (x, y) = FindSpot(beside, width, height, p.Width, p.Height, taken);
        foreach (var t in texts) { t.X = x; t.Y += y; }
        foreach (var f in formulas) { f.X = x; f.Y += y; }
        p.Texts.AddRange(texts);
        p.Images.AddRange(formulas);
        DocumentMutated?.Invoke(this, p);
        pc.RequestRedraw();
        ScrollToRect(page, new Windows.Foundation.Rect(x, y, width, height), keepX: true);
    }

    /// <summary>The closest free place for a w×h box: below, right, left or
    /// above `beside`, else lower down the page, else just below it anyway.</summary>
    internal static (double X, double Y) FindSpot(Bbox beside, double w, double h, double pageW, double pageH, IReadOnlyList<Bbox> taken)
    {
        const double gap = 14, edge = 12;
        double Cx(double x) => Math.Clamp(x, edge, Math.Max(edge, pageW - w - edge));
        double Cy(double y) => Math.Clamp(y, edge, Math.Max(edge, pageH - h - edge));
        bool Free(double x, double y) =>
            x >= edge - 0.5 && y >= edge - 0.5 && x + w <= pageW - edge + 0.5 && y + h <= pageH - edge + 0.5
            && !taken.Any(b => new Bbox((float)x, (float)y, (float)w, (float)h).Overlaps(b));

        var tries = new List<(double X, double Y)>
        {
            (Cx(beside.X), beside.Bottom + gap),
            (beside.Right + gap, Cy(beside.Y)),
            (beside.X - w - gap, Cy(beside.Y)),
            (Cx(beside.X), beside.Y - h - gap),
        };
        for (double y = beside.Bottom + gap; y + h <= pageH - edge; y += 30) tries.Add((Cx(beside.X), y));
        foreach (var (x, y) in tries)
            if (Free(x, y)) return (x, y);
        return (Cx(beside.X), Cy(beside.Bottom + gap));
    }
}
