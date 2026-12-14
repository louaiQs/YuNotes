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
    /// <summary>The ids of everything selected, to find it again later.</summary>
    public IReadOnlySet<string> SelectedElementIds() => SelectedIds();

    /// <summary>Whether the table can be made from the selected handwriting
    /// itself: every cell that says something has ink of its own.</summary>
    public bool TableHasInk(int page, NoteTable table, IReadOnlyList<AiWord> words, IReadOnlySet<string> selected)
    {
        if (page < 0 || page >= _pageCanvases.Count) return false;
        var pen = SelectedPen(_pageCanvases[page].Page, selected);
        var filled = AiTable.Assign(table, words, pen.Select(Bbox.Of).ToList()).ToHashSet();
        for (int r = 0; r < table.Rows.Count; r++)
            for (int c = 0; c < table.Columns; c++)
                if (!table.Rows[r][c].IsEmpty && !filled.Contains(r * table.Columns + c)) return false;
        return pen.Count > 0;
    }

    private static List<Stroke> SelectedPen(NotePage p, IReadOnlySet<string> selected) =>
        p.Strokes.Where(s => s.Kind == StrokeKind.Pen && s.Points.Count > 0 && selected.Contains(s.Id)).ToList();

    /// <summary>Puts a table on the page in place of the selected writing it was
    /// made from, or near it when there is no room there. With `handwriting` that
    /// writing moves into the cells, otherwise they are typed. The result is
    /// ordinary lines, ink and text boxes, selected, and one undo step.</summary>
    public bool AddTable(int page, Bbox region, NoteTable table, IReadOnlyList<AiWord> words, IReadOnlySet<string> selected, bool handwriting)
    {
        int rows = table.Rows.Count, cols = table.Columns;
        if (page < 0 || page >= _pageCanvases.Count || rows == 0 || cols == 0) return false;
        var pc = _pageCanvases[page];
        var p = pc.Page;
        const float edge = 12;
        float maxW = (float)p.Width - edge * 2, maxH = (float)p.Height - edge * 2;

        var pen = SelectedPen(p, selected);
        var cellOf = AiTable.Assign(table, words, pen.Select(Bbox.Of).ToList());
        float em = AiTable.WritingHeight(table, words);
        var color = pen.Where((_, i) => cellOf[i] >= 0).GroupBy(s => s.Color).OrderByDescending(g => g.Count())
                       .Select(g => (Windows.UI.Color?)g.Key).FirstOrDefault() ?? Microsoft.UI.Colors.Black;

        // Where the columns started on the page.
        var byNumber = words.ToDictionary(w => w.Number);
        var left = new float?[cols];
        var place = new List<Bbox>();
        for (int c = 0; c < cols; c++)
        {
            var boxes = table.Rows.SelectMany(r => r[c].Words).Where(byNumber.ContainsKey).Select(n => byNumber[n].Box).ToList();
            if (boxes.Count > 0) left[c] = boxes.Min(b => b.X);
            place.AddRange(boxes);
        }

        // What goes into each cell, and how big it is.
        var size = new (float W, float H)[rows, cols];
        var ink = new Bbox?[rows, cols];
        var typed = new TextElement?[rows, cols];
        var formulas = new ImageElement?[rows, cols];
        if (handwriting)
        {
            for (int i = 0; i < pen.Count; i++)
            {
                if (cellOf[i] < 0) continue;
                int r = cellOf[i] / cols, c = cellOf[i] % cols;
                var b = Bbox.Of(pen[i]);
                ink[r, c] = ink[r, c] is { } had ? Bbox.Union(had, b) : b;
                size[r, c] = (ink[r, c]!.Value.W, ink[r, c]!.Value.H);
            }
        }
        else
        {
            float font = Math.Clamp(em * 0.8f, 9f, 40f);
            em = font * 1.35f;
            MakeTypedCells(table, font, em, maxW, color, typed, formulas, size);
        }
        var grid = AiTable.Arrange(size, left, em, maxW, maxH);

        // Out of the way: the writing the table is made from, and hand-drawn lines.
        var gone = new HashSet<string>();
        for (int i = 0; i < pen.Count; i++)
            if (cellOf[i] == AiTable.Rule || (!handwriting && cellOf[i] >= 0)) gone.Add(pen[i].Id);
        var drawn = p.Shapes.Where(s => selected.Contains(s.Id) && s.Kind is ShapeKind.Line or ShapeKind.Rectangle or ShapeKind.Grid).ToList();
        var shapeIs = AiTable.Assign(table, words, drawn.Select(s => Bbox.Of(s)).ToList());
        for (int i = 0; i < drawn.Count; i++)
            if (shapeIs[i] == AiTable.Rule) gone.Add(drawn[i].Id);
        if (!handwriting)
        {
            // A text box goes only if the table says everything that was in it.
            var used = table.Rows.SelectMany(r => r).SelectMany(c => c.Words).ToHashSet();
            foreach (var t in p.Texts.Where(t => selected.Contains(t.Id)))
            {
                var inside = words.Where(w => AiWords.Share(w.Box, Bbox.Of(t)) > 0.5f).ToList();
                if (inside.Count > 0 && inside.All(w => used.Contains(w.Number))) gone.Add(t.Id);
            }
        }
        var moving = new HashSet<string>(gone);
        for (int i = 0; i < pen.Count; i++)
            if (cellOf[i] >= 0) moving.Add(pen[i].Id);

        var taken = p.Strokes.Where(s => !moving.Contains(s.Id)).Select(Bbox.Of)
            .Concat(p.Shapes.Where(s => !moving.Contains(s.Id)).Select(Bbox.Of))
            .Concat(p.Texts.Where(t => !moving.Contains(t.Id)).Select(Bbox.Of))
            .Concat(p.Images.Select(Bbox.Of))
            .Concat(p.TextRuns.Select(r => new Bbox((float)r.X, (float)r.Y, (float)r.Width, (float)r.Height))).ToList();
        var from = place.Count > 0 ? place.Aggregate(Bbox.Union) : region;
        var (x0, y0) = PlaceTable(from, grid, em * grid.Scale, (float)p.Width, (float)p.Height, moving.Count > 0, taken);

        p.Strokes.RemoveAll(s => gone.Contains(s.Id));
        p.Shapes.RemoveAll(s => gone.Contains(s.Id));
        p.Texts.RemoveAll(t => gone.Contains(t.Id));
        // The selection can have moved to another page while the preview was open.
        var before = ActivePageCanvas;
        Context.SelectedStrokeIds.Clear(); Context.SelectedShapeIds.Clear();
        Context.SelectedTextIds.Clear(); Context.SelectedImageIds.Clear();

        // Left in its cell, and in the middle between the lines above and below.
        (float X, float Y) In(int r, int c, float height) =>
            (x0 + grid.X[c] + grid.PadX, y0 + (grid.Y[r] + grid.Y[r + 1] - height) / 2);

        for (int i = 0; handwriting && i < pen.Count; i++)
        {
            if (cellOf[i] < 0) continue;
            int r = cellOf[i] / cols, c = cellOf[i] % cols;
            var b = ink[r, c]!.Value;
            var (tx, ty) = In(r, c, b.H * grid.Scale);
            var s = pen[i];
            for (int n = 0; n < s.Points.Count; n++)
                s.Points[n] = s.Points[n] with { X = tx + (s.Points[n].X - b.X) * grid.Scale, Y = ty + (s.Points[n].Y - b.Y) * grid.Scale };
            s.Width *= grid.Scale;
            Context.SelectedStrokeIds.Add(s.Id);
        }
        for (int r = 0; r < rows; r++)
            for (int c = 0; c < cols; c++)
            {
                if (typed[r, c] is { } t)
                {
                    t.FontSize *= grid.Scale;
                    t.Width = grid.X[c + 1] - grid.X[c] - grid.PadX * 1.5;
                    t.Height = PageRenderer.MeasureText(t).Height + 2;
                    (t.X, t.Y) = In(r, c, (float)t.Height);
                    p.Texts.Add(t);
                    Context.SelectedTextIds.Add(t.Id);
                }
                else if (formulas[r, c] is { } f)
                {
                    f.Width *= grid.Scale;
                    f.Height *= grid.Scale;
                    (f.X, f.Y) = In(r, c, (float)f.Height);
                    p.Images.Add(f);
                    Context.SelectedImageIds.Add(f.Id);
                }
            }
        foreach (var line in TableLines(table, grid, x0, y0, color, Math.Clamp(em * grid.Scale * 0.05f, 1f, 3f)))
        {
            p.Shapes.Add(line);
            Context.SelectedShapeIds.Add(line.Id);
        }

        Context.CurrentPage = p;
        DocumentMutated?.Invoke(this, p);
        Context.SelectionChanged?.Invoke();
        if (!ReferenceEquals(before, pc)) before?.RequestRedraw();
        pc.RequestRedraw();
        ScrollToRect(page, new Windows.Foundation.Rect(x0, y0, grid.Width, grid.Height), keepX: true);
        return true;
    }

    private static void MakeTypedCells(NoteTable table, float font, float em, float maxWidth, Windows.UI.Color color,
                                       TextElement?[,] typed, ImageElement?[,] formulas, (float W, float H)[,] size)
    {
        int rows = table.Rows.Count, cols = table.Columns;
        float pads = em * 0.8f;
        // Long text wraps. The limit gets lower until all columns fit side by side.
        float limit = maxWidth * 0.5f;
        while (true)
        {
            for (int r = 0; r < rows; r++)
                for (int c = 0; c < cols; c++)
                {
                    typed[r, c] = null;
                    formulas[r, c] = null;
                    size[r, c] = default;
                    var cell = table.Rows[r][c];
                    if (cell.Text.Length == 0) continue;
                    var blocks = AiText.Parse(cell.Text);
                    if (blocks.Count == 1 && AiText.OnlyFormula(blocks[0]) is { } latex && MathPicture.Make(latex, font, limit) is { } f)
                    {
                        formulas[r, c] = f;
                        size[r, c] = ((float)f.Width, (float)f.Height);
                        continue;
                    }
                    var t = new TextElement
                    {
                        Text = AiText.Plain(cell.Text).Replace("\n\n", "\n"), FontSize = font, Color = color, Width = limit,
                        Bold = (table.HeaderRow && r == 0) || (table.HeaderColumn && c == 0),
                    };
                    var (w, h) = PageRenderer.MeasureText(t);
                    typed[r, c] = t;
                    size[r, c] = ((float)w + 4, (float)h + 2);
                }
            float total = 0;
            for (int c = 0; c < cols; c++) total += Enumerable.Range(0, rows).Max(r => size[r, c].W) + pads;
            if (total <= maxWidth || limit <= maxWidth / cols - pads || limit < font * 4) return;
            limit *= 0.8f;
        }
    }

    /// <summary>Where the table's top left corner goes: over the writing it
    /// replaces, a little lower if that keeps clear of what is above, else the
    /// closest free place.</summary>
    internal static (float X, float Y) PlaceTable(Bbox from, TableGrid grid, float em, float pageW, float pageH, bool replaces, IReadOnlyList<Bbox> taken)
    {
        const float edge = 12;
        float w = grid.Width, h = grid.Height;
        float x = Math.Clamp(from.X - grid.PadX, edge, Math.Max(edge, pageW - w - edge));
        float y = Math.Clamp(from.Y - em * 0.28f, edge, Math.Max(edge, pageH - h - edge));
        bool Free(double tx, double ty) => !taken.Any(b => new Bbox((float)tx, (float)ty, w, h).Overlaps(b));
        if (replaces)
            for (int i = 0; i <= 4; i++)
            {
                float lower = y + em * 0.25f * i;
                if (lower + h <= pageH - edge + 0.5f && Free(x, lower)) return (x, lower);
            }
        var spot = FindSpot(from, w, h, pageW, pageH, taken);
        // With no free place at all, the writing's own is the least bad.
        return replaces && !Free(spot.X, spot.Y) ? (x, y) : ((float)spot.X, (float)spot.Y);
    }

    /// <summary>The frame and the lines inside it, heavier beside the headings.</summary>
    internal static List<ShapeElement> TableLines(NoteTable table, TableGrid grid, float x, float y, Windows.UI.Color color, float width)
    {
        float right = x + grid.Width, bottom = y + grid.Height;
        var lines = new List<ShapeElement>
        {
            new() { Kind = ShapeKind.Rectangle, X1 = x, Y1 = y, X2 = right, Y2 = bottom, Color = color, StrokeWidth = width },
        };
        for (int r = 1; r < grid.Y.Length - 1; r++)
            lines.Add(new ShapeElement
            {
                Kind = ShapeKind.Line, X1 = x, Y1 = y + grid.Y[r], X2 = right, Y2 = y + grid.Y[r],
                Color = color, StrokeWidth = r == 1 && table.HeaderRow ? width * 2 : width,
            });
        for (int c = 1; c < grid.X.Length - 1; c++)
            lines.Add(new ShapeElement
            {
                Kind = ShapeKind.Line, X1 = x + grid.X[c], Y1 = y, X2 = x + grid.X[c], Y2 = bottom,
                Color = color, StrokeWidth = c == 1 && table.HeaderColumn ? width * 2 : width,
            });
        return lines;
    }
}
