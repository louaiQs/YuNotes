using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace YuNotes.Services;

internal static class LibrarySearch
{
    internal static bool InFolder(string path, string folder) =>
        path.StartsWith(Path.TrimEndingDirectorySeparator(folder) + Path.DirectorySeparatorChar,
                        StringComparison.OrdinalIgnoreCase);

    // Keep cloud-backed notes eligible. Skipping every reparse point also hides
    // regular OneDrive files. Skip symbolic links and internal folders instead.
    internal static List<string> TabCandidates(string root, IEnumerable<string> recent, Func<string, bool>? exclude, int max)
    {
        var all = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out var folder))
        {
            try
            {
                foreach (var dir in new DirectoryInfo(folder).EnumerateDirectories())
                    if (!dir.Name.StartsWith('_') && dir.LinkTarget == null) pending.Push(dir.FullName);
                foreach (var path in Directory.EnumerateFiles(folder))
                {
                    if (!path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) &&
                        !path.EndsWith(".yunote", StringComparison.OrdinalIgnoreCase)) continue;
                    if (exclude?.Invoke(path) != true) all.Add(path);
                }
            }
            catch (UnauthorizedAccessException) { }
            catch (IOException) { }
        }
        return recent.Where(all.Contains)
            .Concat(all.OrderBy(p => Path.GetFileNameWithoutExtension(p), StringComparer.CurrentCultureIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(max).ToList();
    }

    // Keep the best matching page per file, even when title and page text both match.
    // No page limit here. A long notebook must not crowd out other documents.
    internal static IEnumerable<(T Note, PageMatch? Page)> Merge<T>(IEnumerable<T> scope,
        Func<T, string> path, Func<T, bool> matches, IEnumerable<NoteSearchHit> hits)
    {
        var best = new Dictionary<string, PageMatch>(StringComparer.OrdinalIgnoreCase);
        foreach (var hit in hits) best.TryAdd(hit.Path, hit.Match);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var contentOnly = new List<(T, PageMatch)>();
        foreach (var note in scope)
        {
            var key = path(note);
            if (!seen.Add(key)) continue;
            best.TryGetValue(key, out var page);
            if (matches(note)) yield return (note, page);
            else if (page is not null) contentOnly.Add((note, page));
        }
        foreach (var pair in contentOnly) yield return pair;
    }
}
