using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using YuNotes.Models;

namespace YuNotes.Views;

/// <summary>
/// The "Move to folder" chooser: the notes folder ("YuNotes") and every folder in it,
/// indented by depth with each folder's color. Home's Move to and the editor's
/// Share menu both use it.
/// </summary>
internal static class FolderPickerDialog
{
    /// <summary>Folders whose names start with "_" (Trash, Archive…) are YuNotes' own.</summary>
    public static bool IsSystemFolder(string path)
        => Path.GetFileName(path)?.StartsWith("_") == true;

    public static void CollectFoldersRecursive(string parent, int depth, List<(string Path, int Depth)> result)
    {
        foreach (var dir in Directory.GetDirectories(parent)
                                     .Where(d => !IsSystemFolder(d))
                                     .OrderBy(d => Path.GetFileName(d), StringComparer.OrdinalIgnoreCase))
        {
            result.Add((dir, depth));
            CollectFoldersRecursive(dir, depth + 1, result);
        }
    }

    /// <summary>
    /// Shows the chooser and returns the folder picked, or null when cancelled.
    /// <paramref name="current"/> (the folder the note is in now) starts selected and
    /// is marked; <paramref name="includeRoot"/> offers the notes folder itself as a
    /// target, which takes a note back out of any folder.
    /// </summary>
    public static async Task<string?> PickAsync(XamlRoot root, string title, string? current, bool includeRoot)
    {
        var rootFolder = App.Services.Settings.Current.DocumentsFolder;
        var folders = new List<(string Path, int Depth)>();
        if (includeRoot) folders.Add((rootFolder, 0));
        if (Directory.Exists(rootFolder))
            CollectFoldersRecursive(rootFolder, includeRoot ? 1 : 0, folders);

        if (folders.Count == 0 || (includeRoot && folders.Count == 1))
        {
            var none = new ContentDialog
            {
                Title = "No folders",
                Content = new TextBlock
                {
                    TextWrapping = TextWrapping.Wrap,
                    Text = "Create a folder first using the Folders section on the home screen."
                },
                CloseButtonText = "OK",
                XamlRoot = root
            };
            await none.ShowAsync();
            return null;
        }

        var list = new ListView { SelectionMode = ListViewSelectionMode.Single, MaxHeight = 320 };
        var folderInfos = App.Services.Settings.Current.Folders;
        int selectIndex = 0;
        foreach (var (dir, depth) in folders)
        {
            bool isRoot = string.Equals(dir.TrimEnd(Path.DirectorySeparatorChar),
                                        rootFolder.TrimEnd(Path.DirectorySeparatorChar),
                                        StringComparison.OrdinalIgnoreCase);
            bool isCurrent = current is not null && string.Equals(
                dir.TrimEnd(Path.DirectorySeparatorChar),
                current.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);
            // Indent by depth with a real margin (a spaces-only TextBlock collapses to
            // nothing, which made every subfolder level look the same).
            var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8,
                                      Padding = new Thickness(0, 4, 0, 4),
                                      Margin  = new Thickness(depth * 22, 0, 0, 0) };
            var info = folderInfos.FirstOrDefault(f =>
                string.Equals(f.Path, dir, StringComparison.OrdinalIgnoreCase));
            sp.Children.Add(new FontIcon
            {
                Glyph = isRoot ? "" : "", FontSize = 15,
                FontFamily = (FontFamily)Application.Current.Resources["MaterialIconsFamily"],
                Foreground = isRoot
                    ? (Brush)Application.Current.Resources["AppTextSecondaryBrush"]
                    : new SolidColorBrush(FolderColors.Parse(info?.Color))
            });
            sp.Children.Add(new TextBlock { Text = isRoot ? "YuNotes (no folder)" : Path.GetFileName(dir),
                                            VerticalAlignment = VerticalAlignment.Center });
            if (isCurrent)
            {
                selectIndex = list.Items.Count;
                sp.Children.Add(new TextBlock
                {
                    Text = "current", FontSize = 12, VerticalAlignment = VerticalAlignment.Center,
                    Foreground = (Brush)Application.Current.Resources["AppTextSecondaryBrush"]
                });
            }
            list.Items.Add(new ListViewItem { Content = sp, Tag = dir });
        }
        list.SelectedIndex = selectIndex;

        var dlg = new ContentDialog
        {
            Title             = title,
            Content           = list,
            PrimaryButtonText = "Move",
            CloseButtonText   = "Cancel",
            DefaultButton     = ContentDialogButton.Primary,
            XamlRoot          = root
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return null;
        return (list.SelectedItem as ListViewItem)?.Tag as string;
    }

    /// <summary>A free path for <paramref name="fileName"/> in <paramref name="folder"/>: "Name (2).pdf" when taken.</summary>
    public static string FreePathIn(string folder, string fileName, string? except = null)
    {
        var dest = Path.Combine(folder, fileName);
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext  = Path.GetExtension(fileName);
        for (int n = 2; File.Exists(dest) && !string.Equals(dest, except, StringComparison.OrdinalIgnoreCase); n++)
            dest = Path.Combine(folder, $"{stem} ({n}){ext}");
        return dest;
    }
}
