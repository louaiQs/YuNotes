using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace YuNotes.Services.Ai;

/// <summary>The AI services YuNotes can use. Stored in settings by number, so
/// new ones go at the end.</summary>
public enum AiProviderKind { None = 0, ChatGpt = 1, Gemini = 2, Claude = 3 }

/// <summary>A model the user can pick. Prices are US dollars per million
/// tokens, used only for the "about this much" estimates.</summary>
public sealed record AiModel(string Id, string Name, string Note, double InPerMillion, double OutPerMillion)
{
    public double Cost(long inTokens, long outTokens) =>
        (inTokens * InPerMillion + outTokens * OutPerMillion) / 1_000_000.0;
}

/// <summary>One piece of a request, in order: some text or a PNG picture.</summary>
public sealed record AiPart(string? Text, byte[]? Png)
{
    public static AiPart Of(string text) => new(text, null);
    public static AiPart Of(byte[] png) => new(null, png);
}

public enum AiEffort { Low, Medium, High }

public sealed class AiRequest
{
    public required string Instructions { get; init; }
    public List<AiPart> Parts { get; init; } = new();
    /// <summary>When set, the answer is JSON in this shape (a JSON Schema in
    /// which every object lists all its properties as required).</summary>
    public JsonObject? Schema { get; init; }
    public AiEffort Effort { get; init; } = AiEffort.Low;
    /// <summary>Room for the model's thinking and its answer together.</summary>
    public int MaxTokens { get; init; } = 16000;

    // Rough size for a cost estimate: four letters a token, and a page-sized
    // picture is around 1,600 tokens with all three services.
    public long EstimatedInputTokens =>
        (Instructions.Length + Parts.Sum(p => p.Text?.Length ?? 0) + (Schema?.ToJsonString().Length ?? 0)) / 4
        + Parts.Count(p => p.Png is not null) * 1600L;
}

public sealed record AiReply(string Text, long InTokens, long OutTokens);

public enum AiProblem
{
    NotConnected, BadKey, NoCredit, PlanLimit, NotEligible, MonthlyLimit, RateLimited,
    Refused, CutOff, ModelMissing, Offline, Busy, Other,
}

/// <summary>Something went wrong in a way worth telling the user about. The
/// message is ready to show; Link, when set, is where they can fix it.</summary>
public sealed class AiException : Exception
{
    public AiProblem Problem { get; }
    public string? LinkText { get; }
    public string? Link { get; }

    public AiException(AiProblem problem, string message, string? linkText = null, string? link = null, Exception? inner = null)
        : base(message, inner)
    {
        Problem = problem;
        LinkText = linkText;
        Link = link;
    }
}

/// <summary>One AI service. Implementations only talk to their own service,
/// with the user's own key or sign-in, and never on their own initiative.</summary>
public interface IAiProvider
{
    /// <summary>Checks that the key or sign-in works, without using paid tokens.</summary>
    Task CheckAsync(CancellationToken ct);

    /// <summary>Sends a request. `onText` gets the answer so far as it arrives
    /// (the whole text each time, on any thread).</summary>
    Task<AiReply> SendAsync(AiModel model, AiRequest request, Action<string>? onText, CancellationToken ct);
}

/// <summary>What the app knows about each service: names, pages and models.</summary>
public static class AiCatalog
{
    public sealed record Info(string Name, string Company, string KeyPage, string BillingPage, string PrivacyPage, AiModel[] Models);

    // The first model is the default. Checked against each service's own price
    // list in December 2026; a model that has since gone gives a clear message
    // and another can be picked in Settings.
    private static readonly Dictionary<AiProviderKind, Info> s_info = new()
    {
        [AiProviderKind.ChatGpt] = new("ChatGPT", "OpenAI",
            "https://platform.openai.com/api-keys",
            "https://platform.openai.com/settings/organization/billing/overview",
            "https://openai.com/policies/privacy-policy/",
            new AiModel[]
            {
                new("gpt-6.2-sol", "GPT-6.2 Sol", "Good at handwriting and maths", 2, 10),
                new("gpt-6.3-astra", "GPT-6.3 Astra", "Most capable, costs more", 8, 40),
                new("gpt-6-luna", "GPT-6 Luna", "Fastest and cheapest", 0.10, 0.50),
            }),
        [AiProviderKind.Gemini] = new("Gemini", "Google",
            "https://aistudio.google.com/apikey",
            "https://aistudio.google.com/usage",
            "https://ai.google.dev/gemini-api/terms",
            new AiModel[]
            {
                new("gemini-4-hydrogen", "Gemini 4 Hydrogen", "Good all-rounder, has a free tier", 1.5, 7.5),
                new("gemini-4-carbon", "Gemini 4 Carbon", "Most capable, paid only", 4, 20),
                new("gemini-3.5-flash-lite", "Gemini 3.5 Flash-Lite", "Fastest and cheapest, has a free tier", 0.30, 2.50),
            }),
        [AiProviderKind.Claude] = new("Claude", "Anthropic",
            "https://platform.claude.com/settings/keys",
            "https://platform.claude.com/settings/billing",
            "https://www.anthropic.com/legal/privacy",
            new AiModel[]
            {
                new("claude-opus-5-5", "Claude Opus 5.5", "Best at handwriting and maths", 4, 20),
                new("claude-sonnet-5-5", "Claude Sonnet 5.5", "Strong, half the price", 2, 10),
                new("claude-haiku-5-5", "Claude Haiku 5.5", "Fastest and cheapest", 0.10, 0.50),
            }),
    };

    public static readonly AiProviderKind[] All = { AiProviderKind.ChatGpt, AiProviderKind.Gemini, AiProviderKind.Claude };

    public static Info For(AiProviderKind kind) => s_info[kind];

    public const string ChatGptUsagePage = "https://chatgpt.com/settings/usage";

    /// <summary>Which service a pasted key belongs to, or None when the text
    /// doesn't look like a key. The services don't promise these shapes, so this
    /// only saves the user a step; whether a key works is found out by trying it.</summary>
    public static AiProviderKind GuessKey(string? text)
    {
        var t = (text ?? "").Trim();
        if (t.Length is < 20 or > 400 || t.Any(c => char.IsWhiteSpace(c) || c > 126)) return AiProviderKind.None;
        if (!t.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')) return AiProviderKind.None;
        if (t.StartsWith("sk-ant-", StringComparison.Ordinal)) return AiProviderKind.Claude;
        if (t.StartsWith("sk-", StringComparison.Ordinal)) return AiProviderKind.ChatGpt;
        if (t.StartsWith("AIza", StringComparison.Ordinal) || t.StartsWith("AQ.", StringComparison.Ordinal)) return AiProviderKind.Gemini;
        return AiProviderKind.None;
    }
}
