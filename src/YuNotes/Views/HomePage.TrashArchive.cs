using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml.Controls;
using YuNotes.Services;

namespace YuNotes.Views;

public sealed partial class HomePage
{
    // ── Delete / Trash ────────────────────────────────────────────────────────

    private async Task DeleteOrTrashSelectedAsync()
    {
        var picked = RecentList.SelectedItems.OfType<RecentItem>().ToList();
        if (picked.Count == 0) return;

        if (_activeSection is NavSection.Trash or NavSection.Archive)
            await DeletePermanentlyAsync(picked);
        else
            await MoveToTrashAsync(picked);
    }

    private async Task MoveToTrashAsync(IList<RecentItem> items)
    {
        var noun = items.Count == 1 ? "note" : "notes";
        var dlg  = new ContentDialog
        {
            Title             = $"Move {items.Count} {noun} to Trash?",
            Content           = "You can restore them from the Trash section.",
            PrimaryButtonText = "Move to Trash",
            CloseButtonText   = "Cancel",
            DefaultButton     = ContentDialogButton.Close,
            XamlRoot          = this.XamlRoot
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        await TransferNotesAsync(items.Select(n => n.Path), p => StoredPath(p, TrashFolder), "Moved to Trash");
    }

    private async Task RestoreSelectedAsync()
    {
        var picked = RecentList.SelectedItems.OfType<RecentItem>().ToList();
        if (picked.Count > 0) await RestoreFromTrashAsync(picked);
    }

    private Task RestoreFromTrashAsync(IEnumerable<RecentItem> items) =>
        TransferNotesAsync(items.Select(n => n.Path), p => RestoredPath(p, TrashFolder), "Restored");

    private async Task DeletePermanentlyAsync(IEnumerable<RecentItem> items)
    {
        var list = items.ToList();
        var noun = list.Count == 1 ? "note" : "notes";
        var dlg  = new ContentDialog
        {
            Title             = $"Permanently delete {list.Count} {noun}?",
            Content           = "This cannot be undone.",
            PrimaryButtonText = "Delete permanently",
            CloseButtonText   = "Cancel",
            DefaultButton     = ContentDialogButton.Close,
            XamlRoot          = this.XamlRoot
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        var recent = App.Services.Settings.Current.RecentDocuments;
        var errors = new List<string>();
        foreach (var item in list)
        {
            try
            {
                App.Services.Documents.Delete(item.Path);
                Services.NoteTags.Remove(item.Path);
                recent.Remove(item.Path);
                var settings = App.Services.Settings.Current;
                settings.PinnedNotes.RemoveAll(p => string.Equals(p, item.Path, StringComparison.OrdinalIgnoreCase));
                settings.LastPageByDocument.Remove(item.Path);
                settings.NoteViews.Remove(item.Path);
                settings.StudyMissed.Remove(item.Path);
            }
            catch (Exception ex) { errors.Add($"{item.Title}: {ex.Message}"); }
        }
        App.Services.Settings.Save();
        SetSelectMode(false);
        Refresh();
        if (errors.Count > 0)
            await ShowDialogAsync("Some files couldn't be deleted", string.Join("\n", errors));
    }

    private static string LibraryRoot => App.Services.Settings.Current.DocumentsFolder;

    private static string StoredPath(string path, string store) =>
        NoteTransfer.StorePath(path, LibraryRoot, store);

    private static string RestoredPath(string path, string store) =>
        NoteTransfer.Mirrored(path, NoteTransfer.OriginalRoot(path, store), LibraryRoot);

    private List<RecentItem> StoredNotes(string store)
    {
        var notes = new List<RecentItem>();
        foreach (var root in NoteTransfer.StorageRoots(store))
        {
            foreach (var p in GetAllNotePaths(root))
            {
                try { notes.Add(MakeItem(App.Services.Documents.ReadInfo(p), root)); }
                catch (Exception ex) { App.LogError(ex, "Read stored note"); }
            }
        }
        return notes;
    }

    private Task ArchiveSelectedAsync(List<RecentItem>? notes = null) =>
        TransferNotesAsync((notes ?? SelectedNotes()).Select(n => n.Path), p => StoredPath(p, ArchiveFolder), "Archived");

    private Task UnarchiveSelectedAsync() => UnarchiveAsync(SelectedNotes());

    private Task UnarchiveAsync(IEnumerable<RecentItem> items) =>
        TransferNotesAsync(items.Select(n => n.Path), p => RestoredPath(p, ArchiveFolder), "Unarchived");

    private async Task ArchiveFolderAsync(string folderPath)
    {
        var name      = Path.GetFileName(folderPath);
        bool hasNotes = Directory.Exists(folderPath) && GetAllNotePaths(folderPath).Any();
        var msg = hasNotes
            ? $"Archive \"{name}\" and all its notes? You can unarchive them later from the Archive section."
            : $"Archive the folder \"{name}\"?";

        var dlg = new ContentDialog
        {
            Title = "Archive folder", Content = msg,
            PrimaryButtonText = "Archive", CloseButtonText = "Cancel",
            XamlRoot = this.XamlRoot
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        await StoreFolderAsync(folderPath, ArchiveFolder, "Archived");
    }
}
