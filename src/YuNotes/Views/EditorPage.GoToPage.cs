using System;
using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace YuNotes.Views;

// Go to page: click the page number in the title bar (or Ctrl+G), type a number
// and press Enter. The page counts in the page sorter and while presenting open
// the same popup.
public sealed partial class EditorPage
{
    private void InitGoToPage()
    {
        TopBarPageBtn.Click += (_, __) => ShowGoToPage(TopBarPageBtn);
        PageIndicatorBtn.Click += (_, __) => ShowGoToPage(PageIndicatorBtn);
        PresentPageBtn.Click += (_, __) => ShowGoToPage(PresentPageBtn);
        Canvas.PageInViewChanged += (index, count) =>
        {
            TopBarPageText.Text = $"{index + 1}";
            string total = $" of {count}";
            if (TopBarPageCount.Text == total) return;
            TopBarPageCount.Text = TopBarCountRoom.Text = total;
            TopBarPageRoom.Text = new string('0', count.ToString(CultureInfo.InvariantCulture).Length);
            FitTopBar();   // only a new page total can change the button's width
        };

        GoToPageBox.BeforeTextChanging += (_, e) =>
        {
            foreach (var ch in e.NewText)
                if (!char.IsAsciiDigit(ch)) { e.Cancel = true; break; }
        };
        // Preview, so the page's own Enter and Esc shortcuts (study, presenting,
        // clear selection) never see these keys.
        GoToPageBox.PreviewKeyDown += (_, e) =>
        {
            if (e.Key is not (VirtualKey.Enter or VirtualKey.Escape)) return;
            e.Handled = true;
            GoToPageFlyout.Hide();
            if (e.Key == VirtualKey.Enter
                && int.TryParse(GoToPageBox.Text, NumberStyles.None, CultureInfo.InvariantCulture, out int page))
                GoToPage(page);
        };
        GoToPageFlyout.Opened += (_, __) =>
        {
            GoToPageBox.Focus(FocusState.Programmatic);
            GoToPageBox.SelectAll();
        };

        var a = new KeyboardAccelerator { Key = VirtualKey.G, Modifiers = VirtualKeyModifiers.Control };
        a.Invoked += (_, e) =>
        {
            if (ScreenshotOverlay.Visibility == Visibility.Visible) return;
            ExitFocusMode();
            ShowGoToPage(_presenting ? PresentPageBtn : TopBarPageBtn);
            e.Handled = true;
        };
        KeyboardAccelerators.Add(a);
    }

    private void ShowGoToPage(FrameworkElement anchor)
    {
        int count = Canvas.PageCount;
        if (_doc is null || count == 0) return;
        GoToPageCount.Text = $"of {count}";
        GoToPageBox.Text = (Math.Max(0, Canvas.ActivePageIndex) + 1).ToString(CultureInfo.InvariantCulture);
        GoToPageFlyout.ShowAt(anchor);
    }

    // Page is 1-based; a number past the end goes to the last page.
    private void GoToPage(int page)
    {
        int count = Canvas.PageCount;
        if (count == 0) return;
        int index = Math.Clamp(page, 1, count) - 1;
        if (_presenting)
        {
            Canvas.ClearLaser();
            Canvas.FitPageToViewport(index);
            UpdatePresentPageLabel(index);
        }
        else Canvas.GoToPage(index);
    }
}
