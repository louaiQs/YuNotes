using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using YuNotes.Controls;
using YuNotes.Services.Ai;
using YuNotes.Tools;

namespace YuNotes.Views;

public sealed partial class EditorPage
{
    // ─── Ask your notes ─────────────────────────────────────────────────────────
    // Finds the pages that fit the question on this PC, sends only those, and
    // shows where in the notes each answer comes from. What is under tape is
    // left out, so an answer never spoils a study card.

    private sealed record AskSource(string Label, string Path, int Page, Bbox Box);
    private sealed class AskTurn
    {
        public required string Question { get; init; }
        public string Answer { get; init; } = "";
        public bool Found { get; init; } = true;
        public bool FromNotes { get; init; } = true;
        public bool AllNotes { get; init; }
        public List<AskSource> Sources { get; init; } = new();
        public string Read { get; init; } = "";          // which pages the AI got, in their order
        public string ReadInFull { get; init; } = "";    // the same when that is too long for the panel
    }

    // One page that could be sent: from the open note (its words read live) or
    // from the search index.
    private sealed record AskPage(string Path, string Title, int Index, Services.PageText? Indexed, List<AiWord>? Live);

    private readonly List<AskTurn> _chat = new();
    private bool _askAllNotes;
    private AskSource? _pendingSource;
    private const int AskMaxPages = 8, AskMaxPictures = 3;

    private Microsoft.UI.Xaml.Controls.TextBox? _askInput;
    private Button? _askSend;
    private string _askDraft = "";
    private string? _asking;         // the question being answered now
    private AskTurn? _askReplaces;   // the earlier answer it would take the place of
    private AskSource? _openSource;  // the one marked on the page
    private readonly List<(Microsoft.UI.Xaml.Controls.Primitives.ToggleButton Chip, AskSource Source)> _askChips = new();

    private void InitAsk()
    {
        var key = new Microsoft.UI.Xaml.Input.KeyboardAccelerator
        {
            Key = Windows.System.VirtualKey.J, Modifiers = Windows.System.VirtualKeyModifiers.Control,
        };
        key.Invoked += async (_, e) =>
        {
            if (!Ai.Enabled || _presenting || _doc is null) return;
            e.Handled = true;
            if (Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(XamlRoot).Any(x => x.Child is ContentDialog)) return;
            // A second press closes it again, unless the cursor was somewhere else.
            if (_aiView == AiView.Ask && _askInput?.FocusState != FocusState.Unfocused) { CloseAi(); return; }
            if (Ai.Ready || await AiConnectDialog.ShowAsync(this)) OpenAsk();
        };
        KeyboardAccelerators.Add(key);

        // Scrolling by hand wins over keeping the question in view.
        void Mine() => _askFollow = false;
        AiScroller.AddHandler(PointerWheelChangedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler((_, _) => Mine()), true);
        AiScroller.DirectManipulationStarted += (_, _) => Mine();
    }

    private void OpenAsk()
    {
        if (_doc is null) return;
        if (_aiView != AiView.Ask)
        {
            OpenAi(AiView.Ask, "\uE8AF", "Ask your notes");
            _askFollow = true;
            ShowAskInput();
            ShowChat();
        }
        _askInput?.Focus(FocusState.Programmatic);
    }

    private void NewChat()
    {
        if (_asking is not null) StopAsk();
        _chat.Clear();
        _askDraft = "";
        if (_askInput is not null) _askInput.Text = "";
        ShowChat();
        _askInput?.Focus(FocusState.Programmatic);
    }

    // ── The question box ────────────────────────────────────────────────────────

    // Made once, so it keeps its text and the cursor while answers come and go.
    private void ShowAskInput()
    {
        var scope = new ChoiceStrip();
        foreach (var label in new[] { "This note", "All notes" }) scope.Add(label, label);
        for (int i = 0; i < scope.Count; i++) { scope.ButtonAt(i).Height = 28; scope.ButtonAt(i).FontSize = 12; }
        scope.SelectedIndex = _askAllNotes ? 1 : 0;
        scope.ItemClicked += (_, i) => SetAskScope(i == 1);
        _askScope = scope;

        var input = _askInput = new Microsoft.UI.Xaml.Controls.TextBox
        {
            PlaceholderText = AskPrompt(), Text = _askDraft, MaxLength = 1000,
            TextWrapping = TextWrapping.Wrap, MinHeight = 36, MaxHeight = 120, CornerRadius = new CornerRadius(10),
        };
        AutomationProperties.SetName(input, "Question");
        input.TextChanged += (_, _) => { _askDraft = input.Text; ShowAskState(); };
        input.KeyDown += (_, e) =>
        {
            if (e.Key != Windows.System.VirtualKey.Enter) return;
            e.Handled = true;
            if (_asking is null) SendQuestion();
        };
        _askSend = new Button
        {
            Width = 36, Height = 36, Padding = new Thickness(0), CornerRadius = new CornerRadius(18), VerticalAlignment = VerticalAlignment.Bottom,
            Style = (Style)Application.Current.Resources["AccentButtonStyle"],
        };
        _askSend.Click += (_, _) => { if (_asking is null) SendQuestion(); else StopAsk(); };

        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(_askSend, 1);
        row.Children.Add(input);
        row.Children.Add(_askSend);
        _askOrderShort = AiUi.Text(ActualTheme, "", 12, muted: true);
        _askOrderShort.VerticalAlignment = VerticalAlignment.Center;
        AiFooter(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { scope, _askOrderShort } }, row);
        AiFoot.Orientation = Orientation.Vertical;
        ShowAskState();
        ShowAskOrder();
    }
    private ChoiceStrip? _askScope;
    private TextBlock? _askOrderShort, _askOrder;

    // Which pages are read first, beside the question box and above what is sent.
    // It follows the page in view.
    private void ShowAskOrder()
    {
        if (_aiView != AiView.Ask || _askOrderShort is null || _doc is not { Pages.Count: > 0 } doc) return;
        int here = Math.Clamp(Canvas.ActivePageIndex, 0, doc.Pages.Count - 1);
        var (sentence, few) = AiPageFinder.Plan(_askAllNotes, IsEmptyPage(doc.Pages[here]) ? null : here, doc.Pages.Count, AskMaxPages);
        if (_askOrder is not null) _askOrder.Text = sentence;
        if (_askOrderShort.Text == few && ToolTipService.GetToolTip(_askOrderShort) as string == sentence) return;
        _askOrderShort.Text = few;
        ToolTipService.SetToolTip(_askOrderShort, sentence);
    }

    private string AskPrompt() => _askAllNotes ? "Ask about all your notes" : "Ask about this note";

    private void SetAskScope(bool all)
    {
        _askAllNotes = all;
        if (_askScope is not null) _askScope.SelectedIndex = all ? 1 : 0;
        if (_askInput is not null) _askInput.PlaceholderText = AskPrompt();
        if (_chat.Count == 0 && _asking is null) ShowChat();   // what is sent and the ideas depend on it
        ShowAskOrder();
    }

    // One button sends the question and, while an answer is on its way, stops it.
    private void ShowAskState()
    {
        if (_askSend is null || _askInput is null) return;
        bool busy = _asking is not null;
        var name = busy ? "Stop" : "Ask";
        _askSend.IsEnabled = busy || _askInput.Text.Trim().Length > 0;
        if (AutomationProperties.GetName(_askSend) == name) return;
        _askSend.Content = busy ? new TextBlock { Text = "\u25A0", FontSize = 15 }   // a filled square
                                : new FontIcon { Glyph = "\uE5D8", FontSize = 18, FontFamily = AiUi.Icons };
        AutomationProperties.SetName(_askSend, name);
        ToolTipService.SetToolTip(_askSend, name);
    }

    private void SendQuestion()
    {
        var q = (_askInput?.Text ?? "").Trim();
        if (q.Length == 0) return;
        _askInput!.Text = "";
        AskQuestion(q, _askAllNotes);
    }

    // ── The chat ────────────────────────────────────────────────────────────────

    private void ShowChat()
    {
        AiBody.Children.Clear();
        _askChips.Clear();
        _askOrder = null;
        AiNewBtn.Visibility = _chat.Count > 0 || _asking is not null ? Visibility.Visible : Visibility.Collapsed;
        if (_chat.Count == 0 && _asking is null) { ShowAskIntro(); return; }
        foreach (var turn in _chat) AddTurn(turn);
        KeepQuestionInView();
    }

    private void ShowAskIntro()
    {
        ShowOpenSource(null);
        ShowAiMarks(null);
        AiSay(_askAllNotes ? "Ask about anything you wrote, in any note. Name the topic, so the right pages are found."
                           : "Ask about what you wrote. Answers come only from your notes and show you the line they're from.");
        if (!_askAllNotes)
        {
            var ideas = new StackPanel { Spacing = 6 };
            foreach (var (glyph, idea) in new[]
            {
                ("\uF0C5", "Is my work on this page right?"),
                ("\uE0F0", "What are the main points of this note?"),
                ("\uE6B1", "What did I leave unfinished?"),
            })
            {
                var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
                line.Children.Add(AiUi.Icon(ActualTheme, glyph, 16, "AppAccentBrush"));
                line.Children.Add(AiUi.Text(ActualTheme, idea, 13));
                ideas.Children.Add(AiUi.Row(line, idea, () => AskQuestion(idea, allNotes: false), framed: true));
            }
            AiBody.Children.Add(ideas);
        }
        _askOrder = AiInfo("\uE873", "");
        ShowAskOrder();
        AiSendInfo("your question, the text of those pages, and pictures of the first " + AskMaxPictures + (_askAllNotes ? " that are in this note" : ""), 7000, 500);
    }

    private void AddTurn(AskTurn turn)
    {
        bool last = ReferenceEquals(turn, _chat[^1]) && _asking is null;
        AddQuestion(turn.Question);
        var answer = new StackPanel();
        AiBody.Children.Add(answer);
        ShowAnswer(answer, turn);
        // Where it is from, unless that can only be this page.
        if (turn.Sources.Count > 0 && (_doc?.Pages.Count > 1 || turn.Sources.Any(s => !SamePath(s.Path, _doc?.Info.FilePath ?? ""))))
            AiBody.Children.Add(AiUi.Pages(ActualTheme, SourcesOf(turn, chips: false)));
        if (turn.Read.Length > 0)
        {
            var read = AiUi.Text(ActualTheme, turn.Read, 12, muted: true);
            if (turn.ReadInFull.Length > 0) ToolTipService.SetToolTip(read, turn.ReadInFull);
            AiBody.Children.Add(read);
        }
        AiAnswerActions("Ask your notes", () => AiText.Plain(turn.Answer, turn.Sources.Count), !last ? null : () =>
        {
            if (turn.FromNotes) AskQuestion(turn.Question, turn.AllNotes, replaces: turn); else AskWithoutNotes(turn);
        });
        if (turn.Found || !last) return;
        if (!turn.AllNotes)
            AiBody.Children.Add(AiUi.Button("Search all notes", () =>
            {
                SetAskScope(all: true);
                AskQuestion(turn.Question, allNotes: true, replaces: turn);
            }));
        AiBody.Children.Add(AiUi.Button("Answer without my notes", () => AskWithoutNotes(turn)));
    }

    private void ShowAnswer(StackPanel host, AskTurn turn) =>
        AiUi.Show(host, ActualTheme, (turn.FromNotes ? "" : "**Not from your notes**\n\n") + turn.Answer, SourcesOf(turn, chips: true));

    private AiSources SourcesOf(AskTurn turn, bool chips) => new(
        turn.Sources.Select(s => s.Label).ToList(),
        i => ToggleSource(turn.Sources[i], canClose: chips),
        (i, chip) =>
        {
            _askChips.Add((chip, turn.Sources[i]));
            chip.IsChecked = turn.Sources[i] == _openSource;
        });

    // Pressing the number of the place that is marked takes the mark away again.
    private void ToggleSource(AskSource source, bool canClose)
    {
        if (canClose && source == _openSource) { ShowOpenSource(null); ShowAiMarks(null); return; }
        ShowOpenSource(source);
        _ = OpenSourceAsync(source);
    }

    private void ShowOpenSource(AskSource? source)
    {
        _openSource = source;
        foreach (var (chip, s) in _askChips) chip.IsChecked = s == source;
    }

    private void AddQuestion(string question)
    {
        var bubble = new Border
        {
            Background = ThemeBrushes.Brush(ActualTheme, "AppAccentSoftBrush"),
            CornerRadius = new CornerRadius(12, 12, 4, 12), Padding = new Thickness(12, 8, 12, 9),
            HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(32, AiBody.Children.Count == 0 ? 0 : 12, 0, 0),
            Child = AiUi.Text(ActualTheme, question, 14),
        };
        AiBody.Children.Add(bubble);
        _askAnchor = bubble;
    }

    // The newest question moves up while its answer grows, but never out of sight:
    // reading starts at the top of an answer, not at its end.
    private FrameworkElement? _askAnchor;
    private bool _askFollow = true;

    private void KeepQuestionInView()
    {
        if (!_askFollow) return;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (!_askFollow || _aiView != AiView.Ask || _askAnchor is not { } question || !AiBody.Children.Contains(question)) return;
            AiScroller.UpdateLayout();
            double top = question.TransformToVisual(AiBody).TransformPoint(default).Y - 8;
            double to = Math.Min(Math.Max(0, top), AiScroller.ScrollableHeight);
            if (to > AiScroller.VerticalOffset + 0.5) AiScroller.ChangeView(null, to, null, disableAnimation: true);
        });
    }

    // ── Asking ──────────────────────────────────────────────────────────────────

    // The conversation so far, for follow-up questions.
    private List<(string Q, string A)> EarlierAnswers() =>
        _chat.Where(t => t.Found).TakeLast(3).Select(t => (t.Question, t.Answer)).ToList();

    private void AskQuestion(string question, bool allNotes, AskTurn? replaces = null) =>
        RunAsk(question, replaces, allNotes ? "Looking through your notes…" : "Reading this note…",
               (earlier, status, show, ct) => AnswerFromNotesAsync(question, allNotes, earlier, status, show, ct),
               () => AskQuestion(question, allNotes, replaces));

    private void AskWithoutNotes(AskTurn before) =>
        RunAsk(before.Question, before, "Thinking…", async (earlier, _, show, ct) =>
        {
            AskTurn Turn(string answer) => new() { Question = before.Question, Answer = answer, FromNotes = false, AllNotes = before.AllNotes };
            var reply = await Ai.SendAsync(AiTasks.AskWithoutNotes(before.Question, earlier), AiLive(AiView.Ask, ct, text =>
            {
                if (AiText.Arrived(text).Trim() is { Length: > 0 } now) show(Turn(now));
            }), ct);
            return Turn(reply.Text.Trim());
        }, () => AskWithoutNotes(before));

    private delegate Task<AskTurn> AskWork(List<(string Q, string A)> earlier, TextBlock status, Action<AskTurn> show, CancellationToken ct);

    // `replaces` goes out of the chat for the new answer, and comes back if there is none.
    private async void RunAsk(string question, AskTurn? replaces, string waiting, AskWork work, Action retry)
    {
        if (_doc is null || _asking is not null || _aiView != AiView.Ask) return;
        _asking = question;
        _askReplaces = replaces is not null && _chat.Remove(replaces) ? replaces : null;
        _askFollow = true;
        ShowOpenSource(null);
        ShowAiMarks(null);
        ShowAskState();
        ShowChat();
        AddQuestion(question);
        var answer = new StackPanel();
        var (row, status) = AiUi.Wait(ActualTheme, waiting);
        answer.Children.Add(row);
        AiBody.Children.Add(answer);
        KeepQuestionInView();

        var earlier = EarlierAnswers();
        bool failed = false;
        var turn = await RunAi(async ct =>
        {
            try { return await work(earlier, status, t => { ShowAnswer(answer, t); KeepQuestionInView(); }, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (!ct.IsCancellationRequested) { failed = true; answer.Children.Clear(); }
                throw;
            }
        }, retry, keepBody: true);
        if (turn is null)
        {
            if (failed) EndAsk();   // the panel says why, with a button to try again
            return;                 // otherwise it was stopped, and StopAsk tidied up
        }
        _askReplaces = null;
        EndAsk();
        _chat.Add(turn);
        ShowChat();
    }

    private void EndAsk()
    {
        if (_askReplaces is { } back) _chat.Add(back);
        _askReplaces = null;
        _asking = null;
        ShowAskState();
    }

    // The panel closes or shows something else while an answer is on its way.
    private void LeaveAsk()
    {
        if (_asking is { } question)
        {
            if (_askReplaces is null) _askDraft = question;   // so it isn't lost
            EndAsk();
        }
        _askInput = null;
        _askSend = null;
        _askScope = null;
        _askOrderShort = _askOrder = null;
        _openSource = null;
        _askChips.Clear();
    }

    private void StopAsk()
    {
        StopAi();
        if (_asking is not { } question) return;
        bool isNew = _askReplaces is null;
        EndAsk();
        // To change and ask again, unless something else was typed meanwhile.
        if (isNew && _askInput is { Text: "" } input) { input.Text = question; input.SelectionStart = question.Length; }
        ShowChat();
        _askInput?.Focus(FocusState.Programmatic);
    }

    private async Task<AskTurn> AnswerFromNotesAsync(string question, bool allNotes, List<(string Q, string A)> earlier, TextBlock status, Action<AskTurn> show, CancellationToken ct)
    {
        var doc = _doc!;
        var path = doc.Info.FilePath;
        int here = Math.Max(0, Canvas.ActivePageIndex);

        // Everything in the open note, read live so unsaved writing counts too.
        var candidates = new List<AskPage>();
        for (int i = 0; i < doc.Pages.Count; i++)
        {
            if (doc.Pages.Count > 1 && !allNotes) status.Text = $"Looking through this note, {i + 1} of {doc.Pages.Count}…";
            var words = await ReadPageWordsAsync(doc.Pages[i], i, 1, keepTaped: false, ct);
            if (!ReferenceEquals(doc, _doc)) throw new OperationCanceledException();
            // An empty page would only take the place of one that says something.
            if (!IsEmptyPage(doc.Pages[i])) candidates.Add(new AskPage(path, doc.Info.Title, i, null, words));
        }
        if (allNotes)
            candidates.AddRange(App.Services.Search.AllPages().Where(p => !SamePath(p.Path, path))
                .Select(p => new AskPage(p.Path, p.Title, p.Page.Index, p.Page, null)));

        static IEnumerable<string> WordsOf(AskPage p) => p.Live?.Select(w => w.Text) ?? p.Indexed!.Boxes.Select(b => b.T);
        // A follow-up like "and why?" only says something with the question before it.
        var looking = AiPageFinder.Terms(question).Length > 1 || earlier.Count == 0 ? question : earlier[^1].Q + " " + question;
        var picked = await Task.Run(() => allNotes ? AiPageFinder.Rank(looking, candidates, WordsOf, p => p.Title, AskMaxPages)
                                                   : AiPageFinder.Pick(looking, candidates, WordsOf, p => p.Index, here, AskMaxPages), ct);

        var pages = await Task.Run(() => WithoutTapedWords(picked, ct), ct);
        if (!ReferenceEquals(doc, _doc)) throw new OperationCanceledException();

        // Number the words and lines straight through, so a source points to one
        // place. Here a word's Page is its place in `sent`, not a page of one note.
        var sent = new List<AskPage>();
        var request = new List<AiPage>();
        var all = new List<AiWord>();
        int pictures = 0, lines = 0;
        string? inView = null;
        foreach (var (p, words) in pages)
        {
            bool open = p.Indexed is null;
            if (open && (p.Index >= doc.Pages.Count || IsEmptyPage(doc.Pages[p.Index]))) continue;
            int before = all.Count;
            var numbered = words.Select((w, i) => w with { Number = before + 1 + i, Page = sent.Count, Line = lines + w.Line }).ToList();
            var pngs = open && pictures < AskMaxPictures ? Canvas.RenderPageForAi(p.Index, AiTape.Covered, numbered, numbers: true) : Array.Empty<byte[]>();
            if (pngs.Count == 0 && words.Count == 0) continue;
            if (pngs.Count > 0) pictures++;
            if (numbered.Count > 0) lines = numbered.Max(w => w.Line) + 1;
            all.AddRange(numbered);
            var label = allNotes ? $"Note \"{p.Title}\", page {p.Index + 1}" : $"Page {p.Index + 1}";
            if (open && p.Index == here) inView = label;
            request.Add(new AiPage(label, pngs, numbered));
            sent.Add(p);
        }
        if (sent.Count == 0)
            return new AskTurn
            {
                Question = question, AllNotes = allNotes, Found = false,
                Answer = allNotes ? "None of your notes mention this." : "There's nothing written in this note yet.",
            };

        // "Analysis II, page 3 first, then 7 more" says enough; pointing at it lists them all.
        string read = "", inFull = "";
        if (!allNotes) read = doc.Pages.Count > 1 ? AiPageFinder.Read(sent.Select(p => p.Index).ToList()) : "";
        else
        {
            var names = sent.Select(p => $"{p.Title}, page {p.Index + 1}").ToList();
            read = $"Read {names[0]}" + (names.Count > 1 ? $" first, then {names.Count - 1} more." : ".");
            if (names.Count > 1) inFull = "In this order:\n" + string.Join("\n", names);
        }

        AskTurn Turn(NoteAnswer answer) => new()
        {
            Read = read, ReadInFull = inFull,
            Question = question, AllNotes = allNotes, Found = answer.Found, Answer = answer.Answer,
            Sources = answer.Sources.Select(s =>
            {
                var cited = all.Where(w => w.Line >= s.First && w.Line <= s.Last).ToList();
                var page = sent[cited[0].Page];
                var box = cited.Select(w => w.Box).Aggregate(Bbox.Union);
                return new AskSource(SamePath(page.Path, path) ? $"Page {page.Index + 1}" : $"{page.Title}, page {page.Index + 1}", page.Path, page.Index, box);
            }).ToList(),
        };
        status.Text = "Thinking about the answer…";
        var reply = await Ai.SendAsync(AiTasks.Ask(question, request, earlier, inView), AiLive(AiView.Ask, ct, text =>
        {
            if (AiTasks.ReadAnswerSoFar(text, all) is { } soFar) show(Turn(soFar));
        }), ct);
        return Turn(AiTasks.ReadAnswer(reply.Text, all));
    }

    // The search index also holds words under tape, so for other notes the tape
    // is read from the file. A note that can't be read is left out.
    private static List<(AskPage Page, List<AiWord> Words)> WithoutTapedWords(IReadOnlyList<AskPage> pages, CancellationToken ct)
    {
        var tapes = new Dictionary<string, List<(string Id, List<Bbox> Tape)>?>(StringComparer.OrdinalIgnoreCase);
        var result = new List<(AskPage, List<AiWord>)>();
        foreach (var p in pages)
        {
            if (p.Live is not null) { result.Add((p, p.Live)); continue; }
            if (!tapes.TryGetValue(p.Path, out var note))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var (doc, _) = App.Services.Documents.OpenForIndex(p.Path, App.Services.PdfContainer);
                    note = doc?.Pages.Select(x => (x.Id, TapeOn(x))).ToList() ?? new();   // a plain PDF has no tape
                }
                catch (Exception ex) { App.LogError(ex, "Reading a note for AI"); }
                tapes[p.Path] = note;
            }
            if (note is null) continue;
            // The index can be older than the file: only trust a page that is still the same one.
            int at = p.Indexed!.PageId.Length > 0 ? note.FindIndex(n => n.Id == p.Indexed.PageId) : p.Index;
            if (note.Count > 0 && (at < 0 || at >= note.Count)) continue;
            result.Add((p with { Index = note.Count > 0 ? at : p.Index },
                AiWords.Build(0, p.Indexed.Boxes, Array.Empty<Bbox>(), note.Count > 0 ? note[at].Tape : new List<Bbox>(), 1)));
        }
        return result;
    }

    private async Task OpenSourceAsync(AskSource source)
    {
        _pendingSource = source;
        if (_doc is not null && SamePath(_doc.Info.FilePath, source.Path)) { ShowPendingSource(); return; }
        if (!System.IO.File.Exists(source.Path))
        {
            _pendingSource = null;
            ShowOpenSource(null);
            ShowToast("That note was moved or deleted", error: true);
            return;
        }
        await OpenInNewTabAsync(source.Path);   // OnAiNoteChanged then shows the place
    }

    private void ShowPendingSource()
    {
        if (_pendingSource is not { } s || _doc is null || !SamePath(_doc.Info.FilePath, s.Path)) return;
        _pendingSource = null;
        if (s.Page >= _doc.Pages.Count) { ShowOpenSource(null); ShowToast("That page isn't in the note any more", error: true); return; }
        // After the note has gone back to where it was last read.
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (_aiView != AiView.Ask) return;
            ShowAiMarks(new[] { (s.Page, s.Box) }, (s.Page, s.Box));
            GoToMark((s.Page, s.Box));
        });
    }
}
