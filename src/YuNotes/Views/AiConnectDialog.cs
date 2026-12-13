using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using YuNotes.Controls;
using YuNotes.Services.Ai;

namespace YuNotes.Views;

/// <summary>
/// "Connect an AI": pick ChatGPT, Gemini or Claude, then sign in or get a key.
/// Meant to take as few steps as the services allow: ChatGPT is one button and
/// the browser; for a key, YuNotes opens the right page and picks the key up
/// from the clipboard when the user comes back.
/// </summary>
internal sealed class AiConnectDialog
{
    private static AiService Ai => App.Services.Ai;

    private readonly MainWindow? _window;
    private readonly ElementTheme _theme;
    private readonly ContentDialog _dialog;
    private readonly StackPanel _body = new() { Spacing = 14, Width = 420 };
    private CancellationTokenSource? _work;
    private bool _closed, _connected;

    // Set while the key page is open.
    private AiProviderKind _keyKind;
    private PasswordBox? _keyBox;
    private string _triedKey = "";

    /// <summary>Shows the dialog; true when a service was connected. `start`
    /// skips the choice and goes straight to that service.</summary>
    public static Task<bool> ShowAsync(FrameworkElement owner, AiProviderKind start = AiProviderKind.None) =>
        new AiConnectDialog(owner).RunAsync(start);

    private AiConnectDialog(FrameworkElement owner)
    {
        _window = MainWindow.Of(owner);
        _theme = owner.ActualTheme;
        _dialog = new ContentDialog
        {
            XamlRoot = owner.XamlRoot,
            RequestedTheme = _theme,
            CloseButtonText = "Cancel",
            // Solid: over a white page the usual see-through one leaves the text hard to read.
            Background = ThemeBrushes.Brush(_theme, "AppPopupCardBrush"),
            Content = new ScrollViewer { Content = _body, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled },
        };
    }

    private async Task<bool> RunAsync(AiProviderKind start)
    {
        if (start == AiProviderKind.None) ShowChoice(); else ShowProvider(start);
        // Coming back from the browser brings the window to the front, which is
        // when a freshly copied key is looked for.
        if (_window is not null) _window.Activated += OnWindowActivated;
        try { await _dialog.ShowAsync(); }
        finally
        {
            _closed = true;
            if (_window is not null) _window.Activated -= OnWindowActivated;
            _work?.Cancel();
        }
        return _connected;
    }

    private void Page(string title, bool back)
    {
        _work?.Cancel();
        _work = null;   // whoever was waiting sees that the page has moved on
        _keyKind = AiProviderKind.None;
        _keyBox = null;
        _dialog.Title = title;
        _dialog.CloseButtonText = "Cancel";
        _body.Children.Clear();
        if (back)
        {
            var link = AiUi.Link("‹ Choose another AI", ShowChoice);
            link.Margin = new Thickness(0, 0, 0, -4);
            _body.Children.Add(link);
        }
    }

    private TextBlock Say(string text, bool muted = false) => AiUi.Text(_theme, text, muted ? 13 : 14, muted);

    // ── Step 1: which one ───────────────────────────────────────────────────

    private void ShowChoice()
    {
        Page("Connect an AI", back: false);
        _body.Children.Add(Say("Pick the one you already use. You can switch at any time."));
        _body.Children.Add(Card(AiProviderKind.ChatGpt, "Easiest",
            "Sign in with your browser. Uses your ChatGPT plan (Go, Plus, Pro or Business)."));
        _body.Children.Add(Card(AiProviderKind.Gemini, "Free to start",
            "Get a free key with your Google account and paste it here."));
        _body.Children.Add(Card(AiProviderKind.Claude, "Pay as you go",
            "Get a key from Anthropic and paste it here. A Claude subscription can't be used in other apps."));
        _body.Children.Add(Say("Nothing is sent until you press an AI button.", muted: true));
    }

    private UIElement Card(AiProviderKind kind, string badge, string text)
    {
        bool on = Ai.IsConnected(kind);
        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        head.Children.Add(AiUi.Text(_theme, AiCatalog.For(kind).Name, 16, bold: true));
        head.Children.Add(new Border
        {
            Background = ThemeBrushes.Brush(_theme, "AppAccentSoftBrush"),
            CornerRadius = new CornerRadius(9), Padding = new Thickness(8, 1, 8, 2), VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { Text = on ? "Connected" : badge, FontSize = 12, Foreground = ThemeBrushes.Brush(_theme, "AppAccentBrush") },
        });
        var button = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(16, 12, 16, 13), CornerRadius = new CornerRadius(12),
            Content = new StackPanel { Spacing = 3, Children = { head, Say(text, muted: true) } },
        };
        AutomationProperties.SetName(button, $"{AiCatalog.For(kind).Name}, {(on ? "connected" : badge)}. {text}");
        button.Click += (_, _) => ShowProvider(kind);
        return button;
    }

    private void ShowProvider(AiProviderKind kind)
    {
        if (kind == AiProviderKind.ChatGpt) ShowChatGpt(); else ShowKey(kind);
    }

    // ── ChatGPT: sign in with the browser ───────────────────────────────────

    private void ShowChatGpt(string? problem = null)
    {
        Page("Connect ChatGPT", back: true);
        if (problem is not null) _body.Children.Add(Problem(problem, null, null));
        _body.Children.Add(Say("Use the ChatGPT plan you already have. Your browser opens, you sign in, and you're done."));

        var last = Ai.LastChatGptAccount;
        bool known = last is { Email.Length: > 0 };
        // OpenAI asks for this exact label, in black or white.
        bool dark = _theme == ElementTheme.Dark;
        var button = new Button
        {
            Content = known ? $"Continue as {last!.Email}" : "Continue with ChatGPT",
            HorizontalAlignment = HorizontalAlignment.Stretch, CornerRadius = new CornerRadius(20),
            Padding = new Thickness(16, 10, 16, 11), FontSize = 15,
            RequestedTheme = dark ? ElementTheme.Light : ElementTheme.Dark,
            Background = new SolidColorBrush(dark ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black),
        };
        button.Click += (_, _) => SignIn(last);
        _body.Children.Add(button);

        var links = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 18 };
        if (known) links.Children.Add(AiUi.Link("Use a different account", () => SignIn(null)));
        links.Children.Add(AiUi.Link("Use an API key instead", () => ShowKey(AiProviderKind.ChatGpt)));
        _body.Children.Add(links);
        _body.Children.Add(Consent(AiProviderKind.ChatGpt));
    }

    private async void SignIn(ChatGptAccount? returning)
    {
        Page("Connect ChatGPT", back: true);
        Uri? page = null;
        _body.Children.Add(Waiting("Finish signing in in your browser, then come back here."));
        _body.Children.Add(AiUi.Link("Open the page again", () => { if (page is not null) AiUi.Open(page.AbsoluteUri); }));

        var work = _work = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        try
        {
            await Ai.ConnectChatGptAsync(returning, url => { page = url; AiUi.Open(url.AbsoluteUri); }, work.Token);
            if (_closed || _work != work) return;
            _window?.Activate();
            ShowDone(AiProviderKind.ChatGpt);
        }
        catch (OperationCanceledException)
        {
            // Closed or went back, or (when this page is still open) timed out.
            if (!_closed && _work == work)
                ShowChatGpt("The sign-in took too long. Please try again.");
        }
        catch (AiException ex)
        {
            if (!_closed && _work == work) ShowChatGpt(ex.Message);
        }
        catch (Exception ex)
        {
            App.LogError(ex, "AiSignIn");
            if (!_closed && _work == work) ShowChatGpt("Something went wrong. Please try again.");
        }
    }

    // ── Any of the three: paste a key ───────────────────────────────────────

    private TextBlock? _keyState;
    private StackPanel? _keyProblem;

    private void ShowKey(AiProviderKind kind)
    {
        var info = AiCatalog.For(kind);
        Page("Connect " + info.Name, back: true);
        _keyKind = kind;
        _triedKey = "";

        var (open, make) = kind switch
        {
            AiProviderKind.Gemini => ("Open Google AI Studio", "Sign in, press Create API key and copy it."),
            AiProviderKind.Claude => ("Open Claude's key page", "Sign in, make a key and copy it. Your account there needs some credit."),
            _ => ("Open OpenAI's key page", "Sign in, make a key and copy it. Your account there needs some credit."),
        };
        var openButton = AiUi.Button(open, () => AiUi.Open(info.KeyPage), primary: true);
        _body.Children.Add(Step("1", make, openButton));

        _keyBox = new PasswordBox { PlaceholderText = "Or paste it here", HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(_keyBox, info.Name + " API key");
        _keyBox.PasswordChanged += (_, _) =>
        {
            // A pasted key is tried right away; typing needs Enter.
            if (_keyBox is { } box && AiCatalog.GuessKey(box.Password) == _keyKind && box.Password.Trim().Length >= 35) TryKey();
        };
        _keyBox.KeyDown += (_, e) =>
        {
            if (e.Key != Windows.System.VirtualKey.Enter) return;
            e.Handled = true;   // not the dialog's own Enter
            _triedKey = "";
            TryKey();
        };
        _keyState = Say("", muted: true);
        _keyState.Visibility = Visibility.Collapsed;
        AutomationProperties.SetLiveSetting(_keyState, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        _keyProblem = new StackPanel();
        _body.Children.Add(Step("2", "Come back here. YuNotes finds the copied key by itself.",
                                new StackPanel { Spacing = 8, Children = { _keyBox, _keyState, _keyProblem } }));

        if (kind == AiProviderKind.Gemini)
            _body.Children.Add(Say("On the free tier, Google may use what you send to improve its products. Google's terms ask that you are 18 or older.", muted: true));
        _body.Children.Add(Consent(kind));
        LookForCopiedKey();
    }

    private void OnWindowActivated(object sender, WindowActivatedEventArgs e)
    {
        if (e.WindowActivationState != WindowActivationState.Deactivated) LookForCopiedKey();
    }

    // Only while the key page is open, and only text shaped like this
    // service's keys is used; anything else on the clipboard is left alone.
    private async void LookForCopiedKey()
    {
        if (_keyKind == AiProviderKind.None || _keyBox is not { Password.Length: 0 } box) return;
        try
        {
            var view = Clipboard.GetContent();
            if (!view.Contains(StandardDataFormats.Text)) return;
            var text = (await view.GetTextAsync()).Trim();
            if (_closed || _keyBox != box || text == _triedKey || AiCatalog.GuessKey(text) != _keyKind) return;
            box.Password = text;   // PasswordChanged tries it
            TryKey();
        }
        catch { /* another app is holding the clipboard: paste still works */ }
    }

    private async void TryKey()
    {
        if (_keyBox is not { } box || _keyState is not { } state || _keyProblem is not { } problem) return;
        var key = box.Password.Trim();
        if (key.Length == 0 || key == _triedKey) return;
        _triedKey = key;
        var kind = _keyKind;
        _work?.Cancel();
        var work = _work = new CancellationTokenSource();
        problem.Children.Clear();
        state.Text = "Checking the key…";
        state.Visibility = Visibility.Visible;
        try
        {
            await Ai.ConnectKeyAsync(kind, key, work.Token);
            if (!_closed && _work == work) ShowDone(kind);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (_closed || _work != work) return;
            state.Visibility = Visibility.Collapsed;
            if (ex is not AiException) App.LogError(ex, "AiConnectKey");
            var ai = ex as AiException;
            problem.Children.Add(Problem(ai?.Message ?? "Something went wrong. Please try again.", ai?.LinkText, ai?.Link));
            // Emptied so a newly copied key is picked up; a network problem
            // keeps the key for another try with Enter.
            if (ai?.Problem == AiProblem.BadKey) box.Password = "";
        }
    }

    // ── Done ────────────────────────────────────────────────────────────────

    private void ShowDone(AiProviderKind kind)
    {
        _connected = true;
        bool firstPlanUse = Ai.UsesPlan(kind) && !Ai.PlanNoteSeen;
        Page(firstPlanUse ? "You're using your ChatGPT plan" : AiCatalog.For(kind).Name + " is connected", back: false);
        _dialog.CloseButtonText = firstPlanUse ? "Got it" : "Done";
        if (Ai.UsesPlan(kind))
        {
            _body.Children.Add(Say("AI in YuNotes counts towards your ChatGPT plan. You can see and limit how much YuNotes uses in your ChatGPT settings."));
            _body.Children.Add(AiUi.Link("Manage usage", () => AiUi.Open(AiCatalog.ChatGptUsagePage)));
            Ai.PlanNoteSeen = true;
        }
        _body.Children.Add(Say("Open a note and press AI at the top, or lasso something and press Explain."));
    }

    // ── Pieces ──────────────────────────────────────────────────────────────

    private UIElement Consent(AiProviderKind kind)
    {
        var info = AiCatalog.For(kind);
        var panel = new StackPanel { Spacing = 2 };
        panel.Children.Add(Say($"By connecting, you agree that when you press an AI button, that part of your note is sent to {info.Company}. Nothing is sent at any other time.", muted: true));
        panel.Children.Add(AiUi.Link($"How {info.Company} handles your data", () => AiUi.Open(info.PrivacyPage)));
        return panel;
    }

    private UIElement Step(string number, string text, UIElement action)
    {
        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.Children.Add(new Border
        {
            Width = 24, Height = 24, CornerRadius = new CornerRadius(12), VerticalAlignment = VerticalAlignment.Top,
            Background = ThemeBrushes.Brush(_theme, "AppAccentSoftBrush"),
            Child = new TextBlock
            {
                Text = number, FontSize = 13, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                Foreground = ThemeBrushes.Brush(_theme, "AppAccentBrush"),
            },
        });
        var right = new StackPanel { Spacing = 8, Children = { Say(text), action } };
        Grid.SetColumn(right, 1);
        grid.Children.Add(right);
        return grid;
    }

    private UIElement Waiting(string text)
    {
        var row = new StackPanel { Spacing = 14, Padding = new Thickness(0, 10, 0, 6) };
        row.Children.Add(new ProgressRing { IsActive = true, Width = 32, Height = 32 });
        var t = Say(text);
        t.TextAlignment = TextAlignment.Center;
        row.Children.Add(t);
        return row;
    }

    private UIElement Problem(string text, string? linkText, string? link)
    {
        var panel = new StackPanel { Spacing = 2, Children = { Say(text) } };
        if (link is not null) panel.Children.Add(AiUi.Link(linkText ?? "Open", () => AiUi.Open(link)));
        var box = new Border
        {
            Background = ThemeBrushes.Brush(_theme, "AppSurfaceVariantBrush"), BorderBrush = ThemeBrushes.Brush(_theme, "AppBorderBrush"),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(12, 9, 12, 10), Child = panel,
        };
        AutomationProperties.SetLiveSetting(box, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Assertive);
        return box;
    }
}
