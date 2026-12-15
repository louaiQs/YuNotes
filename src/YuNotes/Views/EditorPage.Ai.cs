using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using YuNotes.Controls;
using YuNotes.Models;
using YuNotes.Rendering;
using YuNotes.Services;
using YuNotes.Services.Ai;
using YuNotes.Tools;
using DataPackage = Windows.ApplicationModel.DataTransfer.DataPackage;
using Clipboard = Windows.ApplicationModel.DataTransfer.Clipboard;
using Rect = Windows.Foundation.Rect;

namespace YuNotes.Views;

public sealed partial class EditorPage
{
    // ─── AI panel ───────────────────────────────────────────────────────────────
    // Everything starts from the AI menu; Explain, Check my work and Make a table
    // also from the bar over a selection. All of them show in one panel beside the note. Nothing is sent until one of their buttons is pressed, and
    // nothing in the note changes until the user accepts a result.

    private enum AiView { None, Explain, Check, Table, Cards, Ask, Summary }

    private static AiService Ai => App.Services.Ai;
    private AiView _aiView;
    private CancellationTokenSource? _aiWork;
    private const double AiPanelWidth = 356, AiOverlayBelow = 860;

    private void InitAi()
    {
        AiBtn.Click += (_, _) => ShowAiMenu(AiBtn);
        FoldedAiItem.Click += (_, _) => ShowAiMenu(ViewMenuBtn);
        AiCardsItem.Click += (_, _) => OpenCards();
        AiAskItem.Click += (_, _) => OpenAsk();
        AiSummaryItem.Click += (_, _) => OpenSummary();
        AiSettingsItem.Click += (_, _) => OpenAiSettings();
        AiExplainItem.Click += (_, _) => WithSelection(StartExplain, "Draw around what you want explained, then press Explain");
        AiCheckItem.Click += (_, _) => WithSelection(StartCheck, "Draw around your working, then press Check my work");
        AiTableItem.Click += (_, _) => WithSelection(StartTable, "Draw around what should become a table, then press Table");
        AiNewBtn.Click += (_, _) => NewChat();
        SelExplainBtn.Click += (_, _) => StartExplain();
        AreaExplainBtn.Click += (_, _) => StartExplain();
        SelCheckBtn.Click += (_, _) => StartCheck();
        SelTableBtn.Click += (_, _) => StartTable();
        AreaTableBtn.Click += (_, _) => StartTable();
        AiCloseBtn.Click += (_, _) => CloseAi();
        AiPanel.KeyDown += (_, e) =>
        {
            if (e.Key != Windows.System.VirtualKey.Escape || e.Handled) return;
            e.Handled = true;
            if (_asking is not null) StopAsk(); else CloseAi();
        };
        InitAsk();

        void Refresh() => DispatcherQueue.TryEnqueue(UpdateAiButtons);
        Loaded += (_, _) => { Ai.Changed -= Refresh; Ai.Changed += Refresh; UpdateAiButtons(); };
        Unloaded += (_, _) => { Ai.Changed -= Refresh; CloseAi(); };
        SizeChanged += (_, e) => PlaceAiPanel(e.NewSize.Width);
    }

    private async void ShowAiMenu(FrameworkElement anchor)
    {
        if (Ai.Enabled && (Ai.Ready || await AiConnectDialog.ShowAsync(this)))
            AiMenu.ShowAt(anchor);
    }

    private void UpdateAiButtons()
    {
        var ready = Ai.Ready ? Visibility.Visible : Visibility.Collapsed;
        SelAiActions.Visibility = ready;
        AreaExplainBtn.Visibility = ready;
        AreaTableBtn.Visibility = ready;
        if (!Ai.Enabled) CloseAi();
        FitTopBar();
    }

    private async void OpenAiSettings()
    {
        // Same as leaving for Home: the note is saved (or asked about) first.
        if (!await ConfirmLeaveAsync()) return;
        SettingsPage.OpenOn("ai");
        MainWindow.Navigate<SettingsPage>(this);
    }

    // Explain, Check and Table need to know which part is meant. Without a selection the
    // lasso is picked up and a message says what to do with it; nothing is sent yet.
    private void WithSelection(Action start, string how)
    {
        if (Canvas.TryGetAiSelection(out _, out _)) { start(); return; }
        if (_doc is null) return;
        if (_studying) ExitStudy();
        if (_openSource is not null) { ShowOpenSource(null); ShowAiMarks(null); }   // the page is needed for drawing now
        SelectTool(_selectMode);
        ShowToast(how, seconds: 5);
        ToastIcon.Glyph = "\uEB03";   // a lasso
        ToastIcon.Foreground = ThemeBrushes.Brush(ActualTheme, "AppAccentBrush");
    }

    // Beside the note when there is room, over it in a narrow window.
    private void PlaceAiPanel(double width)
    {
        bool over = width < AiOverlayBelow;
        Grid.SetColumn(AiPanel, over ? 0 : 3);
        Grid.SetColumnSpan(AiPanel, over ? 4 : 1);
        // Solid over the page, so its writing doesn't shine through the text.
        AiPanel.Background = ThemeBrushes.Brush(ActualTheme, over ? "AppPopupCardBrush" : "AppSurfaceBrush");
        AiPanel.HorizontalAlignment = over ? HorizontalAlignment.Right : HorizontalAlignment.Stretch;
        AiPanel.Width = Math.Min(AiPanelWidth, Math.Max(280, width));
    }

    private void OpenAi(AiView view, string glyph, string title)
    {
        StopAi();
        LeaveAsk();
        if (_studying) ExitStudy();
        _aiView = view;
        AiPanelIcon.Glyph = glyph;
        AiPanelIcon.FontFamily = AiUi.Icons;
        AiPanelTitle.Text = title;
        AiNewBtn.Visibility = Visibility.Collapsed;
        PlaceAiPanel(ActualWidth);
        ClearAi();
        ShowAiNote();
        if (AiPanel.Visibility == Visibility.Visible) return;
        AiPanel.Visibility = Visibility.Visible;
        SlideInAi();
    }

    private void SlideInAi()
    {
        if (!new Windows.UI.ViewManagement.UISettings().AnimationsEnabled) return;
        var move = new Microsoft.UI.Xaml.Media.TranslateTransform { X = 28 };
        AiPanel.RenderTransform = move;
        var sb = new Microsoft.UI.Xaml.Media.Animation.Storyboard();
        void Run(DependencyObject target, string property, double from, double to)
        {
            var a = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation
            {
                From = from, To = to, Duration = TimeSpan.FromMilliseconds(180),
                EasingFunction = new Microsoft.UI.Xaml.Media.Animation.CubicEase { EasingMode = Microsoft.UI.Xaml.Media.Animation.EasingMode.EaseOut },
            };
            Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(a, target);
            Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(a, property);
            sb.Children.Add(a);
        }
        Run(move, "X", 28, 0);
        Run(AiPanel, "Opacity", 0.2, 1);
        sb.Begin();
    }

    private void CloseAi()
    {
        if (_aiView == AiView.None) return;
        StopAi();
        LeaveAsk();
        _aiView = AiView.None;
        AiPanel.Visibility = Visibility.Collapsed;
        ClearAi();
        _cards.Clear();
        _aiArea = null;
        Canvas.Focus(FocusState.Programmatic);
    }

    private void StopAi()
    {
        _aiWork?.Cancel();
        _aiWork = null;
    }

    // Another note came into view. The chat stays: its sources can be in any
    // note. Everything else belonged to the note that was open before.
    private void OnAiNoteChanged()
    {
        if (_aiView is AiView.None) return;
        if (_aiView is not AiView.Ask) { CloseAi(); return; }
        if (_asking is not null) StopAsk();
        if (_pendingSource is null) ShowOpenSource(null);
        ShowPendingSource();
    }

    // ── Panel content ───────────────────────────────────────────────────────────

    private void ClearAi()
    {
        AiBody.Children.Clear();
        AiFooter();
        ShowAiMarks(null);
    }

    private TextBlock AiSay(string text, bool muted = false, bool bold = false)
    {
        var t = AiUi.Text(ActualTheme, text, muted ? 13 : 14, muted, bold);
        AiBody.Children.Add(t);
        return t;
    }

    private void AiFooter(params UIElement[] buttons)
    {
        AiFoot.Children.Clear();
        AiFoot.Orientation = Orientation.Horizontal;
        foreach (var b in buttons) AiFoot.Children.Add(b);
        AiFoot.Margin = new Thickness(0, 0, 0, buttons.Length > 0 ? 8 : 0);
    }

    // What will be sent, to whom and roughly what it costs, before each first request.
    private void AiSendInfo(string what, long inputTokens, long outputTokens)
    {
        var text = $"Sent to {Ai.SenderText}: {what}.";
        if (!Ai.UsesPlan(Ai.Provider)) text += $" Cost: {Ai.CostText(inputTokens, outputTokens)}.";
        AiInfo("\uE88E", text);
    }

    private TextBlock AiInfo(string glyph, string text)
    {
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var icon = AiUi.Icon(ActualTheme, glyph, 15, "AppTextSecondaryBrush");
        icon.VerticalAlignment = VerticalAlignment.Top;
        icon.Margin = new Thickness(0, 1, 0, 0);
        row.Children.Add(icon);
        var said = AiUi.Text(ActualTheme, text, 12, muted: true);
        Grid.SetColumn(said, 1);
        row.Children.Add(said);
        AiBody.Children.Add(row);
        return said;
    }

    // The line at the bottom of the panel. OpenAI asks apps to show the part about
    // the plan wherever it is used.
    private void ShowAiNote()
    {
        AiNote.Children.Clear();
        bool plan = Ai.UsesPlan(Ai.Provider);
        var text = AiUi.Text(ActualTheme, plan ? "AI can be wrong. Using ChatGPT plan." : $"{Ai.SenderText} can be wrong. Check it yourself.", 12, muted: true);
        text.VerticalAlignment = VerticalAlignment.Center;
        AiNote.Children.Add(text);
        if (!plan) return;
        var usage = AiUi.Link("Manage usage", () => AiUi.Open(AiCatalog.ChatGptUsagePage));
        usage.FontSize = 12;
        usage.VerticalAlignment = VerticalAlignment.Center;
        AiNote.Children.Add(usage);
    }

    // Small buttons under an answer. The report page opens in the browser;
    // nothing from the note is put into it.
    private void AiAnswerActions(string feature, Func<string>? copy = null, Action? again = null)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, Margin = new Thickness(-8, -4, 0, 0) };
        if (copy is not null) row.Children.Add(AiUi.IconButton(ActualTheme, "\uE14D", "Copy", () => CopyAiText(copy())));
        if (again is not null) row.Children.Add(AiUi.IconButton(ActualTheme, "\uE5D5", "Answer again", again));
        row.Children.Add(AiUi.IconButton(ActualTheme, "\uE153", "Report a wrong or harmful answer", () => AiUi.Open(
            "https://github.com/yoztuerk/YuNotes/issues/new?title=" + Uri.EscapeDataString($"AI answer: {feature}") +
            "&body=" + Uri.EscapeDataString($"What was wrong with the answer?\n\n\n(Made with {Ai.SenderText}. This page is public: leave out anything private.)"))));
        AiBody.Children.Add(row);
    }

    private TextBlock ShowAiWait(string text)
    {
        ClearAi();
        var (row, label) = AiUi.Wait(ActualTheme, text);
        AiBody.Children.Add(row);
        AiFooter(AiUi.Button("Cancel", () => { StopAi(); _aiBack?.Invoke(); }));
        return label;
    }

    // Shows an answer while it is being written. The text so far comes from another
    // thread, many times a second: only the newest one is drawn.
    private Action<string> AiLive(AiView view, CancellationToken ct, Action<string> show)
    {
        string latest = "";
        int queued = 0;
        return text =>
        {
            Volatile.Write(ref latest, text);
            if (Interlocked.Exchange(ref queued, 1) == 1) return;
            if (!DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                {
                    Volatile.Write(ref queued, 0);
                    if (ct.IsCancellationRequested || _aiWork is null || _aiView != view) return;
                    show(Volatile.Read(ref latest));
                })) Volatile.Write(ref queued, 0);
        };
    }

    // Where Cancel and "Try again" lead for the feature that is open.
    private Action? _aiBack;

    private void ShowAiProblem(Exception ex, Action retry, bool keepBody = false)
    {
        if (ex is not AiException) App.LogError(ex, "AI");
        var ai = ex as AiException ?? new AiException(AiProblem.Other, "Something went wrong. Please try again.");
        if (!keepBody) ClearAi();
        var text = AiSay(ai.Message);
        AutomationProperties.SetLiveSetting(text, AutomationLiveSetting.Assertive);

        // What fixes it comes first; "Try again" only leads when there is nothing to fix.
        bool primary = true;
        void Add(string label, Action click) { AiBody.Children.Add(AiUi.Button(label, click, primary)); primary = false; }
        if (ai.Link is { } link) Add(ai.LinkText ?? "Open", () => AiUi.Open(link));
        if (ai.Problem is AiProblem.NotConnected or AiProblem.BadKey or AiProblem.NotEligible)
            Add("Connect again", async () => { if (await AiConnectDialog.ShowAsync(this, Ai.Provider)) retry(); });
        else if (ai.Problem is AiProblem.MonthlyLimit or AiProblem.ModelMissing) Add("AI settings", OpenAiSettings);
        if (keepBody) Add("Try again", retry);
        else AiFooter(AiUi.Button("Try again", retry, primary), AiUi.Button("Back", () => _aiBack?.Invoke()));
    }

    /// <summary>Runs one request. Comes back with null when it was cancelled,
    /// replaced by another, or failed (the panel then says why).</summary>
    private async Task<T?> RunAi<T>(Func<CancellationToken, Task<T>> work, Action retry, bool keepBody = false) where T : class
    {
        StopAi();
        var cts = _aiWork = new CancellationTokenSource();
        try
        {
            var result = await work(cts.Token);
            return ReferenceEquals(_aiWork, cts) ? result : null;
        }
        catch (OperationCanceledException) { return null; }
        catch (Exception ex)
        {
            if (ReferenceEquals(_aiWork, cts)) ShowAiProblem(ex, retry, keepBody);
            return null;
        }
        finally { if (ReferenceEquals(_aiWork, cts)) _aiWork = null; }
    }

    // Marks on the page use the same highlight as search, so the find bar closes first.
    private void ShowAiMarks(IReadOnlyCollection<(int Page, Bbox Box)>? marks, (int Page, Bbox Box)? current = null)
    {
        if (SearchPanel.Visibility == Visibility.Visible)
        {
            if (marks is null) return;   // search is showing its own
            CloseSearch();
        }
        static Rect R(Bbox b) => new(b.X, b.Y, Math.Max(1, b.W), Math.Max(1, b.H));
        if (marks is null || marks.Count == 0) { Canvas.SetSearchHighlights(null); return; }
        Canvas.SetSearchHighlights(marks.GroupBy(m => m.Page).ToDictionary(g => g.Key, g => g.Select(m => R(m.Box)).ToList()),
                                   current?.Page ?? -1, current is { } c ? R(c.Box) : null);
    }

    private void GoToMark((int Page, Bbox Box) m) =>
        Canvas.ScrollToRect(m.Page, new Rect(m.Box.X, m.Box.Y, Math.Max(1, m.Box.W), Math.Max(1, m.Box.H)), keepX: true);

    private void CopyAiText(string text)
    {
        var dp = new DataPackage();
        dp.SetText(text);
        Clipboard.SetContent(dp);
        ShowToast("Copied");
    }

    // ── What is on a page ───────────────────────────────────────────────────────

    /// <summary>Everything written on a page of this note, numbered. Reads the
    /// handwriting first if it changed since it was last read.</summary>
    private async Task<List<AiWord>> ReadPageWordsAsync(NotePage p, int key, int firstNumber, bool keepTaped, CancellationToken ct)
    {
        SeedInkWordsFromIndex();
        var pen = p.Strokes.Where(s => s.Kind == StrokeKind.Pen).ToList();
        var sig = InkSignature(p);
        if (pen.Count > 0 && !(_inkWords.TryGetValue(p.Id, out var known) && known.Sig == sig)
            && await Task.Run(() => HandwritingRecognizer.IsAvailable, ct))
        {
            try { _inkWords[p.Id] = (sig, await HandwritingRecognizer.RecognizeAsync(p.Strokes.ToList())); }
            catch (Exception ex) { App.LogError(ex, "Reading handwriting for AI"); }   // the picture still shows it
            ct.ThrowIfCancellationRequested();
        }
        var boxes = new List<Services.TextBox>();
        if (_inkWords.TryGetValue(p.Id, out var ink) && ink.Sig == sig) boxes.AddRange(ink.Words);
        boxes.AddRange(SearchIndex.PdfBoxes(p.TextRuns, 0));
        boxes.AddRange(p.Texts.SelectMany(PageRenderer.TypedWords).Select(w => new Services.TextBox
        {
            T = w.Word, K = TextSource.Typed, X = (float)w.Box.X, Y = (float)w.Box.Y, W = (float)w.Box.Width, H = (float)w.Box.Height,
        }));
        return AiWords.Build(key, boxes, pen.Select(Bbox.Of), keepTaped ? Array.Empty<Bbox>() : TapeOn(p), firstNumber);
    }

    private static List<Bbox> TapeOn(NotePage p) =>
        p.Shapes.Where(s => s.Kind == ShapeKind.Tape).Select(s => Bbox.Of(s)).ToList();

    // Tells whether a page still is what the AI saw, so tape never lands where
    // the writing used to be.
    private static string PageSignature(NotePage p) =>
        $"{InkSignature(p)}|{p.Width:0}x{p.Height:0}|{p.BackgroundLeft:0}|{p.Gaps.Count}|" +
        string.Join(",", p.Texts.Select(t => $"{t.X:0}:{t.Y:0}:{t.Width:0}:{t.Text.Length}"));

    // The lassoed area, kept so "Simpler" or "Try again" use the same one even
    // after the selection is gone.
    private sealed record AiArea(int Page, string PageId, Bbox Region, byte[] Png, List<AiWord> Words)
    {
        public string Text => string.Join("\n", Words.GroupBy(w => w.Line).Select(l => string.Join(" ", l.Select(w => w.Text))));
    }
    private AiArea? _aiArea;

    private async Task<AiArea> ReadAreaAsync(int page, Bbox region, AiTape tape, CancellationToken ct, bool numberLines = false)
    {
        var p = _doc!.Pages[page];
        var all = await ReadPageWordsAsync(p, page, 1, keepTaped: tape == AiTape.Seen, ct);
        // Only what was selected, with its lines counted from the top again.
        var inside = all.Where(w => AiWords.Share(w.Box, region) > 0.5f).ToList();
        var lines = inside.Select(w => w.Line).Distinct().OrderBy(l => l).ToList();
        var words = inside.Select(w => w with { Line = lines.IndexOf(w.Line) }).ToList();
        var png = Canvas.RenderRegionForAi(page, region, tape, numberLines ? AiWords.LineBoxes(words) : null)
                  ?? throw new AiException(AiProblem.Other, "That part of the page couldn't be read. Try selecting it again.");
        return new AiArea(page, p.Id, region, png, words);
    }

    private bool TakeAiArea(out int page, out Bbox region)
    {
        page = -1; region = default;
        return _doc is not null && Ai.Ready && Canvas.TryGetAiSelection(out page, out region) && page < _doc.Pages.Count;
    }

    // ── Explain ─────────────────────────────────────────────────────────────────

    private readonly Dictionary<ExplainLevel, string> _explained = new();
    private ExplainLevel? _explainShown;

    private void StartExplain()
    {
        if (!TakeAiArea(out int page, out var region)) return;
        OpenAi(AiView.Explain, "\uE0F0", "Explain");
        _explained.Clear();
        _explainShown = null;
        _aiArea = null;
        Explain(ExplainLevel.Normal, page, region);
    }

    // The choice of level stays in place while an explanation is written below it.
    private StackPanel ExplainPage(ExplainLevel level, int page, Bbox region)
    {
        ClearAi();
        var levels = new ChoiceStrip();
        foreach (var name in new[] { "Simpler", "Normal", "Example" }) levels.Add(name, name);
        levels.SelectedIndex = (int)level;
        levels.ItemClicked += (_, i) => { if (i != (int)level) Explain((ExplainLevel)i, page, region); };
        AiBody.Children.Add(levels);
        var shown = new StackPanel();
        AiBody.Children.Add(shown);
        return shown;
    }

    private async void Explain(ExplainLevel level, int page, Bbox region)
    {
        StopAi();   // another level can still be on its way
        if (_explained.ContainsKey(level)) { ShowExplanation(level, page, region); return; }
        _aiBack = _explainShown is { } before ? () => ShowExplanation(before, page, region) : CloseAi;
        var shown = ExplainPage(level, page, region);
        shown.Children.Add(AiUi.Wait(ActualTheme, _aiArea is null ? "Reading your selection…" : "Thinking…").Row);
        AiFooter(AiUi.Button("Cancel", () => { StopAi(); _aiBack?.Invoke(); }));
        var reply = await RunAi(async ct =>
        {
            _aiArea ??= await ReadAreaAsync(page, region, AiTape.AsOnScreen, ct);
            var request = AiTasks.Explain(_aiArea.Png, _aiArea.Text, level, _explained.GetValueOrDefault(ExplainLevel.Normal));
            return await Ai.SendAsync(request, AiLive(AiView.Explain, ct, text =>
            {
                if (AiText.Arrived(text) is { Length: > 0 } now) AiUi.Show(shown, ActualTheme, now);
            }), ct);
        }, () => Explain(level, page, region));
        if (reply is null) return;
        _explained[level] = reply.Text.Trim();
        ShowExplanation(level, page, region);
    }

    private void ShowExplanation(ExplainLevel level, int page, Bbox region)
    {
        _explainShown = level;
        var text = _explained[level];
        AiUi.Show(ExplainPage(level, page, region), ActualTheme, text);
        AiAnswerActions("Explain", () => AiText.Plain(text));

        Button? add = null;
        add = AiUi.Button("Add to page", () =>
        {
            if (_doc is null || Canvas.Context.EditingSuspended || page >= _doc.Pages.Count) return;
            Canvas.AddAnswerNear(page, region, text);
            add!.IsEnabled = false;
            add.Content = "Added";
            ShowToast("Explanation added to the page");
        }, primary: true);
        AiFooter(add);
    }

    // ── Check my work ───────────────────────────────────────────────────────────

    private void StartCheck()
    {
        if (!TakeAiArea(out int page, out var region)) return;
        OpenAi(AiView.Check, "\uF0C5", "Check my work");
        // The result is marked line by line, so the selection and its bar make room.
        Canvas.ClearSelectionArea();
        Canvas.ClearSelection();
        UpdateSelectionUi();
        CheckWork(page, region);
    }

    private async void CheckWork(int page, Bbox region)
    {
        _aiBack = CloseAi;
        var status = ShowAiWait("Reading your working…");
        _aiArea = null;   // read again each time: it may have been corrected since
        var check = await RunAi(async ct =>
        {
            if (page >= _doc!.Pages.Count) throw new AiException(AiProblem.Other, "That page isn't in the note any more.");
            _aiArea = await ReadAreaAsync(page, region,
                App.Services.Settings.Current.AiSeesTape ? AiTape.Seen : AiTape.Covered, ct, numberLines: true);
            int lines = _aiArea.Words.Count == 0 ? 0 : _aiArea.Words.Max(w => w.Line) + 1;
            if (lines == 0) return new WorkCheck(false, new(), "", "");   // nothing written: no need to ask
            status.Text = lines == 1 ? "Checking 1 line…" : $"Checking {lines} lines…";
            var reply = await Ai.SendAsync(AiTasks.CheckWork(_aiArea.Png, _aiArea.Words), null, ct);
            return AiTasks.ReadWorkCheck(reply.Text, lines);
        }, () => CheckWork(page, region));
        if (check is not null) ShowCheck(check, region, showFix: false);
    }

    private void ShowCheck(WorkCheck check, Bbox region, bool showFix)
    {
        ClearAi();
        if (!check.IsWork || _aiArea is not { } area)
        {
            AiBody.Children.Add(AiUi.Result(ActualTheme, "\uE887", "AppTextSecondaryBrush", "No worked exercise found",
                "Draw around your own steps, one line under the other, and try again."));
            AiFooter(AiUi.Button("Close", CloseAi));
            return;
        }

        var wrong = check.Lines.FirstOrDefault(l => l.Verdict == LineVerdict.Wrong);
        int unsure = check.Lines.Count(l => l.Verdict != LineVerdict.Right), right = check.Lines.Count - unsure;
        int mistakes = check.Lines.Count(l => l.Verdict == LineVerdict.Wrong);
        AiBody.Children.Add(
            wrong is not null ? AiUi.Result(ActualTheme, "\uE5C9", "AppDangerBrush", mistakes == 1 ? "Found a mistake" : $"Found {mistakes} mistakes",
                                            right > 0 ? $"{right} of {check.Lines.Count} lines are right." : null)
            : unsure > 0 ? AiUi.Result(ActualTheme, "\uE887", "AppTextSecondaryBrush", "No mistakes found", "But not every line could be checked.")
            : AiUi.Result(ActualTheme, "\uE86C", "AppSuccessBrush", "Everything looks right",
                          check.Lines.Count == 1 ? "1 line checked." : $"All {check.Lines.Count} lines checked."));

        // Where lines are on the page; null when the AI counted more than were read here.
        Bbox? Place(int from, int to)
        {
            var boxes = area.Words.Where(w => w.Line >= from && w.Line <= to).Select(w => w.Box).ToList();
            return boxes.Count == 0 ? null : boxes.Aggregate(Bbox.Union);
        }
        void Mark(Bbox? box, bool go)
        {
            if (box is not { } b) return;
            ShowAiMarks(new[] { (area.Page, b) }, (area.Page, b));
            if (go) GoToMark((area.Page, b));
        }

        if (unsure > 0) AiSay("Press a line to see it on the page.", muted: true);
        for (int i = 0; unsure > 0 && i < check.Lines.Count; i++)
        {
            var l = check.Lines[i];
            // Right lines that follow each other need only one entry.
            int last = i;
            while (l.Verdict == LineVerdict.Right && last + 1 < check.Lines.Count && check.Lines[last + 1].Verdict == LineVerdict.Right) last++;
            var (glyph, brush, name) = l.Verdict switch
            {
                LineVerdict.Right => ("\uE86C", "AppSuccessBrush", last > i ? "are right" : "is right"),
                LineVerdict.Wrong => ("\uE5C9", "AppDangerBrush", "has a mistake"),
                LineVerdict.Follows => ("\uE5DA", "AppTextSecondaryBrush", "follows from the mistake"),
                _ => ("\uE887", "AppTextSecondaryBrush", "couldn't be checked"),
            };
            var title = last > i ? $"Lines {l.Line + 1} {(last == i + 1 ? "and" : "to")} {check.Lines[last].Line + 1} {name}" : $"Line {l.Line + 1} {name}";
            var note = l.Verdict == LineVerdict.Right ? "" : l.Note;
            var place = Place(l.Line, check.Lines[last].Line);
            bool main = ReferenceEquals(l, wrong);

            var row = new Grid { ColumnSpacing = 10 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var icon = AiUi.Icon(ActualTheme, glyph, 18, brush);
            icon.VerticalAlignment = VerticalAlignment.Top;
            row.Children.Add(icon);
            var text = new StackPanel { Spacing = 2 };
            text.Children.Add(AiUi.Text(ActualTheme, title, 14, bold: main));
            if (note.Length > 0) text.Children.Add(AiUi.Sentence(ActualTheme, note, AiUi.PanelText - 54, 13, muted: true));
            Grid.SetColumn(text, 1);
            row.Children.Add(text);
            var line = AiUi.Row(row, note.Length > 0 ? $"{title}. {AiText.Plain(note)}" : title, () => Mark(place, go: true));
            i = last;
            if (!main) { AiBody.Children.Add(line); continue; }

            // The mistake comes with its hint, and the fix only when asked for.
            Mark(place, go: false);
            line.Margin = new Thickness(-8, -6, -8, 0);
            var card = new StackPanel { Spacing = 8 };
            card.Children.Add(line);
            void Part(string t)
            {
                var host = new StackPanel { Margin = new Thickness(0, 0, 0, 2) };
                AiUi.Show(host, ActualTheme, t, width: AiUi.PanelText - 26);
                card.Children.Add(host);
            }
            if (check.Hint.Length > 0) Part("**Hint:** " + check.Hint);
            if (showFix) Part(check.Fix.Length > 0 ? "**Fix:** " + check.Fix : "There's no worked-out fix for this one.");
            card.Children.Add(AiUi.Button(showFix ? "Hide the fix" : "Show the fix", () => ShowCheck(check, region, !showFix)));
            AiBody.Children.Add(AiUi.Card(ActualTheme, card, "AppDangerBrush"));
        }
        AiAnswerActions("Check my work");
        void Again()
        {
            int now = _doc?.Pages.ToList().FindIndex(p => p.Id == area.PageId) ?? -1;   // it can have moved
            if (now < 0) ShowToast("That page isn't in the note any more", error: true); else CheckWork(now, region);
        }
        if (unsure > 0) AiFooter(AiUi.Button("Check again", Again, primary: true), AiUi.Button("Close", CloseAi));
        else AiFooter(AiUi.Button("Close", CloseAi));
    }
}
