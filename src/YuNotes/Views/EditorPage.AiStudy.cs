using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using YuNotes.Controls;
using YuNotes.Models;
using YuNotes.Rendering;
using YuNotes.Services.Ai;
using YuNotes.Tools;

namespace YuNotes.Views;

public sealed partial class EditorPage
{
    // ─── Study cards and Summary page ───────────────────────────────────────────
    // Both work on this page or the whole note, show what they would do, and
    // change the note only when the user says so, as one undo step.

    private const int AiMaxPages = 8;

    private sealed class CardChoice
    {
        public required StudyCard Card { get; init; }
        public required string PageId { get; init; }
        public required string Signature { get; init; }   // what the page looked like when it was read
        public required List<Bbox> Boxes { get; init; }
        public bool On { get; set; } = true;
    }
    private readonly List<CardChoice> _cards = new();
    private bool _aiWholeNote;

    // Pages the next request is about: the one in view, or the whole note. Of a
    // long note it's eight, from the one in view on.
    private List<int> AiPages()
    {
        int count = _doc?.Pages.Count ?? 0;
        if (count == 0) return new();
        int here = Math.Clamp(Canvas.ActivePageIndex, 0, count - 1);
        if (!_aiWholeNote) return new() { here };
        if (count <= AiMaxPages) return Enumerable.Range(0, count).ToList();
        return Enumerable.Range(Math.Min(here, count - AiMaxPages), AiMaxPages).ToList();
    }

    private static string PagesText(IReadOnlyList<int> pages) =>
        pages.Count == 1 ? $"page {pages[0] + 1}" : $"pages {pages[0] + 1} to {pages[^1] + 1}";

    private void AiScopeChoice(Action changed)
    {
        int count = _doc?.Pages.Count ?? 0;
        if (count < 2) { _aiWholeNote = false; return; }
        var strip = new ChoiceStrip();
        foreach (var label in new[] { "This page", count <= AiMaxPages ? "Whole note" : $"{AiMaxPages} pages from here" }) strip.Add(label, label);
        strip.SelectedIndex = _aiWholeNote ? 1 : 0;
        strip.ItemClicked += (_, i) => { _aiWholeNote = i == 1; changed(); };
        AiBody.Children.Add(strip);
    }

    /// <summary>Reads pages for a request: a picture of each, and their words
    /// numbered straight through.</summary>
    private async Task<(List<AiPage> Pages, List<AiWord> Words)> ReadAiPagesAsync(IReadOnlyList<int> pages, bool keepTaped, TextBlock status, CancellationToken ct)
    {
        var doc = _doc!;
        bool seeTape = App.Services.Settings.Current.AiSeesTape;
        var result = new List<AiPage>();
        var all = new List<AiWord>();
        foreach (int i in pages)
        {
            if (i >= doc.Pages.Count) throw new OperationCanceledException();
            if (pages.Count > 1) status.Text = $"Reading page {i + 1}…";
            var words = await ReadPageWordsAsync(doc.Pages[i], i, all.Count + 1, keepTaped && seeTape, ct);
            if (!ReferenceEquals(doc, _doc) || i >= doc.Pages.Count) throw new OperationCanceledException();
            if (words.Count == 0 && IsEmptyPage(doc.Pages[i])) continue;
            result.Add(new AiPage($"Page {i + 1}", Canvas.RenderPageForAi(i, seeTape ? AiTape.Seen : AiTape.Covered, words), words));
            all.AddRange(words);
        }
        return (result, all);
    }

    private static bool IsEmptyPage(NotePage p) =>
        p.Strokes.Count == 0 && p.Texts.Count == 0 && p.Images.Count == 0 && p.Shapes.Count == 0
        && p.BackgroundPng is not { Length: > 0 } && p.SourcePageIndex is null;

    private static AiException NothingOnPage() =>
        new(AiProblem.Other, "There's nothing to read here yet. Write something first, or choose another page.");

    // Takes back what AI just added, unless the user has changed more since:
    // then their own Undo is the one to use.
    private int _historySteps;
    private Button AiUndoButton(Action then)
    {
        int step = _historySteps;
        return AiUi.Button("Undo", () =>
        {
            if (Canvas.Context.EditingSuspended) return;
            if (_historySteps != step) { ShowToast("You changed more since then. Use Undo in the toolbar.", error: true); return; }
            DoUndo();
            then();
        });
    }

    // ── Study cards ─────────────────────────────────────────────────────────────

    private void OpenCards()
    {
        if (_doc is null) return;
        OpenAi(AiView.Cards, "", "Study cards");
        ShowCardsStart();
    }

    private void ShowCardsStart()
    {
        ClearAi();
        _cards.Clear();
        AiSay("AI reads this note and suggests key terms and formulas to cover with tape. You choose which ones to use.");
        AiScopeChoice(ShowCardsStart);
        var pages = AiPages();
        AiSendInfo($"{PagesText(pages)}, as pictures and text", 2200L * pages.Count, 900L + 500L * pages.Count);
        AiFooter(AiUi.Button("Make suggestions", SuggestCards, primary: true));
    }

    private async void SuggestCards()
    {
        if (_doc is not { } doc) return;
        var pages = AiPages();
        _aiBack = ShowCardsStart;
        _cards.Clear();
        var status = ShowAiWait("Reading your note…");
        var found = await RunAi(async ct =>
        {
            var (sent, words) = await ReadAiPagesAsync(pages, keepTaped: false, status, ct);
            if (words.Count == 0) throw NothingOnPage();
            var seen = pages.ToDictionary(i => i, i => (doc.Pages[i].Id, Sig: PageSignature(doc.Pages[i])));
            status.Text = "Choosing what's worth learning…";
            var reply = await Ai.SendAsync(AiTasks.StudyCards(sent), null, ct);
            return AiTasks.ReadStudyCards(reply.Text, words)
                .Select(c => new CardChoice
                {
                    Card = c, PageId = seen[c.Page].Id, Signature = seen[c.Page].Sig,
                    Boxes = AiWords.Cover(words, c.First, c.Last),
                })
                .Where(c => c.Boxes.Count > 0).ToList();
        }, SuggestCards);
        if (found is null) return;
        _cards.AddRange(found);
        ShowCards();
    }

    private void ShowCards()
    {
        ClearAi();
        if (_cards.Count == 0)
        {
            AiBody.Children.Add(AiUi.Result(ActualTheme, "\uE887", "AppTextSecondaryBrush", "Nothing new to cover here", "Try another page, or the whole note."));
            AiFooter(AiUi.Button("Back", ShowCardsStart));
            return;
        }

        var count = AiUi.Text(ActualTheme, "", 13, muted: true);
        count.VerticalAlignment = VerticalAlignment.Center;
        var boxes = new List<CheckBox>();
        bool many = false;   // several boxes change at once
        HyperlinkButton? all = null;
        Button? put = null;
        all = AiUi.Link("", () =>
        {
            bool on = _cards.Any(c => !c.On);
            many = true;
            foreach (var box in boxes) box.IsChecked = on;
            many = false;
            Update();
        });
        put = AiUi.Button("", PutTape, primary: true);
        void Update()
        {
            if (many) return;
            int on = _cards.Count(c => c.On);
            count.Text = $"{on} of {_cards.Count} selected";
            all!.Content = on < _cards.Count ? "Select all" : "Select none";
            put!.Content = on == 0 ? "Put tape" : $"Put tape on {on}";
            put.IsEnabled = on > 0;
            MarkCards(null);
        }
        AiSay("Keep the ones you want to learn. Point at one to see it on the page.");
        var head = new Grid();
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(all, 1);
        head.Children.Add(count);
        head.Children.Add(all);
        AiBody.Children.Add(head);

        bool manyPages = _cards.Select(c => c.Card.Page).Distinct().Count() > 1;
        int page = -1;
        foreach (var c in _cards)
        {
            if (manyPages && c.Card.Page != page)
            {
                page = c.Card.Page;
                AiSay($"Page {page + 1}", bold: true);
            }
            var covers = c.Card.Answer.Length > 0 ? c.Card.Answer : "the marked words";
            var text = new StackPanel { Spacing = 2 };
            text.Children.Add(AiUi.Sentence(ActualTheme, c.Card.Question, AiUi.PanelText - 28));
            text.Children.Add(AiUi.Sentence(ActualTheme, $"Covers: {covers}", AiUi.PanelText - 28, 13, muted: true));
            var box = new CheckBox { Content = text, IsChecked = c.On, VerticalContentAlignment = VerticalAlignment.Top, MinWidth = 0 };
            AutomationProperties.SetName(box, AiText.Plain($"{c.Card.Question} Covers: {covers}"));
            box.Checked += (_, _) => { c.On = true; Update(); if (!many) ShowCard(c); };
            box.Unchecked += (_, _) => { c.On = false; Update(); };
            box.PointerEntered += (_, _) => MarkCards(c);
            box.PointerExited += (_, _) => MarkCards(null);
            box.GotFocus += (_, _) => { if (box.FocusState == FocusState.Keyboard) ShowCard(c); };
            boxes.Add(box);
            AiBody.Children.Add(box);
        }
        AiAnswerActions("Study cards");
        AiFooter(put, AiUi.Button("Suggest again", SuggestCards));
        Update();
        ShowCard(_cards[0]);
    }

    private void ShowCard(CardChoice c)
    {
        MarkCards(c);
        GoToMark((c.Card.Page, c.Boxes[0]));
    }

    private void MarkCards(CardChoice? current) =>
        ShowAiMarks(_cards.Where(c => c.On).SelectMany(c => c.Boxes.Select(b => (c.Card.Page, b))).ToList(),
                    current is null ? null : (current.Card.Page, current.Boxes[0]));

    private void PutTape()
    {
        if (_doc is null || Canvas.Context.EditingSuspended) return;
        var strips = new List<(int, ShapeElement)>();
        int placed = 0, skipped = 0;
        foreach (var c in _cards.Where(c => c.On))
        {
            // Pages can have moved, and their writing changed, since the AI read them.
            int page = _doc.Pages.ToList().FindIndex(p => p.Id == c.PageId);
            if (page < 0 || PageSignature(_doc.Pages[page]) != c.Signature) { skipped++; continue; }
            strips.AddRange(c.Boxes.Select(b => (page, TapeOver(b))));
            placed++;
        }
        if (strips.Count == 0)
        {
            ShowToast("The page changed since it was read. Choose Suggest again.", error: true);
            return;
        }
        Canvas.AddTape(strips);
        _cards.Clear();
        ShowToast($"Tape added: {placed}");

        ClearAi();
        AiBody.Children.Add(AiUi.Result(ActualTheme, "\uE86C", "AppSuccessBrush",
            placed == 1 ? "1 answer is covered" : $"{placed} answers are covered", "Tap a strip to peek, or let YuNotes quiz you."));
        if (skipped > 0) AiSay($"{skipped} left out, because their page changed since it was read.", muted: true);
        AiFooter(AiUi.Button("Quiz me", () => { CloseAi(); StartQuiz(); }, primary: true), AiUndoButton(ShowCardsStart), AiUi.Button("Close", CloseAi));
    }

    // A strip a little larger than the writing, so no edges stick out.
    internal static ShapeElement TapeOver(Bbox b)
    {
        float padX = Math.Clamp(b.H * 0.14f, 3, 9), padY = Math.Clamp(b.H * 0.1f, 2, 7);
        return new ShapeElement
        {
            Kind = ShapeKind.Tape, Filled = true, StrokeWidth = 0, Color = ColorPickerControl.ParseHex("#FFF2C94C"),
            X1 = b.X - padX, Y1 = b.Y - padY, X2 = b.Right + padX, Y2 = b.Bottom + padY,
        };
    }

    // ── Summary page ────────────────────────────────────────────────────────────

    private bool _sumIdeas = true, _sumFormulas = true, _sumReview = true;

    private void OpenSummary()
    {
        if (_doc is null) return;
        OpenAi(AiView.Summary, "", "Summary page");
        _aiWholeNote = _doc.Pages.Count > 1;
        ShowSummaryStart();
    }

    private void ShowSummaryStart()
    {
        ClearAi();
        AiSay("AI writes a new page at the end of this note with what matters most. Your own pages stay as they are.");
        AiScopeChoice(ShowSummaryStart);
        var create = AiUi.Button("Create page", MakeSummary, primary: true);
        void Ready() => create.IsEnabled = _sumIdeas || _sumFormulas || _sumReview;
        void Add(string label, bool on, Action<bool> set)
        {
            var box = new CheckBox { Content = label, IsChecked = on };
            box.Checked += (_, _) => { set(true); Ready(); };
            box.Unchecked += (_, _) => { set(false); Ready(); };
            AiBody.Children.Add(box);
        }
        Add("Key ideas", _sumIdeas, v => _sumIdeas = v);
        Add("Formulas", _sumFormulas, v => _sumFormulas = v);
        Add("What to review", _sumReview, v => _sumReview = v);
        Ready();
        var pages = AiPages();
        AiSendInfo($"{PagesText(pages)}, as pictures and text", 2200L * pages.Count, 1500);
        AiFooter(create);
    }

    private async void MakeSummary()
    {
        if (_doc is not { } doc) return;
        var pages = AiPages();
        _aiBack = ShowSummaryStart;
        var status = ShowAiWait("Reading your note…");
        var summary = await RunAi(async ct =>
        {
            var (sent, _) = await ReadAiPagesAsync(pages, keepTaped: true, status, ct);
            if (sent.Count == 0) throw NothingOnPage();
            status.Text = "Writing the summary…";
            var reply = await Ai.SendAsync(AiTasks.Summary(sent), null, ct);
            return AiTasks.ReadSummary(reply.Text);
        }, MakeSummary);
        if (summary is null || !ReferenceEquals(doc, _doc)) return;

        var sections = new List<(string Title, IReadOnlyList<string> Lines)>();
        if (_sumIdeas) sections.Add(("Key ideas", summary.KeyIdeas));
        if (_sumFormulas) sections.Add(("Formulas", summary.Formulas));
        if (_sumReview) sections.Add(("What to review", summary.Review));
        sections.RemoveAll(s => s.Lines.Count == 0);
        if (sections.Count == 0)
        {
            ClearAi();
            AiSay("AI found nothing for the parts you chose. Try with another part ticked.");
            AiFooter(AiUi.Button("Back", ShowSummaryStart));
            return;
        }
        AddSummaryPages(doc, pages, sections);
    }

    private void AddSummaryPages(Document doc, IReadOnlyList<int> from, IReadOnlyList<(string Title, IReadOnlyList<string> Lines)> sections)
    {
        if (!ReferenceEquals(doc, _doc)) return;
        if (Canvas.Context.EditingSuspended)   // being saved right now: keep the result, add it after
        {
            ClearAi();
            AiSay("The summary is ready. YuNotes is saving the note; add the page when it's done.");
            AiFooter(AiUi.Button("Add page", () => AddSummaryPages(doc, from, sections), primary: true));
            return;
        }

        // Same size as the last page, without any room added beside a PDF.
        var last = doc.Pages.LastOrDefault();
        double width = last?.BackgroundContentWidth > 0 ? last.BackgroundContentWidth : last?.Width ?? 1240;
        int first = doc.Pages.Count;
        foreach (var p in SummaryPages(doc.Info.Title, $"Made with AI from {PagesText(from)}", sections, width, last?.Height ?? 1754))
        {
            p.Index = doc.Pages.Count;
            doc.Pages.Add(p);
        }
        Canvas.Rebuild();
        App.Services.History.RecordPageListChange();   // undoable: undo removes the summary
        UpdateHistoryUi();
        MarkPageSetChanged();
        if (_pagePanelOpen) _ = RefreshPagePanelAsync();
        Canvas.ScrollToPageDeferred(first);

        ClearAi();
        AiBody.Children.Add(AiUi.Result(ActualTheme, "\uE86C", "AppSuccessBrush", $"The summary is on page {first + 1}",
            "It's part of your note now: change, move or delete any of it."));
        AiAnswerActions("Summary page");
        AiFooter(AiUi.Button("Done", CloseAi, primary: true), AiUndoButton(ShowSummaryStart));
    }

    /// <summary>Lays a summary out as text boxes on blank pages, going on to
    /// another page when one is full.</summary>
    private static List<NotePage> SummaryPages(string title, string madeFrom, IReadOnlyList<(string Title, IReadOnlyList<string> Lines)> sections, double width, double height)
    {
        double unit = Math.Clamp(width / 1240, 0.35, 2);
        double margin = width * 0.08, top = height * 0.06, bottom = height * 0.94;
        var pages = new List<NotePage>();
        double y = 0;
        var ink = Microsoft.UI.Colors.Black;
        void NewPage()
        {
            pages.Add(new NotePage { Width = width, Height = height, TemplateOverride = new TemplateSettings { Kind = TemplateKind.Blank } });
            y = top;
        }
        TextElement Make(string text, double size, bool bold, double indent, Windows.UI.Color color)
        {
            var t = new TextElement
            {
                Text = text, FontSize = (float)(size * unit), Bold = bold, Color = color,
                X = margin + indent * unit, Width = width - 2 * margin - indent * unit,
            };
            t.Height = Math.Ceiling(PageRenderer.MeasureTextHeight(t) + 4 * unit);
            return t;
        }
        void Put(TextElement t, double space, double keepWith = 0)
        {
            if (y + t.Height + keepWith > bottom && y > top) NewPage();
            t.Y = y;
            pages[^1].Texts.Add(t);
            y += t.Height + space * unit;
        }
        // "Product rule: $…$" becomes the name with the typeset formula under it.
        // Maths in the middle of a sentence is written with ordinary characters.
        void PutLine(string line)
        {
            var runs = AiText.Parse(line).SelectMany(b => b.Runs).ToList();
            while (runs.Count > 1 && !runs[^1].Math && runs[^1].Text.Trim(' ', '.', ',', ';').Length == 0) runs.RemoveAt(runs.Count - 1);
            const double indent = 40;
            bool alone = runs.Count is 1 or 2 && runs[^1].Math && runs.Count(r => r.Math) == 1
                         && (runs.Count == 1 || runs[0].Text.TrimEnd().EndsWith(':'));
            var picture = alone ? MathPicture.Make(runs[^1].Text, 25 * unit, width - 2 * margin - indent * unit) : null;
            if (picture is null) { Put(Make("•  " + AiText.Plain(line), 23, false, 14, ink), 8); return; }
            if (runs.Count == 2) Put(Make("•  " + runs[0].Text.Trim(), 23, false, 14, ink), 4, keepWith: picture.Height);
            if (y + picture.Height > bottom && y > top) NewPage();
            (picture.X, picture.Y) = (margin + indent * unit, y);
            pages[^1].Images.Add(picture);
            y += picture.Height + 12 * unit;
        }

        NewPage();
        Put(Make("Summary: " + title, 38, true, 0, ink), 4);
        Put(Make(madeFrom, 18, false, 0, ColorPickerControl.ParseHex("#FF6B7280")), 26);
        foreach (var (name, lines) in sections)
        {
            Put(Make(name, 27, true, 0, ink), 8, keepWith: 60 * unit);   // a heading never ends a page
            foreach (var line in lines) PutLine(line);
            y += 18 * unit;
        }
        return pages;
    }
}
