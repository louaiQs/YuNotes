using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace YuNotes.Views;

public sealed partial class EditorPage
{
    private bool _focusMode;

    private void InitEditorHeader()
    {
        TopBarGrid.SizeChanged += (_, _) => FitTopBar();
        PageControls.SizeChanged += (_, e) =>
        {
            if (e.PreviousSize.Width != e.NewSize.Width) FitTopBar();
        };
        HeaderZoomIn.Click += (_, _) => Canvas.ZoomStep(+1);
        HeaderZoomOut.Click += (_, _) => Canvas.ZoomStep(-1);
        HeaderZoomReset.Click += (_, _) => Canvas.SetZoom(1);
        FocusBtn.Click += (_, _) => EnterFocusMode();
        FocusItem.Click += (_, _) => EnterFocusMode();
        ExitFocusBtn.Click += (_, _) => ExitFocusMode();

        FindItem.Click += (_, _) => OpenSearch();
        ScreenshotItem.Click += (_, _) => EnterScreenshotMode();
        FoldedUndoItem.Click += (_, _) => DoUndo();
        FoldedRedoItem.Click += (_, _) => DoRedo();
        FoldedStudyItem.Click += (_, _) => StudyMenu.ShowAt(ViewMenuBtn);
        SaveNowItem.Click += async (_, _) => await SaveAsync();
        ViewMenu.Opening += (_, _) =>
        {
            FoldedUndoItem.IsEnabled = UndoBtn.IsEnabled;
            FoldedRedoItem.IsEnabled = RedoBtn.IsEnabled;
            SaveNowItem.Text = $"Save now ({SaveStateText.Text})";
        };
    }

    // Keep page and zoom aligned to the window center. The system buttons
    // occupy part of the right side, even though they aren't in the XAML tree.
    private void FitTopBar()
    {
        double width = TopBarGrid.ActualWidth;
        if (width <= 0) return;
        static Visibility Show(bool on) => on ? Visibility.Visible : Visibility.Collapsed;
        double inset = MainWindow.CaptionButtonInset(this) + 14;
        double available = width - inset;
        bool labels = available >= 970;
        bool extras = available >= 570;
        bool history = available >= 410;
        bool save = available >= 1100;
        ToolbarSecondary.Margin = new Thickness(0, 0, inset, 0);
        StudyLabel.Visibility = AILabel.Visibility = Show(labels);
        ShareLabel.Visibility = Show(available >= 720);
        StudyBtn.Visibility = Show(extras);
        AiShell.Visibility = Show(extras && Ai.Enabled);
        HistoryControls.Visibility = Show(history);
        SaveStateBtn.Visibility = Show(save);
        FoldedToolsSep.Visibility = SaveNowItem.Visibility = Show(!save);
        FoldedUndoItem.Visibility = FoldedRedoItem.Visibility = Show(!history);
        FoldedStudyItem.Visibility = Show(!extras);
        FoldedAiItem.Visibility = Show(!extras && Ai.Enabled);

        var unconstrained = new Size(double.PositiveInfinity, double.PositiveInfinity);
        PageControls.Measure(unconstrained);
        TopBarLeft.Measure(unconstrained);
        ToolbarSecondary.Measure(unconstrained);

        // Budget for the title independently of its current text so changing
        // tabs or entering rename mode never pushes the controls to one side.
        double fixedLeft = TopBarLeft.DesiredSize.Width - NoteTitleSlot.DesiredSize.Width;
        double side = Math.Floor((width - PageControls.DesiredSize.Width) / 2) - 28;
        bool roomForTitle = fixedLeft + 140 <= side;
        if (roomForTitle && labels && ToolbarSecondary.DesiredSize.Width > side)
        {
            StudyLabel.Visibility = AILabel.Visibility = Visibility.Collapsed;
            ToolbarSecondary.Measure(unconstrained);
        }

        double right = ToolbarSecondary.DesiredSize.Width;
        bool inline = roomForTitle && right <= side;
        Grid.SetRow(PageControls, inline ? 0 : 1);
        PageControls.Margin = new Thickness(0, 0, 0, inline ? 0 : 10);

        // On two rows, keep a strip of empty title bar for dragging the window.
        double leftLimit = inline ? side : width - right - 40;
        double titleWidth = Math.Clamp(leftLimit - fixedLeft, 78, inline ? 184 : 230);
        NoteTitleSlot.MaxWidth = TopBarTitleBox.Width = titleWidth;
        NoteTitleIcon.Visibility = Show(titleWidth >= 130);
        TopBarTitleBtn.Padding = titleWidth >= 130 ? new Thickness(12, 0, 12, 0) : new Thickness(9, 0, 6, 0);
    }

    private void EnterFocusMode()
    {
        if (_focusMode || _presenting || _doc is null) return;
        CloseSearch();
        ExitStudy();
        CloseAi();
        _focusMode = true;
        TopBar.Visibility = ToolbarHost.Visibility = StatusBar.Visibility = PagePanel.Visibility = Visibility.Collapsed;
        ExitFocusHost.Visibility = Visibility.Visible;
        SetTitlePassthrough(null);
    }

    private void ExitFocusMode()
    {
        if (!_focusMode) return;
        _focusMode = false;
        ExitFocusHost.Visibility = Visibility.Collapsed;
        TopBar.Visibility = ToolbarHost.Visibility = StatusBar.Visibility = Visibility.Visible;
        PagePanel.Visibility = _pagePanelOpen ? Visibility.Visible : Visibility.Collapsed;
        FitTopBar();
    }

    private async Task ReturnToLibraryAsync()
    {
        if (!_switchingTab && await ConfirmLeaveAsync()) MainWindow.GoBack(this);
    }

    private void SetHeaderTitle(string title)
    {
        TopBarTitle.Text = title;
        ToolTipService.SetToolTip(TopBarTitleBtn, $"{title} \u00b7 Switch or rename note");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(TopBarTitleBtn, $"{title}, switch or rename note");
    }

    private void ShowNoteSwitcher()
    {
        if (_switchingTab || ActiveTab is null) return;
        var menu = new MenuFlyout { ShouldConstrainToRootBounds = true };
        var icons = (FontFamily)Application.Current.Resources["MaterialIconsFamily"];
        void Add(string text, string glyph, Action action, string? shortcut = null)
        {
            var item = new MenuFlyoutItem
            {
                Text = text,
                Icon = new FontIcon { Glyph = glyph, FontFamily = icons }
            };
            if (shortcut != null) item.KeyboardAcceleratorTextOverride = shortcut;
            item.Click += (_, _) => DispatcherQueue.TryEnqueue(() => action());
            menu.Items.Add(item);
        }

        foreach (var tab in _tabs)
        {
            bool current = tab == ActiveTab;
            Add(string.IsNullOrEmpty(tab.Title) ? "Untitled" : tab.Title, current ? "\uE5CA" : "\uE24D",
                () => _ = SwitchTabAsync(_tabs.IndexOf(tab)));
        }
        var paths = _tabs.Select(t => t.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var recent = App.Services.Settings.Current.RecentDocuments
            .Where(paths.Add).Where(HomePage.IsLiveNotePath).Take(3).ToList();
        if (recent.Count > 0) menu.Items.Add(new MenuFlyoutSeparator());
        foreach (string path in recent)
            Add(NoteMenuLabel(path), "\uE889", () => _ = OpenInNewTabAsync(path));
        menu.Items.Add(new MenuFlyoutSeparator());
        Add("Open another note\u2026", "\uE2C8", ShowNewTabPicker, "Ctrl+T");
        Add("Rename note", "\uE3C9", BeginTitleEdit);
        Add("Close tab", "\uE5CD", () => _ = CloseTabAsync(_activeTab), "Ctrl+W");
        Add("Back to library", "\uE88A", () => _ = ReturnToLibraryAsync());
        menu.ShowAt(TopBarTitleBtn);
    }

    private async Task CreateEditorNoteAsync()
    {
        if (_switchingTab || _doc is null || _saving) return;
        _switchingTab = true;
        try
        {
            var folder = Path.GetDirectoryName(_doc.Info.FilePath);
            var note = await HomePage.CreateNoteAsync(this, folder, LeaveActiveTabAsync);
            if (note is null) return;
            ActivateTab(_tabSet.GetOrAdd(note.Info.FilePath, note));
        }
        catch (Exception ex)
        {
            App.LogError(ex, "New editor note");
            ShowToast("Couldn't create the note. Check the folder and try again.", error: true);
        }
        finally { _switchingTab = false; }
    }
}
