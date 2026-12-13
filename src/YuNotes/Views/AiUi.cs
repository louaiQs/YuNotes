using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using YuNotes.Controls;
using YuNotes.Services.Ai;

namespace YuNotes.Views;

/// <summary>What the numbers in an answer lead to. `Open` gets the place of one in
/// the list; `Made` also gets the small button that was made for it.</summary>
internal sealed record AiSources(IReadOnlyList<string> Labels, Action<int> Open, Action<int, ToggleButton> Made);

/// <summary>Small building blocks shared by the AI panel and the connect dialog,
/// both of which are built in code. Pass the theme the host is shown in.</summary>
internal static class AiUi
{
    public static FontFamily Icons => (FontFamily)Application.Current.Resources["MaterialIconsFamily"];

    public static TextBlock Text(ElementTheme theme, string text, double size = 14, bool muted = false, bool bold = false) => new()
    {
        Text = text,
        FontSize = size,
        TextWrapping = TextWrapping.Wrap,
        FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
        Foreground = ThemeBrushes.Brush(theme, muted ? "AppTextSecondaryBrush" : "AppTextPrimaryBrush"),
    };

    // The maths font at this size has letters as tall as the text beside it.
    private const double MathSize = 1.0;

    /// <summary>How wide text is in the AI panel.</summary>
    public const double PanelText = 356 - 1 - 32;

    /// <summary>Shows an AI answer with its paragraphs, lists, formulas and bold
    /// words. Called again with more of the same answer, it only redraws what changed.</summary>
    public static void Show(StackPanel host, ElementTheme theme, string text, AiSources? sources = null, double width = PanelText)
    {
        var blocks = AiText.Parse(text, sources?.Labels.Count ?? 0);
        var had = host.Tag as List<AiBlock> ?? new();
        int same = 0;
        while (same < had.Count && same < blocks.Count && had[same].Kind == blocks[same].Kind && had[same].Marker == blocks[same].Marker
               && had[same].Runs.SequenceEqual(blocks[same].Runs)) same++;
        while (host.Children.Count > same) host.Children.RemoveAt(host.Children.Count - 1);
        host.Tag = blocks;

        for (int i = same; i < blocks.Count; i++)
        {
            var block = blocks[i];
            var before = i > 0 ? blocks[i - 1] : null;
            FrameworkElement shown;
            double indent = block.Kind switch { AiBlockKind.Step => 24, AiBlockKind.Bullet => 16, _ => 0 };
            if (block.Kind == AiBlockKind.Formula)
                shown = new Border
                {
                    Background = ThemeBrushes.Brush(theme, "AppSurfaceVariantBrush"),
                    CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 8, 12, 8),
                    Child = AiText.OnlyFormula(block) is { } latex && Formula(theme, latex, width - 24) is { } formula
                        ? formula : Line(theme, block.Runs, width - 24, sources: sources),
                };
            else
            {
                var line = Line(theme, block.Runs, width - indent, sources: sources);
                shown = line;
                if (indent > 0)
                {
                    // The marker stands in its own column, so long points line up under themselves.
                    var row = new Grid();
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(indent) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    row.Children.Add(Line(theme, new[] { new AiRun(block.Marker) }, indent, muted: true, select: false));
                    Grid.SetColumn(line, 1);
                    row.Children.Add(line);
                    shown = row;
                }
            }
            // Points of one list, and lines of one calculation, belong closer together.
            bool together = before is not null && before.Kind == block.Kind && block.Kind != AiBlockKind.Text;
            shown.Margin = new Thickness(0, before is null ? 0 : together ? 5 : 10, 0, 0);
            host.Children.Add(shown);
        }
    }

    /// <summary>Short AI text in one piece, such as a question or a note.</summary>
    public static RichTextBlock Sentence(ElementTheme theme, string text, double width, double size = 14, bool muted = false)
    {
        var runs = new List<AiRun>();
        foreach (var b in AiText.Parse(text))
        {
            if (runs.Count > 0) runs.Add(new AiRun(" "));
            runs.AddRange(b.Runs);
        }
        return Line(theme, runs, width, size, muted, select: false);
    }

    private static RichTextBlock Line(ElementTheme theme, IReadOnlyList<AiRun> runs, double width, double size = 14, bool muted = false, bool select = true,
                                      AiSources? sources = null)
    {
        var brush = ThemeBrushes.Brush(theme, muted ? "AppTextSecondaryBrush" : "AppTextPrimaryBrush");
        var p = new Paragraph();
        foreach (var run in runs)
        {
            if (run.Math)
            {
                if (AiMath.Draw(run.Text, size * MathSize, display: false) is { } d)
                    p.Inlines.Add(new InlineUIContainer { Child = Inline(d, brush, Math.Min(1, width / d.Width), AiLatex.ToText(run.Text)) });
                else
                    p.Inlines.Add(new Run { Text = AiLatex.ToText(run.Text), FontWeight = run.Bold ? FontWeights.SemiBold : FontWeights.Normal });
                continue;
            }
            var r = new Run { Text = run.Text };
            if (run.Bold) r.FontWeight = FontWeights.SemiBold;
            if (run.Source == 0) { p.Inlines.Add(r); continue; }

            p.Inlines.Add(new InlineUIContainer { Child = SourceChip(theme, run.Source, sources!) });
        }
        return new RichTextBlock
        {
            FontSize = size, LineHeight = Math.Round(size * 1.6), LineStackingStrategy = LineStackingStrategy.MaxHeight,
            TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = select, Foreground = brush, Blocks = { p },
        };
    }

    // A source number: a small button in the line of text, easy to hit. Like a
    // formula it hangs a little below the line the letters stand on.
    private static Canvas SourceChip(ElementTheme theme, int number, AiSources sources)
    {
        int at = number - 1;
        double width = number > 9 ? 26 : 21;
        var b = new ToggleButton
        {
            Content = number.ToString(System.Globalization.CultureInfo.InvariantCulture), FontSize = 11,
            Width = width, Height = 19, MinWidth = 0, MinHeight = 0, Padding = new Thickness(0), CornerRadius = new CornerRadius(6),
            Background = ThemeBrushes.Brush(theme, "AppSurfaceVariantBrush"), BorderBrush = ThemeBrushes.Brush(theme, "AppBorderBrush"),
            Foreground = ThemeBrushes.Brush(theme, "AppAccentBrush"), FontWeight = FontWeights.SemiBold,
        };
        AutomationProperties.SetName(b, $"Source {number}: {sources.Labels[at]}");
        ToolTipService.SetToolTip(b, $"Show on {Lower(sources.Labels[at])}");
        b.Click += (_, _) => sources.Open(at);
        sources.Made(at, b);
        Microsoft.UI.Xaml.Controls.Canvas.SetLeft(b, 3);
        return new Canvas { Width = width + 4, Height = 15, Children = { b } };
    }

    private static string Lower(string label) => label.StartsWith("Page ", StringComparison.Ordinal) ? "page " + label[5..] : label;

    // A line of text puts the bottom of what it contains on its baseline. So this
    // is only as tall as the formula above the baseline; the rest hangs below it.
    private static Canvas Inline(MathDrawing d, Brush brush, double scale, string name)
    {
        var host = Scaled(d, brush, scale, name);
        host.Height = d.Baseline * scale;
        // The words beside it already leave a space.
        host.Width = (d.Width - 2 * d.Air) * scale;
        Microsoft.UI.Xaml.Controls.Canvas.SetLeft(host.Children[0], -d.Air * scale);
        return host;
    }

    // A formula on a line of its own: over several lines if it is too wide, then
    // a little smaller, and only then with a scroll bar.
    private static FrameworkElement? Formula(ElementTheme theme, string latex, double width)
    {
        if (AiMath.Fit(latex, 16, width) is not { } d) return null;
        var host = Scaled(d, ThemeBrushes.Brush(theme, "AppTextPrimaryBrush"), Math.Clamp(width / d.Width, 0.75, 1), AiLatex.ToText(latex));
        host.HorizontalAlignment = HorizontalAlignment.Left;
        if (host.Width <= width + 0.5) return host;
        return new ScrollViewer
        {
            Content = host, Padding = new Thickness(0, 0, 0, 10),
            HorizontalScrollMode = ScrollMode.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollMode = ScrollMode.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };
    }

    private static Canvas Scaled(MathDrawing d, Brush brush, double scale, string name)
    {
        var shape = new Microsoft.UI.Xaml.Shapes.Path
        {
            // "F1": fill everything inside the outlines, also where two of them overlap.
            Data = (Geometry)Microsoft.UI.Xaml.Markup.XamlBindingHelper.ConvertValue(typeof(Geometry), "F1 " + d.Path),
            Fill = brush,
        };
        if (scale < 1) shape.RenderTransform = new ScaleTransform { ScaleX = scale, ScaleY = scale };
        AutomationProperties.SetName(shape, name);
        return new Canvas { Width = d.Width * scale, Height = d.Height * scale, Children = { shape } };
    }

    /// <summary>The pages an answer comes from, for when that isn't just the page
    /// in view. The numbers in the answer lead to the exact places.</summary>
    public static StackPanel Pages(ElementTheme theme, AiSources sources)
    {
        var list = new StackPanel { Spacing = 2 };
        foreach (var page in sources.Labels.Select((label, at) => (Label: label, At: at)).GroupBy(x => x.Label))
        {
            int first = page.First().At;
            var link = Link("", () => sources.Open(first));
            link.Content = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 6,
                Children = { Icon(theme, "\uE873", 15, "AppTextSecondaryBrush"), new TextBlock { Text = page.Key, MaxWidth = PanelText - 24, TextTrimming = TextTrimming.CharacterEllipsis } },
            };
            AutomationProperties.SetName(link, $"Go to {page.Key}");
            list.Children.Add(link);
        }
        return list;
    }

    /// <summary>A small ring and what is being done, where the answer will appear.</summary>
    public static (StackPanel Row, TextBlock Label) Wait(ElementTheme theme, string text)
    {
        var label = Text(theme, text, 14, muted: true);
        label.VerticalAlignment = VerticalAlignment.Center;
        label.MaxWidth = PanelText - 30;
        AutomationProperties.SetLiveSetting(label, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        var ring = new ProgressRing { IsActive = true, Width = 18, Height = 18, MinWidth = 0, MinHeight = 0 };
        return (new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Margin = new Thickness(0, 4, 0, 4), Children = { ring, label } }, label);
    }

    /// <summary>The result in one line, with an icon, and what there is to add below it.</summary>
    public static Border Result(ElementTheme theme, string glyph, string brush, string title, string? detail = null)
    {
        var text = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(Text(theme, title, 14, bold: true));
        if (detail is not null) text.Children.Add(Text(theme, detail, 13, muted: true));
        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.Children.Add(Icon(theme, glyph, 24, brush));
        Grid.SetColumn(text, 1);
        row.Children.Add(text);
        return Card(theme, row);
    }

    public static Border Card(ElementTheme theme, UIElement child, string? border = null) => new()
    {
        Background = ThemeBrushes.Brush(theme, "AppSurfaceVariantBrush"),
        BorderBrush = ThemeBrushes.Brush(theme, border ?? "AppBorderBrush"), BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(10), Padding = new Thickness(12, 10, 12, 11), Child = child,
    };

    /// <summary>A whole line of the panel that can be pressed.</summary>
    public static Button Row(UIElement content, string name, Action click, bool framed = false)
    {
        var b = new Button
        {
            Content = content, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            CornerRadius = new CornerRadius(8), Padding = framed ? new Thickness(12, 8, 12, 9) : new Thickness(8, 6, 8, 7),
        };
        if (!framed)
        {
            b.Margin = new Thickness(-8, 0, -8, 0);   // its text stays in line with the rest
            b.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            b.BorderThickness = new Thickness(0);
        }
        AutomationProperties.SetName(b, name);
        b.Click += (_, _) => click();
        return b;
    }

    public static FontIcon Icon(ElementTheme theme, string glyph, double size = 18, string brush = "AppTextPrimaryBrush") => new()
    {
        Glyph = glyph,
        FontSize = size,
        FontFamily = Icons,
        Foreground = ThemeBrushes.Brush(theme, brush),
    };

    public static Button Button(string text, Action click, bool primary = false)
    {
        var b = new Button { Content = text, CornerRadius = new CornerRadius(8), Padding = new Thickness(14, 6, 14, 7) };
        if (primary) b.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
        b.CornerRadius = new CornerRadius(8);
        b.Click += (_, _) => click();
        return b;
    }

    public static HyperlinkButton Link(string text, Action click)
    {
        var b = new HyperlinkButton { Content = text, Padding = new Thickness(0, 2, 0, 2), FontSize = 13 };
        b.Click += (_, _) => click();
        return b;
    }

    public static Button IconButton(ElementTheme theme, string glyph, string name, Action click)
    {
        var b = new Button
        {
            Content = Icon(theme, glyph, 16, "AppTextSecondaryBrush"),
            Width = 32, Height = 30, Padding = new Thickness(0), CornerRadius = new CornerRadius(8),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), BorderThickness = new Thickness(0),
        };
        AutomationProperties.SetName(b, name);
        ToolTipService.SetToolTip(b, name);
        b.Click += (_, _) => click();
        return b;
    }

    /// <summary>Opens a page in the user's browser.</summary>
    public static async void Open(string url)
    {
        try { await Windows.System.Launcher.LaunchUriAsync(new Uri(url)); }
        catch (Exception ex) { App.LogError(ex, "OpenLink"); }
    }
}
