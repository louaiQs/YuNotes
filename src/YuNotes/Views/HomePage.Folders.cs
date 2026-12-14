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

public sealed partial class HomePage
{
    // ── Folder tree ───────────────────────────────────────────────────────────

    private static bool IsSystemFolder(string path) => FolderPickerDialog.IsSystemFolder(path);

    private void LoadFolderTree()
    {
        FolderTree.RootNodes.Clear();

        var rootFolder = App.Services.Settings.Current.DocumentsFolder;
        NoFoldersHint.Visibility = Visibility.Collapsed;
        if (!Directory.Exists(rootFolder)) return;

        // Keep the registry in sync with the actual filesystem before building the tree.
        SyncFolderRegistry(rootFolder, parent: null);
        App.Services.Settings.Save();

        foreach (var dir in Directory.GetDirectories(rootFolder)
                                     .Where(d => !IsSystemFolder(d))
                                     .OrderBy(d => Path.GetFileName(d), StringComparer.OrdinalIgnoreCase))
        {
            FolderTree.RootNodes.Add(BuildFolderNode(dir, depth: 0));
        }

        ShowArrows(FolderTree.RootNodes);

        if (FolderTree.RootNodes.Count == 0) NoFoldersHint.Visibility = Visibility.Visible;
        FoldersMoreBtn.Visibility = FolderTree.RootNodes.Any(n => n.Children.Count > 0) ? Visibility.Visible : Visibility.Collapsed;
        ShowSelectedFolder();
    }

    private TreeViewNode BuildFolderNode(string dirPath, int depth)
    {
        var name = Path.GetFileName(dirPath)!;
        var info = App.Services.Settings.Current.Folders
            .FirstOrDefault(f => string.Equals(f.Path, dirPath, StringComparison.OrdinalIgnoreCase));

        var item = new FolderTreeItem
        {
            Id         = info?.Id ?? Guid.NewGuid().ToString("N"),
            Name       = name,
            Path       = dirPath,
            Depth      = depth,
            ColorBrush = new SolidColorBrush(FolderColors.Parse(info?.Color)),
        };
        item.IsOpen = info?.Collapsed != true;
        var node = new TreeViewNode { Content = item, IsExpanded = item.IsOpen };

        foreach (var sub in Directory.GetDirectories(dirPath)
                                     .Where(d => !IsSystemFolder(d))
                                     .OrderBy(d => Path.GetFileName(d), StringComparer.OrdinalIgnoreCase))
        {
            node.Children.Add(BuildFolderNode(sub, depth + 1));
        }
        item.HasSubfolders = node.Children.Count > 0;
        ShowArrows(node.Children);
        return node;
    }

    // Folders side by side all have an arrow or none does, so their icons stay in one column.
    private static void ShowArrows(IList<TreeViewNode> siblings)
    {
        bool any = siblings.Any(n => n.Children.Count > 0);
        foreach (var n in siblings)
            if (n.Content is FolderTreeItem item) item.HasArrow = any;
    }

    private void SetAllFoldersOpen(bool open)
    {
        foreach (var f in App.Services.Settings.Current.Folders)
            if (Subfolders(f.Path).Count > 0) f.Collapsed = !open;
        App.Services.Settings.Save();
        LoadFolderTree();
    }

    // A folder stays open or closed the way it was left, also after a restart.
    private static void KeepFolderOpen(TreeViewNode node, bool open)
    {
        if (node.Content is not FolderTreeItem item) return;
        item.IsOpen = open;
        var info = App.Services.Settings.Current.Folders.FirstOrDefault(f =>
            string.Equals(f.Path, item.Path, StringComparison.OrdinalIgnoreCase));
        if (info is null || info.Collapsed == !open) return;
        info.Collapsed = !open;
        App.Services.Settings.Save();
    }

    private void FolderToggle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: TreeViewNode node }) return;
        if (node.Children.Count > 0) node.IsExpanded = !node.IsExpanded;
        else if (node.Content is FolderTreeItem item) SelectFolder(item.Path);   // nothing to unfold: view it
    }

    // The whole name, when there isn't room for it in the row.
    private void FolderName_IsTextTrimmedChanged(TextBlock sender, IsTextTrimmedChangedEventArgs e) =>
        ToolTipService.SetToolTip(sender, sender.IsTextTrimmed ? sender.Text : null);

    // Adds any filesystem folders missing from the registry; removes stale entries.
    private static void SyncFolderRegistry(string parentDir, FolderInfo? parent)
    {
        var parentId = parent?.Id;
        var settings = App.Services.Settings.Current;
        foreach (var dir in Directory.GetDirectories(parentDir).Where(d => !IsSystemFolder(d)))
        {
            var existing = settings.Folders.FirstOrDefault(f =>
                string.Equals(f.Path, dir, StringComparison.OrdinalIgnoreCase));
            if (existing is null)
            {
                existing = new FolderInfo
                {
                    Name     = Path.GetFileName(dir)!,
                    Path     = dir,
                    ParentId = parentId,
                    Color    = FolderColors.ForNew(settings.Folders, parent)
                };
                settings.Folders.Add(existing);
            }
            // Folders saved before colors existed get one now.
            existing.Color ??= FolderColors.ForNew(settings.Folders, parent);
            SyncFolderRegistry(dir, existing);
        }
        // Prune entries whose directories no longer exist under this parent.
        settings.Folders.RemoveAll(f =>
            !Directory.Exists(f.Path) &&
            (parentId is null
                ? Path.GetDirectoryName(f.Path)?.Equals(parentDir, StringComparison.OrdinalIgnoreCase) == true
                : f.ParentId == parentId));
    }

    private void FolderTree_ItemInvoked(TreeView sender, TreeViewItemInvokedEventArgs e)
    {
        if (e.InvokedItem is TreeViewNode node && node.Content is FolderTreeItem item)
            SelectFolder(item.Path);
    }

    private void FolderTree_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        DependencyObject? d = e.OriginalSource as DependencyObject;
        while (d is not null && d is not TreeViewItem) d = VisualTreeHelper.GetParent(d);
        if (d is not TreeViewItem tvi) return;

        // The container's DataContext may be the TreeViewNode or its FolderTreeItem
        // content depending on TreeView mode — handle both.
        FolderTreeItem? item = tvi.DataContext switch
        {
            TreeViewNode { Content: FolderTreeItem fi } => fi,
            FolderTreeItem fi => fi,
            _ => null
        };
        if (item is null) return;

        BuildFolderMenu(item).ShowAt(tvi, new FlyoutShowOptions { Position = e.GetPosition(tvi) });
        e.Handled = true;
    }

    // Per-row "⋯" button — a discoverable alternative to right-clicking.
    private void FolderMoreBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe) return;
        var item = fe.DataContext switch
        {
            TreeViewNode { Content: FolderTreeItem fi } => fi,
            FolderTreeItem fi => fi,
            _ => null
        };
        if (item is null) return;
        BuildFolderMenu(item).ShowAt(fe);
    }

    private async void FolderAddBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: TreeViewNode { Content: FolderTreeItem item } })
            await CreateFolderAsync(item.Path);
    }

    private MenuFlyout BuildFolderMenu(FolderTreeItem item)
    {
        var flyout   = new MenuFlyout { ShouldConstrainToRootBounds = true };
        var newSub   = new MenuFlyoutItem { Text = "New subfolder" };
        newSub.Click += async (_, __) => await CreateFolderAsync(item.Path);
        var rename   = new MenuFlyoutItem { Text = "Rename" };
        rename.Click += async (_, __) => await RenameFolderAsync(item.Path);
        var archive  = new MenuFlyoutItem { Text = "Archive folder" };
        archive.Click += async (_, __) => await ArchiveFolderAsync(item.Path);
        var deleteFi = new MenuFlyoutItem { Text = "Delete folder" };
        deleteFi.Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 224, 58, 58));
        deleteFi.Click += async (_, __) => await DeleteFolderAsync(item.Path);
        var colorMenu = new MenuFlyoutSubItem { Text = "Color" };
        var current = App.Services.Settings.Current.Folders.FirstOrDefault(f =>
            string.Equals(f.Path, item.Path, StringComparison.OrdinalIgnoreCase));
        foreach (var (cname, hex) in FolderColors.Palette)
        {
            var ci = new MenuFlyoutItem
            {
                Text = string.Equals(current?.Color, hex, StringComparison.OrdinalIgnoreCase) ? $"{cname}  ✓" : cname,
                Icon = new FontIcon
                {
                    Glyph = "●",
                    FontFamily = new FontFamily("Segoe UI"),
                    Foreground = new SolidColorBrush(FolderColors.Parse(hex))
                }
            };
            ci.Click += (_, __) => SetFolderColor(item.Path, hex);
            colorMenu.Items.Add(ci);
        }
        var inside = Subfolders(item.Path);
        if (current?.Color is { } own && inside.Any(f => !string.Equals(f.Color, own, StringComparison.OrdinalIgnoreCase)))
        {
            var same = new MenuFlyoutItem { Text = "Same for its subfolders" };
            same.Click += (_, __) =>
            {
                foreach (var f in Subfolders(item.Path)) f.Color = own;
                App.Services.Settings.Save();
                LoadFolderTree();
                Refresh();
            };
            colorMenu.Items.Add(new MenuFlyoutSeparator());
            colorMenu.Items.Add(same);
        }
        flyout.Items.Add(newSub);
        flyout.Items.Add(new MenuFlyoutSeparator());
        flyout.Items.Add(rename);
        flyout.Items.Add(colorMenu);
        flyout.Items.Add(archive);
        flyout.Items.Add(new MenuFlyoutSeparator());
        flyout.Items.Add(deleteFi);
        return flyout;
    }

    private static List<FolderInfo> Subfolders(string folderPath) =>
        App.Services.Settings.Current.Folders
            .Where(f => f.Path.StartsWith(folderPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)).ToList();

    private void SetFolderColor(string folderPath, string hex)
    {
        var settings = App.Services.Settings.Current;
        var info = settings.Folders.FirstOrDefault(f =>
            string.Equals(f.Path, folderPath, StringComparison.OrdinalIgnoreCase));
        if (info is null) return;
        info.Color = hex;
        App.Services.Settings.Save();
        LoadFolderTree();
        Refresh();
    }

    // The + and ⋯ buttons of a folder show while its row is hovered.
    private void FolderRow_PointerEntered(object sender, PointerRoutedEventArgs e) => SetFolderRowHover(sender, true);
    private void FolderRow_PointerExited(object sender, PointerRoutedEventArgs e)  => SetFolderRowHover(sender, false);

    private static void SetFolderRowHover(object sender, bool hover)
    {
        if (sender is not Grid g || g.FindName("RowActions") is not StackPanel actions) return;
        actions.Opacity = hover ? 1 : 0;
        actions.IsHitTestVisible = hover;
        if (g.FindName("RowName") is TextBlock name) Grid.SetColumnSpan(name, hover ? 1 : 2);
    }

    // ── Drag-drop from notes grid onto folder tree ────────────────────────────

    private void RecentList_DragItemsStarting(object sender, DragItemsStartingEventArgs e)
    {
        var paths = e.Items.OfType<RecentItem>().Select(r => r.Path);
        e.Data.SetText(string.Join("\n", paths));
        e.Data.RequestedOperation = DataPackageOperation.Move;
    }

    private void FolderTree_DragOver(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.Text))
        {
            e.AcceptedOperation = DataPackageOperation.None;
            return;
        }
        var item = HitTestFolderTree(e.GetPosition(FolderTree));
        if (item is not null)
        {
            _dragTargetPath = item.Path;
            e.AcceptedOperation = DataPackageOperation.Move;
            e.DragUIOverride.Caption          = $"Move to \"{item.Name}\"";
            e.DragUIOverride.IsCaptionVisible  = true;
            e.DragUIOverride.IsContentVisible  = false;
        }
        else
        {
            _dragTargetPath     = null;
            e.AcceptedOperation = DataPackageOperation.None;
        }
        e.Handled = true;
    }

    private async void FolderTree_Drop(object sender, DragEventArgs e)
    {
        var targetPath = _dragTargetPath;
        _dragTargetPath = null;
        if (targetPath is not null) await MoveDroppedNotesAsync(e, targetPath);
    }

    // ── The folders inside the open one, in the main view ─────────────────────

    // Returns how many are shown. The search box narrows them by name.
    private int ShowSubfolders()
    {
        var open = _activeSection == NavSection.Folders ? _selectedFolderPath : null;
        var q = SearchBox.Text.Trim();
        var infos = App.Services.Settings.Current.Folders;
        var items = new List<FolderTreeItem>();
        if (open is not null && Directory.Exists(open))
            foreach (var dir in Directory.GetDirectories(open)
                                         .Where(d => !IsSystemFolder(d))
                                         .Where(d => Path.GetFileName(d).Contains(q, StringComparison.CurrentCultureIgnoreCase))
                                         .OrderBy(d => Path.GetFileName(d), StringComparer.OrdinalIgnoreCase))
            {
                var info = infos.FirstOrDefault(f => string.Equals(f.Path, dir, StringComparison.OrdinalIgnoreCase));
                items.Add(new FolderTreeItem
                {
                    Name = Path.GetFileName(dir), Path = dir,
                    ColorBrush = new SolidColorBrush(FolderColors.Parse(info?.Color)),
                });
            }
        SubfolderList.ItemsSource = items;
        SubfolderList.Visibility = items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        return items.Count;
    }

    private static FolderTreeItem? SubfolderOf(object sender) => (sender as FrameworkElement)?.DataContext as FolderTreeItem;

    private void Subfolder_Click(object sender, RoutedEventArgs e)
    {
        if (SubfolderOf(sender) is not { } item) return;
        SelectFolder(item.Path);
        ShowSelectedFolder(reveal: true);
    }

    private void Subfolder_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (SubfolderOf(sender) is not { } item) return;
        BuildFolderMenu(item).ShowAt((FrameworkElement)sender, new FlyoutShowOptions { Position = e.GetPosition((UIElement)sender) });
        e.Handled = true;
    }

    private void Subfolder_DragOver(object sender, DragEventArgs e)
    {
        bool fits = SubfolderOf(sender) is not null && e.DataView.Contains(StandardDataFormats.Text);
        e.AcceptedOperation = fits ? DataPackageOperation.Move : DataPackageOperation.None;
        if (fits)
        {
            e.DragUIOverride.Caption          = $"Move to \"{SubfolderOf(sender)!.Name}\"";
            e.DragUIOverride.IsCaptionVisible = true;
            e.DragUIOverride.IsContentVisible = false;
        }
        e.Handled = true;
    }

    private async void Subfolder_Drop(object sender, DragEventArgs e)
    {
        if (SubfolderOf(sender) is { } item) await MoveDroppedNotesAsync(e, item.Path);
    }

    private async Task MoveDroppedNotesAsync(DragEventArgs e, string targetPath)
    {
        if (!e.DataView.Contains(StandardDataFormats.Text)) return;

        var text  = await e.DataView.GetTextAsync();
        var paths = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var recent = App.Services.Settings.Current.RecentDocuments;
        var errors = new List<string>();
        foreach (var src in paths)
        {
            if (string.Equals(Path.GetDirectoryName(src), targetPath, StringComparison.OrdinalIgnoreCase))
                continue;   // already in target
            try
            {
                var dest = Path.Combine(targetPath, Path.GetFileName(src));
                if (File.Exists(dest) && !string.Equals(src, dest, StringComparison.OrdinalIgnoreCase))
                    dest = Path.Combine(targetPath,
                        Path.GetFileNameWithoutExtension(src) +
                        $"_{DateTime.Now:yyyyMMddHHmmss}" +
                        Path.GetExtension(src));
                File.Move(src, dest);
                Services.NoteTags.MovePath(src, dest);
                recent.Remove(src);
                if (!recent.Contains(dest)) recent.Insert(0, dest);
            }
            catch (Exception ex) { errors.Add($"{Path.GetFileName(src)}: {ex.Message}"); }
        }
        App.Services.Settings.Save();
        Refresh();
        if (errors.Count > 0)
            await ShowDialogAsync("Some files couldn't be moved", string.Join("\n", errors));
    }

    // Returns the FolderTreeItem under the given TreeView-local point, or null.
    private FolderTreeItem? HitTestFolderTree(Point localPoint)
    {
        try
        {
            var windowPoint = FolderTree.TransformToVisual(null).TransformPoint(localPoint);
            var elements    = VisualTreeHelper.FindElementsInHostCoordinates(windowPoint, FolderTree);
            foreach (var el in elements)
            {
                DependencyObject? d = el as DependencyObject;
                while (d is not null && d != FolderTree)
                {
                    if (d is TreeViewItem tvi &&
                        tvi.DataContext is TreeViewNode node &&
                        node.Content is FolderTreeItem item)
                        return item;
                    d = VisualTreeHelper.GetParent(d);
                }
            }
        }
        catch { }
        return null;
    }

    // ── Folder CRUD ───────────────────────────────────────────────────────────

    private async Task CreateFolderAsync(string? parentPath = null)
    {
        var box = new TextBox { PlaceholderText = "Folder name", Width = 260 };
        // Inside a folder from its own + or menu; the + of the header makes a top-level one.
        var inside = parentPath;
        var dlg = new ContentDialog
        {
            Title = inside is null ? "New folder" : $"New folder in “{Path.GetFileName(inside)}”", Content = box,
            PrimaryButtonText = "Create", CloseButtonText = "Cancel",
            XamlRoot = this.XamlRoot
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        var name = box.Text?.Trim();
        if (string.IsNullOrEmpty(name)) return;

        var parent = inside ?? App.Services.Settings.Current.DocumentsFolder;

        var safeName = string.Join("_", name.Split(Path.GetInvalidFileNameChars()));
        var dirPath  = Path.Combine(parent, safeName);
        try
        {
            Directory.CreateDirectory(dirPath);

            var parentInfo = App.Services.Settings.Current.Folders
                .FirstOrDefault(f => string.Equals(f.Path, parent, StringComparison.OrdinalIgnoreCase));
            App.Services.Settings.Current.Folders.Add(new FolderInfo
            {
                Name     = name,
                Path     = dirPath,
                ParentId = parentInfo?.Id,
                Color    = FolderColors.ForNew(App.Services.Settings.Current.Folders, parentInfo)
            });
            if (parentInfo is not null) parentInfo.Collapsed = false;   // so the new one shows
            App.Services.Settings.Save();

            LoadFolderTree();
            Refresh();   // it may belong in the main view too
        }
        catch (Exception ex) { await ShowDialogAsync("Could not create folder", ex.Message); }
    }

    private async Task RenameFolderAsync(string folderPath)
    {
        var box = new TextBox { Text = Path.GetFileName(folderPath), Width = 260 };
        var dlg = new ContentDialog
        {
            Title = "Rename folder", Content = box,
            PrimaryButtonText = "Rename", CloseButtonText = "Cancel",
            XamlRoot = this.XamlRoot
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        var newName = box.Text?.Trim();
        if (string.IsNullOrEmpty(newName) || newName == Path.GetFileName(folderPath)) return;

        var newPath = Path.Combine(Path.GetDirectoryName(folderPath)!,
                                   string.Join("_", newName.Split(Path.GetInvalidFileNameChars())));
        try
        {
            Directory.Move(folderPath, newPath);
            Services.NoteTags.MoveFolder(folderPath, newPath);

            // Update FolderInfo registry
            var info = App.Services.Settings.Current.Folders
                .FirstOrDefault(f => string.Equals(f.Path, folderPath, StringComparison.OrdinalIgnoreCase));
            if (info is not null) { info.Name = newName; info.Path = newPath; }

            // Also patch RecentDocuments paths (they store full file paths)
            var recent = App.Services.Settings.Current.RecentDocuments;
            var prefix = folderPath + Path.DirectorySeparatorChar;
            for (int i = 0; i < recent.Count; i++)
                if (recent[i].StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    recent[i] = Path.Combine(newPath, recent[i][prefix.Length..]);

            App.Services.Settings.Save();

            if (string.Equals(_selectedFolderPath, folderPath, StringComparison.OrdinalIgnoreCase))
            {
                _selectedFolderPath = newPath;
                SectionTitle.Text   = newName;
            }
            LoadFolderTree();
            Refresh();
        }
        catch (Exception ex) { await ShowDialogAsync("Could not rename folder", ex.Message); }
    }

    private async Task DeleteFolderAsync(string folderPath)
    {
        var name     = Path.GetFileName(folderPath);
        bool hasNotes = Directory.Exists(folderPath) &&
                        GetAllNotePaths(folderPath).Any();

        var msg = hasNotes
            ? $"\"{name}\" contains notes. Move the folder and all its notes to Trash?"
            : $"Move the folder \"{name}\" to Trash?";

        var dlg = new ContentDialog
        {
            Title = "Delete folder", Content = msg,
            PrimaryButtonText = "Move to Trash", CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = this.XamlRoot
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        try
        {
            // Move each note in the folder to trash first, then delete the empty directory.
            Directory.CreateDirectory(TrashFolder);
            var recent = App.Services.Settings.Current.RecentDocuments;
            foreach (var notePath in GetAllNotePaths(folderPath).ToList())
            {
                var dest = UniqueTrashPath(notePath);
                File.Move(notePath, dest);
                Services.NoteTags.MovePath(notePath, dest);
                recent.Remove(notePath);
            }

            // Remove the folder from disk. The tree is rebuilt by scanning the filesystem, so
            // the directory MUST actually leave the documents root or it reappears on refresh.
            RemoveFolderTree(folderPath);

            // Clean up registry
            App.Services.Settings.Current.Folders.RemoveAll(f =>
                f.Path.StartsWith(folderPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(f.Path, folderPath, StringComparison.OrdinalIgnoreCase));

            App.Services.Settings.Save();

            if (string.Equals(_selectedFolderPath, folderPath, StringComparison.OrdinalIgnoreCase) ||
                _selectedFolderPath?.StartsWith(folderPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) == true)
            {
                _selectedFolderPath = null;
                SectionTitle.Text   = "Folders";
            }
            LoadFolderTree();
            Refresh();
        }
        catch (Exception ex) { await ShowDialogAsync("Could not delete folder", ex.Message); }
    }

    /// <summary>
    /// Removes a folder directory from the documents root. Because the folder tree is rebuilt
    /// by scanning the filesystem, the directory must genuinely leave the root. Tries a normal
    /// recursive delete (first clearing the read-only attributes that OneDrive-synced files
    /// often carry, which otherwise make Directory.Delete throw); if that still fails, moves the
    /// directory into the hidden "_trash" folder (excluded from the tree) as a guaranteed fallback.
    /// </summary>
    private void RemoveFolderTree(string folderPath)
    {
        if (!Directory.Exists(folderPath)) return;
        try
        {
            foreach (var f in Directory.EnumerateFiles(folderPath, "*", SearchOption.AllDirectories))
            {
                try { File.SetAttributes(f, FileAttributes.Normal); } catch { }
            }
            Directory.Delete(folderPath, recursive: true);
        }
        catch
        {
            try
            {
                Directory.CreateDirectory(TrashFolder);
                var dest = Path.Combine(TrashFolder, "_folder_" + Path.GetFileName(folderPath));
                if (Directory.Exists(dest)) dest += "_" + DateTime.Now.ToString("yyyyMMddHHmmss");
                Directory.Move(folderPath, dest);
            }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Folder cleanup failed: {ex.Message}"); }
        }
    }

    // ── Move to folder ────────────────────────────────────────────────────────

    // `notes`: what to move; the ticked notes when left out. The same goes for
    // the other actions the right-click menu shares with the select bar.
    private async Task MoveToFolderAsync(List<RecentItem>? notes = null)
    {
        var picked = notes ?? SelectedNotes();
        if (picked.Count == 0) return;

        var noun = picked.Count == 1 ? "note" : "notes";
        var current = picked.Select(p => Path.GetDirectoryName(p.Path)).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1
            ? Path.GetDirectoryName(picked[0].Path) : null;
        var targetFolder = await FolderPickerDialog.PickAsync(this.XamlRoot,
            $"Move {picked.Count} {noun} to folder", current, includeRoot: true);
        if (targetFolder is null) return;

        var errors = new List<string>();
        var recent = App.Services.Settings.Current.RecentDocuments;
        foreach (var item in picked)
        {
            try
            {
                if (string.Equals(Path.GetDirectoryName(item.Path), targetFolder.TrimEnd(Path.DirectorySeparatorChar),
                                  StringComparison.OrdinalIgnoreCase)) continue;   // already there
                var dest = FolderPickerDialog.FreePathIn(targetFolder, Path.GetFileName(item.Path));
                File.Move(item.Path, dest);
                Services.NoteTags.MovePath(item.Path, dest);
                recent.Remove(item.Path);
                if (!recent.Contains(dest)) recent.Insert(0, dest);
                if (App.Services.Settings.Current.LastPageByDocument.Remove(item.Path, out var lastPage))
                    App.Services.Settings.Current.LastPageByDocument[dest] = lastPage;
            }
            catch (Exception ex) { errors.Add($"{item.Title}: {ex.Message}"); }
        }
        App.Services.Settings.Save();
        SetSelectMode(false);
        Refresh();

        if (errors.Count > 0)
            await ShowDialogAsync("Some files couldn't be moved", string.Join("\n", errors));
    }
}
