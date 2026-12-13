using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace YuNotes.Services.Ai;

/// <summary>Gemini, through Google's generateContent API with the user's own key.</summary>
public sealed class GeminiProvider : IAiProvider
{
    private const string BaseUrl = "https://generativelanguage.googleapis.com/v1beta";
    private readonly string _key;

    public GeminiProvider(string key) => _key = key;

    // The key goes in a header, never in the address, where it would end up in logs.
    private HttpRequestMessage Request(HttpMethod method, string path)
    {
        var r = new HttpRequestMessage(method, BaseUrl + path);
        r.Headers.TryAddWithoutValidation("x-goog-api-key", _key);
        return r;
    }

    public async Task CheckAsync(CancellationToken ct)
    {
        using var request = Request(HttpMethod.Get, "/models?pageSize=1");
        using var response = await AiHttp.SendAsync(request, stream: false, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw Problem((int)response.StatusCode, await AiHttp.BodyAsync(response, ct).ConfigureAwait(false));
    }

    public async Task<AiReply> SendAsync(AiModel model, AiRequest request, Action<string>? onText, CancellationToken ct)
    {
        using var http = Request(HttpMethod.Post, $"/models/{model.Id}:streamGenerateContent?alt=sse");
        http.Content = AiHttp.Json(BuildBody(request));
        using var response = await AiHttp.SendAsync(http, stream: true, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw Problem((int)response.StatusCode, await AiHttp.BodyAsync(response, ct).ConfigureAwait(false));
        return await ReadAsync(AiHttp.EventsAsync(response, ct), onText).ConfigureAwait(false);
    }

    internal static JsonObject BuildBody(AiRequest r)
    {
        var parts = new JsonArray();
        foreach (var p in r.Parts)
            parts.Add(p.Png is { } png
                ? new JsonObject { ["inlineData"] = new JsonObject { ["mimeType"] = "image/png", ["data"] = Convert.ToBase64String(png) } }
                : new JsonObject { ["text"] = p.Text });
        var config = new JsonObject
        {
            ["maxOutputTokens"] = r.MaxTokens,
            ["thinkingConfig"] = new JsonObject { ["thinkingLevel"] = r.Effort.ToString().ToUpperInvariant() },
        };
        if (r.Schema is not null)
        {
            config["responseMimeType"] = "application/json";
            config["responseJsonSchema"] = r.Schema.DeepClone();
        }
        return new JsonObject
        {
            ["systemInstruction"] = new JsonObject { ["parts"] = new JsonArray(new JsonObject { ["text"] = r.Instructions }) },
            ["contents"] = new JsonArray(new JsonObject { ["role"] = "user", ["parts"] = parts }),
            ["generationConfig"] = config,
        };
    }

    internal static async Task<AiReply> ReadAsync(IAsyncEnumerable<JsonObject> events, Action<string>? onText)
    {
        var text = new StringBuilder();
        long input = 0, output = 0;
        string finish = "";
        await foreach (var e in events.ConfigureAwait(false))
        {
            if (e["error"] is not null) throw Problem((int)AiHttp.Num(AiHttp.At(e, "error", "code")), e);
            if (AiHttp.Str(AiHttp.At(e, "promptFeedback", "blockReason")).Length > 0) throw Refused();
            if (e["usageMetadata"] is { } u)
            {
                input = AiHttp.Num(AiHttp.At(u, "promptTokenCount"));
                output = AiHttp.Num(AiHttp.At(u, "candidatesTokenCount")) + AiHttp.Num(AiHttp.At(u, "thoughtsTokenCount"));
            }
            if (e["candidates"] is not JsonArray { Count: > 0 } candidates) continue;
            var candidate = candidates[0];
            bool grew = false;
            if (AiHttp.At(candidate, "content", "parts") is JsonArray parts)
                foreach (var part in parts)
                {
                    bool thought = AiHttp.At(part, "thought") is JsonValue v && v.TryGetValue<bool>(out var b) && b;
                    var piece = AiHttp.Str(AiHttp.At(part, "text"));
                    if (thought || piece.Length == 0) continue;
                    text.Append(piece);
                    grew = true;
                }
            if (grew) onText?.Invoke(text.ToString());
            if (AiHttp.Str(AiHttp.At(candidate, "finishReason")) is { Length: > 0 } f) finish = f;
        }
        return finish switch
        {
            "STOP" => new AiReply(text.ToString(), input, output),
            "MAX_TOKENS" => throw new AiException(AiProblem.CutOff, "The answer was cut off. Try with less on the page."),
            "" => throw new AiException(AiProblem.Offline, "The connection dropped before the answer was finished. Please try again."),
            "SAFETY" or "RECITATION" or "BLOCKLIST" or "PROHIBITED_CONTENT" or "SPII" => throw Refused(),
            _ => throw new AiException(AiProblem.Other, "Gemini couldn't finish the answer. Please try again."),
        };
    }

    private static AiException Refused() =>
        new(AiProblem.Refused, "Gemini wouldn't answer this one. Try selecting something else.");

    internal static AiException Problem(int status, JsonObject? body)
    {
        var info = AiCatalog.For(AiProviderKind.Gemini);
        var message = AiHttp.Str(AiHttp.At(body, "error", "message"));
        bool key = message.Contains("API key", StringComparison.OrdinalIgnoreCase);
        return status switch
        {
            // Google answers a wrong key with 400 rather than 401.
            401 => BadKey(),
            400 or 403 when key => BadKey(),
            400 when message.Contains("location", StringComparison.OrdinalIgnoreCase) =>
                new(AiProblem.NotEligible, "Google doesn't offer Gemini keys in your country."),
            402 => new(AiProblem.NoCredit, "This needs billing turned on in Google AI Studio.", "Open Google AI Studio", info.BillingPage),
            403 => new(AiProblem.NotEligible, "Google doesn't allow this with your key."),
            404 => new(AiProblem.ModelMissing, "This model isn't available with your key. Pick another one in Settings → AI."),
            429 => new(AiProblem.RateLimited, "You've reached Google's limit for your key. Wait a minute and try again. The most capable model needs a paid key.",
                       "See your usage", info.BillingPage),
            >= 500 => new(AiProblem.Busy, "Gemini is busy right now. Try again in a minute."),
            _ => new(AiProblem.Other, "Gemini couldn't answer. Please try again."),
        };

        AiException BadKey() => new(AiProblem.BadKey, "Google didn't accept this key. Copy it again, or make a new one.", "Open Google AI Studio", info.KeyPage);
    }
}
