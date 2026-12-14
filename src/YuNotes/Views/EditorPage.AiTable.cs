using System.Collections.Generic;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using YuNotes.Controls;
using YuNotes.Services.Ai;
using YuNotes.Tools;

namespace YuNotes.Views;

public sealed partial class EditorPage
{
    // ─── Make a table ───────────────────────────────────────────────────────────
    // Select writing that is laid out like a table, or a list that could be one. AI
    // says which words go into which cell; YuNotes draws the lines and moves the
    // handwriting into the cells, or types them. The page only changes when the
    // preview in the panel is accepted.

    private sealed record TableResult(NoteTable? Table);
    private bool _tableTyped;

    private void StartTable()
    {
        if (!TakeAiArea(out int page, out var region)) return;
        var selected = Canvas.SelectedElementIds();   // the selection can change while waiting
        OpenAi(AiView.Table, "", "Make a table");
        _tableTyped = false;
        ReadTable(_doc!.Pages[page].Id, region, selected);
    }

    private int PageAt(string pageId) => _doc?.Pages.ToList().FindIndex(p => p.Id == pageId) ?? -1;

    private async void ReadTable(string pageId, Bbox region, IReadOnlySet<string> selected)
    {
        _aiBack = CloseAi;
        var status = ShowAiWait("Reading your selection…");
        _aiArea = null;
        string signature = "";
        var result = await RunAi(async ct =>
        {
            int page = PageAt(pageId);
            if (page < 0) throw new AiException(AiProblem.Other, "That page isn't in the note any more.");
            signature = PageSignature(_doc!.Pages[page]);
            _aiArea = await ReadAreaAsync(page, region, AiTape.AsOnScreen, ct);
            if (_aiArea.Words.Count == 0) return new TableResult(null);   // nothing written: no need to ask
            status.Text = "Working out rows and columns…";
            var reply = await Ai.SendAsync(AiTasks.MakeTable(_aiArea.Png, _aiArea.Words), null, ct);
            return new TableResult(AiTasks.ReadTable(reply.Text, _aiArea.Words));
        }, () => ReadTable(pageId, region, selected));
        if (result is null) return;
        if (result.Table is { } table && _aiArea is { } area)
        {
            ShowTable(table, area, selected, signature);
            return;
        }
        ClearAi();
        AiBody.Children.Add(AiUi.Result(ActualTheme, "", "AppTextSecondaryBrush", "No table found",
            "Select headings with rows or columns under them, or a list with the same things in each line."));
        AiFooter(AiUi.Button("Try again", () => ReadTable(pageId, region, selected)), AiUi.Button("Close", CloseAi));
    }

    private void ShowTable(NoteTable table, AiArea area, IReadOnlySet<string> selected, string signature)
    {
        ClearAi();
        bool ink = Canvas.TableHasInk(PageAt(area.PageId), table, area.Words, selected);
        static string Count(int n, string one) => n == 1 ? $"1 {one}" : $"{n} {one}s";
        AiSay($"{Count(table.Rows.Count, "row")}, {Count(table.Columns, "column")}", bold: true);
        if (ink)
        {
            var style = new ChoiceStrip();
            style.Add("My handwriting", "My handwriting");
            style.Add("Typed", "Typed");
            style.SelectedIndex = _tableTyped ? 1 : 0;
            style.ItemClicked += (_, i) => { _tableTyped = i == 1; style.SelectedIndex = i; };
            AiBody.Children.Add(style);
        }
        AiBody.Children.Add(TablePreview(table));
        AiAnswerActions("Make a table", again: () => ReadTable(area.PageId, area.Region, selected));

        AiFooter(AiUi.Button("Add to page", () =>
        {
            if (_doc is null || Canvas.Context.EditingSuspended) return;
            int page = PageAt(area.PageId);
            if (page < 0 || PageSignature(_doc.Pages[page]) != signature)
            {
                ShowToast("The page changed since it was read. Select it and try again.", error: true);
                return;
            }
            if (!Canvas.AddTable(page, area.Region, table, area.Words, selected, handwriting: ink && !_tableTyped)) return;
            CloseAi();
            UpdateSelectionUi();
            ShowToast("Table added");
        }, primary: true), AiUi.Button("Cancel", CloseAi));
    }

    // What the AI read, to check before it goes onto the page.
    private FrameworkElement TablePreview(NoteTable table)
    {
        var grid = new Grid();
        for (int c = 0; c < table.Columns; c++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        for (int r = 0; r < table.Rows.Count; r++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (int c = 0; c < table.Columns; c++)
            {
                bool heading = (table.HeaderRow && r == 0) || (table.HeaderColumn && c == 0);
                var said = AiUi.Sentence(ActualTheme, table.Rows[r][c].Text, 140, 13);
                said.MaxWidth = 140;
                if (heading) said.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
                var cell = new Border
                {
                    Child = said, Padding = new Thickness(8, 4, 8, 5), MinWidth = 44, MinHeight = 30,
                    BorderBrush = ThemeBrushes.Brush(ActualTheme, "AppBorderBrush"),
                    BorderThickness = new Thickness(c == 0 ? 1 : 0, r == 0 ? 1 : 0, 1, 1),
                };
                if (heading) cell.Background = ThemeBrushes.Brush(ActualTheme, "AppSurfaceVariantBrush");
                Grid.SetRow(cell, r);
                Grid.SetColumn(cell, c);
                grid.Children.Add(cell);
            }
        }
        var scroll = new ScrollViewer
        {
            Content = grid, Padding = new Thickness(0, 0, 0, 10),
            HorizontalScrollMode = ScrollMode.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollMode = ScrollMode.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
        AutomationProperties.SetName(scroll, "Preview of the table");
        return scroll;
    }
}
