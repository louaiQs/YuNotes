using System;
using System.IO;
using Xunit;
using YuNotes.Services;

namespace YuNotes.Tests;

public sealed class HandwritingCrashGuardTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "yunotes-guard-tests-" + Guid.NewGuid().ToString("N"));

    public HandwritingCrashGuardTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, recursive: true); } catch { } }

    // A new guard on the same folder stands for the next start of YuNotes.
    private HandwritingCrashGuard Start(out string? interrupted)
    {
        var g = new HandwritingCrashGuard(_dir);
        interrupted = g.Load();
        return g;
    }

    [Fact]
    public void SkipsANoteOnlyAfterTwoInterruptedReads()
    {
        Start(out _).Begin(@"C:\a.pdf");
        var second = Start(out var interrupted);
        Assert.Equal(@"C:\a.pdf", interrupted);
        Assert.False(second.ShouldSkip(@"C:\a.pdf"));

        second.Begin(@"C:\a.pdf");
        var third = Start(out _);
        Assert.True(third.ShouldSkip(@"C:\A.pdf"));
        Assert.False(third.ShouldSkip(@"C:\b.pdf"));
        Assert.True(Start(out interrupted).ShouldSkip(@"C:\a.pdf"));
        Assert.Null(interrupted);
    }

    [Fact]
    public void AFinishedReadForgetsTheEarlierFailure()
    {
        Start(out _).Begin(@"C:\a.pdf");
        var second = Start(out _);
        second.Begin(@"C:\a.pdf");
        second.End(@"C:\a.pdf");
        Start(out _).Begin(@"C:\a.pdf");
        Assert.False(Start(out _).ShouldSkip(@"C:\a.pdf"));
    }

    [Fact]
    public void NotesSkippedByEarlierVersionsGetAnotherTry()
    {
        File.WriteAllText(Path.Combine(_dir, "skip-handwriting.txt"), "C:\\a.pdf\r\nC:\\b.pdf\r\n");
        var g = Start(out _);
        Assert.False(g.ShouldSkip(@"C:\a.pdf"));
        Assert.False(g.ShouldSkip(@"C:\b.pdf"));
    }
}
