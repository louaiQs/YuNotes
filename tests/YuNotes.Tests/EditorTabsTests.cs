using Xunit;
using YuNotes.Models;
using YuNotes.Views;

namespace YuNotes.Tests;

public sealed class EditorTabsTests
{
    [Fact]
    public void OpeningAnotherNoteFromHomeKeepsTheFirstTabAndItsDocument()
    {
        var tabs = new EditorTabs();
        var first = new Document { Info = { FilePath = @"Math\A.pdf", Title = "First note" } };
        tabs.Active = tabs.GetOrAdd(first.Info.FilePath, first);
        tabs.Active = tabs.GetOrAdd(@"Math\B.pdf");

        Assert.Equal(1, tabs.Active);
        Assert.Collection(tabs.List,
            a => Assert.Same(first, a.Doc),
            b => Assert.Equal(@"Math\B.pdf", b.Path));
    }

    [Fact]
    public void ReopeningAnEarlierNoteSelectsItWithoutDuplicatingOrReorderingTabs()
    {
        var tabs = new EditorTabs();
        tabs.Active = tabs.GetOrAdd(@"Math\A.pdf");
        var original = tabs.List[0];
        tabs.Active = tabs.GetOrAdd(@"Math\B.pdf");
        tabs.Active = tabs.GetOrAdd(@"math\a.PDF");

        Assert.Equal(0, tabs.Active);
        Assert.Same(original, tabs.List[tabs.Active]);
        Assert.Equal(2, tabs.List.Count);
        Assert.Equal(@"Math\B.pdf", tabs.List[1].Path);
    }
}
