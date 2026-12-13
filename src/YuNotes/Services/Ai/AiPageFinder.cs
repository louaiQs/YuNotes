using System;
using System.Collections.Generic;
using System.Linq;

namespace YuNotes.Services.Ai;

/// <summary>Finds the pages that are most likely to answer a question, on this
/// PC, so only those are sent. Unlike search, a page doesn't need every word.</summary>
public static class AiPageFinder
{
    private static readonly HashSet<string> s_common = new(StringComparer.Ordinal)
    {
        // Question words and fillers that say nothing about the subject.
        "the", "and", "for", "are", "was", "what", "which", "who", "how", "why", "when", "where", "does", "did", "can",
        "could", "should", "would", "from", "with", "that", "this", "these", "those", "there", "have", "has", "had", "about",
        "into", "between", "explain", "tell", "give", "show", "mean", "means", "need", "note", "notes", "page", "you", "your", "our", "use", "used",
        "der", "die", "das", "und", "ist", "sind", "war", "was", "wie", "warum", "wann", "welche", "welcher", "welches", "ein", "eine", "einen", "einer",
        "den", "dem", "des", "mit", "von", "fur", "auf", "aus", "bei", "nicht", "auch", "kann", "wird", "werden", "zwischen", "erklare", "mir", "bitte",
    };

    internal static string[] Terms(string question) =>
        new string(TextMatcher.Normalize(question).Select(c => char.IsLetterOrDigit(c) ? c : ' ').ToArray())
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(t => (t.Length > 2 || t.Any(char.IsDigit)) && !s_common.Contains(t))
            .Distinct().ToArray();

    /// <summary>Pages that fit the question, best first. `titleOf` is the
    /// note's name: a match there counts for all of its pages.</summary>
    public static List<T> Rank<T>(string question, IReadOnlyList<T> pages, Func<T, IEnumerable<string>> wordsOf, Func<T, string> titleOf, int max)
    {
        var terms = Terms(question);
        if (terms.Length == 0 || pages.Count == 0) return new();

        var counts = new int[pages.Count][];
        for (int i = 0; i < pages.Count; i++)
        {
            var words = wordsOf(pages[i]).Select(TextMatcher.Normalize).ToList();
            counts[i] = terms.Select(t => words.Count(w => Fits(w, t))).ToArray();
        }
        // A word that is on few pages says more than one that is everywhere.
        var weight = terms.Select((_, t) =>
            Math.Log(1 + (pages.Count + 1.0) / (1 + counts.Count(c => c[t] > 0)))).ToArray();

        return pages.Select((p, i) =>
            {
                var title = TextMatcher.Normalize(titleOf(p));
                double score = 0;
                for (int t = 0; t < terms.Length; t++)
                {
                    int n = counts[i][t];
                    if (n > 0) score += weight[t] * (1 + 0.3 * Math.Min(n - 1, 4));
                    if (score > 0 && title.Contains(terms[t], StringComparison.Ordinal)) score += weight[t] * 0.5;
                }
                return (Page: p, Score: score);
            })
            .Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score)
            .Take(max).Select(x => x.Page).ToList();
    }

    /// <summary>The pages of one note to read, in this order: the page in view, the
    /// ones that fit the question, best first, and then those closest to the page in view.</summary>
    public static List<T> Pick<T>(string question, IReadOnlyList<T> pages, Func<T, IEnumerable<string>> wordsOf, Func<T, int> indexOf, int here, int max)
    {
        var order = pages.Where(p => indexOf(p) == here).ToList();
        order.AddRange(Rank(question, pages, wordsOf, _ => "", pages.Count));
        order.AddRange(pages.OrderBy(p => Math.Abs(indexOf(p) - here)));
        return order.DistinctBy(indexOf).Take(max).ToList();
    }

    /// <summary>Says before asking which pages are read first, in a sentence and in a few words.</summary>
    /// <param name="here">The page in view, counted from 0; null when nothing is on it.</param>
    public static (string Sentence, string Short) Plan(bool allNotes, int? here, int count, int max)
    {
        if (allNotes) return ($"Reads the pages that fit your question best first, up to {max}, from any note.", "Best matches first");
        if (here is not { } at) return ($"The page you're on is empty, so the pages that fit your question best are read first, up to {max}.", "Best matches first");
        if (count <= 1) return ("Reads this page.", "");
        return ($"Reads page {at + 1} first, the one you're on, then " +
                (count <= max ? "the rest of this note." : $"{max - 1} more: the ones that fit your question best, then those close by."),
                $"Page {at + 1} first");
    }

    /// <summary>Says after an answer which pages were read, in their order.</summary>
    public static string Read(IReadOnlyList<int> pages)
    {
        var n = pages.Select(p => (p + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)).ToList();
        return n.Count switch
        {
            0 => "",
            1 => $"Read page {n[0]}.",
            _ => $"Read page {n[0]} first, then " + (n.Count == 2 ? n[1] : string.Join(", ", n.Skip(1).SkipLast(1)) + " and " + n[^1]) + ".",
        };
    }

    // "derivatives" finds "derivative" and "Ableitungsregel" finds "Ableitung":
    // one contains the other, or they share a long beginning.
    internal static bool Fits(string word, string term)
    {
        if (word.Contains(term, StringComparison.Ordinal)) return true;
        if (term.Length < 5) return false;
        int same = 0;
        while (same < word.Length && same < term.Length && word[same] == term[same]) same++;
        return same >= Math.Max(5, term.Length * 2 / 3);
    }
}
