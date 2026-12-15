using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;
using YuNotes.Services;

namespace YuNotes.Views;

public sealed partial class HomePage
{
    private readonly DispatcherTimer _noticeTimer = new() { Interval = TimeSpan.FromSeconds(9) };
    private Func<Task>? _undoMove;

    private static void Reveal(FrameworkElement element)
    {
        if (!new Windows.UI.ViewManagement.UISettings().AnimationsEnabled) return;
        var storyboard = new Storyboard();
        var fade = new DoubleAnimation { From = 0, To = 1, Duration = TimeSpan.FromMilliseconds(145),
                                         FillBehavior = FillBehavior.Stop };
        Storyboard.SetTarget(fade, element);
        Storyboard.SetTargetProperty(fade, "Opacity");
        storyboard.Children.Add(fade);
        storyboard.Begin();
    }

    private void InitMoveNotice()
    {
        _noticeTimer.Tick += (_, _) => HideMoveNotice();
        MoveNotice.PointerEntered += (_, _) => _noticeTimer.Stop();
        MoveNotice.PointerExited += (_, _) => { if (_undoMove != null) _noticeTimer.Start(); };
        DismissMove.Click += (_, _) => HideMoveNotice();
        Unloaded += (_, _) => HideMoveNotice();
        UndoMove.Click += async (_, _) =>
        {
            var undo = _undoMove;
            HideMoveNotice();
            if (undo == null) return;
            try { await undo(); }
            catch (Exception ex) { await ShowDialogAsync("Couldn't undo", ex.Message); }
        };
    }

    private void HideMoveNotice()
    {
        _noticeTimer.Stop();
        _undoMove = null;
        MoveNotice.Visibility = Visibility.Collapsed;
    }

    private void ShowMoveNotice(string message, Func<Task> undo)
    {
        HideMoveNotice();
        _undoMove = undo;
        MoveMessage.Text = message;
        MoveNotice.Visibility = Visibility.Visible;
        Reveal(MoveNotice);
        _noticeTimer.Start();
    }

    private Task MoveNotesToAsync(IEnumerable<string> paths, string target)
    {
        var name = string.Equals(LibraryRoot, target, StringComparison.OrdinalIgnoreCase) ? "Home" : Path.GetFileName(target);
        return TransferNotesAsync(paths, p => Path.Combine(target, Path.GetFileName(p)), $"Moved to {name}");
    }

    private static void TrackMove(string from, string to, int? recentPosition = null)
    {
        var settings = App.Services.Settings.Current;
        NoteTags.MovePath(from, to);
        if (settings.LastPageByDocument.Remove(from, out var page)) settings.LastPageByDocument[to] = page;
        var recent = settings.RecentDocuments;
        recent.RemoveAll(p => string.Equals(p, from, StringComparison.OrdinalIgnoreCase) ||
                              string.Equals(p, to, StringComparison.OrdinalIgnoreCase));
        if (recentPosition is >= 0) recent.Insert(Math.Min(recentPosition.Value, recent.Count), to);
    }

    private void RefreshAfterTransfer()
    {
        HideMoveNotice();
        App.Services.Settings.Save();
        if (_selectMode) SetSelectMode(false);
        LoadFolderTree();
        Refresh();
        StartIndexing();
    }

    private async Task TransferNotesAsync(IEnumerable<string> paths, Func<string, string> destination, string message)
    {
        var recent = App.Services.Settings.Current.RecentDocuments;
        var changes = new List<(NoteTransfer Move, int Index)>();
        var errors = new List<string>();
        foreach (var from in paths.Distinct(StringComparer.OrdinalIgnoreCase).ToList())
        {
            try
            {
                string to = destination(from);
                if (string.Equals(from, to, StringComparison.OrdinalIgnoreCase)) continue;
                RequireAvailable(from);
                int position = recent.FindIndex(p => string.Equals(p, from, StringComparison.OrdinalIgnoreCase));
                var move = NoteTransfer.Move(from, to);
                changes.Add((move, position));
                TrackMove(from, move.To, IsLiveNotePath(move.To) ? 0 : -1);
            }
            catch (Exception ex) { errors.Add($"{Path.GetFileName(from)}: {ex.Message}"); }
        }
        if (changes.Count > 0) RefreshAfterTransfer();
        if (errors.Count > 0) await ShowDialogAsync("Some notes couldn't be moved", string.Join("\n", errors));
        if (changes.Count == 0) return;
        string detail = changes.Count == 1 ? Path.GetFileNameWithoutExtension(changes[0].Move.From) : $"{changes.Count} notes";
        ShowMoveNotice($"{message}  ·  {detail}", async () =>
        {
            var failed = new List<string>();
            changes.Reverse();
            foreach (var (op, index) in changes)
            {
                try
                {
                    RequireAvailable(op.To);
                    op.Undo();
                    TrackMove(op.To, op.From, index);
                }
                catch (Exception ex) { failed.Add($"{Path.GetFileName(op.To)}: {ex.Message}"); }
            }
            RefreshAfterTransfer();
            if (failed.Count != 0) await ShowDialogAsync("Some moves couldn't be undone", string.Join("\n", failed));
        });
    }

    private void RequireAvailable(string path)
    {
        if (MainWindow.FindOpenTab(path) is { } open && open.Window != MainWindow.Of(this))
            throw new IOException("Close this note in the other window first.");
    }

    private static void RebasePages(string from, string to)
    {
        var pages = App.Services.Settings.Current.LastPageByDocument;
        foreach (var path in pages.Keys.Where(p => LibrarySearch.InFolder(p, from)).ToList())
        {
            pages[NoteTransfer.Mirrored(path, from, to)] = pages[path];
            pages.Remove(path);
        }
    }

    private async Task StoreFolderAsync(string folder, string store, string message)
    {
        var settings = App.Services.Settings.Current;
        var savedFolders = settings.Folders.Where(f => string.Equals(f.Path, folder, StringComparison.OrdinalIgnoreCase)
                                                    || LibrarySearch.InFolder(f.Path, folder)).ToList();
        var recents = settings.RecentDocuments.Select((p, i) => (Path: p, Index: i))
                              .Where(t => LibrarySearch.InFolder(t.Path, folder)).ToList();
        try
        {
            foreach (var path in GetAllNotePaths(folder)) RequireAvailable(path);
            string dest = NoteTransfer.FreePath(StoredPath(folder, store));
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            // Keep the whole subtree, including non-note attachments and empty folders.
            Directory.Move(folder, dest);
            NoteTags.MoveFolder(folder, dest);
            RebasePages(folder, dest);
            settings.RecentDocuments.RemoveAll(p => LibrarySearch.InFolder(p, folder));
            foreach (var info in savedFolders) settings.Folders.Remove(info);
            if (_selectedFolderPath != null && (string.Equals(_selectedFolderPath, folder, StringComparison.OrdinalIgnoreCase)
                                             || LibrarySearch.InFolder(_selectedFolderPath, folder)))
            {
                _selectedFolderPath = null;
                _activeSection = NavSection.Home;
                ApplyNavSelection();
            }
            RefreshAfterTransfer();
            ShowMoveNotice($"{message}  ·  {Path.GetFileName(folder)}", () =>
            {
                Directory.Move(dest, folder);
                NoteTags.MoveFolder(dest, folder);
                RebasePages(dest, folder);
                settings.Folders.AddRange(savedFolders);
                foreach (var (path, index) in recents)
                    settings.RecentDocuments.Insert(Math.Min(index, settings.RecentDocuments.Count), path);
                RefreshAfterTransfer();
                return Task.CompletedTask;
            });
        }
        catch (Exception ex) { await ShowDialogAsync("Could not move folder", ex.Message); }
    }

    private async Task RenameNoteAsync(RecentItem item)
    {
        var box = new Microsoft.UI.Xaml.Controls.TextBox { Text = item.Title, MinWidth = 260, CornerRadius = new CornerRadius(8) };
        var dialog = new ContentDialog
        {
            Title = "Rename note", Content = box, PrimaryButtonText = "Rename", CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary, XamlRoot = XamlRoot,
        };
        dialog.Opened += (_, _) => { box.Focus(FocusState.Programmatic); box.SelectAll(); };
        box.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(box.Text);
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        var title = box.Text.Trim();
        if (title.Length == 0 || title == item.Title) return;
        try
        {
            RequireAvailable(item.Path);
            var open = MainWindow.FindOpenTab(item.Path);
            var path = await Task.Run(() => DocumentService.RenameStoredNote(item.Path, title));
            var recent = App.Services.Settings.Current.RecentDocuments;
            TrackMove(item.Path, path, recent.FindIndex(p => string.Equals(p, item.Path, StringComparison.OrdinalIgnoreCase)));
            if (open is { } cached)
            {
                cached.Tab.Title = title;
                cached.Tab.Path = path;
                if (cached.Tab.Doc is { } doc)
                {
                    doc.Info.Title = title;
                    doc.Info.FilePath = path;
                    if (string.Equals(doc.Info.SourcePdfPath, item.Path, StringComparison.OrdinalIgnoreCase))
                        doc.Info.SourcePdfPath = path;
                }
            }
            RefreshAfterTransfer();
        }
        catch (Exception ex) { await ShowDialogAsync("Could not rename note", ex.Message); }
    }
}
