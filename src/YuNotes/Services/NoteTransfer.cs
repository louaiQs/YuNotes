using System;
using System.IO;

namespace YuNotes.Services;

// A move never replaces a note. Mirrored paths let Trash and Archive restore
// nested folders after a restart, including old flat entries at the root.
internal sealed record NoteTransfer(string From, string To, long Length, DateTime Written)
{
    internal static string Mirrored(string path, string sourceRoot, string destinationRoot)
    {
        var full = Path.GetFullPath(path);
        var root = Path.GetFullPath(sourceRoot);
        string relative = LibrarySearch.InFolder(full, root) ? Path.GetRelativePath(root, full) : Path.GetFileName(full);
        return Path.Combine(destinationRoot, relative);
    }

    // A folder can already exist in Trash because one of its notes was removed
    // earlier. Keep subsequent snapshots separate, without renaming the folder.
    private const string Versions = "_versions";

    internal static string StorePath(string path, string root, string store)
    {
        string proposed = Mirrored(path, root, store);
        if (!File.Exists(proposed) && !Directory.Exists(proposed)) return proposed;
        return Mirrored(path, root, Path.Combine(store, Versions, Guid.NewGuid().ToString("N")));
    }

    internal static string OriginalRoot(string path, string store)
    {
        string versions = Path.Combine(store, Versions);
        if (!LibrarySearch.InFolder(path, versions)) return store;
        string id = Path.GetRelativePath(versions, path).Split(Path.DirectorySeparatorChar)[0];
        return Guid.TryParseExact(id, "N", out _) ? Path.Combine(versions, id) : store;
    }

    internal static System.Collections.Generic.IEnumerable<string> StorageRoots(string store)
    {
        yield return store;
        string versions = Path.Combine(store, Versions);
        if (Directory.Exists(versions))
            foreach (var dir in Directory.EnumerateDirectories(versions))
                if (Guid.TryParseExact(Path.GetFileName(dir), "N", out _)) yield return dir;
    }

    internal static string FreePath(string path, string? except = null)
    {
        var stem = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        var result = path;
        for (int n = 2; Directory.Exists(result) || (File.Exists(result) &&
             !string.Equals(result, except, StringComparison.OrdinalIgnoreCase)); n++)
            result = Path.Combine(Path.GetDirectoryName(path)!, $"{stem} ({n}){ext}");
        return result;
    }

    internal static NoteTransfer Move(string path, string destination)
    {
        var file = new FileInfo(path);
        var op = new NoteTransfer(path, FreePath(destination), file.Length, file.LastWriteTimeUtc);
        Directory.CreateDirectory(Path.GetDirectoryName(op.To)!);
        File.Move(path, op.To);
        return op;
    }

    internal void Undo()
    {
        var file = new FileInfo(To);
        if (!file.Exists || file.Length != Length || file.LastWriteTimeUtc != Written)
            throw new IOException("The moved note has changed or is no longer available.");
        Directory.CreateDirectory(Path.GetDirectoryName(From)!);
        File.Move(To, From); // A new file at the old location must survive Undo.
    }
}
