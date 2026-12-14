using System;
using System.Collections.Generic;
using System.Linq;
using YuNotes.Tools;

namespace YuNotes.Services.Ai;

/// <summary>A cell: what it says, and the numbers of the words on the page it comes from.</summary>
public sealed record TableCell(string Text, IReadOnlyList<int> Words)
{
    public static readonly TableCell Empty = new("", Array.Empty<int>());
    public bool IsEmpty => Text.Length == 0 && Words.Count == 0;
}

/// <summary>A table read from the notes. Every row has the same number of cells.</summary>
public sealed record NoteTable(bool HeaderRow, bool HeaderColumn, IReadOnlyList<IReadOnlyList<TableCell>> Rows)
{
    public int Columns => Rows.Count == 0 ? 0 : Rows[0].Count;
}

/// <summary>Where the lines of a table go, from its top left corner. Everything
/// in it is drawn at `Scale`, which is below 1 when it would not fit otherwise.</summary>
public sealed record TableGrid(float[] X, float[] Y, float Scale, float PadX)
{
    public float Width => X[^1];
    public float Height => Y[^1];
}

/// <summary>Works out which ink belongs in which cell and how big the cells are.
/// No UI, so it can be tested.</summary>
public static class AiTable
{
    /// <summary>The stroke isn't part of the table and stays where it is.</summary>
    public const int Stay = -1;
    /// <summary>A line of a table drawn by hand: the new lines take its place.</summary>
    public const int Rule = -2;

    /// <summary>The middle height of the words in the table.</summary>
    public static float WritingHeight(NoteTable table, IReadOnlyList<AiWord> words)
    {
        var used = Used(table);
        var h = words.Where(w => used.ContainsKey(w.Number)).Select(w => w.Box.H).OrderBy(v => v).ToList();
        return h.Count == 0 ? 30f : Math.Max(4f, h[h.Count / 2]);
    }

    /// <summary>For each box of ink the cell it belongs to, counted row by row,
    /// or Stay or Rule.</summary>
    public static int[] Assign(NoteTable table, IReadOnlyList<AiWord> words, IReadOnlyList<Bbox> ink)
    {
        var used = Used(table);
        var result = new int[ink.Count];
        Array.Fill(result, Stay);
        var inTable = words.Where(w => used.ContainsKey(w.Number)).ToList();
        if (inTable.Count == 0) return result;
        float em = WritingHeight(table, words);
        var area = inTable.Select(w => w.Box).Aggregate(Bbox.Union);
        for (int i = 0; i < ink.Count; i++)
        {
            if (IsRule(ink[i], area, em, table)) { result[i] = Rule; continue; }
            // All words count, so ink of a word beside the table isn't pulled into it.
            var near = words.Select(w => (Word: w, Share: AiWords.Share(ink[i], w.Box), Far: Distance(ink[i], w.Box)))
                            .OrderByDescending(x => x.Share).ThenBy(x => x.Far).First();
            if (near.Share > 0 || near.Far <= em) result[i] = used.GetValueOrDefault(near.Word.Number, Stay);
        }
        return result;
    }

    // Long and thin, or a frame around everything. Joined-up writing can be long
    // too, but is about as tall as the rest.
    private static bool IsRule(Bbox b, Bbox area, float em, NoteTable table)
    {
        bool across = b.W >= area.W * 0.6f && b.W > em * 3 && b.H <= em * 0.5f;
        bool down = table.Rows.Count > 1 && b.H >= area.H * 0.6f && b.H > em * 1.6f && b.W <= em * 0.5f;
        bool frame = table.Rows.Count > 1 && table.Columns > 1 && b.W >= area.W * 0.9f && b.H >= area.H * 0.9f;
        return across || down || frame;
    }

    private static float Distance(Bbox a, Bbox b)
    {
        float dx = Math.Max(0, Math.Max(a.X, b.X) - Math.Min(a.Right, b.Right)), dy = Math.Max(0, Math.Max(a.Y, b.Y) - Math.Min(a.Bottom, b.Bottom));
        return MathF.Sqrt(dx * dx + dy * dy);
    }

    // Word number → cell.
    private static Dictionary<int, int> Used(NoteTable table)
    {
        var used = new Dictionary<int, int>();
        for (int r = 0; r < table.Rows.Count; r++)
            for (int c = 0; c < table.Columns; c++)
                foreach (var n in table.Rows[r][c].Words) used.TryAdd(n, r * table.Columns + c);
        return used;
    }

    /// <summary>Sizes the columns and rows. A column with cells still to fill in
    /// is as wide as the space that was left for it on the page; a full one only
    /// as wide as what is in it.</summary>
    /// <param name="size">How big what is in each cell is; nothing for an empty one.</param>
    /// <param name="left">Where each column's writing began on the page, if known.</param>
    /// <param name="em">The height of one line of writing.</param>
    public static TableGrid Arrange((float W, float H)[,] size, float?[] left, float em, float maxWidth, float maxHeight)
    {
        int rows = size.GetLength(0), cols = size.GetLength(1);
        float padX = em * 0.4f, padY = em * 0.28f;
        var need = new float[cols];
        var open = new bool[cols];
        float roomy = em * 3;
        for (int c = 0; c < cols; c++)
        {
            float content = em;
            for (int r = 0; r < rows; r++)
            {
                content = Math.Max(content, size[r, c].W);
                // The corner above the row names is usually empty for good.
                if (size[r, c].W <= 0 && !(r == 0 && c == 0)) open[c] = true;
            }
            need[c] = content + padX * 2;
            if (!open[c]) continue;
            roomy = Math.Max(roomy, need[c]);
            if (c + 1 < cols && left[c] is { } from && left[c + 1] is { } to) roomy = Math.Max(roomy, to - from);
        }
        var width = need.Select((n, c) => open[c] ? roomy : n).ToArray();
        float least = need.Sum(), wanted = width.Sum(), scale = 1;
        if (wanted > maxWidth)
        {
            // Give up spare room first, and only then make the writing smaller.
            float keep = wanted > least ? Math.Max(0, (maxWidth - least) / (wanted - least)) : 0;
            for (int c = 0; c < cols; c++) width[c] = need[c] + (width[c] - need[c]) * keep;
            if (least > maxWidth) scale = maxWidth / least;
        }

        var height = new float[rows];
        for (int r = 0; r < rows; r++)
        {
            height[r] = em;
            for (int c = 0; c < cols; c++) height[r] = Math.Max(height[r], size[r, c].H);
        }
        // Rows of about the same height look better with exactly the same.
        float usual = height.OrderBy(h => h).ElementAt(rows / 2);
        float same = height.Where(h => h <= usual * 1.4f).Max();
        for (int r = 0; r < rows; r++) height[r] = Math.Max(height[r], same) + padY * 2;
        if (height.Sum() * scale > maxHeight) scale = maxHeight / height.Sum();

        return new TableGrid(Edges(width, scale), Edges(height, scale), scale, padX * scale);
    }

    private static float[] Edges(float[] sizes, float scale)
    {
        var at = new float[sizes.Length + 1];
        for (int i = 0; i < sizes.Length; i++) at[i + 1] = at[i] + sizes[i] * scale;
        return at;
    }
}
