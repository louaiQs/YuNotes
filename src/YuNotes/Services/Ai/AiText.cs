using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace YuNotes.Services.Ai;

public enum AiBlockKind { Text, Bullet, Step, Formula }

/// <summary>A stretch of text in one style. Source is the number of a [1], or 0.
/// Math: the text is LaTeX.</summary>
public sealed record AiRun(string Text, bool Bold = false, int Source = 0, bool Math = false);
public sealed record AiBlock(AiBlockKind Kind, string Marker, IReadOnlyList<AiRun> Runs);

/// <summary>
/// Reads the few marks AI answers may use (see AiTasks.Layout): blank lines,
/// "- " and "1. " lists, "> " before a formula, **bold** and $maths$. Headings are
/// read as bold lines, since models write them anyway. Everything else is ordinary
/// text, so a * or _ stays what it is.
/// </summary>
public static class AiText
{
    private static readonly Regex Bullet = new(@"^\s*[-*•]\s+(?=\S)", RegexOptions.Compiled);
    private static readonly Regex Step = new(@"^\s*(\d{1,2})[.)]\s+(?=\S)", RegexOptions.Compiled);
    private static readonly Regex Formula = new(@"^\s*>\s*", RegexOptions.Compiled);
    private static readonly Regex Heading = new(@"^\s*#{1,6}\s+(?=\S)", RegexOptions.Compiled);
    private static readonly Regex Source = new(@"\s*\[(\d{1,2})\]", RegexOptions.Compiled);

    private static readonly Regex BeforeMark = new(@"((?:\s*\[\d{1,2}\])+)([.,;:!?]+)", RegexOptions.Compiled);

    // $x$, but not the prices in "from $5 to $10". The other ways to write maths
    // are brought into this form first.
    private static readonly Regex Maths = new(@"(?<!\\)\$(?=[^\s$])((?:\\.|[^$\\\n])*?)(?<=\S)\$(?!\d)", RegexOptions.Compiled);
    private static readonly Regex Display = new(@"(?:>[ \t]*)?(?:\\\[(.+?)\\\]|\$\$(.+?)\$\$)[ \t]*[.,;]?", RegexOptions.Compiled | RegexOptions.Singleline);
    private static readonly Regex InLine = new(@"\\\((.+?)\\\)", RegexOptions.Compiled | RegexOptions.Singleline);

    /// <param name="sources">How many sources there are: only [1] to [sources] are links.</param>
    public static List<AiBlock> Parse(string text, int sources = 0)
    {
        var blocks = new List<AiBlock>();
        foreach (var raw in Normalize(text).Split('\n'))
        {
            var line = raw.TrimEnd();
            if (line.Trim().Length == 0) continue;
            var (kind, marker, bold) = (AiBlockKind.Text, "", false);
            if (Formula.Match(line) is { Success: true } f) { kind = AiBlockKind.Formula; line = line[f.Length..]; }
            else if (Bullet.Match(line) is { Success: true } b) { kind = AiBlockKind.Bullet; marker = "•"; line = line[b.Length..]; }
            else if (Step.Match(line) is { Success: true } s) { kind = AiBlockKind.Step; marker = s.Groups[1].Value + "."; line = line[s.Length..]; }
            else if (Heading.Match(line) is { Success: true } h) { bold = true; line = line[h.Length..]; }
            var runs = Runs(line.Trim(), bold, sources);
            if (runs.Count > 0) blocks.Add(new AiBlock(kind, marker, runs));
        }
        return blocks;
    }

    private static string Normalize(string text)
    {
        static string OneLine(string s) => s.Replace('\n', ' ').Trim();
        text = text.Replace("\r", "", StringComparison.Ordinal);
        text = Display.Replace(text, m => "\n> $" + OneLine(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value) + "$\n");
        return InLine.Replace(text, m => "$" + OneLine(m.Groups[1].Value) + "$");
    }

    /// <summary>Changes the text but leaves its formulas alone, so that the
    /// interval in $t \in [0, 1]$ isn't taken for a source.</summary>
    internal static string OutsideMaths(string text, Func<string, string> change)
    {
        var kept = new List<string>();
        var rest = Maths.Replace(Normalize(text), m => { kept.Add(m.Value); return $"\uE000{kept.Count - 1}\uE001"; });
        return Regex.Replace(change(rest), "\uE000(\\d+)\uE001", m => kept[int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)]);
    }

    /// <summary>The text up to a formula that hasn't arrived completely yet.</summary>
    public static string Arrived(string text)
    {
        int open = -1;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\\') { i++; continue; }
            if (text[i] == '$') open = open < 0 ? i : -1;
        }
        return open < 0 ? text : text[..open];
    }

    /// <summary>The LaTeX of a block that is one formula and nothing else, or null.</summary>
    public static string? OnlyFormula(AiBlock b)
    {
        var said = b.Runs.Where(r => r.Source == 0 && (r.Math || r.Text.Trim(' ', '.', ',', ';').Length > 0)).ToList();
        if (said.Count != 1 || !said[0].Math) return null;
        var latex = said[0].Text.TrimEnd(' ', '.');   // a full stop only looks lost beside it
        return latex.EndsWith('\\') ? said[0].Text : latex;
    }

    /// <summary>The same text without any marks or source numbers and with maths in
    /// ordinary characters, for text boxes, the clipboard and screen readers.</summary>
    public static string Plain(string text, int sources = 0) => Plain(Parse(text, sources));

    private static string Plain(IEnumerable<AiBlock> blocks)
    {
        var sb = new StringBuilder();
        AiBlock? before = null;
        foreach (var b in blocks)
        {
            bool together = b.Kind != AiBlockKind.Text && before?.Kind == b.Kind;
            if (before is not null) sb.Append(together ? "\n" : "\n\n");
            if (b.Marker.Length > 0) sb.Append(b.Marker).Append(' ');
            foreach (var r in b.Runs.Where(r => r.Source == 0)) sb.Append(r.Math ? AiLatex.ToText(r.Text) : r.Text);
            before = b;
        }
        return sb.ToString();
    }

    /// <summary>An answer as it goes onto a page: formulas on a line of their own
    /// with their LaTeX, and the text between them with Latex null.</summary>
    public static List<(string? Latex, string Text)> Pieces(string text)
    {
        var result = new List<(string?, string)>();
        var between = new List<AiBlock>();
        void Flush()
        {
            if (between.Count > 0) result.Add((null, Plain(between)));
            between.Clear();
        }
        foreach (var b in Parse(text))
        {
            if (b.Kind != AiBlockKind.Formula || OnlyFormula(b) is not { } latex) { between.Add(b); continue; }
            Flush();
            result.Add((latex, AiLatex.ToText(latex)));
        }
        Flush();
        return result;
    }

    private static List<AiRun> Runs(string line, bool bold, int sources)
    {
        var runs = new List<AiRun>();
        bool strong = false;
        int from = 0;
        foreach (Match m in Maths.Matches(line))
        {
            Words(line[from..m.Index]);
            runs.Add(new AiRun(m.Groups[1].Value.Trim(), bold || strong, Math: true));
            from = m.Index + m.Length;
        }
        Words(line[from..]);
        return runs;

        // Everything outside formulas, where a ** or [1] means something.
        void Words(string text)
        {
            // "right [1]." is shown as "right.[1]": a full stop after the number looks lost.
            if (sources > 0) text = BeforeMark.Replace(text, "$2$1");
            // A ** without its partner makes the rest of the line bold: that is how
            // bold text looks while the answer is still coming in.
            var parts = text.Split("**");
            for (int i = 0; i < parts.Length; i++)
            {
                if (i > 0) strong = !strong;
                int at = 0;
                foreach (Match m in Source.Matches(parts[i]))
                {
                    int n = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                    if (n < 1 || n > sources) continue;
                    Add(parts[i][at..m.Index]);   // the space before it goes, so it sits at its word
                    runs.Add(new AiRun($"[{n}]", false, n));
                    at = m.Index + m.Length;
                }
                Add(parts[i][at..]);
            }
        }

        void Add(string t)
        {
            if (t.Length > 0) runs.Add(new AiRun(t.Replace(@"\$", "$", StringComparison.Ordinal), bold || strong));
        }
    }
}
