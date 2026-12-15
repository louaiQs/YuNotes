using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using YuNotes.Controls;
using YuNotes.Models;

namespace YuNotes.Views;

public sealed partial class HomePage
{
    private async Task NewNoteAsync()
    {
        if (await CreateNoteAsync(this, _selectedFolderPath) is { } note)
            MainWindow.Navigate<EditorPage>(this, note, new DrillInNavigationTransitionInfo());
    }

    // Both entry points use the same folder defaults, templates and filename rules.
    internal static async Task<Document?> CreateNoteAsync(Page owner, string? initialFolder,
        Func<Task<bool>>? beforeCreate = null)
    {
        var folder = initialFolder ?? LibraryRoot;
        FolderInfo? folderInfo = null;
        var accent = ThemeBrushes.Brush(owner.ActualTheme, "AppAccentBrush");
        var primary = ThemeBrushes.Brush(owner.ActualTheme, "AppTextPrimaryBrush");
        var secondary = ThemeBrushes.Brush(owner.ActualTheme, "AppTextSecondaryBrush");
        var icons = (FontFamily)Application.Current.Resources["MaterialIconsFamily"];
        var root = new StackPanel { Spacing = 12, MaxWidth = 450 };
        var dlg = new ContentDialog
        {
            Title = "New note", PrimaryButtonText = "Create note", CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary, XamlRoot = owner.XamlRoot,
            Content = new ScrollViewer { Content = root, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
        };
        var box = new TextBox { PlaceholderText = "Untitled", Height = 42, FontSize = 16,
                                Padding = new Thickness(12, 7, 8, 5), CornerRadius = new CornerRadius(9) };
        AutomationProperties.SetName(box, "Note name");
        dlg.Opened += (_, _) => box.Focus(FocusState.Programmatic);

        var destination = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, BorderThickness = new Thickness(0),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), Padding = new Thickness(2, 4, 28, 4) };
        AutomationProperties.SetName(destination, "Save in folder");
        var dirs = new List<(string Path, int Depth)> { (LibraryRoot, 0) };
        if (Directory.Exists(LibraryRoot)) FolderPickerDialog.CollectFoldersRecursive(LibraryRoot, 1, dirs);
        foreach (var (path, depth) in dirs)
        {
            string name = depth == 0 ? "Home" : Path.GetRelativePath(LibraryRoot, path).Replace("\\", "  ›  ");
            var label = new TextBlock { Text = name, FontSize = 13, Foreground = primary,
                TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
            var option = new ComboBoxItem { Content = label, Tag = path, HorizontalContentAlignment = HorizontalAlignment.Stretch };
            ToolTipService.SetToolTip(option, name);
            destination.Items.Add(option);
        }
        var location = new Grid { ColumnSpacing = 4 };
        location.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        location.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        location.Children.Add(new FontIcon { Glyph = "\uE2C7", FontFamily = icons, FontSize = 19, Foreground = accent });
        Grid.SetColumn(destination, 1);
        location.Children.Add(destination);
        root.Children.Add(location);
        root.Children.Add(box);

        TemplateKind selectedTemplate = TemplateKind.Blank;
        var sizePicker = new TemplateSizePicker(selectedTemplate, TemplateSizePicker.DefaultSpacing, compact: true);
        var customRow = new CustomTemplateRow(owner, () => dlg, compact: true);
        var makeDefault = new CheckBox();
        var heading = new Grid();
        heading.Children.Add(new TextBlock { Text = "Paper", FontSize = 15, VerticalAlignment = VerticalAlignment.Center,
                                             FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        var importContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        importContent.Children.Add(new FontIcon { Glyph = "\uE145", FontFamily = icons, FontSize = 17 });
        importContent.Children.Add(new TextBlock { Text = "Import template", FontSize = 13 });
        var import = new Button { Style = (Style)Application.Current.Resources["LibraryAction"], Content = importContent, Foreground = accent,
                                  HorizontalAlignment = HorizontalAlignment.Right };
        import.Click += (_, _) => customRow.Import();
        ToolTipService.SetToolTip(import, "Use an image or the first page of a PDF");
        heading.Children.Add(import);
        root.Children.Add(heading);

        var papers = new Grid { ColumnSpacing = 8 };
        var choices = new List<(TemplateKind Kind, Button Button, Border Page, Border Check)>();
        var renderedSpacing = new Dictionary<TemplateKind, double>();
        void UpdateCards()
        {
            foreach (var (kind, button, page, check) in choices)
            {
                bool active = customRow.Current == null && selectedTemplate == kind;
                button.BorderBrush = active ? accent : ThemeBrushes.Brush(owner.ActualTheme, "AppBorderBrush");
                button.Foreground = active ? accent : secondary;
                button.Background = ThemeBrushes.Brush(owner.ActualTheme, active ? "SidebarSelectedBrush" : "LibraryCardBrush");
                check.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
                AutomationProperties.SetItemStatus(button, active ? "Selected" : "");
                double spacing = active ? sizePicker.Spacing * 0.32 : 10;
                if (renderedSpacing.GetValueOrDefault(kind) == spacing) continue;
                renderedSpacing[kind] = spacing;
                page.Child = EditorPage.BuildTemplatePreview(kind, 62, 80, spacing);
            }
            sizePicker.View.Visibility = customRow.Current == null && selectedTemplate != TemplateKind.Blank
                ? Visibility.Visible : Visibility.Collapsed;
        }
        foreach (var kind in Enum.GetValues<TemplateKind>())
        {
            var page = new Border { Width = 62, Height = 80, CornerRadius = new CornerRadius(4) };
            var check = new Border
            {
                Width = 20, Height = 20, CornerRadius = new CornerRadius(10), Background = accent,
                BorderBrush = ThemeBrushes.Brush(owner.ActualTheme, "OnAccentBrush"), BorderThickness = new Thickness(1),
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(4),
                Child = new FontIcon { Glyph = "\uE5CA", FontSize = 15, FontFamily = icons,
                                       Foreground = ThemeBrushes.Brush(owner.ActualTheme, "OnAccentBrush") }
            };
            var stack = new StackPanel { Spacing = 6 };
            stack.Children.Add(new Viewbox { Height = 80, MaxWidth = 62, Child = new Grid { Children = { page, check } } });
            stack.Children.Add(new TextBlock { Text = kind.ToString(), FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center });
            var button = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(4, 8, 4, 8),
                Content = stack, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10),
            };
            AutomationProperties.SetName(button, $"{kind} paper");
            button.Click += (_, _) =>
            {
                customRow.ClearSelection();
                selectedTemplate = kind;
                sizePicker.SetKind(kind);
            };
            Grid.SetColumn(button, choices.Count);
            papers.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            papers.Children.Add(button);
            choices.Add((kind, button, page, check));
        }
        sizePicker.SpacingChanged += UpdateCards;
        customRow.Selected += _ => UpdateCards();
        root.Children.Add(papers);
        root.Children.Add(customRow.View);
        root.Children.Add(sizePicker.View);
        root.Children.Add(makeDefault);

        destination.SelectionChanged += (_, _) =>
        {
            if (destination.SelectedItem is not ComboBoxItem { Tag: string path }) return;
            folder = path;
            folderInfo = App.Services.Settings.Current.Folders.FirstOrDefault(f =>
                string.Equals(f.Path, folder, StringComparison.OrdinalIgnoreCase));
            var key = folderInfo?.DefaultTemplate;
            customRow.SelectTemplate(Services.TemplateLibrary.FromKey(key));
            selectedTemplate = Enum.TryParse<TemplateKind>(key, out var kind) && Enum.IsDefined(kind) ? kind : TemplateKind.Blank;
            sizePicker.SetKind(selectedTemplate, folderInfo?.DefaultTemplateSpacing ?? TemplateSizePicker.DefaultSpacing);
            makeDefault.Visibility = folderInfo == null ? Visibility.Collapsed : Visibility.Visible;
            makeDefault.Content = new TextBlock { Text = $"Use as default for {folderInfo?.Name}", TextWrapping = TextWrapping.Wrap };
            makeDefault.IsChecked = key != null;
        };
        destination.SelectedIndex = Math.Max(0, dirs.FindIndex(d => string.Equals(d.Path, folder, StringComparison.OrdinalIgnoreCase)));
        if (await customRow.ShowHostAsync(dlg) != ContentDialogResult.Primary) return null;
        if (beforeCreate is not null && !await beforeCreate()) return null;
        var title = string.IsNullOrWhiteSpace(box.Text) ? "Untitled" : box.Text.Trim();
        var custom = customRow.Current;

        if (folderInfo is not null)
        {
            if (makeDefault.IsChecked == true)
            {
                folderInfo.DefaultTemplate = custom is not null
                    ? Services.TemplateLibrary.KeyFor(custom)
                    : selectedTemplate.ToString();
                folderInfo.DefaultTemplateSpacing = custom is null ? sizePicker.Spacing : null;
            }
            else
            {
                folderInfo.DefaultTemplate = null;
                folderInfo.DefaultTemplateSpacing = null;
            }
            App.Services.Settings.Save();
        }

        Directory.CreateDirectory(folder);
        var newPath = UniquePath(folder, title, ".pdf");
        var doc  = App.Services.Documents.CreatePdf(newPath, title, App.Services.PdfContainer,
            custom is null ? selectedTemplate : TemplateKind.Blank, sizePicker.Spacing,
            custom is null ? null : page => Services.TemplateLibrary.ApplyTo(page, custom));
        if (custom is not null)
        {
            // The PDF pages other apps see get the paper on the first full save.
            doc.IsDirty = true;
            doc.MarkFlattenDirty(null);
        }
        TouchRecent(doc.Info.FilePath);
        return doc;
    }
}
