using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using YuNotes.Controls;
using YuNotes.Models;

namespace YuNotes.Views;

public sealed partial class HomePage
{
    // Keep the compact Home feed independent of the collection's preferred layout.
    private bool _homeList = true;
    private bool _collectionList;
    private bool? _showingRows;
    private string? _noteTemplate;
    private bool IsHomeFeed => _activeSection == NavSection.Home && SearchBox.Text.Trim().Length == 0;
    private bool IsList => IsHomeFeed ? _homeList : _collectionList;
    private readonly Dictionary<string, int> _folderCounts = new(StringComparer.OrdinalIgnoreCase);

    private void InitLibrary()
    {
        HomeNavBtn.Click += (_, _) => SelectNav(NavSection.Home);
        ShowAllBtn.Click += (_, _) => SelectNav(NavSection.AllNotes);
        PinnedNavBtn.Click += (_, _) => SelectNav(NavSection.Pinned);
        CloseSidebarBtn.Click += (_, _) => ToggleSidebar();
        AddFolderBtn.Click += async (_, _) => await CreateFolderAsync(_selectedFolderPath);
        ContinuePrevious.Click += (_, _) => ScrollResume(-1);
        ContinueNext.Click += (_, _) => ScrollResume(1);
        InitMoveNotice();
        ReverseSortBtn.Click += (_, _) => SetSort(_sortOrder);
        GridBtn.Click += (_, _) => SetLibraryLayout(false);
        ListBtn.Click += (_, _) => SetLibraryLayout(true);
        SwitchThemeBtn.Click += (_, _) =>
        {
            App.Services.Settings.Current.Theme = ActualTheme == ElementTheme.Dark ? AppThemeMode.Light : AppThemeMode.Dark;
            App.Services.Settings.Save();
        };
        ActualThemeChanged += (_, _) =>
        {
            if (!IsLoaded) return;
            ApplySidebarVisibility();
            ApplyNavSelection();
            ApplyLibraryLayout();
            RebuildSmartFolderList();
            RebuildTagList();
            if (!_searchExpanded) SetSearchCollapsed(_searchCollapsed);
            UpdateContentResults();
        };
        Loaded += (_, _) => UpdateThemeButton();
    }

    private void UpdateThemeButton()
    {
        bool dark = ActualTheme == ElementTheme.Dark;
        ThemeIcon.Glyph = dark ? "\uE430" : "\uE51C";
        var label = dark ? "Switch to light mode" : "Switch to dark mode";
        ToolTipService.SetToolTip(SwitchThemeBtn, label);
        AutomationProperties.SetName(SwitchThemeBtn, label);
    }

    private void BeginSectionChange()
    {
        if (_selectMode) SetSelectMode(false);
        if (_narrowSidebarOpen)
        {
            _narrowSidebarOpen = false;
            ApplySidebarVisibility();
        }
        if (SearchBox.Text.Length != 0) SearchBox.Text = "";
        LibraryScroll.ChangeView(null, 0, null, true);
    }

    private void SidebarDismiss_Tapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs args)
    {
        if (_narrowSidebarOpen) ToggleSidebar();
        args.Handled = true;
    }

    private readonly List<string> _trail = new();

    private void ShowTrail()
    {
        FolderTrail.Visibility = _selectedFolderPath == null ? Visibility.Collapsed : Visibility.Visible;
        _trail.Clear();
        if (_selectedFolderPath == null) return;
        string root = App.Services.Settings.Current.DocumentsFolder;
        _trail.Add(root);
        var names = new List<string> { "Home" };
        foreach (var dir in Path.GetRelativePath(root, _selectedFolderPath).Split(Path.DirectorySeparatorChar))
        {
            _trail.Add(Path.Combine(_trail[^1], dir));
            names.Add(dir);
        }
        FolderTrail.ItemsSource = names;
    }

    private void FolderTrail_ItemClicked(BreadcrumbBar sender, BreadcrumbBarItemClickedEventArgs e)
    {
        if (e.Index == 0) SelectNav(NavSection.Home);
        else if (e.Index > 0 && e.Index < _trail.Count) SelectFolder(_trail[e.Index]);
    }

    private void MarkNavigation(Button button, bool selected)
    {
        button.Background = selected ? ThemeBrushes.Brush(ActualTheme, "SidebarSelectedBrush") : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        button.Foreground = ThemeBrushes.Brush(ActualTheme, selected ? "AppAccentBrush" : "AppTextSecondaryBrush");
        button.FontWeight = selected ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
    }

    private void UpdateNavigationCounts(IEnumerable<string> paths)
    {
        var root = App.Services.Settings.Current.DocumentsFolder;
        var pins = App.Services.Settings.Current.PinnedNotes.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var unique = paths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        AllNotesCount.Text = unique.Count.ToString();
        PinnedCount.Text = unique.Count(pins.Contains).ToString();
        _folderCounts.Clear();
        foreach (var path in unique)
        {
            var dir = Path.GetDirectoryName(path);
            while (!string.IsNullOrEmpty(dir) && !string.Equals(dir, root, StringComparison.OrdinalIgnoreCase))
            {
                _folderCounts[dir] = _folderCounts.GetValueOrDefault(dir) + 1;
                dir = Path.GetDirectoryName(dir);
            }
        }

        void UpdateNode(TreeViewNode node)
        {
            if (node.Content is FolderTreeItem folder) folder.Count = _folderCounts.GetValueOrDefault(folder.Path);
            foreach (var sub in node.Children) UpdateNode(sub);
        }
        foreach (var node in FolderTree.RootNodes) UpdateNode(node);
    }

    private List<RecentItem> UpdateContinueRow(bool show)
    {
        var settings = App.Services.Settings.Current;
        var resume = new List<RecentItem>();
        if (ContinueList.ItemsSource is List<RecentItem> previous)
            foreach (var old in previous) old.SetResumePage(null);
        if (show)
        {
            foreach (var path in settings.RecentDocuments)
            {
                var item = _allItems.FirstOrDefault(i => string.Equals(i.Path, path, StringComparison.OrdinalIgnoreCase));
                if (item is null || resume.Contains(item)) continue;
                item.SetResumePage(settings.LastPageByDocument.GetValueOrDefault(path) + 1);
                resume.Add(item);
                if (resume.Count == 3) break;
            }
        }
        ContinueList.ItemsSource = resume;
        ContinuePanel.Visibility = resume.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (resume.Count > 0) DispatcherQueue.TryEnqueue(UpdateResumeButtons);
        return resume;
    }

    private void NoteMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: RecentItem item } button) return;
        var selected = SelectedNotes();
        BuildNoteMenu(item, selected.Contains(item) ? selected : new List<RecentItem> { item }).ShowAt(button);
    }

    private void SetLibraryLayout(bool list)
    {
        if (IsHomeFeed) _homeList = list;
        else _collectionList = list;
        ApplyLibraryLayout();
    }

    private void LibraryBody_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (args.PreviousSize.Width != args.NewSize.Width) ApplyLibraryLayout();
    }

    private ScrollViewer? _resumeScroll;

    private void NoteGrid_Loaded(object sender, RoutedEventArgs args)
    {
        if (ReferenceEquals(sender, ContinueList) && _resumeScroll == null)
        {
            _resumeScroll = FindScroller(ContinueList);
            if (_resumeScroll != null) _resumeScroll.ViewChanged += (_, _) => UpdateResumeButtons();
        }
        SizeNoteGrid((GridView)sender);
    }

    private static ScrollViewer? FindScroller(DependencyObject parent)
    {
        if (parent is ScrollViewer scroll) return scroll;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            if (FindScroller(VisualTreeHelper.GetChild(parent, i)) is { } found) return found;
        return null;
    }

    private void ScrollResume(int direction)
    {
        if (_resumeScroll is not { } scroll || ContinueList.ItemsPanelRoot is not ItemsWrapGrid panel) return;
        scroll.ChangeView(Math.Clamp(scroll.HorizontalOffset + direction * panel.ItemWidth, 0, scroll.ScrollableWidth), null, null);
    }

    private void UpdateResumeButtons()
    {
        if (_resumeScroll is not { } scroll) return;
        ContinuePrevious.IsEnabled = scroll.HorizontalOffset > 1;
        ContinueNext.IsEnabled = scroll.HorizontalOffset + 1 < scroll.ScrollableWidth;
    }

    private void NoteGrid_SizeChanged(object sender, SizeChangedEventArgs args) => SizeNoteGrid((GridView)sender);

    private void ApplyLibraryLayout()
    {
        UpdateThemeButton();
        bool list = Searching || IsList;
        bool compact = LibraryBody.ActualWidth < 640;
        SortLabel.Visibility = LibraryBody.ActualWidth < 490 ? Visibility.Collapsed : Visibility.Visible;
        MarkNavigation(ListBtn, list);
        MarkNavigation(GridBtn, !list);
        SearchHelp.Visibility = LibraryBody.ActualWidth > 660 && !InStorage && !_selectMode ? Visibility.Visible : Visibility.Collapsed;
        string template = Searching ? "SearchRow" : list ? (compact ? "CompactNoteRow" : "NoteRow") : "NotePreview";
        // Stack rows at their natural height. A wrapping panel can retain card
        // dimensions while WinUI recycles the containers during a view change.
        if (_showingRows != list)
        {
            _showingRows = list;
            RecentList.ItemsPanel = (ItemsPanelTemplate)Resources[list ? "NoteRows" : "NotePanel"];
            RecentList.ItemContainerStyle = list
                ? (Style)Application.Current.Resources["NoteCardContainerStyle"]
                : (Style)Resources["SpacedCards"];
            RecentList.Margin = new Thickness(0, 0, list ? 0 : -16, 0);
        }
        if (_noteTemplate != template)
        {
            _noteTemplate = template;
            RecentList.ItemTemplate = (DataTemplate)Resources[template];
        }
        SizeNoteGrid(ContinueList);
        if (!list) SizeNoteGrid(RecentList);
    }

    private void SizeNoteGrid(GridView grid)
    {
        if (grid.ItemsPanelRoot is not ItemsWrapGrid panel || grid.ActualWidth < 1) return;
        bool resume = grid == ContinueList;
        if (!resume && (IsList || Searching)) return;
        int columns = Math.Max(1, (int)(grid.ActualWidth / 240));
        if (resume) columns = Math.Min(3, columns);
        // Round down so fractional display scaling never forces the last card onto another line.
        double width = Math.Floor(grid.ActualWidth / columns);
        if (resume)
        {
            bool overflow = grid.Items.Count > columns;
            if (overflow) width = Math.Max(205, Math.Floor((grid.ActualWidth - 42) / columns));
            ContinuePrevious.Visibility = ContinueNext.Visibility = overflow ? Visibility.Visible : Visibility.Collapsed;
            if (panel.ItemWidth != width) DispatcherQueue.TryEnqueue(UpdateResumeButtons);
        }
        panel.ItemWidth = width;
        panel.ItemHeight = 92 + Math.Clamp(Math.Round((width - 16) * (resume ? 0.51 : 0.65)), 132, 205);
    }
}
