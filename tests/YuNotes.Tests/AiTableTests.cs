using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;
using YuNotes.Controls;
using YuNotes.Models;
using YuNotes.Services.Ai;
using YuNotes.Tools;

namespace YuNotes.Tests;

// Make a table: how the answer is read, which ink goes into which cell, and how
// the cells are laid out.
public class AiTableTests
{
    // Headings with nothing filled in yet:
    //   TLB:        way 1      way 2
    //         set 0
    //         set 1
    private static readonly AiWord[] Notes =
    {
        new(1, 0, 0, "TLB:", new Bbox(60, 100, 150, 70)),
        new(2, 0, 0, "way", new Bbox(500, 100, 100, 60)), new(3, 0, 0, "1", new Bbox(630, 100, 20, 50)),
        new(4, 0, 0, "way", new Bbox(800, 100, 100, 60)), new(5, 0, 0, "2", new Bbox(930, 100, 30, 50)),
        new(6, 0, 1, "set", new Bbox(280, 190, 90, 60)), new(7, 0, 1, "0", new Bbox(390, 190, 40, 60)),
        new(8, 0, 2, "set", new Bbox(280, 270, 90, 60)), new(9, 0, 2, "1", new Bbox(390, 270, 20, 60)),
    };

    private const string Answer = """
        {"is_table":true,"header_row":true,"header_column":true,"rows":[
          {"cells":[{"text":"TLB","words":[1]},{"text":"way 1","words":[2,3]},{"text":"way 2","words":[4,5]}]},
          {"cells":[{"text":"set 0","words":[6,7]},{"text":"","words":[]},{"text":"","words":[]}]},
          {"cells":[{"text":"set 1","words":[8,9]}]}]}
        """;

    private static NoteTable Table() => AiTasks.ReadTable(Answer, Notes)!;

    [Fact]
    public void Headings_and_row_labels_become_a_table_with_empty_cells()
    {
        var t = Table();
        Assert.True(t.HeaderRow && t.HeaderColumn);
        Assert.Equal((3, 3), (t.Rows.Count, t.Columns));
        Assert.All(t.Rows, r => Assert.Equal(3, r.Count));   // the short last row is filled up
        Assert.Equal("way 2", t.Rows[0][2].Text);
        Assert.Equal(new[] { 8, 9 }, t.Rows[2][0].Words);
        Assert.Equal(4, t.Rows.Sum(r => r.Count(c => c.IsEmpty)));
    }

    [Fact]
    public void Word_numbers_that_make_no_sense_are_dropped()
    {
        var t = AiTasks.ReadTable("""{"is_table":true,"rows":[{"cells":[{"text":"a","words":[2,99]},{"text":"b","words":[2,3]},{"text":"","words":[4]}]}]}""", Notes)!;
        Assert.Equal(new[] { 2 }, t.Rows[0][0].Words);
        Assert.Equal(new[] { 3 }, t.Rows[0][1].Words);   // a word is in one cell only
        Assert.Equal("way", t.Rows[0][2].Text);          // without text, what Windows read
        Assert.False(t.HeaderRow);
    }

    [Theory]
    [InlineData("""{"is_table":false,"header_row":false,"header_column":false,"rows":[]}""")]
    [InlineData("""{"is_table":true,"rows":[]}""")]
    [InlineData("""{"is_table":true,"rows":[{"cells":[{"text":"one","words":[]}]}]}""")]
    [InlineData("""{"is_table":true,"rows":[{"cells":[{"text":"","words":[]},{"text":"","words":[]}]}]}""")]
    public void No_table_is_said_as_such(string answer) => Assert.Null(AiTasks.ReadTable(answer, Notes));

    [Fact]
    public void Ink_goes_to_the_cell_of_its_word()
    {
        var ink = new[]
        {
            new Bbox(505, 105, 40, 50),    // in "way" of way 1
            new Bbox(392, 192, 36, 56),    // the 0 of set 0
            new Bbox(415, 275, 5, 5),      // a dot just beside the 1 of set 1
            new Bbox(700, 600, 80, 60),    // a drawing further down
        };
        Assert.Equal(new[] { 1, 3, 6, AiTable.Stay }, AiTable.Assign(Table(), Notes, ink));
    }

    [Fact]
    public void Lines_drawn_by_hand_are_recognized_but_writing_never_is()
    {
        var ink = new[]
        {
            new Bbox(60, 175, 900, 8),      // under the headings
            new Bbox(460, 95, 10, 240),     // after the first column
            new Bbox(50, 90, 920, 250),     // a frame
            new Bbox(60, 100, 600, 60),     // a long joined-up word
        };
        var cells = AiTable.Assign(Table(), Notes, ink);
        Assert.Equal(new[] { AiTable.Rule, AiTable.Rule, AiTable.Rule }, cells.Take(3));
        Assert.NotEqual(AiTable.Rule, cells[3]);
    }

    [Fact]
    public void Ink_of_a_word_the_table_leaves_out_stays()
    {
        var t = AiTasks.ReadTable(Answer.Replace("{\"text\":\"TLB\",\"words\":[1]}", "{\"text\":\"\",\"words\":[]}"), Notes)!;
        Assert.Equal(new[] { AiTable.Stay }, AiTable.Assign(t, Notes, new[] { new Bbox(70, 110, 60, 50) }));
    }

    private static (float W, float H)[,] Sizes() => new (float, float)[,]
    {
        { (150, 70), (150, 60), (160, 60) },
        { (150, 60), (0, 0), (0, 0) },
        { (130, 60), (0, 0), (0, 0) },
    };

    [Fact]
    public void Columns_to_fill_in_keep_the_room_that_was_left_for_them()
    {
        var g = AiTable.Arrange(Sizes(), new float?[] { 60, 500, 800 }, 60, 1200, 1700);
        Assert.Equal(1, g.Scale);
        Assert.Equal(150 + 48, g.X[1], 0.1f);                    // full: as wide as its writing
        Assert.Equal(300, g.X[2] - g.X[1], 0.1f);                // way 2 began 300 further right
        Assert.Equal(g.X[2] - g.X[1], g.X[3] - g.X[2], 0.1f);    // and the last is just as wide
        Assert.Equal(g.Y[2] - g.Y[1], g.Y[3] - g.Y[2], 0.1f);
    }

    [Fact]
    public void Spare_room_goes_before_the_writing_gets_smaller()
    {
        var tight = AiTable.Arrange(Sizes(), new float?[] { 60, 500, 800 }, 60, 650, 1700);
        Assert.Equal(1, tight.Scale);
        Assert.Equal(650, tight.Width, 0.1f);

        var small = AiTable.Arrange(Sizes(), new float?[] { 60, 500, 800 }, 60, 300, 1700);
        Assert.InRange(small.Scale, 0.3f, 0.7f);
        Assert.Equal(300, small.Width, 0.1f);

        Assert.Equal(100, AiTable.Arrange(Sizes(), new float?[3], 60, 1200, 100).Height, 0.1f);
    }

    [Fact]
    public void The_table_takes_the_place_of_the_writing_or_moves_out_of_the_way()
    {
        var g = AiTable.Arrange(Sizes(), new float?[] { 60, 500, 800 }, 60, 1200, 1700);
        var from = new Bbox(60, 100, 900, 230);
        var above = new Bbox(60, 50, 400, 40);
        var (x, y) = InkCanvasControl.PlaceTable(from, g, 60, 1240, 1754, true, new[] { above });
        Assert.InRange(x, 30, 60);
        Assert.InRange(y, 90.1f, 140);   // just clear of the printed line above

        // Something in the middle of it, or nothing replaced: below.
        var pdf = InkCanvasControl.PlaceTable(from, g, 60, 1240, 1754, false, new[] { from });
        Assert.True(pdf.Y >= from.Bottom);
        Assert.True(pdf.Y + g.Height <= 1754);
    }

    [Fact]
    public void The_lines_meet_the_frame_and_headings_stand_out()
    {
        var g = AiTable.Arrange(Sizes(), new float?[] { 60, 500, 800 }, 60, 1200, 1700);
        var lines = InkCanvasControl.TableLines(Table(), g, 10, 20, Microsoft.UI.Colors.Black, 2);
        Assert.Equal(5, lines.Count);   // frame, 2 across, 2 down
        Assert.Equal(2, lines.Count(l => l.StrokeWidth == 4));
        Assert.All(lines, l => Assert.True(l.X2 <= 10 + g.Width + 0.01f && l.Y2 <= 20 + g.Height + 0.01f));
    }
}
