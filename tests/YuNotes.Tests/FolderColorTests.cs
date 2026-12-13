using YuNotes.Models;
using Xunit;

namespace YuNotes.Tests;

public class FolderColorTests
{
    [Fact]
    public void A_subfolder_starts_in_the_color_of_its_folder()
    {
        var top = new FolderInfo { Name = "Maths", Color = FolderColors.Palette[0].Hex };
        Assert.Equal(top.Color, FolderColors.ForNew(new[] { top }, top));

        // Subfolders don't use up colors for the next top folder.
        var sub = new FolderInfo { Name = "Exams", ParentId = top.Id, Color = FolderColors.Palette[1].Hex };
        Assert.Equal(FolderColors.Palette[1].Hex, FolderColors.ForNew(new[] { top, sub }, null));
    }
}
