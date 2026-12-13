using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace YuNotes.Services.Ai;

/// <summary>Small helpers for the LaTeX in AI answers: putting it into the words
/// CSharpMath knows, breaking a long formula over lines, and writing it as
/// ordinary text (γ′(t) = x²) for the clipboard, screen readers and text boxes.</summary>
public static class AiLatex
{
    // ── For typesetting ─────────────────────────────────────────────────────

    private static readonly Dictionary<string, string> Rewrites = new()
    {
        ["dfrac"] = @"\frac", ["tfrac"] = @"\frac", ["cfrac"] = @"\frac", ["dbinom"] = @"\binom", ["tbinom"] = @"\binom",
        ["lVert"] = @"\|", ["rVert"] = @"\|", ["lvert"] = "|", ["rvert"] = "|",
        ["implies"] = @"\;\Longrightarrow\;", ["iff"] = @"\;\Longleftrightarrow\;", ["lnot"] = @"\neg ",
        ["coloneqq"] = ":=", ["mathscr"] = @"\mathcal", ["boldsymbol"] = @"\bm", ["operatorname*"] = @"\operatorname",
        ["textbf"] = @"\text", ["textit"] = @"\text", ["textrm"] = @"\text", ["mbox"] = @"\text", ["textnormal"] = @"\text",
        ["bmod"] = @"\;\mathrm{mod}\;", ["overrightarrow"] = @"\vec", ["euro"] = "€", ["prime"] = "′",
        // Only about size or numbering: the formula says the same without them.
        ["big"] = "", ["Big"] = "", ["bigg"] = "", ["Bigg"] = "", ["bigl"] = "", ["bigr"] = "", ["Bigl"] = "", ["Bigr"] = "",
        ["biggl"] = "", ["biggr"] = "", ["Biggl"] = "", ["Biggr"] = "", ["bigm"] = "", ["Bigm"] = "", ["middle"] = "",
        ["nonumber"] = "", ["notag"] = "", ["displaystyle"] = "", ["textstyle"] = "",
    };

    private static readonly Dictionary<string, string> Environments = new()
    {
        ["align"] = "aligned", ["align*"] = "aligned", ["split"] = "aligned", ["gathered"] = "aligned", ["gather"] = "aligned",
        ["gather*"] = "aligned", ["multline"] = "aligned", ["multline*"] = "aligned", ["smallmatrix"] = "matrix", ["equation"] = "", ["equation*"] = "",
    };

    public static string Simplify(string latex)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < latex.Length;)
        {
            char c = latex[i];
            if (c is '\'' or '’' or '′')
            {
                sb.Append('′');   // the font's own prime is already raised
                i++;
                continue;
            }
            if (c != '\\') { sb.Append(c); i++; continue; }

            var name = Command(latex, ref i);
            switch (name)
            {
                case "begin" or "end":
                    var env = Argument(latex, ref i);
                    env = Environments.GetValueOrDefault(env, env);
                    if (env.Length > 0) sb.Append('\\').Append(name).Append('{').Append(env).Append('}');
                    break;
                case "boxed" or "cancel" or "mathop" or "mathrel" or "mathbin":
                    sb.Append('{').Append(Simplify(Argument(latex, ref i))).Append('}');
                    break;
                case "textcolor":
                    Argument(latex, ref i);
                    sb.Append('{').Append(Simplify(Argument(latex, ref i))).Append('}');
                    break;
                case "phantom" or "tag" or "label":
                    Argument(latex, ref i);
                    break;
                case "overset" or "stackrel" or "underset":
                    string mark = Simplify(Argument(latex, ref i)), on = Simplify(Argument(latex, ref i));
                    sb.Append('{').Append(on).Append('}').Append(name == "underset" ? "_{" : "^{").Append(mark).Append('}');
                    break;
                case "pmod":
                    sb.Append(@"\;(\mathrm{mod}\;").Append(Simplify(Argument(latex, ref i))).Append(')');
                    break;
                case "not":
                    var what = Argument(latex, ref i);
                    sb.Append(what switch { "=" => @"\neq ", @"\in" => @"\notin ", _ => @"\not" + what });
                    break;
                default:
                    if (Rewrites.TryGetValue(name, out var better))
                    {
                        sb.Append(better);
                        // "\lnot p" must not become "\negp".
                        if (better.Length > 1 && better[0] == '\\' && char.IsLetter(better[^1]) && i < latex.Length && char.IsLetter(latex[i])) sb.Append(' ');
                    }
                    else sb.Append('\\').Append(name);
                    break;
            }
        }
        return sb.ToString().Trim();
    }

    private static readonly HashSet<string> Relations = new()
    {
        "le", "leq", "ge", "geq", "approx", "equiv", "neq", "ne", "Rightarrow", "Longrightarrow", "implies", "iff", "Leftrightarrow", "sim", "simeq", "cong",
    };

    /// <summary>Ways to write A = B = C as lines under each other, for a formula too
    /// wide for its place; the narrowest comes last. None when it has no = to break at.</summary>
    public static IEnumerable<string> BreakLines(string latex)
    {
        if (latex.Contains(@"\begin", StringComparison.Ordinal) || latex.Contains(@"\\", StringComparison.Ordinal)) yield break;
        var parts = new List<string>();
        int depth = 0, from = 0;
        for (int i = 0; i < latex.Length;)
        {
            int at = i;
            char c = latex[i];
            bool relation = c is '=' or '<' or '>';
            if (c == '\\')
            {
                var name = Command(latex, ref i);
                relation = Relations.Contains(name);
                if (name is "left" or "{") depth++;
                else if (name is "right" or "}") depth--;
                if (name is "left" or "right" && i < latex.Length) { if (latex[i] == '\\') Command(latex, ref i); else i++; }
            }
            else
            {
                i++;
                if (c is '{' or '(' or '[') depth++;
                else if (c is '}' or ')' or ']') depth--;
            }
            if (!relation || depth != 0 || latex[from..at].Trim().Length == 0) continue;
            parts.Add(latex[from..at].Trim());
            from = at;
        }
        parts.Add(latex[from..].Trim());
        if (parts.Count < 2) yield break;
        // The signs under each other, or everything after the first part indented below it.
        if (parts.Count > 2) yield return @"\begin{aligned} " + parts[0] + @"\: & " + string.Join(@" \\ & ", parts.Skip(1)) + @" \end{aligned}";
        yield return @"\begin{aligned} & " + parts[0] + @" \\ & \quad " + string.Join(@" \\ & \quad ", parts.Skip(1)) + @" \end{aligned}";
    }

    // ── As ordinary text ────────────────────────────────────────────────────

    // Letters and signs that stand by themselves.
    private static readonly Dictionary<string, string> Symbols = Table(
        "alpha α beta β gamma γ delta δ epsilon ε varepsilon ε zeta ζ eta η theta θ vartheta ϑ iota ι kappa κ lambda λ mu μ nu ν xi ξ pi π rho ρ sigma σ " +
        "varsigma ς tau τ upsilon υ phi φ varphi φ chi χ psi ψ omega ω Gamma Γ Delta Δ Theta Θ Lambda Λ Xi Ξ Pi Π Sigma Σ Upsilon Υ Phi Φ Psi Ψ Omega Ω " +
        "infty ∞ partial ∂ nabla ∇ int ∫ iint ∬ iiint ∭ oint ∮ oiint ∯ sum ∑ prod ∏ bigcup ⋃ bigcap ⋂ ell ℓ hbar ℏ Re ℜ Im ℑ aleph ℵ " +
        "emptyset ∅ varnothing ∅ forall ∀ exists ∃ neg ¬ lnot ¬ top ⊤ bot ⊥ angle ∠ degree ° prime ′ dots … ldots … cdots … dotsc … dotsb … vdots ⋮ " +
        "langle ⟨ rangle ⟩ lfloor ⌊ rfloor ⌋ lceil ⌈ rceil ⌉ lVert ‖ rVert ‖ Vert ‖ lvert | rvert | vert | | ‖ { { } } % % & & # # $ $ _ _ euro € " +
        "checkmark ✓ square □ blacksquare ■ therefore ∴ because ∵ lbrace { rbrace } backslash \\ colon :");

    // Signs with a space on both sides.
    private static readonly Dictionary<string, string> Operators = Table(
        "cdot · times × div ÷ pm ± mp ∓ ast ∗ star ⋆ bullet • oplus ⊕ otimes ⊗ le ≤ leq ≤ leqslant ≤ ge ≥ geq ≥ geqslant ≥ ne ≠ neq ≠ approx ≈ equiv ≡ " +
        "sim ∼ simeq ≃ cong ≅ propto ∝ ll ≪ gg ≫ in ∈ notin ∉ ni ∋ subset ⊂ subseteq ⊆ supset ⊃ supseteq ⊇ cup ∪ cap ∩ setminus ∖ land ∧ wedge ∧ lor ∨ vee ∨ " +
        "to → rightarrow → longrightarrow → gets ← leftarrow ← mapsto ↦ leftrightarrow ↔ Rightarrow ⇒ Longrightarrow ⇒ implies ⇒ Leftarrow ⇐ " +
        "Leftrightarrow ⇔ Longleftrightarrow ⇔ iff ⇔ perp ⊥ parallel ∥ mid ∣ nmid ∤ models ⊨ vdash ⊢ coloneqq := bmod mod");

    private static readonly HashSet<string> Functions = new(
        ("sin cos tan cot sec csc arcsin arccos arctan sinh cosh tanh coth log ln lg exp lim limsup liminf max min sup inf " +
         "det dim ker deg gcd arg hom Pr").Split(' '));

    private static readonly Dictionary<string, char> Accents = new()
    {
        ["hat"] = '̂', ["widehat"] = '̂', ["vec"] = '⃗', ["overrightarrow"] = '⃗', ["bar"] = '̄', ["overline"] = '̄',
        ["tilde"] = '̃', ["widetilde"] = '̃', ["dot"] = '̇', ["ddot"] = '̈', ["mathring"] = '̊',
    };

    private const string Raised = "0⁰1¹2²3³4⁴5⁵6⁶7⁷8⁸9⁹+⁺-⁻−⁻=⁼(⁽)⁾aᵃbᵇcᶜdᵈeᵉfᶠgᵍhʰiⁱjʲkᵏlˡmᵐnⁿoᵒpᵖrʳsˢtᵗuᵘvᵛwʷxˣyʸzᶻTᵀ′′°°∘°";
    private const string Lowered = "0₀1₁2₂3₃4₄5₅6₆7₇8₈9₉+₊-₋−₋=₌(₍)₎aₐeₑhₕiᵢjⱼkₖlₗmₘnₙoₒpₚrᵣsₛtₜuᵤvᵥxₓ";

    public static string ToText(string latex)
    {
        var t = Text(latex).Replace('-', '−');
        t = Regex.Replace(t, " {2,}", " ");
        t = Regex.Replace(t, @" ?\n ?", "\n");
        return Regex.Replace(t, @" (?=[,;)\]}⟩⌋⌉])|(?<=[(\[⟨⌊⌈]) ", "").Trim();
    }

    private static string Text(string s)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < s.Length;)
        {
            char c = s[i];
            switch (c)
            {
                case '{': sb.Append(Text(Argument(s, ref i))); continue;
                case '}' or '&': i++; continue;
                case '~': sb.Append(' '); i++; continue;
                case '\'' or '’': sb.Append('′'); i++; continue;
                case '^' or '_':
                    i++;
                    // Straight after a sign that has spaces around it, as in ∈_x.
                    while (sb.Length > 0 && sb[^1] == ' ') sb.Length--;
                    sb.Append(Script(Text(Argument(s, ref i)).Trim(), c));
                    continue;
                case '\\': break;
                default: sb.Append(c is '\n' or '\r' or '\t' ? ' ' : c); i++; continue;
            }

            var name = Command(s, ref i);
            if (Operators.TryGetValue(name, out var op)) sb.Append(' ').Append(op).Append(' ');
            else if (name == "circ") sb.Append('∘');
            else if (Symbols.TryGetValue(name, out var symbol))
            {
                sb.Append(symbol);
                // "\pi r" is πr, but "\pi > 3" keeps its spaces.
                int next = i;
                while (next < s.Length && s[next] == ' ') next++;
                if (next < s.Length && char.IsLetter(name[0]) && "=<>+-|".IndexOf(s[next]) < 0) i = next;
            }
            else if (Functions.Contains(name))
            {
                sb.Append(name);
                if (i < s.Length && (char.IsLetterOrDigit(s[i]) || s[i] == '\\')) sb.Append(' ');
            }
            else if (Accents.TryGetValue(name, out var accent))
            {
                var on = Text(Argument(s, ref i)).Trim();
                sb.Append(on);
                if (on.Length == 1) sb.Append(accent);
            }
            else switch (name)
            {
                case "\\": sb.Append('\n'); break;
                case "," or ";" or ":" or " " or "quad" or "qquad": sb.Append(' '); break;
                case "!" or "limits" or "nolimits" or "displaystyle" or "textstyle" or "nonumber" or "notag": break;
                case "frac" or "dfrac" or "tfrac" or "cfrac":
                    string up = Text(Argument(s, ref i)).Trim(), down = Text(Argument(s, ref i)).Trim();
                    sb.Append(Together(up)).Append('/').Append(Together(down));
                    break;
                case "binom":
                    string n = Text(Argument(s, ref i)).Trim(), k = Text(Argument(s, ref i)).Trim();
                    sb.Append("C(").Append(n).Append(", ").Append(k).Append(')');
                    break;
                case "sqrt":
                    var root = "";
                    if (i < s.Length && s[i] == '[' && s.IndexOf(']', i) is > 0 and var close) { root = s[(i + 1)..close]; i = close + 1; }
                    sb.Append(root switch { "" or "2" => "", "3" => "", _ => Script(Text(root), '^') }).Append(root == "3" ? '∛' : '√')
                      .Append(Together(Text(Argument(s, ref i)).Trim()));
                    break;
                case "mathbb":
                    var set = Argument(s, ref i);
                    sb.Append(set switch { "R" => "ℝ", "N" => "ℕ", "Z" => "ℤ", "Q" => "ℚ", "C" => "ℂ", "P" => "ℙ", "E" => "𝔼", "F" => "𝔽", _ => Text(set) });
                    break;
                case "left" or "right":
                    if (i < s.Length && s[i] == '.') i++;
                    break;
                case "begin": sb.Append(Environment(s, ref i)); break;
                case "end" or "phantom" or "tag" or "label" or "color": Argument(s, ref i); break;
                case "textcolor": Argument(s, ref i); sb.Append(Text(Argument(s, ref i))); break;
                case "overset" or "stackrel" or "underset":
                    var mark = Text(Argument(s, ref i));
                    sb.Append(Text(Argument(s, ref i))).Append(Script(mark.Trim(), name == "underset" ? '_' : '^'));
                    break;
                case "pmod": sb.Append(" (mod ").Append(Text(Argument(s, ref i))).Append(')'); break;
                case "not":
                    var what = Argument(s, ref i);
                    sb.Append(what switch { "=" => " ≠ ", @"\in" => " ∉ ", _ => " not " + Text(what) });
                    break;
                case "text" or "textbf" or "textit" or "textrm" or "mbox" or "textnormal":
                    sb.Append(Argument(s, ref i));   // words, not maths
                    break;
                case "mathbf" or "mathrm" or "mathit" or "mathsf" or "mathtt" or "mathcal" or "mathscr" or "mathfrak" or "bm" or "boldsymbol"
                    or "operatorname" or "operatorname*" or "boxed" or "cancel" or "mathop" or "underbrace" or "overbrace" or "underline":
                    sb.Append(Text(Argument(s, ref i)));
                    break;
                default:
                    if (name.Length > 0 && char.IsLetter(name[0]) && !name.StartsWith("big", StringComparison.OrdinalIgnoreCase)) sb.Append(name);
                    break;
            }
        }
        return sb.ToString();
    }

    private static string Environment(string s, ref int i)
    {
        var name = Argument(s, ref i);
        var end = $@"\end{{{name}}}";
        int to = s.IndexOf(end, i, StringComparison.Ordinal);
        if (to < 0) to = s.Length;
        var inside = s[i..to];
        i = Math.Min(s.Length, to + end.Length);
        if (name == "array") { int at = 0; Argument(inside, ref at); inside = inside[at..]; }
        bool grid = name.Contains("matrix", StringComparison.Ordinal) || name is "cases" or "array";
        if (!grid) return Text(inside);
        var rows = inside.Split(@"\\").Select(r => r.Trim()).Where(r => r.Length > 0)
            .Select(r => string.Join(", ", r.Split('&').Select(c => Text(c).Trim())));
        var all = string.Join("; ", rows);
        return name switch { "cases" => "{ " + all, "vmatrix" => "|" + all + "|", "bmatrix" => "[" + all + "]", _ => "(" + all + ")" };
    }

    // Brackets around what would read wrongly next to a / or after a √.
    private static string Together(string t) => t.Length > 1 && t.IndexOfAny(" +-−·/=,<>".ToCharArray()) >= 0 ? "(" + t + ")" : t;

    private static string Script(string t, char kind)
    {
        if (t.Length == 0) return "";
        var map = kind == '^' ? Raised : Lowered;
        var sb = new StringBuilder();
        foreach (var c in t)
        {
            if (c == ' ') continue;
            int at = 0;
            while (at < map.Length && map[at] != c) at += 2;
            if (at >= map.Length) return kind + (t.Length == 1 ? t : "(" + t + ")");
            sb.Append(map[at + 1]);
        }
        return sb.ToString();
    }

    // ── Repairing ───────────────────────────────────────────────────────────

    private static readonly Regex Dollars = new(@"\$[^$]*\$", RegexOptions.Compiled);

    /// <summary>In JSON a backslash has to be doubled. Where the AI forgot that,
    /// "\frac" arrives as a form feed and "rac": this puts the command back.</summary>
    public static string RestoreCommands(string text)
    {
        if (text.IndexOfAny(new[] { '\f', '\b', '\t', '\r', '\n' }) < 0) return text;
        return Dollars.Replace(text, m => Regex.Replace(m.Value, @"[\f\b\t\r](?=[A-Za-z])|\n(?=(?:abla|eq|e|u|eg|ot|otin|i|mid)\b)", c => c.Value[0] switch
        {
            '\f' => @"\f", '\b' => @"\b", '\t' => @"\t", '\r' => @"\r", _ => @"\n",
        }));
    }

    /// <summary>Doubles every backslash that can't be an escape in JSON, such as the one in "\gamma".</summary>
    public static string EscapeForJson(string json)
    {
        var sb = new StringBuilder(json.Length + 16);
        for (int i = 0; i < json.Length; i++)
        {
            sb.Append(json[i]);
            if (json[i] != '\\') continue;
            char next = i + 1 < json.Length ? json[i + 1] : ' ';
            bool fine = next is '"' or '\\' or '/' or 'b' or 'f' or 'n' or 'r' or 't'
                        || (next == 'u' && i + 5 < json.Length && json.Skip(i + 2).Take(4).All(Uri.IsHexDigit));
            if (fine) { sb.Append(next); i++; } else sb.Append('\\');
        }
        return sb.ToString();
    }

    // ── Reading ─────────────────────────────────────────────────────────────

    // i stands on the backslash; afterwards just behind the name.
    private static string Command(string s, ref int i)
    {
        int from = ++i;
        if (i >= s.Length) return "";
        if (!char.IsAsciiLetter(s[i])) { i++; return s[from..i]; }
        while (i < s.Length && char.IsAsciiLetter(s[i])) i++;
        if (i < s.Length && s[i] == '*' && s[from..i] == "operatorname") i++;
        return s[from..i];
    }

    // What belongs to a command: {a group}, one \command or one character.
    private static string Argument(string s, ref int i)
    {
        while (i < s.Length && s[i] == ' ') i++;
        if (i >= s.Length) return "";
        if (s[i] == '\\') { int at = i; Command(s, ref i); return s[at..i]; }
        if (s[i] != '{') return s[i++].ToString();
        int from = ++i, depth = 1;
        for (; i < s.Length; i++)
        {
            if (s[i] == '\\') { i++; continue; }
            if (s[i] == '{') depth++;
            else if (s[i] == '}' && --depth == 0) return s[from..i++];
        }
        i = s.Length;
        return s[from..];
    }

    private static Dictionary<string, string> Table(string pairs)
    {
        var parts = pairs.Split(' ');
        var d = new Dictionary<string, string>();
        for (int i = 0; i + 1 < parts.Length; i += 2) d[parts[i]] = parts[i + 1];
        return d;
    }
}
