using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Controls.Primitives;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Storage.Pickers;
using YuNotes.Models;

namespace YuNotes.Views;

// Data object for a folder node in the TreeView.
public sealed class FolderTreeItem : System.ComponentModel.INotifyPropertyChanged
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    /// <summary>How many folders this one is in.</summary>
    public int Depth { get; set; }
    /// <summary>One entry per folder this one is in; each draws a line.</summary>
    public int[] Levels => new int[Depth];
    /// <summary>
    /// Set when this folder or one beside it has subfolders: then all of them get an
    /// arrow. Without any, the icons take its place, right beside the line.
    /// </summary>
    public bool HasArrow { get; set; }

    // One level is 22 wide, so the arrow of a subfolder sits under the icon of its
    // folder, and a line (at 18) runs down from the middle of an arrow.
    private const double Level = 22;
    public Thickness Indent => new(9 + Depth * Level, 0, 8, 0);
    public Thickness IconMargin => new(HasArrow ? 3 : 1, 0, 0, 0);
    // Starts after the lines, so they are not drawn across it.
    public Thickness BackgroundMargin => new(Depth == 0 ? 0 : Depth * Level + 1, 1, 0, 1);
    // Changed in place, so the list keeps its scroll position and focus on a click.
    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(NameWeight)));
        }
    }
    public string Glyph => HasSubfolders && _isOpen ? "\uE2C8" : "\uE2C7";   // an open and a closed folder

    public bool HasSubfolders { get; set; }
    private bool _isOpen = true;
    public bool IsOpen
    {
        get => _isOpen;
        set
        {
            if (_isOpen == value) return;
            _isOpen = value;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(ToggleGlyph)));
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Glyph)));
        }
    }
    public string ToggleGlyph => HasSubfolders && _isOpen ? "\uE5CF" : "\uE5CC";
    public Visibility ToggleVisibility => HasArrow ? Visibility.Visible : Visibility.Collapsed;

    public Windows.UI.Text.FontWeight NameWeight => new() { Weight = (ushort)(_isSelected ? 600 : 400) };
    public Brush ColorBrush { get; set; } = new SolidColorBrush(Microsoft.UI.Colors.Gray);
    public Brush FaceBrush
    {
        get
        {
            if (ColorBrush is not SolidColorBrush brush) return ColorBrush;
            var c = brush.Color;
            static byte Lighten(byte channel) => (byte)(channel + (255 - channel) * 0.38);
            var top = Windows.UI.Color.FromArgb(255, Lighten(c.R), Lighten(c.G), Lighten(c.B));
            var face = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0.12, 1) };
            face.GradientStops.Add(new GradientStop { Color = top, Offset = 0 });
            face.GradientStops.Add(new GradientStop { Color = c, Offset = 1 });
            return face;
        }
    }

    private int _count;
    public int Count
    {
        get => _count;
        set
        {
            if (_count == value) return;
            _count = value;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(CountLabel)));
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(CountDescription)));
        }
    }
    public string CountLabel => Count.ToString();
    public string CountDescription => Count == 1 ? "1 note" : $"{Count} notes";
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
}

public sealed partial class HomePage : Page
{
    public sealed class RecentItem : System.ComponentModel.INotifyPropertyChanged
    {
        public string Title { get; set; } = "";
        public string Subtitle { get; set; } = "";
        public string Path { get; set; } = "";
        public string FolderName { get; set; } = "";
        public DateTime ModifiedAt { get; set; }

        // Thumbnails load (and, for legacy docs, render) off-thread after the
        // list is shown, so this needs change notification to pop in late.
        private Microsoft.UI.Xaml.Media.ImageSource? _thumbnail;
        public Microsoft.UI.Xaml.Media.ImageSource? Thumbnail
        {
            get => _thumbnail;
            set
            {
                _thumbnail = value;
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(Thumbnail)));
            }
        }
        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
        // ── Card presentation ────────────────────────────────────────────────
        public int Pages { get; set; }
        // "Today 17:18 · 5 pages"; a single page isn't worth mentioning.
        public string DateAndPages => Pages > 1 ? $"{Subtitle} · {Pages} pages" : Subtitle;
        public bool IsPdf { get; set; }
        public Microsoft.UI.Xaml.Visibility PdfIconVisibility =>
            IsPdf ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
        // " · 17 Nov" when another visible note has the same title, so two
        // "Untitled" notes can be told apart; empty otherwise.
        public string TitleHint { get; set; } = "";
        public string? FolderColor { get; set; }

        public int? MatchPage { get; set; }
        public string SearchDetail { get; set; } = "";
        // Distinct snippets on each refresh so a recycled container never shows a previous query.
        public TextBlock? SearchSnippet { get; set; }
        private Brush? _searchBackground;
        public Brush? SearchBackground
        {
            get => _searchBackground;
            set
            {
                _searchBackground = value;
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(SearchBackground)));
            }
        }
        public bool IsPinned { get; set; }
        public Visibility PinVisibility => IsPinned ? Visibility.Visible : Visibility.Collapsed;
        public string DisplayTitle => Title + TitleHint;
        public string PageCount => Pages > 1 ? $"{Pages} pages" : "1 page";
        public string ShortFolder => string.IsNullOrEmpty(FolderName) ? "No folder" : FolderName.Split(" / ")[^1];
        public string Description => $"{Title}\n{FolderDisplay}  \u00b7  {DateAndPages}" +
            (Tags.Count == 0 ? "" : "\n" + TagsText);
        private string? _resumeDetail;
        public string CardDetail => _resumeDetail ?? PageCount;

        public void SetResumePage(int? page)
        {
            string? next = page is null ? null : Pages > 1
                ? $"Page {Math.Clamp(page.Value, 1, Pages)} of {Pages}" : "Page 1";
            if (next == _resumeDetail) return;
            _resumeDetail = next;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(CardDetail)));
        }

        public IReadOnlyList<string> Tags { get; set; } = Array.Empty<string>();
        public string TagsText => string.Join("  ", Tags.Select(t => "#" + t));
        public Microsoft.UI.Xaml.Visibility TagsVisibility =>
            Tags.Count > 0 ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
        public string FolderDisplay => string.IsNullOrEmpty(FolderName) ? "No folder" : FolderName;

        public string FolderGlyph => string.IsNullOrEmpty(FolderName) ? "" : "";
        public Brush FolderTextBrush => string.IsNullOrEmpty(FolderName)
            ? (Brush)Application.Current.Resources["AppTextSecondaryBrush"]
            : new SolidColorBrush(FolderColors.Parse(FolderColor));
    }

    private enum NavSection { Home, AllNotes, Pinned, Trash, Archive, Folders }

    private enum SortOrder { Date, Name, Folder }
    private SortOrder _sortOrder = SortOrder.Date;
    // Date defaults to newest first; Name and Folder to A→Z.
    private bool _sortDescending = true;

    // Last list built by Refresh (sorted, unfiltered); the search box filters it.
    private List<RecentItem> _allItems = new();

    private NavSection _activeSection = NavSection.Home;
    private bool _selectMode;
    private bool _sidebarOpen = true;
    private string? _selectedFolderPath;
    // Tag filter (All notes narrowed to one tag, across every folder); null = off.
    private string? _activeTag;

    // Folder currently under the drag cursor (set during DragOver, consumed in Drop).
    private string? _dragTargetPath;

    private string TrashFolder =>
        Path.Combine(App.Services.Settings.Current.DocumentsFolder, "_trash");

    private string ArchiveFolder =>
        Path.Combine(App.Services.Settings.Current.DocumentsFolder, "_archive");

    public HomePage()
    {
        InitializeComponent();

        InitLibrary();

        // Top-bar action buttons
        NewBtn.Click    += async (_, __) => await NewNoteAsync();
        OpenBtn.Click   += async (_, __) => await OpenExistingAsync();
        SettingsBtn.Click += (_, __) => MainWindow.Navigate<SettingsPage>(this, 
            null, new SlideNavigationTransitionInfo { Effect = SlideNavigationTransitionEffect.FromRight });

        // Folder section
        NewFolderBtn.Click += async (_, __) => await CreateFolderAsync();
        ExpandFoldersItem.Click   += (_, __) => SetAllFoldersOpen(true);
        CollapseFoldersItem.Click += (_, __) => SetAllFoldersOpen(false);

        // TreeView events
        FolderTree.ItemInvoked   += FolderTree_ItemInvoked;
        FolderTree.Expanding     += (_, e) => KeepFolderOpen(e.Node, true);
        FolderTree.Collapsed     += (_, e) => KeepFolderOpen(e.Node, false);
        // Use handledEventsToo so the right-tap still reaches us even when a
        // TreeViewItem marks the event handled before it bubbles up.
        FolderTree.AddHandler(UIElement.RightTappedEvent,
            new RightTappedEventHandler(FolderTree_RightTapped), handledEventsToo: true);
        FolderTree.DragOver      += FolderTree_DragOver;
        FolderTree.Drop          += FolderTree_Drop;
        FolderTree.DragLeave     += DropTarget_Leave;

        // Selection mode
        SelectBtn.Click       += (_, __) => SetSelectMode(true);
        CancelSelectBtn.Click += (_, __) => SetSelectMode(false);
        DeleteBtn.Click       += async (_, __) => await DeleteOrTrashSelectedAsync();
        RestoreBtn.Click      += async (_, __) => await RestoreSelectedAsync();
        ArchiveBtn.Click      += async (_, __) => await ArchiveSelectedAsync();
        UnarchiveBtn.Click    += async (_, __) => await UnarchiveSelectedAsync();
        RecentList.SelectionChanged += (_, __) =>
        {
            // SelectedItems is only valid in a multi-select mode; reading it in None/Single
            // can throw COMException (0x8000FFFF), and this fires during mode transitions.
            int n = RecentList.SelectionMode is ListViewSelectionMode.Multiple or ListViewSelectionMode.Extended
                ? RecentList.SelectedItems.OfType<RecentItem>().Count() : 0;
            SelectionCountLabel.Text = $"{n} selected";
            DeleteBtn.IsEnabled    = n > 0;
            MoveToFolderBtn.IsEnabled = n > 0;
            TagsBtn.IsEnabled      = n > 0;
            RestoreBtn.IsEnabled   = n > 0;
            ArchiveBtn.IsEnabled   = n > 0;
            UnarchiveBtn.IsEnabled = n > 0;
        };
        RecentList.RightTapped += OnRecentRightTapped;
        ContinueList.RightTapped += OnRecentRightTapped;
        ContinueList.DragItemsStarting += RecentList_DragItemsStarting;

        // Drag from notes grid
        RecentList.DragItemsStarting += RecentList_DragItemsStarting;

        // Sidebar navigation
        SidebarToggleBtn.Click += (_, __) => ToggleSidebar();
        AllNotesNavBtn.Click   += (_, __) => SelectNav(NavSection.AllNotes);
        TrashNavBtn.Click      += (_, __) => SelectNav(NavSection.Trash);
        ArchiveNavBtn.Click    += (_, __) => SelectNav(NavSection.Archive);

        // Selection — move to folder
        MoveToFolderBtn.Click += async (_, __) => await MoveToFolderAsync();
        TagsBtn.Click         += async (_, __) => await EditTagsForSelectedAsync();
        InitSelectionExtras();
        InitSmartFolders();

        // Sort bar
        SortByDateBtn.Click   += (_, __) => SetSort(SortOrder.Date);
        SortByNameBtn.Click   += (_, __) => SetSort(SortOrder.Name);
        SortByFolderBtn.Click += (_, __) => SetSort(SortOrder.Folder);

        // Search: filter as you type; Ctrl+F focuses the box, Escape clears it.
        SearchBox.TextChanged += (_, __) =>
        {
            _searchCursor = 0;
            if (!Searching) _everywhere = false;
            ApplyFilter();
            LibraryScroll.ChangeView(null, 0, null, true);
        };
        SearchBox.SizeChanged += (_, e) => SearchBox.PlaceholderText = e.NewSize.Width < 310
            ? "Search notes" : "Search notes and handwriting (Ctrl+F)";
        SearchBox.PreviewKeyDown += SearchKey;
        ScopeHere.Click += (_, _) => SetSearchScope(false);
        ScopeAll.Click += (_, _) => SetSearchScope(true);
        SizeChanged += (_, e) => OnPageWidthChanged(e.NewSize.Width);
        SearchBox.KeyDown += (_, e) =>
        {
            if (e.Key == Windows.System.VirtualKey.Escape && SearchBox.Text.Length > 0)
            {
                SearchBox.Text = "";
                e.Handled = true;
            }
        };
        var findKey = new KeyboardAccelerator
        {
            Key = Windows.System.VirtualKey.F,
            Modifiers = Windows.System.VirtualKeyModifiers.Control
        };
        findKey.Invoked += (_, e) =>
        {
            ExpandSearch();
            SearchBox.Focus(FocusState.Keyboard);
            SearchBox.SelectAll();
            e.Handled = true;
        };
        KeyboardAccelerators.Add(findKey);
        KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;

        // Update notice: shown when the background updater has staged a new version.
        // (Re)subscribed on every Loaded since a cached page unloads and reloads.
        Unloaded += (_, __) =>
        {
            Services.UpdateService.StatusChanged -= ShowUpdateNotice;
            App.Services.Search.Updated -= OnIndexUpdated;
        };

        Loaded += (_, __) =>
        {
            Services.UpdateService.StatusChanged -= ShowUpdateNotice;
            Services.UpdateService.StatusChanged += ShowUpdateNotice;
            ShowUpdateNotice();
            MainWindow.SetDragRegion(HeaderDragRegion);
            HeaderBar.Padding = new Thickness(4, 0, 12 + MainWindow.CaptionButtonInset(this), 0);
            ApplySidebarVisibility();
            ApplyNavSelection();
            ApplySortSelection();
            LoadFolderTree();
            Refresh();
            App.Services.Search.Updated -= OnIndexUpdated;
            App.Services.Search.Updated += OnIndexUpdated;
            StartIndexing();
        };
    }

    // ── Sidebar toggle ────────────────────────────────────────────────────────

    // In a narrow window the sidebar hides on its own so the notes keep their
    // room; the toggle still opens it there (and that choice is forgotten once
    // the window is wide again, where the user's own setting applies).
    private const double SidebarAutoHideWidth = 900;
    private bool _narrow;
    private bool _narrowSidebarOpen;

    private void ToggleSidebar()
    {
        if (_narrow) _narrowSidebarOpen = !_narrowSidebarOpen;
        else _sidebarOpen = !_sidebarOpen;
        ApplySidebarVisibility();
        if (SidebarBorder.Visibility == Visibility.Visible) Reveal(SidebarBorder);
    }

    private void OnPageWidthChanged(double width)
    {
        double gutter = width < 600 ? 14 : width < 1260 ? 26 : 40;
        LibraryBody.Margin = new Thickness(gutter, 26, gutter, _selectMode ? 90 : 36);
        SidebarBorder.Width = Math.Min(width * 0.65, width < 1260 ? 224 : 246);
        bool narrow = width > 0 && width < SidebarAutoHideWidth;
        if (narrow == _narrow) return;
        _narrow = narrow;
        _narrowSidebarOpen = false;
        ApplySidebarVisibility();
    }

    private void ApplySidebarVisibility()
    {
        bool open = _narrow ? _narrowSidebarOpen : _sidebarOpen;
        SidebarBorder.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        SidebarDismiss.Visibility = _narrow && open ? Visibility.Visible : Visibility.Collapsed;
        Grid.SetColumnSpan(SidebarBorder, _narrow ? 2 : 1);
        SidebarBorder.Background = Controls.ThemeBrushes.Brush(ActualTheme,
            _narrow ? "LibraryDrawerBrush" : "LibrarySidebarBrush");

        Grid.SetColumn(MainLibrary, _narrow ? 0 : 1);
        Grid.SetColumnSpan(MainLibrary, _narrow ? 2 : 1);
        FitHeader();
    }

    // ── Sidebar navigation ────────────────────────────────────────────────────

    private void SelectNav(NavSection section)
    {
        BeginSectionChange();
        _activeSection = section;
        _selectedFolderPath = null;
        _activeTag = null;
        _activeSmartId = null;
        ApplyNavSelection();
        SectionTitle.Text = section switch
        {
            NavSection.Pinned  => "Pinned",
            NavSection.Trash   => "Trash",
            NavSection.Archive => "Archive",
            NavSection.Folders => "Folders",
            _                  => "All notes"
        };
        Refresh();
    }

    private void SelectFolder(string folderPath)
    {
        BeginSectionChange();
        _activeSection = NavSection.Folders;
        _selectedFolderPath = folderPath;
        _activeTag = null;
        _activeSmartId = null;
        ApplyNavSelection();
        SectionTitle.Text = Path.GetFileName(folderPath);
        if (!Directory.Exists(folderPath)) LoadFolderTree();   // removed outside YuNotes
        Refresh();
    }

    // Marks the open folder in the sidebar, or none when something else is open.
    private void ShowSelectedFolder(bool reveal = false)
    {
        TreeViewNode? selected = null;
        void Walk(IList<TreeViewNode> nodes)
        {
            foreach (var node in nodes)
            {
                if (node.Content is FolderTreeItem item)
                {
                    item.IsSelected = string.Equals(item.Path, _selectedFolderPath, StringComparison.OrdinalIgnoreCase);
                    if (item.IsSelected) selected = node;
                }
                Walk(node.Children);
            }
        }
        Walk(FolderTree.RootNodes);
        if (!ReferenceEquals(FolderTree.SelectedNode, selected)) FolderTree.SelectedNode = selected;
        // Opened from the main view while its place in the sidebar is folded away.
        if (reveal)
            for (var up = selected?.Parent; up?.Content is FolderTreeItem; up = up.Parent) up.IsExpanded = true;
    }

    private void ApplyNavSelection()
    {
        MarkNavigation(HomeNavBtn, _activeSection == NavSection.Home);
        MarkNavigation(AllNotesNavBtn, _activeSection == NavSection.AllNotes && _activeTag is null && _activeSmartId is null);
        MarkNavigation(PinnedNavBtn, _activeSection == NavSection.Pinned);
        MarkNavigation(TrashNavBtn, _activeSection == NavSection.Trash);
        MarkNavigation(ArchiveNavBtn, _activeSection == NavSection.Archive);
        ShowSelectedFolder();
    }

    // Clicking the active sort option flips its direction; picking another
    // option starts it in its natural direction (newest first / A→Z).
    private void SetSort(SortOrder order)
    {
        if (_sortOrder == order) _sortDescending = !_sortDescending;
        else
        {
            _sortOrder = order;
            _sortDescending = order == SortOrder.Date;
        }
        ApplySortSelection();
        Refresh();
    }

    private void ApplySortSelection()
    {
        SortLabel.Text = _sortOrder switch
        {
            SortOrder.Name => "Name",
            SortOrder.Folder => "Folder",
            _ => "Date edited"
        };
        SortArrow.Glyph = _sortDescending ? "\uE5DB" : "\uE5D8";
        string dir = _sortOrder == SortOrder.Date
            ? (_sortDescending ? "newest first" : "oldest first")
            : (_sortDescending ? "Z to A" : "A to Z");
        ToolTipService.SetToolTip(SortBtn, $"{SortLabel.Text}, {dir}");
        ReverseSortBtn.Text = _sortOrder == SortOrder.Date
            ? (_sortDescending ? "Oldest first" : "Newest first")
            : (_sortDescending ? "A to Z" : "Z to A");
    }

    private void ApplySort(List<RecentItem> items)
    {
        Comparison<RecentItem> byDate = (a, b) => b.ModifiedAt.CompareTo(a.ModifiedAt);
        Comparison<RecentItem> byName = (a, b) => string.Compare(a.Title, b.Title, StringComparison.CurrentCultureIgnoreCase);
        int sign = _sortOrder == SortOrder.Date
            ? (_sortDescending ? 1 : -1)
            : (_sortDescending ? -1 : 1);
        switch (_sortOrder)
        {
            case SortOrder.Name:
                items.Sort((a, b) => sign * byName(a, b));
                break;
            case SortOrder.Folder:
                // Grouped by folder; notes without a folder always go last.
                // Inside a folder, newest first.
                items.Sort((a, b) =>
                {
                    bool na = string.IsNullOrEmpty(a.FolderName), nb = string.IsNullOrEmpty(b.FolderName);
                    if (na != nb) return na ? 1 : -1;
                    int c = sign * string.Compare(a.FolderName, b.FolderName, StringComparison.CurrentCultureIgnoreCase);
                    return c != 0 ? c : byDate(a, b);
                });
                break;
            default:
                items.Sort((a, b) => sign * byDate(a, b));
                break;
        }
        // Pinned notes first, keeping the chosen order within each group.
        if (_activeSection != NavSection.Home && items.Any(i => i.IsPinned))
        {
            var ordered = items.Where(i => i.IsPinned).Concat(items.Where(i => !i.IsPinned)).ToList();
            items.Clear();
            items.AddRange(ordered);
        }
    }

    private void ApplyFilter()
    {
        var q = SearchBox.Text.Trim();
        bool home = _activeSection == NavSection.Home;
        bool dashboard = home && q.Length == 0 && !_selectMode;
        var resume = UpdateContinueRow(dashboard);
        var shown = Searching ? SearchNotes(q) : _allItems.Except(resume).ToList();
        ShowNoteRows(shown);
        int folders = ShowSubfolders(dashboard);
        if (home)
            SectionTitle.Text = Searching ? "Search results" : _selectMode ? "All notes" :
                _sortOrder == SortOrder.Date ? "Recently edited" : "More notes";
        bool hasSections = dashboard && (folders > 0 || resume.Count > 0) || _selectedFolderPath != null;
        SectionTitle.FontSize = hasSections ? 21 : 28;
        LibraryHeadingRow.Visibility = hasSections && shown.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        SortActions.Visibility = Searching || shown.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        SearchOptions.Visibility = Searching ? Visibility.Visible : Visibility.Collapsed;
        if (!Searching) IndexingRing.IsActive = false;
        EmptyHintTitle.Text = Searching ? "No matching notes" : _emptyTitle;
        EmptyHintSubtitle.Text = !Searching ? _emptySubtitle : CanWiden && !_everywhere
            ? "Try All notes or a different search." : $"Nothing matches “{q}”.";
        EmptyHint.Visibility = shown.Count + folders + resume.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ApplyLibraryLayout();
    }

    private string _emptyTitle = "", _emptySubtitle = "";

    // Hands a freshly built list to the grid: sorts, marks duplicate titles,
    // remembers the empty-state text, then applies the search filter.
    private void ShowItems(List<RecentItem> items, string emptyTitle, string emptySubtitle)
    {
        ApplySort(items);
        foreach (var group in items.GroupBy(i => i.Title, StringComparer.CurrentCultureIgnoreCase))
        {
            bool dup = group.Count() > 1;
            foreach (var i in group)
                i.TitleHint = dup ? $" · {i.ModifiedAt.ToLocalTime():d MMM}" : "";
        }
        _allItems      = items;
        _emptyTitle    = emptyTitle;
        _emptySubtitle = emptySubtitle;
        ApplyFilter();
    }

    // Card item for a document. folderRoot is what folder names are relative
    // to (the documents root, or the archive root for archived notes).
    private RecentItem MakeItem(DocumentInfo info, string folderRoot)
    {
        var dir = Path.GetDirectoryName(info.FilePath);
        var folder = App.Services.Settings.Current.Folders.FirstOrDefault(f =>
            string.Equals(f.Path, dir, StringComparison.OrdinalIgnoreCase));
        var item = new RecentItem
        {
            Title       = info.Title,
            Subtitle    = FriendlyDate(info.ModifiedAt.ToLocalTime()),
            Path        = info.FilePath,
            FolderName  = GetFolderLabelRelativeTo(info.FilePath, folderRoot),
            FolderColor = folder?.Color,
            ModifiedAt  = info.ModifiedAt,
            Pages       = info.PageCount,
            IsPdf       = !string.IsNullOrEmpty(info.SourcePdfPath),
            IsPinned    = IsPinnedPath(info.FilePath),
            Tags        = Services.NoteTags.Get(info.FilePath),
        };
        _ = LoadThumbnailAsync(item, info.FilePath);
        return item;
    }

    // "Today 17:18", "Yesterday 17:18", "4 days ago", "Last week", "3 Nov", "3 Nov 2025".
    private static string FriendlyDate(DateTime local)
    {
        var today = DateTime.Today;
        var days  = (today - local.Date).Days;
        if (days <= 0)  return $"Today {local:HH:mm}";
        if (days == 1)  return $"Yesterday {local:HH:mm}";
        if (days < 7)   return $"{days} days ago";
        if (days < 14)  return "Last week";
        return local.Year == today.Year ? local.ToString("d MMM") : local.ToString("d MMM yyyy");
    }

    // ── Select mode ───────────────────────────────────────────────────────────

    private void OnRecentRightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        DependencyObject? d = e.OriginalSource as DependencyObject;
        while (d is not null && d is not GridViewItem) d = VisualTreeHelper.GetParent(d);
        if (d is not GridViewItem container) return;
        if (container.Content is not RecentItem item) return;

        // On a ticked note the menu is for all ticked notes, otherwise for this one.
        var selected = SelectedNotes();
        var notes = selected.Contains(item) ? selected : new List<RecentItem> { item };
        BuildNoteMenu(item, notes).ShowAt(container, new FlyoutShowOptions { Position = e.GetPosition(container) });
        e.Handled = true;
    }

    private MenuFlyout BuildNoteMenu(RecentItem item, List<RecentItem> notes)
    {
        // Constrained so the in-app acrylic menu background can blur the app
        // content beneath.
        var flyout = new MenuFlyout { ShouldConstrainToRootBounds = true };
        MenuFlyoutItem Add(string text, string glyph, Action click)
        {
            var entry = new MenuFlyoutItem
            {
                Text = text,
                Icon = new FontIcon { Glyph = glyph, FontFamily = (FontFamily)Application.Current.Resources["MaterialIconsFamily"] },
            };
            entry.Click += (_, _) => click();
            flyout.Items.Add(entry);
            return entry;
        }
        void AddDelete(string text, Action click)
        {
            flyout.Items.Add(new MenuFlyoutSeparator());
            var red = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 224, 58, 58));
            var entry = Add(text, "\uE872", click);
            entry.Foreground = red;
            entry.Icon.Foreground = red;
        }

        bool inTrash = _activeSection == NavSection.Trash, inArchive = _activeSection == NavSection.Archive;
        if (notes.Count > 1)
        {
            flyout.Items.Add(new MenuFlyoutItem { Text = $"{notes.Count} notes selected", IsEnabled = false });
            flyout.Items.Add(new MenuFlyoutSeparator());
        }
        if (inTrash) Add("Restore", "\uE938", async () => await RestoreFromTrashAsync(notes));
        else if (inArchive) Add("Unarchive", "\uE169", async () => await UnarchiveAsync(notes));
        else
        {
            if (notes.Count == 1)
            {
                Add(MainWindow.FindOpenTab(item.Path) is null ? "Open in new tab" : "Switch to tab",
                    "\uE89E", () => OpenLibraryNote(item));
                Add(item.IsPinned ? "Unpin" : "Pin to the top", "\uF10D", () => TogglePin(item.Path));
                Add("Rename…", "\uE3C9", async () => await RenameNoteAsync(item));
                flyout.Items.Add(new MenuFlyoutSeparator());
            }
            Add("Move to…", "\uE2C8", async () => await MoveToFolderAsync(notes));
            Add("Tags…", "\uE9EF", async () => await EditTagsForSelectedAsync(notes));
            Add("Archive", "\uE149", async () => await ArchiveSelectedAsync(notes));
        }
        flyout.Items.Add(new MenuFlyoutSeparator());
        if (notes.Count == 1)
        {
            Add("Reveal in Explorer", "\uE89E", async () => await RevealInExplorerAsync(item));
            if (!_selectMode)
                Add("Select", "\uE162", () =>
                {
                    SetSelectMode(true);
                    try { RecentList.SelectedItems.Add(item); }
                    catch (COMException) { }
                });
        }
        else flyout.Items.RemoveAt(flyout.Items.Count - 1);   // AddDelete brings its own
        if (inTrash || inArchive) AddDelete("Delete permanently", async () => await DeletePermanentlyAsync(notes));
        else AddDelete("Move to Trash", async () => await MoveToTrashAsync(notes));
        return flyout;
    }

    // Opens the note's folder in File Explorer with the file selected.
    private async Task RevealInExplorerAsync(RecentItem item)
    {
        if (!File.Exists(item.Path))
        {
            await ShowDialogAsync("File not found", $"\"{item.Title}\" is no longer at {item.Path}.");
            return;
        }
        try
        {
            using var _ = System.Diagnostics.Process.Start(
                new System.Diagnostics.ProcessStartInfo("explorer.exe", $"/select,\"{item.Path}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            App.LogError(ex, "Reveal in Explorer");
            await ShowDialogAsync("Couldn't open File Explorer", ex.Message);
        }
    }

    private void SetSelectMode(bool on)
    {
        bool regroup = on != _selectMode && (_activeSection == NavSection.Home || Searching);
        SelectionBar.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        if (on) { HideMoveNotice(); Reveal(SelectionBar); }
        var margin = LibraryBody.Margin;
        LibraryBody.Margin = new Thickness(margin.Left, margin.Top, margin.Right, on ? 90 : 36);
        _selectMode = on;
        // In selection mode the resume cards rejoin the collection, including for Ctrl+A.
        if (regroup && on) ApplyFilter();
        if (on)
        {
            RecentList.SelectionMode      = ListViewSelectionMode.Multiple;
            RecentList.IsItemClickEnabled = false;
            HeaderNormal.Visibility       = Visibility.Collapsed;
            HeaderSelect.Visibility       = Visibility.Visible;
            SelectionCountLabel.Text      = "0 selected";
            DeleteBtn.IsEnabled           = false;
            MoveToFolderBtn.IsEnabled     = false;
            TagsBtn.IsEnabled             = false;
            RestoreBtn.IsEnabled          = false;
            ArchiveBtn.IsEnabled          = false;
            UnarchiveBtn.IsEnabled        = false;

            bool inTrash   = _activeSection == NavSection.Trash;
            bool inArchive = _activeSection == NavSection.Archive;
            RestoreBtn.Visibility      = inTrash   ? Visibility.Visible : Visibility.Collapsed;
            UnarchiveBtn.Visibility    = inArchive ? Visibility.Visible : Visibility.Collapsed;
            MoveToFolderBtn.Visibility = (inTrash || inArchive) ? Visibility.Collapsed : Visibility.Visible;
            TagsBtn.Visibility         = (inTrash || inArchive) ? Visibility.Collapsed : Visibility.Visible;
            ArchiveBtn.Visibility      = (inTrash || inArchive) ? Visibility.Collapsed : Visibility.Visible;
            DeleteBtnLabel.Text        = (inTrash || inArchive) ? "Delete permanently" : "Move to Trash";
            ToolTipService.SetToolTip(DeleteBtn, DeleteBtnLabel.Text);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(DeleteBtn, DeleteBtnLabel.Text);
            var live = (inTrash || inArchive) ? Visibility.Collapsed : Visibility.Visible;
            SelectMoreSep.Visibility = PinSelectedItem.Visibility = UnpinSelectedItem.Visibility = live;
            _selectAnchor = -1;
        }
        else
        {
            // SelectedItems may only be mutated while SelectionMode is Multiple/Extended;
            // in None/Single it throws COMException (0x8000FFFF) — and even in Multiple the
            // WinUI 3 GridView projection can throw. Guard the precondition AND swallow
            // defensively. Switching SelectionMode to None below also resets the selection,
            // so that is the real backstop here.
            if (RecentList.SelectionMode is ListViewSelectionMode.Multiple or ListViewSelectionMode.Extended)
            {
                try { RecentList.SelectedItems.Clear(); }
                catch (COMException) { /* WinUI selection quirk — mode change below clears anyway */ }
            }
            RecentList.SelectionMode      = ListViewSelectionMode.None;
            RecentList.IsItemClickEnabled = true;
            HeaderNormal.Visibility       = _searchExpanded ? Visibility.Collapsed : Visibility.Visible;
            HeaderSelect.Visibility       = Visibility.Collapsed;
        }
        if (regroup && !on) ApplyFilter();
        FitHeader();
    }

    // ── Refresh / load notes ──────────────────────────────────────────────────

    // Loads the saved thumbnail off the UI thread; when a document has none
    // (plain PDFs never annotated, .yunote files never saved since thumbnails
    // were added — most trash items), renders a first-page fallback. Called
    // fire-and-forget: cards appear immediately, previews pop in via binding.
    internal static async Task LoadThumbnailAsync(RecentItem item, string path)
    {
        byte[]? thumb = null;
        try
        {
            thumb = await Task.Run(() =>
                App.Services.Documents.ReadThumbnail(path)
                ?? App.Services.Documents.RenderFallbackThumbnail(path, App.Services.Templates));
        }
        catch { }
        if (thumb is not { Length: > 0 }) return;
        try
        {
            var bmp = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage();
            using var ms = new System.IO.MemoryStream(thumb);
            await bmp.SetSourceAsync(ms.AsRandomAccessStream());
            item.Thumbnail = bmp;
        }
        catch { }
    }

    private void Refresh()
    {
        RecentList.CanDragItems = !InStorage;
        _allLiveItems = null;
        if (_activeSection is NavSection.Folders or NavSection.Archive or NavSection.Trash)
            UpdateNavigationCounts(GetAllNotePaths(App.Services.Settings.Current.DocumentsFolder)
                .Concat(App.Services.Settings.Current.RecentDocuments.Where(IsLiveNotePath)));
        RebuildTagList();
        RebuildSmartFolderList();

        // ── Trash ─────────────────────────────────────────────────────────────
        if (_activeSection == NavSection.Trash)
        {
            var trashItems = StoredNotes(TrashFolder);
            ShowItems(trashItems, "Trash is empty", "Deleted notes will appear here.");
            return;
        }

        // ── Archive ───────────────────────────────────────────────────────────
        if (_activeSection == NavSection.Archive)
        {
            var archiveItems = StoredNotes(ArchiveFolder);
            ShowItems(archiveItems, "Archive is empty", "Archived notes and folders will appear here.");
            return;
        }

        // ── Folders — no folder chosen yet ────────────────────────────────────
        if (_activeSection == NavSection.Folders && _selectedFolderPath is null)
        {
            ShowItems(new List<RecentItem>(), "No folder selected", "Choose a folder from the sidebar, or create one.");
            return;
        }

        // ── Folders — specific folder chosen (direct contents only) ───────────
        if (_activeSection == NavSection.Folders && _selectedFolderPath is not null)
        {
            var folderItems = new List<RecentItem>();
            foreach (var p in GetDirectNotePaths(_selectedFolderPath))
            {
                try { folderItems.Add(MakeItem(App.Services.Documents.ReadInfo(p), App.Services.Settings.Current.DocumentsFolder)); }
                catch { }
            }
            ShowItems(folderItems, "This folder is empty", "Tap New note to add one, or move notes here.");
            return;
        }

        // ── All notes ─────────────────────────────────────────────────────────
        var items = BuildAllNoteItems();
        _allLiveItems = items;
        UpdateNavigationCounts(items.Select(i => i.Path));
        RebuildSmartFolderList();
        if (_activeSection == NavSection.Pinned)
        {
            ShowItems(items.Where(i => i.IsPinned).ToList(), "No pinned notes", "Open a note's menu and choose Pin to the top.");
            return;
        }
        if (ActiveSmartFolder is { } smart)
        {
            items = items.Where(i => MatchesSmartFolder(smart, i)).ToList();
            ShowItems(items, $"Nothing in \u201c{smart.Name}\u201d yet", smart.Describe());
            return;
        }
        if (_activeTag is { } tag)
        {
            items = items.Where(i => i.Tags.Contains(tag, StringComparer.OrdinalIgnoreCase)).ToList();
            ShowItems(items, $"No notes tagged #{tag}", "Select notes and choose Tags to add this tag.");
            return;
        }
        ShowItems(items, "No notes", "Tap New note to add one.");
    }

    // Every live note: everything under the notes folder (subfolders included,
    // Trash and Archive left out) plus recently opened notes that live elsewhere.
    private List<RecentItem> BuildAllNoteItems()
    {
        var folder = App.Services.Settings.Current.DocumentsFolder;
        var seen   = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var infos  = new List<DocumentInfo>();

        // Every note under the notes folder, subfolders included (Trash and
        // Archive are system folders and stay out). Recently opened notes that
        // live elsewhere are added below.
        foreach (var p in GetAllNotePaths(folder))
        {
            if (!seen.Add(p)) continue;
            try { infos.Add(App.Services.Documents.ReadInfo(p)); }
            catch { }
        }

        var recent = App.Services.Settings.Current.RecentDocuments;
        var stale  = new List<string>();
        foreach (var p in recent.ToList())
        {
            if (seen.Contains(p)) continue;
            if (!IsLiveNotePath(p)) { stale.Add(p); continue; }
            try
            {
                var info = App.Services.Documents.ReadInfo(p);
                if (seen.Add(info.FilePath)) infos.Add(info);
            }
            catch { stale.Add(p); }
        }
        if (stale.Count > 0)
        {
            foreach (var s in stale) recent.Remove(s);
            App.Services.Settings.Save();
        }

        return infos.Select(d => MakeItem(d, folder)).ToList();
    }

    // Returns the folder path relative to DocumentsFolder (e.g. "Work / Project A"),
    // or an empty string if the file lives directly in the root.
    private static string GetFolderLabel(string filePath)
        => GetFolderLabelRelativeTo(filePath, App.Services.Settings.Current.DocumentsFolder);

    // Same as GetFolderLabel but relative to an arbitrary root (e.g. the archive root).
    private static string GetFolderLabelRelativeTo(string filePath, string root)
    {
        var dir = System.IO.Path.GetDirectoryName(filePath);
        if (dir is null || string.Equals(dir, root, StringComparison.OrdinalIgnoreCase))
            return "";
        var prefix = root + System.IO.Path.DirectorySeparatorChar;
        if (!dir.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return "";
        return dir[prefix.Length..].Replace(System.IO.Path.DirectorySeparatorChar.ToString(), " / ");
    }

    // Enumerates note files directly inside a folder (no recursion into subfolders).
    private static IEnumerable<string> GetDirectNotePaths(string folder)
    {
        if (!Directory.Exists(folder)) yield break;
        foreach (var f in Directory.GetFiles(folder, "*.pdf").OrderByDescending(File.GetLastWriteTimeUtc))
            yield return f;
        foreach (var f in Directory.GetFiles(folder, "*.yunote").OrderByDescending(File.GetLastWriteTimeUtc))
            yield return f;
    }

    // Recursively enumerates all note files under a folder, excluding system folders.
    private static IEnumerable<string> GetAllNotePaths(string folder)
    {
        if (!Directory.Exists(folder)) yield break;
        foreach (var f in Directory.GetFiles(folder, "*.pdf").OrderByDescending(File.GetLastWriteTimeUtc))
            yield return f;
        foreach (var f in Directory.GetFiles(folder, "*.yunote").OrderByDescending(File.GetLastWriteTimeUtc))
            yield return f;
        foreach (var sub in Directory.GetDirectories(folder).Where(d => !IsSystemFolder(d)))
            foreach (var f in GetAllNotePaths(sub))
                yield return f;
    }

    // ── Create / open notes ───────────────────────────────────────────────────

    private static void TouchRecent(string path) => App.Services.Settings.TouchRecent(path);

    private async Task OpenExistingAsync()
    {
        var picker = new FileOpenPicker();
        picker.FileTypeFilter.Add(".pdf");
        foreach (var ext in Services.Import.ForeignNotes.Extensions) picker.FileTypeFilter.Add(ext);
        WinRT.Interop.InitializeWithWindow.Initialize(
            picker, WinRT.Interop.WindowNative.GetWindowHandle(MainWindow.Of(this)));
        var file = await picker.PickSingleFileAsync();
        if (file is null) return;

        // Bring the PDF into the folder being viewed (or the notes root) so it belongs to
        // that folder for good. Opening it in place left it outside the notes folder,
        // where it showed up as "No folder" after a restart.
        var folder = (_activeSection == NavSection.Folders && _selectedFolderPath is not null)
            ? _selectedFolderPath
            : App.Services.Settings.Current.DocumentsFolder;
        var path = file.Path;
        if (Services.Import.ForeignNotes.IsForeign(path))
        {
            // GoodNotes / Notability: read it and write a new YuNotes note into the folder.
            var made = await ForeignImport.ImportAsync(path, folder, this.XamlRoot);
            if (made is null) return;
            TouchRecent(made);
            OpenPath(made);
            return;
        }
        var alreadyInside = string.Equals(Path.GetDirectoryName(path), folder, StringComparison.OrdinalIgnoreCase);
        if (!alreadyInside)
        {
            try
            {
                var imported = await PdfImport.AskAndImportAsync(path, folder, this.XamlRoot);
                if (imported is null) return;
                path = imported;
            }
            catch (Exception ex)
            {
                await ShowDialogAsync("Could not import PDF", ex.Message);
                return;
            }
        }
        TouchRecent(path);
        OpenPath(path);
    }

    // Navigates immediately; EditorPage opens the document on a background
    // thread so the drill-in transition plays over the editor shell.
    private void OpenPath(string path)
    {
        MainWindow.Navigate<EditorPage>(this, path, new SuppressNavigationTransitionInfo());
    }

    private void RecentList_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not RecentItem item) return;
        if (_activeSection is NavSection.Trash or NavSection.Archive)
        {
            if (RecentList.ContainerFromItem(item) is FrameworkElement anchor)
                BuildNoteMenu(item, new() { item }).ShowAt(anchor);
            return;
        }
        OpenLibraryNote(item);
    }

    private void TogglePin(string path)
    {
        var pins = App.Services.Settings.Current.PinnedNotes;
        bool pin = !pins.Contains(path, StringComparer.OrdinalIgnoreCase);
        if (pin) pins.Add(path); else pins.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        App.Services.Settings.Save();
        Refresh();
    }

    private static bool IsPinnedPath(string path) =>
        App.Services.Settings.Current.PinnedNotes.Contains(path, StringComparer.OrdinalIgnoreCase);

    private static string UniquePath(string folder, string title, string ext)
    {
        var safe = string.Join("_", title.Split(Path.GetInvalidFileNameChars()));
        var p    = Path.Combine(folder, safe + ext);
        int i    = 1;
        while (File.Exists(p)) p = Path.Combine(folder, $"{safe} ({i++}){ext}");
        return p;
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private async Task ShowDialogAsync(string title, string message)
    {
        var d = new ContentDialog
        {
            Title           = title,
            Content         = message,
            CloseButtonText = "OK",
            XamlRoot        = this.XamlRoot
        };
        await d.ShowAsync();
    }
}
