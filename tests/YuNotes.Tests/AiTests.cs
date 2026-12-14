using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using YuNotes.Controls;
using YuNotes.Models;
using YuNotes.Services;
using YuNotes.Services.Ai;
using YuNotes.Tools;

namespace YuNotes.Tests;

// The AI features without the network: where keys are kept, signing in with
// ChatGPT, what is sent to each service and how its answer is read. Nothing in
// here contacts a service.
public sealed class AiConnectionTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "yunotes-ai-tests-" + Guid.NewGuid().ToString("N"));
    private string File1 => Path.Combine(_dir, "ai.bin");
    public void Dispose() { try { Directory.Delete(_dir, recursive: true); } catch { } }

    [Fact]
    public void Keys_survive_a_restart_and_are_not_readable_in_the_file()
    {
        const string key = "sk-ant-test-0123456789abcdef";
        new AiCredentials(File1).SetKey(AiProviderKind.Claude, "  " + key + "\n");

        Assert.Equal(key, new AiCredentials(File1).KeyFor(AiProviderKind.Claude));
        Assert.DoesNotContain(key, Encoding.UTF8.GetString(File.ReadAllBytes(File1)));
        Assert.True(new AiCredentials(File1).IsConnected(AiProviderKind.Claude));
        Assert.False(new AiCredentials(File1).IsConnected(AiProviderKind.Gemini));
    }

    [Fact]
    public void A_damaged_file_means_connecting_again_not_a_crash()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(File1, "not encrypted");
        var store = new AiCredentials(File1);
        Assert.False(store.IsConnected(AiProviderKind.ChatGpt));
        store.SetKey(AiProviderKind.ChatGpt, "sk-x");
        Assert.Equal("sk-x", new AiCredentials(File1).KeyFor(AiProviderKind.ChatGpt));
    }

    [Fact]
    public void Signing_out_of_ChatGPT_drops_the_tokens_but_remembers_the_account()
    {
        var store = new AiCredentials(File1);
        store.SaveChatGpt(new ChatGptAccount { ClientId = "app_1", Email = "a@example.com", AccessToken = "at", RefreshToken = "rt", IdToken = "it" });
        Assert.NotNull(store.ChatGpt);
        store.SignOutChatGpt();

        var again = new AiCredentials(File1);
        Assert.Null(again.ChatGpt);
        Assert.Equal("app_1", again.LastChatGpt!.ClientId);
        Assert.Equal("", again.LastChatGpt.RefreshToken + again.LastChatGpt.AccessToken + again.LastChatGpt.IdToken);
    }

    [Fact]
    public void The_host_id_stays_the_same() =>
        Assert.Equal(new AiCredentials(File1).HostId, new AiCredentials(File1).HostId);

    [Fact]
    public void Settings_hold_no_keys()
    {
        var names = typeof(AppSettings).GetProperties().Select(p => p.Name).Where(n => n.StartsWith("Ai", StringComparison.Ordinal));
        Assert.Equal(new[] { "AiEnabled", "AiMonthlyLimit", "AiSeesTape" }, names.OrderBy(n => n, StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("sk-ant-api03-aaaaaaaaaaaaaaaaaaaa", AiProviderKind.Claude)]
    [InlineData("sk-proj-aaaaaaaaaaaaaaaaaaaaaaaa", AiProviderKind.ChatGpt)]
    [InlineData("  AIzaSyAaaaaaaaaaaaaaaaaaaaaaaaa \n", AiProviderKind.Gemini)]
    [InlineData("AQ.Ab8RN6aaaaaaaaaaaaaaaaaaaa", AiProviderKind.Gemini)]
    [InlineData("just some copied sentence with words", AiProviderKind.None)]
    [InlineData("https://example.com/sk-ant-aaaaaaaaaaaa", AiProviderKind.None)]
    [InlineData("sk-short", AiProviderKind.None)]
    [InlineData(null, AiProviderKind.None)]
    public void A_copied_key_is_recognized(string? text, AiProviderKind kind) => Assert.Equal(kind, AiCatalog.GuessKey(text));

    // ── Sign in with ChatGPT ────────────────────────────────────────────────

    [Fact]
    public void The_first_sign_in_asks_for_a_new_client_and_a_later_one_reuses_it()
    {
        var first = ChatGptSignIn.AuthorizeUri(null, "urn:uuid:1", "http://127.0.0.1:5/auth/callback", "st", "no", "verifier").Query;
        Assert.Contains("agent_name_hint=YuNotes", first);
        Assert.Contains("code_challenge_method=S256", first);
        Assert.Contains("code_challenge=" + ChatGptSignIn.Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes("verifier"))), first);
        Assert.DoesNotContain("code_verifier", first);

        var account = new ChatGptAccount { ClientId = "app_9", Email = "a@example.com", IdToken = new string('x', 5000) };
        var later = ChatGptSignIn.AuthorizeUri(account, "urn:uuid:1", "http://127.0.0.1:5/auth/callback", "st", "no", "verifier").Query;
        Assert.Contains("client_id=app_9", later);
        Assert.DoesNotContain("id_token_hint", later);   // too long for a browser address
    }

    [Fact]
    public void The_client_id_cannot_be_swapped()
    {
        Assert.Equal("app_1", ChatGptSignIn.ResolveClientId(null, "app_1"));
        Assert.Equal("app_1", ChatGptSignIn.ResolveClientId("app_1", null));
        Assert.Throws<AiException>(() => ChatGptSignIn.ResolveClientId("app_1", "app_2"));
        Assert.Throws<AiException>(() => ChatGptSignIn.ResolveClientId(null, null));
    }

    [Fact]
    public void Only_the_callback_request_is_read()
    {
        var q = ChatGptSignIn.ParseCallback("GET /auth/callback?code=a%2Bb&state=s HTTP/1.1");
        Assert.Equal("a+b", q!["code"]);
        Assert.Equal("s", q["state"]);
        Assert.Null(ChatGptSignIn.ParseCallback("GET /favicon.ico HTTP/1.1"));
        Assert.Null(ChatGptSignIn.ParseCallback("POST /auth/callback?code=a HTTP/1.1"));
        Assert.Null(ChatGptSignIn.ParseCallback(null));
    }

    [Fact]
    public void An_ID_token_is_only_accepted_when_everything_fits()
    {
        using var rsa = RSA.Create(2048);
        using var other = RSA.Create(2048);
        var now = DateTimeOffset.UtcNow;
        var p = rsa.ExportParameters(false);
        var jwks = new JsonObject
        {
            ["keys"] = new JsonArray(new JsonObject
            {
                ["kid"] = "k1", ["kty"] = "RSA", ["n"] = ChatGptSignIn.Base64Url(p.Modulus!), ["e"] = ChatGptSignIn.Base64Url(p.Exponent!),
            }),
        };
        string Token(RSA signer, string aud = "app_1", string nonce = "n1", string alg = "RS256", string iss = "https://auth.openai.com", int minutes = 10)
        {
            string Part(JsonObject o) => ChatGptSignIn.Base64Url(Encoding.UTF8.GetBytes(o.ToJsonString()));
            var body = Part(new JsonObject { ["alg"] = alg, ["kid"] = "k1" }) + "." + Part(new JsonObject
            {
                ["iss"] = iss, ["aud"] = aud, ["nonce"] = nonce, ["sub"] = "user1", ["exp"] = now.AddMinutes(minutes).ToUnixTimeSeconds(),
            });
            return body + "." + ChatGptSignIn.Base64Url(signer.SignData(Encoding.ASCII.GetBytes(body), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        }
        JsonObject Check(string t) => ChatGptSignIn.ValidateIdToken(t, jwks, "app_1", "n1", now);

        Assert.Equal("user1", (string?)Check(Token(rsa))["sub"]);
        Assert.Throws<AiException>(() => Check(Token(other)));                  // someone else's signature
        Assert.Throws<AiException>(() => Check(Token(rsa, aud: "app_2")));
        Assert.Throws<AiException>(() => Check(Token(rsa, nonce: "n2")));
        Assert.Throws<AiException>(() => Check(Token(rsa, alg: "none")));
        Assert.Throws<AiException>(() => Check(Token(rsa, iss: "https://example.com")));
        Assert.Throws<AiException>(() => Check(Token(rsa, minutes: -10)));
        Assert.Throws<AiException>(() => Check("a.b"));
    }

    // ── What is sent ────────────────────────────────────────────────────────

    private static AiRequest Sample() => new()
    {
        Instructions = "Do it.",
        Parts = { AiPart.Of("hello"), AiPart.Of(new byte[] { 1, 2, 3 }) },
        Schema = new JsonObject { ["type"] = "object" },
        Effort = AiEffort.Medium,
        MaxTokens = 1234,
    };

    [Fact]
    public void OpenAI_gets_text_picture_and_answer_format()
    {
        var key = OpenAiProvider.BuildBody("m", Sample(), plan: false);
        Assert.False((bool)key["store"]!);
        Assert.Equal(1234, (int)key["max_output_tokens"]!);
        Assert.Equal("medium", (string?)key["reasoning"]!["effort"]);
        Assert.Equal("data:image/png;base64,AQID", (string?)key["input"]![0]!["content"]![1]!["image_url"]);
        Assert.Equal("json_schema", (string?)key["text"]!["format"]!["type"]);

        var plan = OpenAiProvider.BuildBody("m", Sample(), plan: true, schemaInText: true);
        Assert.False(plan.ContainsKey("max_output_tokens"));
        Assert.False(plan.ContainsKey("text"));
        Assert.Contains("JSON Schema", (string?)plan["instructions"]);
    }

    [Fact]
    public void Gemini_gets_text_picture_and_answer_format()
    {
        var b = GeminiProvider.BuildBody(Sample());
        Assert.Equal("AQID", (string?)b["contents"]![0]!["parts"]![1]!["inlineData"]!["data"]);
        Assert.Equal("application/json", (string?)b["generationConfig"]!["responseMimeType"]);
        Assert.Equal("Do it.", (string?)b["systemInstruction"]!["parts"]![0]!["text"]);
    }

    [Fact]
    public void Claude_gets_text_picture_and_answer_format()
    {
        string Body(string model) => JsonSerializer.Serialize(ClaudeProvider.Build(model, Sample()).RawBodyData);
        var opus = JsonNode.Parse(Body("claude-opus-5-5"))!;
        Assert.Equal("AQID", (string?)opus["messages"]![0]!["content"]![1]!["source"]!["data"]);
        Assert.Equal("json_schema", (string?)opus["output_config"]!["format"]!["type"]);
        Assert.Equal("medium", (string?)opus["output_config"]!["effort"]);
        Assert.Equal("default", (string?)opus["fallbacks"]);
        Assert.Null(opus["thinking"]);
        Assert.Null(JsonNode.Parse(Body("claude-haiku-5-5"))!["fallbacks"]);   // it has none
    }

    // ── What comes back ─────────────────────────────────────────────────────

    private static IAsyncEnumerable<JsonObject> Events(string sse) =>
        AiHttp.ReadEventsAsync(new MemoryStream(Encoding.UTF8.GetBytes(sse)), CancellationToken.None);

    [Fact]
    public async Task An_event_stream_is_read_whatever_its_line_breaks()
    {
        var all = new List<JsonObject>();
        await foreach (var e in Events("event: x\r\ndata: {\"a\":1}\r\n\r\n: comment\n\ndata: {\"a\":\ndata: 2}\n\ndata: [DONE]\n\ndata:{\"a\":3}")) all.Add(e);
        Assert.Equal(new[] { 1, 2, 3 }, all.Select(e => (int)e["a"]!));
    }

    [Fact]
    public async Task OpenAI_answers_arrive_piece_by_piece()
    {
        var seen = new List<string>();
        var r = await OpenAiProvider.ReadAsync(Events(
            "data: {\"type\":\"response.output_text.delta\",\"delta\":\"Hel\"}\n\ndata: {\"type\":\"response.output_text.delta\",\"delta\":\"lo\"}\n\n" +
            "data: {\"type\":\"response.completed\",\"response\":{\"usage\":{\"input_tokens\":7,\"output_tokens\":2}}}\n\n"), seen.Add, plan: false);
        Assert.Equal(new AiReply("Hello", 7, 2), r);
        Assert.Equal(new[] { "Hel", "Hello" }, seen);
    }

    [Fact]
    public async Task A_dropped_connection_is_not_taken_for_an_answer()
    {
        var a = await Assert.ThrowsAsync<AiException>(() => OpenAiProvider.ReadAsync(
            Events("data: {\"type\":\"response.output_text.delta\",\"delta\":\"Hel\"}\n\n"), null, plan: false));
        Assert.Equal(AiProblem.Offline, a.Problem);
        var b = await Assert.ThrowsAsync<AiException>(() => GeminiProvider.ReadAsync(
            Events("data: {\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"Hel\"}]}}]}\n\n"), null));
        Assert.Equal(AiProblem.Offline, b.Problem);
    }

    [Fact]
    public async Task Gemini_answers_leave_out_the_thinking()
    {
        var r = await GeminiProvider.ReadAsync(Events(
            "data: {\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"hmm\",\"thought\":true},{\"text\":\"4\"}]}}]}\n\n" +
            "data: {\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"2\"}]},\"finishReason\":\"STOP\"}],\"usageMetadata\":{\"promptTokenCount\":5,\"candidatesTokenCount\":1,\"thoughtsTokenCount\":3}}\n\n"), null);
        Assert.Equal(new AiReply("42", 5, 4), r);
    }

    [Theory]
    [InlineData("subscription_sharing_usage_limit_exceeded", 429, AiProblem.PlanLimit)]
    [InlineData("subscription_sharing_user_not_eligible", 403, AiProblem.NotEligible)]
    [InlineData("insufficient_quota", 429, AiProblem.NoCredit)]
    [InlineData("rate_limit_exceeded", 429, AiProblem.RateLimited)]
    [InlineData("invalid_api_key", 401, AiProblem.BadKey)]
    [InlineData("", 503, AiProblem.Busy)]
    public void OpenAI_problems_are_told_apart(string code, int status, AiProblem problem)
    {
        var ex = OpenAiProvider.Problem(status, new JsonObject { ["error"] = new JsonObject { ["code"] = code } }, plan: false);
        Assert.Equal(problem, ex.Problem);
        if (problem is AiProblem.PlanLimit) Assert.Equal(AiCatalog.ChatGptUsagePage, ex.Link);
    }

    [Fact]
    public void Google_answers_a_wrong_key_with_400()
    {
        var body = new JsonObject { ["error"] = new JsonObject { ["message"] = "API key not valid. Please pass a valid API key." } };
        Assert.Equal(AiProblem.BadKey, GeminiProvider.Problem(400, body).Problem);
        Assert.Equal(AiProblem.Other, GeminiProvider.Problem(400, null).Problem);
    }
}

// Working out what is on a page, and turning answers into something to place.
public sealed class AiStudyTests
{
    private static TextBox Word(string t, float x, float y, float w = 60, float h = 30) => new() { T = t, X = x, Y = y, W = w, H = h };

    // Two lines: "Force equals mass" / "Energy is kept"
    private static List<AiWord> Page(int page = 0, int first = 1, params Bbox[] tape) => AiWords.Build(page, new[]
    {
        Word("kept", 260, 100), Word("Force", 100, 40), Word("mass", 260, 42), Word("equals", 180, 38), Word("Energy", 100, 102), Word("is", 180, 99),
    }, Array.Empty<Bbox>(), tape, first);

    [Fact]
    public void Words_are_numbered_in_reading_order()
    {
        var words = Page(first: 10);
        Assert.Equal("10:Force 11:equals 12:mass\n13:Energy 14:is 15:kept", AiWords.Describe(words));
        Assert.Equal(new[] { 0, 0, 0, 1, 1, 1 }, words.Select(w => w.Line));
    }

    [Fact]
    public void Words_under_tape_are_never_listed()
    {
        var words = Page(0, 1, new Bbox(255, 38, 70, 40));
        Assert.DoesNotContain(words, w => w.Text == "mass");
        Assert.Equal(5, words.Count);
    }

    [Fact]
    public void Ink_that_no_word_accounts_for_shows_as_unread()
    {
        var strokes = new[] { new Bbox(102, 45, 50, 20), new Bbox(400, 40, 14, 28), new Bbox(418, 42, 14, 26) };
        var words = AiWords.Build(0, new[] { Word("Force", 100, 40), Word("equals", 180, 38), Word("mass", 260, 42) }, strokes, Array.Empty<Bbox>(), 1);
        var unread = Assert.Single(words, w => w.Text == AiWords.Unread);
        Assert.Equal(400, unread.Box.X);
        Assert.Equal(32, unread.Box.W);
    }

    [Fact]
    public void Tape_covers_each_line_on_its_own()
    {
        var boxes = AiWords.Cover(Page(), 3, 4);   // "mass" / "Energy"
        Assert.Equal(2, boxes.Count);
        Assert.Equal(260, boxes[0].X);
        Assert.Equal(100, boxes[1].X);

        var joined = Assert.Single(AiWords.Cover(Page(), 1, 2));
        Assert.Equal(100, joined.X);
        Assert.Equal(240, joined.Right);
        Assert.Empty(AiWords.Cover(Page(), 90, 91));

        // As tall as its line: a short word's own box can miss an apostrophe.
        var small = new[] { new AiWord(1, 0, 0, "tall", new Bbox(0, 10, 50, 30)), new AiWord(2, 0, 0, "u'", new Bbox(60, 22, 10, 12)) };
        var strip = Assert.Single(AiWords.Cover(small, 2, 2));
        Assert.Equal((10, 40), (strip.Y, strip.Bottom));
    }

    [Fact]
    public void Study_cards_that_make_no_sense_are_dropped()
    {
        var words = Page().Concat(Page(1, 7)).ToList();
        var cards = AiTasks.ReadStudyCards("""
            ```json
            {"cards":[
              {"question":"What times acceleration?","answer":"mass","first":3,"last":3},
              {"question":"Again","answer":"mass","first":3,"last":3},
              {"question":"Across pages","answer":"x","first":6,"last":7},
              {"question":"Not there","answer":"x","first":40,"last":41},
              {"question":"","answer":"x","first":1,"last":1},
              {"question":"Reversed","answer":"is kept","first":12,"last":11}
            ]}
            ```
            """, words);
        Assert.Equal(new[] { "What times acceleration?", "Reversed" }, cards.Select(c => c.Question));
        Assert.Equal((1, 11, 12), (cards[1].Page, cards[1].First, cards[1].Last));
    }

    [Fact]
    public void Checked_work_never_hides_a_mistake()
    {
        var check = AiTasks.ReadWorkCheck("""
            {"is_work":true,"hint":"Look at the sign.","fix":"x = 2","lines":[
              {"line":2,"verdict":"wrong","note":"sign"},{"line":1,"verdict":"right","note":""},{"line":9,"verdict":"right","note":""},{"line":3,"verdict":"odd","note":""}]}
            """, 3);
        Assert.True(check.IsWork);
        Assert.Equal(new[] { LineVerdict.Right, LineVerdict.Wrong, LineVerdict.Unsure }, check.Lines.Select(l => l.Verdict));

        // A mistake on a line that isn't known here still counts, and so does one
        // on a line named twice. A line that wasn't mentioned wasn't checked.
        static LineVerdict[] Verdicts(string lines, int count) =>
            AiTasks.ReadWorkCheck("{\"is_work\":true,\"hint\":\"\",\"fix\":\"\",\"lines\":[" + lines + "]}", count).Lines.Select(l => l.Verdict).ToArray();
        Assert.Equal(new[] { LineVerdict.Right, LineVerdict.Wrong }, Verdicts("""{"line":1,"verdict":"right","note":""},{"line":2,"verdict":"wrong","note":""}""", 1));
        Assert.Equal(new[] { LineVerdict.Wrong }, Verdicts("""{"line":1,"verdict":"right","note":""},{"line":1,"verdict":"wrong","note":""}""", 1));
        Assert.Equal(new[] { LineVerdict.Right, LineVerdict.Unsure }, Verdicts("""{"line":1,"verdict":"right","note":""}""", 2));

        Assert.False(AiTasks.ReadWorkCheck("{\"is_work\":false,\"lines\":[],\"hint\":\"\",\"fix\":\"\"}", 3).IsWork);
    }

    [Fact]
    public void Answers_are_read_as_paragraphs_lists_and_formulas()
    {
        var text = "Yes, **−8π** is correct. [1]\n\nWhat to fix:\n- Use a dot [2]\n- Not a * b_1\n1. First\n> F · γ′ = −4\n## Note\nSee [7]";
        var b = AiText.Parse(text, 2);
        Assert.Equal(new[] { AiBlockKind.Text, AiBlockKind.Text, AiBlockKind.Bullet, AiBlockKind.Bullet, AiBlockKind.Step, AiBlockKind.Formula, AiBlockKind.Text, AiBlockKind.Text },
                     b.Select(x => x.Kind));
        Assert.Equal(new[] { new AiRun("Yes, "), new AiRun("−8π", true), new AiRun(" is correct."), new AiRun("[1]", false, 1) }, b[0].Runs);
        Assert.Equal("Not a * b_1", Assert.Single(b[3].Runs).Text);
        Assert.True(Assert.Single(b[6].Runs).Bold);
        Assert.Equal("See [7]", Assert.Single(b[7].Runs).Text);   // no such source: left as written
        Assert.Equal("Yes, −8π is correct.\n\nWhat to fix:\n\n• Use a dot\n• Not a * b_1\n\n1. First\n\nF · γ′ = −4\n\nNote\n\nSee [7]", AiText.Plain(text, 2));

        // Half an answer, while it is still coming in, and things that only look like marks.
        Assert.Equal(new[] { new AiRun("It is "), new AiRun("half", true) }, Assert.Single(AiText.Parse("It is **half")).Runs);
        Assert.Equal(AiBlockKind.Text, Assert.Single(AiText.Parse("-8π is right")).Kind);
        Assert.Equal(AiBlockKind.Text, Assert.Single(AiText.Parse("3.5 m")).Kind);
        Assert.Empty(AiText.Parse("\n \n"));
    }

    [Fact]
    public void Formulas_in_answers_are_found()
    {
        var p = Assert.Single(AiText.Parse("**Use $\\gamma'(t)$** for $t \\in [0, 1]$ [1]. It costs $5 to $10.", 1));
        Assert.Equal(new[]
        {
            new AiRun("Use ", true), new AiRun("\\gamma'(t)", true, Math: true), new AiRun(" for "), new AiRun("t \\in [0, 1]", Math: true),
            new AiRun("."), new AiRun("[1]", false, 1), new AiRun(" It costs $5 to $10."),
        }, p.Runs);

        // The other ways models write maths, also over several lines.
        var b = AiText.Parse("So \\(x^2\\) and\n\\[\n x = 1.\n\\]\n> $$y = 2$$\nDone");
        Assert.Equal(new[] { AiBlockKind.Text, AiBlockKind.Formula, AiBlockKind.Formula, AiBlockKind.Text }, b.Select(x => x.Kind));
        Assert.Equal("x = 1", AiText.OnlyFormula(b[1]));
        Assert.Equal("y = 2", AiText.OnlyFormula(b[2]));
        Assert.Null(AiText.OnlyFormula(AiText.Parse("> so $x = 1$")[0]));
        Assert.Equal("So x² and\n\nx = 1.\ny = 2\n\nDone", AiText.Plain("So \\(x^2\\) and\n\\[\n x = 1.\n\\]\n> $$y = 2$$\nDone"));

        Assert.Equal("We get ", AiText.Arrived("We get $\\frac{1"));
        Assert.Equal("Let $x$ be", AiText.Arrived("Let $x$ be"));

        Assert.Equal(new (string?, string)[] { (null, "First:"), ("x^2", "x²"), (null, "Then.") }, AiText.Pieces("First:\n> $x^2$\nThen."));
    }

    [Fact]
    public void An_interval_in_a_formula_is_not_a_source()
    {
        var a = AiTasks.ReadAnswer("""{"found":true,"answer":"Take $t \\in [1, 2]$ and $x[1]$ [2]."}""", Page());
        Assert.Equal("Take $t \\in [1, 2]$ and $x[1]$ [1].", a.Answer);
        Assert.Equal(new NoteSource(1, 1), Assert.Single(a.Sources));
    }

    [Theory]
    [InlineData(@"\gamma'(t) \cdot \mathbf{F} = -4", "γ′(t) · F = −4")]
    [InlineData(@"x = \frac{-b \pm \sqrt{b^2 - 4ac}}{2a}", "x = (−b ± √(b² − 4ac))/2a")]
    [InlineData(@"\int_0^{2\pi} \sin t \, dt", "∫₀^(2π) sin t dt")]
    [InlineData(@"\begin{pmatrix} 1 & 2 \\ 3 & 4 \end{pmatrix}", "(1, 2; 3, 4)")]
    [InlineData(@"\varepsilon > 0, x \in \mathbb{R}^n", "ε > 0, x ∈ ℝⁿ")]
    [InlineData(@"\text{für alle } x_{n+1}", "für alle xₙ₊₁")]
    [InlineData(@"\frac{a", "a/")]   // cut off: no crash
    public void Formulas_can_be_written_as_text(string latex, string text) => Assert.Equal(text, AiLatex.ToText(latex));

    [Theory]
    [InlineData(@"\oint_C \mathbf{F} \cdot d\mathbf{r} = \iint_S (\nabla \times \mathbf{F}) \cdot \hat{n}\, dS")]
    [InlineData(@"f'(x) = y''^2 + \dfrac{1}{2}")]
    [InlineData(@"\begin{align} a &= b \\ &= c \end{align}")]
    [InlineData(@"\left\lVert v \right\rVert \implies \boxed{x = 2} \pmod{5}")]
    [InlineData(@"\bigl( x \bigr) \overset{!}{=} \textbf{ja} \operatorname*{argmin}_x")]
    public void Common_formulas_are_typeset(string latex)
    {
        var d = AiMath.Draw(latex, 16, display: true);
        Assert.NotNull(d);
        Assert.StartsWith("M", d!.Path);
        Assert.InRange(d.Baseline, 1, d.Height);
    }

    [Theory]
    [InlineData(@"\underbrace{a+b}_{n}")]
    [InlineData(@"\frac{a")]
    [InlineData(@"\nonsense{x}")]
    public void What_cannot_be_typeset_is_left_to_the_text(string latex) => Assert.Null(AiMath.Draw(latex, 16, display: true));

    [Fact]
    public void A_wide_formula_goes_over_several_lines()
    {
        const string latex = @"\int_0^{2\pi} F(\gamma(t)) \cdot \gamma'(t)\, dt = \int_0^{2\pi} (-4\sin^2 t - 4\cos^2 t)\, dt = -8\pi";
        var one = AiMath.Draw(latex, 16, display: true)!;
        var fitted = AiMath.Fit(latex, 16, 300)!;
        Assert.True(one.Width > 300 && fitted.Width <= 300 && fitted.Height > one.Height);
        Assert.Same(one, AiMath.Fit(latex, 16, 2000));
        Assert.Empty(AiLatex.BreakLines(@"f(x = 1) + \sqrt{a = b}"));   // only inside brackets
    }

    [Fact]
    public void Maths_survives_JSON_with_single_backslashes()
    {
        // \g is no JSON escape; \f, \t and \n are, and would eat the first letter.
        var s = AiTasks.ReadSummary("""{"key_ideas":["$\gamma \frac{a}{b} \theta \neq \beta$"],"formulas":[],"review":[]}""");
        Assert.Equal(@"$\gamma \frac{a}{b} \theta \neq \beta$", Assert.Single(s.KeyIdeas));
        s = AiTasks.ReadSummary("""{"key_ideas":["Two\nlines, $\\gamma \\nu$"],"formulas":[],"review":[]}""");
        Assert.Equal("Two\nlines, $\\gamma \\nu$", Assert.Single(s.KeyIdeas));
    }

    [Fact]
    public void Cited_lines_become_sources_in_the_order_they_come_up()
    {
        // Lines 1 to 4: two on each of two pages.
        var words = Page().Concat(Page(1, 7).Select(w => w with { Line = w.Line + 2 })).ToList();
        (string, NoteSource[]) Read(string answer)
        {
            var a = AiTasks.ReadAnswer("{\"found\":true,\"answer\":\"" + answer + "\"}", words);
            return (a.Answer, a.Sources.ToArray());
        }
        var (text, sources) = Read("Energy is kept [2]. Force is mass [1], as said [2].");
        Assert.Equal("Energy is kept [1]. Force is mass [2], as said [1].", text);
        Assert.Equal(new[] { new NoteSource(1, 1), new NoteSource(0, 0) }, sources);

        (text, sources) = Read("Both [1, 4]. Together [3–4]. Again [4].");
        Assert.Equal("Both [1][2]. Together [3]. Again [2].", text);
        Assert.Equal(new[] { new NoteSource(0, 0), new NoteSource(3, 3), new NoteSource(2, 3) }, sources);

        // A line that doesn't exist, and a stretch over two pages.
        (text, sources) = Read("No such line [99]. Two pages [2-3].");
        Assert.Equal("No such line. Two pages [1].", text);
        Assert.Equal(new[] { new NoteSource(1, 1) }, sources);

        var none = AiTasks.ReadAnswer("{\"found\":false,\"answer\":\"Your notes don't say [1].\"}", words);
        Assert.False(none.Found);
        Assert.Empty(none.Sources);
    }

    [Fact]
    public void A_full_stop_stands_before_the_source_number()
    {
        string Shown(string text) => string.Concat(AiText.Parse(text, 2).SelectMany(b => b.Runs).Select(r => r.Text));
        Assert.Equal("Right.[1][2] Yes,[1] and no.", Shown("Right [1][2]. Yes [1], and no."));
        Assert.Equal("It is x.[1]", Shown("It is $x$ [1]."));
    }

    [Fact]
    public void The_indent_of_a_continued_line_counts_for_the_width()
    {
        var d = AiMath.Fit(@"\mathbf{F}(\gamma(t)) \cdot \gamma'(t) = -4\sin^2 t - 4\cos^2 t - 4\cos t \sin t", 16, 299)!;
        double right = System.Text.RegularExpressions.Regex.Matches(d.Path, @"(-?[\d.]+),")
            .Max(m => double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture));
        Assert.InRange(right, 1, d.Width);
    }

    [Fact]
    public void An_answer_can_be_read_while_it_is_written()
    {
        const string whole = """{"found":true,"answer":"Yes, it is $\\frac{1}{2}$ [2].\n\nA \"dot\", not a **cross** [1, 2]. \u00dcber $\\gamma$."}""";
        var words = Page();
        var end = AiTasks.ReadAnswer(whole, words);
        string before = "";
        for (int n = 0; n <= whole.Length; n++)
        {
            if (AiTasks.ReadAnswerSoFar(whole[..n], words) is not { } now) { Assert.Equal("", before); continue; }
            // Never something that has to be taken back, such as half a formula or number.
            Assert.StartsWith(now.Answer, end.Answer);
            Assert.True(now.Answer.Length >= before.TrimEnd().Length - 1, now.Answer);
            Assert.Equal(end.Sources.Take(now.Sources.Count), now.Sources);
            Assert.DoesNotMatch(@"\[[^\]]*$|\\u", now.Answer);
            before = now.Answer;
        }
        Assert.Equal(end.Answer, before);
        Assert.Null(AiTasks.ReadAnswerSoFar("""{"found":false,"ans""", words));
    }

    [Fact]
    public void One_broken_word_does_not_merge_the_lines_below_it()
    {
        // Windows once read a word whose box went over the whole exercise.
        var words = Enumerable.Range(0, 6).Select(i => Word("line" + i, 100, 100 + i * 60, 200)).Append(Word("Cylinder", 90, 40, 600, 500));
        var strokes = new[] { new Bbox(90, 40, 120, 30), new Bbox(670, 300, 20, 30) };
        var lines = AiWords.LineBoxes(AiWords.Build(0, words, strokes, Array.Empty<Bbox>(), 1));
        Assert.Equal(8, lines.Count);   // the six lines, and what the broken word was made of
        Assert.All(lines, l => Assert.Equal(30, l.Box.H));
    }

    [Fact]
    public void A_matrix_is_one_line_and_an_accent_joins_none()
    {
        var words = new[]
        {
            Word("y=", 100, 130, 50), Word("(", 160, 90, 15, 110), Word("a", 180, 95), Word("b", 180, 130), Word("c", 180, 165), Word(")", 245, 90, 15, 110),
            Word("next", 100, 230), Word("-", 170, 243, 20, 3), Word("one", 200, 230),
            Word("dot", 100, 265), Word("'", 130, 259, 4, 5),   // between two lines: goes to one of them
            Word("far", 900, 230),
        };
        var lines = AiWords.Build(0, words, Array.Empty<Bbox>(), Array.Empty<Bbox>(), 1).GroupBy(w => w.Line)
                           .Select(l => string.Join(" ", l.Select(w => w.Text).OrderBy(x => x, StringComparer.Ordinal))).ToList();
        Assert.Equal(new[] { "( ) a b c y=", "' - next one", "far", "dot" }, lines);

        // Print and writing beside it stay apart, so each can be shown on its own.
        var mixed = new[] { Word("print", 100, 100), new TextBox { T = "ink", K = TextSource.Pdf, X = 165, Y = 100, W = 60, H = 30 } };
        Assert.Equal(2, AiWords.LineBoxes(AiWords.Build(0, mixed, Array.Empty<Bbox>(), Array.Empty<Bbox>(), 1)).Count);
    }

    [Fact]
    public void A_tall_page_is_cut_between_lines()
    {
        var one = new[] { (0, new Bbox(0, 1800, 500, 100)) };
        var parts = YuNotes.Controls.PageCanvas.AiPageParts(1240, 3786, one);
        Assert.Equal(2, parts.Count);
        Assert.Equal(1798, parts[0].Bottom);
        Assert.Equal((0, 3786), (parts[0].Top, parts[^1].Bottom));
        Assert.Equal(parts[0].Bottom, parts[1].Top);
        Assert.Single(YuNotes.Controls.PageCanvas.AiPageParts(1240, 1754, one));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Sorry, I can't.")]
    [InlineData("{\"key_ideas\":[],\"formulas\":[],\"review\":[]}")]
    public void An_unreadable_summary_is_an_error_not_an_empty_page(string answer) =>
        Assert.Throws<AiException>(() => AiTasks.ReadSummary(answer));

    [Fact]
    public void Every_request_has_a_closed_answer_format()
    {
        var png = new byte[] { 1 };
        var pages = new[] { new AiPage("Page 1", new[] { png }, Page()) };
        foreach (var r in new[] { AiTasks.StudyCards(pages), AiTasks.CheckWork(png, Page()), AiTasks.MakeTable(png, Page()), AiTasks.Ask("q", pages, Array.Empty<(string, string)>()), AiTasks.Summary(pages) })
            CheckClosed(r.Schema!);

        // All three services want every property required and no others allowed.
        static void CheckClosed(JsonNode node)
        {
            if ((string?)node["type"] == "array") { CheckClosed(node["items"]!); return; }
            if ((string?)node["type"] != "object") return;
            Assert.False((bool)node["additionalProperties"]!);
            Assert.Equal(node["properties"]!.AsObject().Select(p => p.Key), node["required"]!.AsArray().Select(n => (string?)n));
            foreach (var (_, child) in node["properties"]!.AsObject()) CheckClosed(child!);
        }
    }

    [Fact]
    public void The_page_about_the_question_comes_first()
    {
        var pages = new[]
        {
            (Title: "Biology", Words: "The cell has a nucleus and the page is long"),
            (Title: "Maths", Words: "The derivative of a product uses the product rule"),
            (Title: "Maths", Words: "Integrals undo derivatives"),
        };
        var found = AiPageFinder.Rank("What is the product rule for derivatives?", pages, p => p.Words.Split(' '), p => p.Title, 5);
        Assert.Equal(2, found.Count);
        Assert.StartsWith("The derivative", found[0].Words);
        Assert.Empty(AiPageFinder.Rank("What is this?", pages, p => p.Words.Split(' '), p => p.Title, 5));
    }

    [Fact]
    public void The_page_in_view_is_read_first_in_a_long_note()
    {
        // Pages 1 to 12; every other one is about the question, the one in view is not.
        var pages = Enumerable.Range(0, 12).Select(i => (Index: i, Words: i % 2 == 0 ? "the product rule" : "something else")).ToList();
        List<int> Pick(string question, int here) =>
            AiPageFinder.Pick(question, pages, p => p.Words.Split(' '), p => p.Index, here, 8).Select(p => p.Index).ToList();

        var picked = Pick("Is the product rule right on this page?", 5);
        Assert.Equal(5, picked[0]);
        Assert.Equal(new[] { 0, 2, 4, 6, 8, 10 }, picked.Skip(1).Take(6).OrderBy(i => i));
        Assert.Equal(8, picked.Distinct().Count());
        Assert.Equal(new[] { 11, 10, 9, 8, 7, 6, 5, 4 }, Pick("Is this right?", 11));   // nothing to go by: those close by

        pages.RemoveAt(5);   // an empty page isn't sent
        Assert.Equal(0, Pick("product rule", 5)[0] % 2);
    }

    [Fact]
    public void The_order_of_the_pages_is_said_in_words()
    {
        Assert.Equal("Read page 4 first, then 2, 7 and 9.", AiPageFinder.Read(new[] { 3, 1, 6, 8 }));
        Assert.Equal("Read page 1 first, then 2.", AiPageFinder.Read(new[] { 0, 1 }));
        Assert.Equal("Read page 3.", AiPageFinder.Read(new[] { 2 }));

        Assert.Equal(("Reads page 1 first, the one you're on, then the rest of this note.", "Page 1 first"), AiPageFinder.Plan(false, 0, 3, 8));
        Assert.Contains("then 7 more", AiPageFinder.Plan(false, 3, 20, 8).Sentence);
        Assert.Equal("Best matches first", AiPageFinder.Plan(false, null, 20, 8).Short);
        Assert.Equal("Best matches first", AiPageFinder.Plan(true, 3, 20, 8).Short);
        Assert.Equal("", AiPageFinder.Plan(false, 0, 1, 8).Short);
    }

    [Fact]
    public void A_text_box_goes_where_there_is_room()
    {
        var selection = new Bbox(100, 100, 300, 50);
        var free = InkCanvasControl.FindSpot(selection, 200, 80, 1000, 1400, Array.Empty<Bbox>());
        Assert.Equal((100, 164), free);

        var below = new Bbox(90, 160, 320, 200);
        var right = InkCanvasControl.FindSpot(selection, 200, 80, 1000, 1400, new[] { selection, below });
        Assert.Equal((414, 100), right);

        // Everything taken: still on the page.
        var (x, y) = InkCanvasControl.FindSpot(new Bbox(900, 1350, 90, 40), 200, 80, 1000, 1400, new[] { new Bbox(0, 0, 1000, 1400) });
        Assert.InRange(x, 0, 800);
        Assert.InRange(y, 0, 1320);
    }
}
