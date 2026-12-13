using System;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using YuNotes.Controls;
using YuNotes.Services.Ai;

namespace YuNotes.Views;

public sealed partial class SettingsPage
{
    // ─── AI ─────────────────────────────────────────────────────────────────
    // Connecting and the model are applied at once and kept apart from the
    // other settings (see AiCredentials), so the page's Undo doesn't cover them.
    private static readonly double[] AiLimits = { 2, 5, 10, 20, 50, 0 };
    private static AiService Ai => App.Services.Ai;
    private bool _fillingAi;

    private void InitAi()
    {
        foreach (var usd in AiLimits)
            AiLimitCombo.Items.Add(new ComboBoxItem { Content = usd == 0 ? "No limit" : AiService.Dollars(usd), Tag = usd });
        AiEnabledToggle.Toggled += (s, _) => OnChanged(s);
        AiTapeToggle.Toggled += (s, _) => OnChanged(s);
        AiLimitCombo.SelectionChanged += (s, _) =>
        {
            if (_loading || AiLimitCombo.SelectedItem is not ComboBoxItem { Tag: double usd }) return;
            App.Services.Settings.Current.AiMonthlyLimit = usd;
            OnChanged(s);
        };
        AiModelCombo.SelectionChanged += (_, _) =>
        {
            if (_fillingAi || AiModelCombo.SelectedItem is not ComboBoxItem { Tag: string id }) return;
            Ai.SetModel(Ai.Provider, id);
        };
        void Refresh() => DispatcherQueue.TryEnqueue(ShowAiConnections);
        Loaded += (_, _) => { Ai.Changed -= Refresh; Ai.Changed += Refresh; ShowAiConnections(); };
        Unloaded += (_, _) => Ai.Changed -= Refresh;
    }

    private void LoadAiIntoUi(Models.AppSettings s)
    {
        AiEnabledToggle.IsOn = s.AiEnabled;
        AiTapeToggle.IsOn = s.AiSeesTape;
        // A limit that isn't in the list (edited by hand) shows as the next higher one.
        AiLimitCombo.SelectedItem = AiLimitCombo.Items.OfType<ComboBoxItem>()
            .FirstOrDefault(i => (double)i.Tag == s.AiMonthlyLimit)
            ?? AiLimitCombo.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (double)i.Tag > s.AiMonthlyLimit)
            ?? AiLimitCombo.Items.OfType<ComboBoxItem>().Last();
    }

    private void ApplyAiToSettings(Models.AppSettings s)
    {
        s.AiEnabled = AiEnabledToggle.IsOn;
        s.AiSeesTape = AiTapeToggle.IsOn;
    }

    private void RefreshAiSummary()
    {
        bool on = AiEnabledToggle.IsOn;
        var used = Ai.Provider;
        foreach (var row in new[] { AiChatGptRow, AiGeminiRow, AiClaudeRow }) SetRowEnabled(row, on);
        bool ready = on && used != AiProviderKind.None;
        SetRowEnabled(AiTapeRow, on);
        SetRowEnabled(AiModelRow, ready);
        SetRowEnabled(AiLimitRow, ready && !Ai.UsesPlan(used));
        AiSummary.Text = !on ? "Off"
            : used == AiProviderKind.None ? "Connect ChatGPT, Gemini or Claude to start"
            : $"Using {AiCatalog.For(used).Name} · {Ai.ModelFor(used).Name}";
        AiLimitRow.Description = Ai.UsesPlan(used)
            ? "Not needed: your ChatGPT plan has its own limits."
            : $"AI stops when the estimated cost reaches this. This month so far: ${Ai.SpentThisMonth:0.00}.";
    }

    private void ShowAiConnections()
    {
        ShowAiService(AiProviderKind.ChatGpt, AiChatGptRow, AiChatGptActions, "Sign in with your browser and use your ChatGPT plan. The easiest way to start.");
        ShowAiService(AiProviderKind.Gemini, AiGeminiRow, AiGeminiActions, "Free to start, with a key from your Google account.");
        ShowAiService(AiProviderKind.Claude, AiClaudeRow, AiClaudeActions, "Pay for what you use, with a key from Anthropic.");

        var used = Ai.Provider;
        _fillingAi = true;
        AiModelCombo.Items.Clear();
        if (used != AiProviderKind.None)
        {
            var current = Ai.ModelFor(used);
            foreach (var m in Ai.ModelsFor(used))
            {
                var item = new ComboBoxItem { Content = m.Name, Tag = m.Id };
                AiModelCombo.Items.Add(item);
                if (m.Id == current.Id) AiModelCombo.SelectedItem = item;
            }
            AiModelRow.Description = current.Note.Length > 0 ? current.Note + "." : "Used for every AI feature.";
        }
        else AiModelRow.Description = "Connect a service first.";
        _fillingAi = false;
        RefreshAiSummary();
    }

    private void ShowAiService(AiProviderKind kind, SettingRow row, StackPanel actions, string pitch)
    {
        bool connected = Ai.IsConnected(kind), inUse = connected && Ai.Provider == kind;
        row.Description = !connected ? pitch
            : (inUse ? "In use · " : "Connected · ")
              + (Ai.UsesPlan(kind) ? "ChatGPT plan · " : "") + Ai.AccountText(kind);
        actions.Children.Clear();
        if (!connected)
        {
            actions.Children.Add(AiUi.Button(kind == AiProviderKind.ChatGpt ? "Continue with ChatGPT" : "Connect",
                () => _ = AiConnectDialog.ShowAsync(this, kind), primary: Ai.Provider == AiProviderKind.None && kind == AiProviderKind.ChatGpt));
            return;
        }
        if (!inUse) actions.Children.Add(AiUi.Button("Use this", () => Ai.Use(kind)));
        var menu = new MenuFlyout();
        void Item(string text, Action click)
        {
            var i = new MenuFlyoutItem { Text = text };
            i.Click += (_, _) => click();
            menu.Items.Add(i);
        }
        if (Ai.UsesPlan(kind)) Item("Manage usage", () => AiUi.Open(AiCatalog.ChatGptUsagePage));
        else Item("See usage and billing", () => AiUi.Open(AiCatalog.For(kind).BillingPage));
        Item(Ai.UsesPlan(kind) ? "Use another account or a key" : "Replace key", () => _ = AiConnectDialog.ShowAsync(this, kind));
        Item("Disconnect", () => DisconnectAi(kind));
        actions.Children.Add(new DropDownButton { Content = "Manage", Flyout = menu, CornerRadius = new CornerRadius(8) });
    }

    private async void DisconnectAi(AiProviderKind kind)
    {
        try
        {
            if (await Ai.DisconnectAsync(kind)) return;
            await new ContentDialog
            {
                Title = "Signed out on this PC",
                Content = new TextBlock
                {
                    Text = "ChatGPT couldn't be reached to end the sign-in there too. You can remove YuNotes in your ChatGPT settings.",
                    TextWrapping = TextWrapping.Wrap,
                },
                CloseButtonText = "OK", XamlRoot = XamlRoot, RequestedTheme = ActualTheme,
            }.ShowAsync();
        }
        catch (Exception ex) { App.LogError(ex, "DisconnectAi"); }
    }
}
