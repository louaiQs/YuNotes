using System;
using System.IO;
using System.Linq;
using Xunit;
using YuNotes.Models;
using YuNotes.Services;

namespace YuNotes.Tests;

public sealed class LibraryInteractionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "yunotes-library-" + Guid.NewGuid().ToString("N"));

    public LibraryInteractionTests() => Directory.CreateDirectory(_root);
    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Note(string name, string content = "note")
    {
        string path = Path.Combine(_root, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public void SearchCombinesTitleAndPageHits_WithinFolderOnly()
    {
        string[] paths = { @"Math\Integrals.pdf", @"Math\Calculus\Review.pdf", @"Math 2\Integrals.pdf", @"Systems\Memory.pdf" };
        static NoteSearchHit Hit(string file, int page) =>
            new(file, "Sample", new PageMatch(page, new(), "area", TextSource.Pdf));
        var hits = new[] { Hit(paths[2], 0), Hit(paths[1], 5), Hit(paths[1], 6), Hit(paths[0].ToUpperInvariant(), 2) };
        var scope = paths.Where(p => LibrarySearch.InFolder(p, @"math\"));
        var rows = LibrarySearch.Merge(scope, p => p, p => p.Contains("Integral"), hits).ToList();
        Assert.Equal(new[] { paths[0], paths[1] }, rows.Select(r => r.Note));
        Assert.Equal(2, rows[0].Page!.PageIndex);
        Assert.Equal(5, rows[1].Page!.PageIndex);
    }

    [Fact]
    public void SearchKeepsTitleOnlyResultsAndEliminatesDuplicates()
    {
        string[] paths = { "A.pdf", "B.pdf", "a.PDF" };
        var result = LibrarySearch.Merge(paths, p => p, p => p.StartsWith("A", StringComparison.OrdinalIgnoreCase),
                                         Array.Empty<NoteSearchHit>());
        var row = Assert.Single(result);
        Assert.Equal("A.pdf", row.Note);
        Assert.Null(row.Page);
    }

    [Theory]
    [InlineData("_trash")]
    [InlineData("_archive")]
    public void RestoreRecreatesEachParentAndPreservesNames(string storage)
    {
        string original = Note(@"Math\Calculus\Review.pdf", "math");
        string second = Note(@"Systems\Review.pdf", "systems");
        string store = Path.Combine(_root, storage);
        string Store(string path) => NoteTransfer.Move(path, NoteTransfer.Mirrored(path, _root, store)).To;
        string Restore(string path) => NoteTransfer.Move(path, NoteTransfer.Mirrored(path, store, _root)).To;
        string a = Store(original), b = Store(second);
        Directory.Delete(Path.GetDirectoryName(original)!);
        Assert.Equal(original, Restore(a));
        Assert.Equal(second, Restore(b));
        Assert.Equal("math", File.ReadAllText(original));
        Assert.Equal("systems", File.ReadAllText(second));
    }

    [Fact]
    public void LegacyFlatTrashAndExternalFilesUseSafeRoot()
    {
        var store = Path.Combine(_root, "_trash");
        Assert.Equal(Path.Combine(_root, "Old.pdf"), NoteTransfer.Mirrored(Path.Combine(store, "Old.pdf"), store, _root));
        Assert.Equal(Path.Combine(store, "Old.pdf"), NoteTransfer.Mirrored(Path.Combine(_root, "..", "Old.pdf"), _root, store));
    }

    [Fact]
    public void ConflictAndUndoDoNotOverwriteExistingFiles()
    {
        string source = Note("Lecture.pdf", "moved");
        string target = Note(@"Math\Lecture.pdf", "existing");
        var operation = NoteTransfer.Move(source, target);
        Assert.Equal("Lecture (2).pdf", Path.GetFileName(operation.To));
        Note("Lecture.pdf", "new");
        Assert.ThrowsAny<IOException>(() => operation.Undo());
        Assert.Equal("new", File.ReadAllText(source));
        Assert.Equal("moved", File.ReadAllText(operation.To));
        Assert.Equal("existing", File.ReadAllText(target));
    }

    [Fact]
    public void UndoRefusesToMoveAChangedNote()
    {
        var op = NoteTransfer.Move(Note("A.pdf"), Path.Combine(_root, "Physics", "A.pdf"));
        File.AppendAllText(op.To, " more content");
        Assert.Throws<IOException>(() => op.Undo());
        Assert.True(File.Exists(op.To));
    }

    [Fact]
    public void UndoReturnsTheOriginalPath()
    {
        string a = Note(@"Math\A.pdf");
        var op = NoteTransfer.Move(a, Path.Combine(_root, "_trash", "Math", "A.pdf"));
        op.Undo();
        Assert.True(File.Exists(a));
        Assert.False(File.Exists(op.To));
    }

    [Theory]
    [InlineData(".pdf")]
    [InlineData(".yunote")]
    public void RenameKeepsNoteDataAndUpdatesStoredTitle(string extension)
    {
        var documents = new DocumentService();
        string path = Path.Combine(_root, "Old" + extension);
        if (extension == ".pdf")
            documents.CreatePdf(path, "Old", new PdfContainerService(), TemplateKind.Grid);
        else documents.Create(path, "Old");
        string id = documents.ReadInfo(path).Id;
        string taken = Note("Lecture" + extension, "unrelated");
        string renamed = DocumentService.RenameStoredNote(path, "Lecture");
        Assert.Equal("Lecture (2)" + extension, Path.GetFileName(renamed));
        Assert.Equal("unrelated", File.ReadAllText(taken));
        Assert.False(File.Exists(path));
        Assert.Equal("Lecture", documents.ReadInfo(renamed).Title);
        Assert.Equal(id, documents.ReadInfo(renamed).Id);
    }

    [Theory]
    [InlineData("_trash")]
    [InlineData("_archive")]
    public void StoringAParentAfterAChildKeepsTheOriginalFolderName(string name)
    {
        string store = Path.Combine(_root, name);
        string first = Note(@"Course\Week 1\A.pdf");
        string second = Note(@"Course\Week 1\B.pdf");
        var saved = NoteTransfer.Move(first, NoteTransfer.StorePath(first, _root, store));
        string parent = Path.Combine(_root, "Course");
        string destination = NoteTransfer.StorePath(parent, _root, store);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        Directory.Move(parent, destination);
        string storedSecond = Path.Combine(destination, @"Week 1\B.pdf");
        Assert.True(File.Exists(storedSecond));
        Assert.True(File.Exists(saved.To));
        var version = NoteTransfer.OriginalRoot(storedSecond, store);
        Assert.Contains(version, NoteTransfer.StorageRoots(store));
        Assert.Equal(second, NoteTransfer.Mirrored(storedSecond, version, _root));
        Assert.Equal(first, NoteTransfer.Mirrored(saved.To, NoteTransfer.OriginalRoot(saved.To, store), _root));
    }

    [Fact]
    public void PlainPdfRenameDoesNotRewriteTheDocument()
    {
        var path = Note("Lecture.pdf", "original pdf bytes");
        string renamed = DocumentService.RenameStoredNote(path, "Renamed");
        Assert.Equal("original pdf bytes", File.ReadAllText(renamed));
    }

    [Fact]
    public void RenameSupportsSemicolonsInNoteNames()
    {
        var documents = new DocumentService();
        var path = Path.Combine(_root, "Old.yunote");
        documents.Create(path, "Old");
        string renamed = DocumentService.RenameStoredNote(path, "Exam; review");
        Assert.Equal("Exam; review", documents.ReadInfo(renamed).Title);
    }

    [Fact]
    public void TabCandidatesCoverTheWholeLibraryAndExcludeOpenAndStoredNotes()
    {
        var paths = Enumerable.Range(0, 30).Select(i => Note($@"Course\Week {i}.pdf")).ToArray();
        Note(@"_trash\Old.pdf");
        Note(@"_archive\Class\Test.pdf");
        Note(@"Course\Notes.txt");
        var other = Note("Other.yunote");
        var candidates = LibrarySearch.TabCandidates(_root, new[] { other, paths[3], other }, p => p == paths[1], int.MaxValue);
        Assert.Equal(30, candidates.Count);
        Assert.Equal(other, candidates[0]);
        Assert.Equal(paths[3], candidates[1]);
        Assert.DoesNotContain(paths[1], candidates);
        Assert.Contains(paths[29], candidates);
    }

    [Fact]
    public void FailedRenamePreservesSource()
    {
        string file = Note("Bad.yunote", "damaged data");
        Assert.ThrowsAny<Exception>(() => DocumentService.RenameStoredNote(file, "Renamed"));
        Assert.Equal("damaged data", File.ReadAllText(file));
        Assert.False(File.Exists(Path.Combine(_root, "Renamed.yunote")));
    }
}
