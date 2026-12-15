using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Storage.Pickers;
using Windows.System;

namespace YuNotes.Views;

// Select mode extras: Select all / none, Shift-click to select a range,
// pin or unpin several notes at once, export copies of them to a folder,
// and the Ctrl+A / Esc shortcuts.
public sealed partial class HomePage
{
    // Index (in the shown list) of the card last ticked or unticked; a
    // Shift-click selects everything between it and the clicked card.
    private int _selectAnchor = -1;
    private bool _rangeSelecting;

    // ── Header fit ───────────────────────────────────────────────────────────
    // Collapse header labels first, then fold secondary actions into the menu.
    // The selection bar uses the body width and always retains its count.
    private const double SearchMinWidth = 150 + 16;   // search column MinWidth + its margins
    private const double SearchIconWidth = 48;        // collapsed search button + margin
    private bool _searchCollapsed;
    private bool _searchExpanded;   // collapsed search opened across the bar

    private void FitHeader()
    {
        if (HeaderBar.ActualWidth <= 0) return;
        SidebarToggleBtn.Visibility = SidebarBorder.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        double avail = HeaderBar.ActualWidth - HeaderBar.Padding.Left - HeaderBar.Padding.Right;
        if (SidebarToggleBtn.Visibility == Visibility.Visible) avail -= SidebarToggleBtn.Width + 6;
        if (_selectMode)
        {
            bool compact = MainLibrary.ActualWidth < 730;
            SelectionCountLabel.Visibility = Visibility.Visible;
            CancelSelectText.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
            CancelSelectIcon.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
            FitLabels(HeaderSelect, compact, compact);
            if (!_searchExpanded) SetSearchCollapsed(avail < SearchMinWidth);
            return;
        }
        if (_searchExpanded) return;
        var inf = new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity);
        for (int level = 0; level <= 4; level++)
        {
            FitLabels(HeaderNormal, level >= 1, level >= 2);
            OpenBtn.Visibility = SelectBtn.Visibility = level >= 3 ? Visibility.Collapsed : Visibility.Visible;
            HeaderMoreBtn.Visibility = level >= 3 ? Visibility.Visible : Visibility.Collapsed;
            SetSearchCollapsed(level >= 4);
            HeaderNormal.Measure(inf);
            if (HeaderNormal.DesiredSize.Width <= avail - (_searchCollapsed ? SearchIconWidth : SearchMinWidth)) break;
        }
    }

    private void FitLabels(StackPanel bar, bool compact, bool compactNew)
    {
        foreach (var btn in bar.Children.OfType<Button>())
        {
            if (btn.Content is not StackPanel sp || sp.Children.OfType<TextBlock>().FirstOrDefault() is not { } label) continue;
            bool off = btn == NewBtn ? compactNew : compact;
            label.Visibility = off ? Visibility.Collapsed : Visibility.Visible;
            if (off && ToolTipService.GetToolTip(btn) is null) ToolTipService.SetToolTip(btn, label.Text);
        }
    }

    private void SetSearchCollapsed(bool collapsed)
    {
        _searchCollapsed = collapsed;
        SearchColumn.MinWidth = collapsed ? SearchIconWidth : 150;
        SearchBox.Visibility = SearchBoxIcon.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
        SearchIconBtn.Visibility = collapsed ? Visibility.Visible : Visibility.Collapsed;
        // A filter is still applied while the box is folded away: show it.
        SearchIconBtn.Foreground = Controls.ThemeBrushes.Brush(ActualTheme,
            SearchBox.Text.Trim().Length > 0 ? "AppAccentBrush" : "AppTextPrimaryBrush");
    }

    // Collapsed search: hide the actions so the box gets their room (it stays
    // in its own column, clear of the window drag region) until it loses focus.
    private void ExpandSearch()
    {
        if (!_searchCollapsed) { SearchBox.Focus(FocusState.Keyboard); return; }
        _searchExpanded = true;
        HeaderNormal.Visibility = Visibility.Collapsed;
        SearchIconBtn.Visibility = Visibility.Collapsed;
        SearchBox.Visibility = SearchBoxIcon.Visibility = Visibility.Visible;
        SearchBox.Focus(FocusState.Programmatic);
    }

    private void CollapseExpandedSearch()
    {
        if (!_searchExpanded) return;
        _searchExpanded = false;
        HeaderNormal.Visibility = _selectMode ? Visibility.Collapsed : Visibility.Visible;
        HeaderSelect.Visibility = _selectMode ? Visibility.Visible : Visibility.Collapsed;
        FitHeader();
    }

    private void InitSelectionExtras()
    {
        HeaderBar.SizeChanged += (_, __) => FitHeader();
        SearchIconBtn.Click += (_, __) => ExpandSearch();
        SearchBox.LostFocus += (_, __) => CollapseExpandedSearch();
        MoreImportItem.Click += async (_, __) => await OpenExistingAsync();
        MoreSelectItem.Click += (_, __) => SetSelectMode(true);
        SelectAllItem.Click      += (_, __) => SelectAllNotes();
        SelectNoneItem.Click     += (_, __) => SelectNoNotes();
        PinSelectedItem.Click    += (_, __) => PinSelected(true);
        UnpinSelectedItem.Click  += (_, __) => PinSelected(false);
        ExportSelectedItem.Click += async (_, __) => await ExportSelectedAsync();
        RecentList.SelectionChanged += OnSelectionRange;

        var selectAll = new KeyboardAccelerator { Key = VirtualKey.A, Modifiers = VirtualKeyModifiers.Control };
        selectAll.Invoked += (_, e) =>
        {
            // Leave Ctrl+A to a focused text box (search).
            if (FocusManager.GetFocusedElement(XamlRoot) is TextBox) return;
            if (!_selectMode) SetSelectMode(true);
            SelectAllNotes();
            e.Handled = true;
        };
        KeyboardAccelerators.Add(selectAll);

        var esc = new KeyboardAccelerator { Key = VirtualKey.Escape };
        esc.Invoked += (_, e) =>
        {
            if (_narrowSidebarOpen) { ToggleSidebar(); e.Handled = true; return; }
            if (!_selectMode || FocusManager.GetFocusedElement(XamlRoot) is TextBox) return;
            SetSelectMode(false);
            e.Handled = true;
        };
        KeyboardAccelerators.Add(esc);
    }

    // Selected notes. Empty outside select mode.
    private List<RecentItem> SelectedNotes()
    {
        if (RecentList.SelectionMode is not (ListViewSelectionMode.Multiple or ListViewSelectionMode.Extended))
            return new List<RecentItem>();
        try { return RecentList.SelectedItems.OfType<RecentItem>().ToList(); }
        catch (COMException) { return new List<RecentItem>(); }
    }

    private void SelectAllNotes()
    {
        if (!_selectMode) return;
        if (RecentList.ItemsSource is not IList<RecentItem> shown) return;
        _rangeSelecting = true;
        try
        {
            foreach (var item in shown)
                if (!RecentList.SelectedItems.Contains(item))
                    RecentList.SelectedItems.Add(item);
        }
        catch (COMException) { }
        finally { _rangeSelecting = false; }
    }

    private void SelectNoNotes()
    {
        if (!_selectMode) return;
        try { RecentList.SelectedItems.Clear(); }
        catch (COMException) { }
        _selectAnchor = -1;
    }

    private void OnSelectionRange(object sender, SelectionChangedEventArgs e)
    {
        if (_rangeSelecting || !_selectMode) return;
        if (RecentList.ItemsSource is not IList<RecentItem> shown) return;
        var changed = e.AddedItems.OfType<RecentItem>().LastOrDefault()
                      ?? e.RemovedItems.OfType<RecentItem>().LastOrDefault();
        if (changed is null) return;
        int index = shown.IndexOf(changed);
        if (index < 0) return;

        var shift = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift);
        bool shiftDown = shift.HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        if (shiftDown && _selectAnchor >= 0 && _selectAnchor < shown.Count && e.AddedItems.Count > 0)
        {
            int from = Math.Min(_selectAnchor, index), to = Math.Max(_selectAnchor, index);
            _rangeSelecting = true;
            try
            {
                for (int i = from; i <= to; i++)
                    if (!RecentList.SelectedItems.Contains(shown[i]))
                        RecentList.SelectedItems.Add(shown[i]);
            }
            catch (COMException) { }
            finally { _rangeSelecting = false; }
        }
        _selectAnchor = index;
    }

    private void PinSelected(bool pin)
    {
        var items = SelectedNotes();
        if (items.Count == 0) return;
        var pins = App.Services.Settings.Current.PinnedNotes;
        foreach (var item in items)
        {
            pins.RemoveAll(p => string.Equals(p, item.Path, StringComparison.OrdinalIgnoreCase));
            if (pin) pins.Add(item.Path);
        }
        App.Services.Settings.Save();
        SetSelectMode(false);
        Refresh();
    }

    // Copies the selected notes into a folder the user picks. YuNotes notes
    // are .pdf files that open in any PDF viewer, so a copy is the export;
    // older .yunote notes are copied as they are (they open in YuNotes).
    private async Task ExportSelectedAsync()
    {
        var items = SelectedNotes();
        if (items.Count == 0) return;
        var picker = new FolderPicker();
        picker.FileTypeFilter.Add("*");
        WinRT.Interop.InitializeWithWindow.Initialize(
            picker, WinRT.Interop.WindowNative.GetWindowHandle(MainWindow.Of(this)));
        var folder = await picker.PickSingleFolderAsync();
        if (folder is null) return;

        int copied = 0;
        var failed = new List<string>();
        foreach (var item in items)
        {
            try
            {
                var ext = Path.GetExtension(item.Path);
                var dest = UniquePath(folder.Path, item.Title, ext);
                await Task.Run(() => File.Copy(item.Path, dest));
                copied++;
            }
            catch { failed.Add(item.Title); }
        }
        SetSelectMode(false);
        string msg = copied == 1 ? "1 note was copied" : $"{copied} notes were copied";
        msg += $" to {folder.Path}.";
        if (failed.Count > 0) msg += $"\n\nCouldn't copy: {string.Join(", ", failed)}";
        await ShowDialogAsync("Export finished", msg);
    }
}
