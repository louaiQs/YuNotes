using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using YuNotes.Services.Import;

namespace YuNotes.Views;

/// <summary>
/// Imports a GoodNotes (.goodnotes) or Notability (.note) file as a new YuNotes note in
/// <c>folder</c>. The original is left untouched. Shows a progress dialog while it reads,
/// then anything the user should know about what came through (or why nothing could).
/// Used by Home's Import button and by opening such a file from File Explorer.
/// </summary>
internal static class ForeignImport
{
    /// <summary>Returns the new note's path, or null if it couldn't be imported.</summary>
    public static async Task<string?> ImportAsync(string path, string folder, XamlRoot root)
    {
        var app = ForeignNotes.AppName(path);
        var progress = new ContentDialog
        {
            Title = $"Importing from {app}",
            Content = new StackPanel
            {
                Spacing = 12,
                Children =
                {
                    new TextBlock { Text = Path.GetFileName(path), TextWrapping = TextWrapping.Wrap },
                    new ProgressBar { IsIndeterminate = true }
                }
            },
            XamlRoot = root
        };
        _ = progress.ShowAsync();

        string? made = null;
        string? notice = null;
        string? error = null;
        try
        {
            (made, notice) = await Task.Run(() =>
            {
                var result = ForeignNotes.Read(path);
                Directory.CreateDirectory(folder);
                var dest = FolderPickerDialog.FreePathIn(folder, SafeName(result.Document.Info.Title) + ".pdf");
                App.Services.Documents.CreatePdfFrom(result.Document, dest, App.Services.PdfContainer);
                return (dest, result.Notice);
            });
        }
        catch (ForeignImportException ex) { error = ex.Message; }
        catch (Exception ex)
        {
            App.LogError(ex, $"Import {app}");
            error = $"“{Path.GetFileName(path)}” couldn't be imported: {ex.Message}";
        }
        finally { progress.Hide(); }

        if (error is not null || notice is not null)
        {
            var dlg = new ContentDialog
            {
                Title = error is not null ? $"Couldn't import from {app}" : $"Imported from {app}",
                Content = new TextBlock { Text = error ?? notice, TextWrapping = TextWrapping.Wrap },
                CloseButtonText = "OK",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = root
            };
            await dlg.ShowAsync();
        }
        return made;
    }

    private static string SafeName(string title)
    {
        var safe = string.Join("_", title.Split(Path.GetInvalidFileNameChars())).Trim().TrimEnd('.');
        return safe.Length == 0 ? "Imported note" : safe;
    }
}
