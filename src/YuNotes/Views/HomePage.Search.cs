using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.System;
using YuNotes.Controls;
using YuNotes.Services;
using TextBlock = Microsoft.UI.Xaml.Controls.TextBlock;

namespace YuNotes.Views;

public sealed partial class HomePage
{
    private bool _everywhere;
    private int _searchCursor;
    private bool Searching => !string.IsNullOrWhiteSpace(SearchBox.Text);
    private bool InStorage => _activeSection is NavSection.Trash or NavSection.Archive;
    private bool CanWiden => _selectedFolderPath != null || _activeSection == NavSection.Pinned ||
                             _activeTag != null || _activeSmartId != null;

    private void StartIndexing()
    {
        var s = App.Services.Settings.Current;
        _ = App.Services.Search.EnsureIndexedAsync(GetAllNotePaths(s.DocumentsFolder)
            .Concat(s.RecentDocuments.Where(IsLiveNotePath)).ToList());
    }

    private void OnIndexUpdated() => DispatcherQueue.TryEnqueue(() =>
    {
        if (IsLoaded && Searching && !InStorage) UpdateContentResults();
    });

    private void SetSearchScope(bool all)
    {
        _everywhere = all;
        _searchCursor = 0;
        ApplyFilter();
        LibraryScroll.ChangeView(null, 0, null, true);
        SearchBox.Focus(FocusState.Keyboard);
    }

    private void UpdateContentResults()
    {
        if (!Searching) return;
        string? path = (RecentList.ItemsSource as List<RecentItem>)?.ElementAtOrDefault(_searchCursor)?.Path;
        ApplyFilter();
        if (path != null && RecentList.ItemsSource is List<RecentItem> rows)
        {
            int i = rows.FindIndex(x => x.Path == path);
            if (i >= 0) HighlightResult(rows, i);
        }
    }

    private void ShowNoteRows(List<RecentItem> rows)
    {
        var selected = SelectedNotes().Select(n => n.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _rangeSelecting = true;
        try
        {
            _selectAnchor = -1;
            RecentList.ItemsSource = rows;
            if (selected.Count > 0)
                foreach (var item in rows.Where(n => selected.Contains(n.Path)))
                    RecentList.SelectedItems.Add(item);
        }
        finally { _rangeSelecting = false; }
    }

    private List<RecentItem> SearchNotes(string q)
    {
        bool all = _everywhere && CanWiden;
        ScopeHere.Visibility = CanWiden || InStorage ? Visibility.Visible : Visibility.Collapsed;
        ScopeAll.Visibility = InStorage ? Visibility.Collapsed : Visibility.Visible;
        ScopeLabel.Text = _selectedFolderPath != null ? Path.GetFileName(_selectedFolderPath) : SectionTitle.Text;
        ToolTipService.SetToolTip(ScopeHere, _selectedFolderPath ?? ScopeLabel.Text);
        MarkNavigation(ScopeHere, !all);
        MarkNavigation(ScopeAll, all || !CanWiden);

        var scope = _allItems;
        if (all || _selectedFolderPath != null)
        {
            _allLiveItems ??= BuildAllNoteItems();
            scope = all ? _allLiveItems : _allLiveItems.Where(n => LibrarySearch.InFolder(n.Path, _selectedFolderPath!)).ToList();
        }
        var index = App.Services.Search;
        string? tag = q.StartsWith('#') ? NoteTags.Normalize(q) : null;
        bool readPages = !InStorage && tag == null && q.Length >= 2;
        var hits = readPages ? index.Search(q, int.MaxValue, scope.Select(n => n.Path).ToHashSet(StringComparer.OrdinalIgnoreCase))
                             : new List<NoteSearchHit>();
        var terms = q.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        bool Matches(RecentItem n) => tag != null
            ? n.Tags.Any(t => t.StartsWith(tag, StringComparison.OrdinalIgnoreCase))
            : n.Title.Contains(q, StringComparison.CurrentCultureIgnoreCase) ||
              n.FolderName.Contains(q, StringComparison.CurrentCultureIgnoreCase) ||
              n.Tags.Any(t => t.Contains(q, StringComparison.CurrentCultureIgnoreCase));

        var rows = new List<RecentItem>();
        foreach (var (note, page) in LibrarySearch.Merge(scope, n => n.Path, Matches, hits))
        {
            note.MatchPage = page?.PageIndex;
            note.SearchDetail = note.FolderDisplay + "  ·  " + (page == null ? note.PageCount : $"Page {page.PageIndex + 1}");
            var snippet = new TextBlock { FontSize = 13, Foreground = ThemeBrushes.Brush(ActualTheme, "AppTextSecondaryBrush"),
                                          TextTrimming = TextTrimming.CharacterEllipsis };
            AddHighlighted(snippet, page?.Snippet ?? (note.Tags.Count == 0 ? note.Subtitle : note.TagsText), terms);
            note.SearchSnippet = snippet;
            note.SearchBackground = null;
            rows.Add(note);
        }
        HighlightResult(rows, _searchCursor);
        ContentResultsStatus.Text = rows.Count == 1 ? "1 note" : $"{rows.Count} notes";
        IndexingRing.IsActive = readPages && index.Pending > 0;
        IndexingRing.Visibility = IndexingRing.IsActive ? Visibility.Visible : Visibility.Collapsed;
        SearchNotice.Text = IndexingRing.IsActive ? $"Reading handwriting · {index.Pending} left"
            : readPages && !index.HandwritingAvailable ? "Handwriting search needs a handwriting language in Windows settings." : "";
        SearchNotice.Visibility = SearchNotice.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        return rows;
    }

    private void HighlightResult(List<RecentItem> rows, int next)
    {
        if (rows.Count == 0) return;
        if (_searchCursor < rows.Count) rows[_searchCursor].SearchBackground = null;
        _searchCursor = Math.Clamp(next, 0, rows.Count - 1);
        if (!_selectMode && !InStorage)
            rows[_searchCursor].SearchBackground = ThemeBrushes.Brush(ActualTheme, "SidebarSelectedBrush");
    }

    private void SearchKey(object sender, KeyRoutedEventArgs e)
    {
        if (!Searching || InStorage || _selectMode || RecentList.ItemsSource is not List<RecentItem> { Count: > 0 } rows) return;
        if (e.Key == VirtualKey.Enter)
        {
            OpenLibraryNote(rows[_searchCursor]);
            e.Handled = true;
        }
        else if (e.Key is VirtualKey.Up or VirtualKey.Down)
        {
            HighlightResult(rows, _searchCursor + (e.Key == VirtualKey.Down ? 1 : -1));
            if (RecentList.ContainerFromItem(rows[_searchCursor]) is GridViewItem container)
                container.StartBringIntoView();
            else RecentList.ScrollIntoView(rows[_searchCursor]);
            e.Handled = true;
        }
    }

    private void OpenLibraryNote(RecentItem item)
    {
        TouchRecent(item.Path);
        object request = Searching && item.MatchPage is int page
            ? new EditorOpenRequest(item.Path, page, SearchBox.Text.Trim())
            : item.Path;
        MainWindow.Navigate<EditorPage>(this, request, new SuppressNavigationTransitionInfo());
    }

    private void AddHighlighted(TextBlock tb, string text, string[] terms)
    {
        var accent = ThemeBrushes.Brush(ActualTheme, "AppAccentBrush");
        int i = 0;
        while (i < text.Length)
        {
            int best = -1, len = 0;
            foreach (var t in terms)
            {
                int at = text.IndexOf(t, i, StringComparison.CurrentCultureIgnoreCase);
                if (at >= 0 && (best < 0 || at < best)) { best = at; len = t.Length; }
            }
            if (best < 0) { tb.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = text[i..] }); break; }
            if (best > i) tb.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = text[i..best] });
            tb.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run
            {
                Text = text.Substring(best, len),
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = accent,
            });
            i = best + len;
        }
    }

    private void ShowUpdateNotice()
    {
        if (Services.UpdateService.Current != Services.UpdateService.State.Ready) return;
        UpdateInfoBar.Message = Services.UpdateService.StatusText;
        UpdateRestartBtn.IsEnabled = !Services.UpdateService.Installing;
        UpdateInfoBar.IsOpen  = true;
    }

    private async void UpdateRestart_Click(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
        => await Services.UpdateService.RestartAndInstallAsync();
}
