using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace YuNotes.Services.Ai;

/// <summary>
/// ChatGPT, through OpenAI's Responses API. Works two ways: with the user's
/// ChatGPT plan (browser sign-in) or with their own API key. The plan route
/// takes a stricter request (always streamed, nothing stored, no length limit).
/// </summary>
public sealed class OpenAiProvider : IAiProvider
{
    private const string BaseUrl = "https://api.openai.com/v1";
    private readonly ChatGptSignIn? _signIn;
    private readonly string _key;

    public OpenAiProvider(string key) => _key = key;
    public OpenAiProvider(ChatGptSignIn signIn) { _signIn = signIn; _key = ""; }

    private bool UsesPlan => _signIn is not null;

    private async Task<HttpResponseMessage> CallAsync(Func<HttpRequestMessage> make, bool stream, CancellationToken ct)
    {
        string? rejected = null;
        while (true)
        {
            using var request = make();
            var token = _signIn is null ? _key : await _signIn.AccessTokenAsync(rejected, ct).ConfigureAwait(false);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var response = await AiHttp.SendAsync(request, stream, ct).ConfigureAwait(false);
            // A plan token can be turned down early: renew it once and try again.
            if ((int)response.StatusCode != 401 || !UsesPlan || rejected is not null) return response;
            response.Dispose();
            rejected = token;
        }
    }

    public async Task CheckAsync(CancellationToken ct) => await ModelsAsync(ct).ConfigureAwait(false);

    /// <summary>The models this ChatGPT plan may use, our usual one first. Empty
    /// for an API key, whose list has no names to show.</summary>
    public async Task<List<AiModel>> ModelsAsync(CancellationToken ct)
    {
        using var response = await CallAsync(() => new HttpRequestMessage(HttpMethod.Get, BaseUrl + "/models"), false, ct).ConfigureAwait(false);
        var body = await AiHttp.BodyAsync(response, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw Problem((int)response.StatusCode, body, UsesPlan);
        return ParsePlanModels(body);
    }

    internal static List<AiModel> ParsePlanModels(JsonObject? body)
    {
        var known = AiCatalog.For(AiProviderKind.ChatGpt).Models;
        return (body?["models"] as JsonArray)?.OfType<JsonObject>()
            .Where(m => AiHttp.Str(m["visibility"]) == "list" && AiHttp.Str(m["slug"]).Length > 0)
            .Select(m =>
            {
                var slug = AiHttp.Str(m["slug"]);
                var name = AiHttp.Str(m["display_name"]);
                var note = slug == known[0].Id ? known[0].Note : "";
                return new AiModel(slug, name.Length > 0 ? name : slug, note, 0, 0);   // covered by the plan
            })
            .OrderByDescending(m => m.Id == known[0].Id)
            .ToList() ?? new();
    }

    public async Task<AiReply> SendAsync(AiModel model, AiRequest request, Action<string>? onText, CancellationToken ct)
    {
        bool schemaInText = false;
        while (true)
        {
            bool inText = schemaInText;
            using var response = await CallAsync(() => new HttpRequestMessage(HttpMethod.Post, BaseUrl + "/responses")
            {
                Content = AiHttp.Json(BuildBody(model.Id, request, UsesPlan, inText)),
            }, stream: true, ct).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
                return await ReadAsync(AiHttp.EventsAsync(response, ct), onText, UsesPlan).ConfigureAwait(false);

            var body = await AiHttp.BodyAsync(response, ct).ConfigureAwait(false);
            // The plan route is a preview and may not take an answer format:
            // ask for the same JSON in words instead.
            if ((int)response.StatusCode == 400 && UsesPlan && !schemaInText && request.Schema is not null
                && AiHttp.Str(AiHttp.At(body, "error", "param")).StartsWith("text", StringComparison.Ordinal))
            {
                schemaInText = true;
                continue;
            }
            throw Problem((int)response.StatusCode, body, UsesPlan);
        }
    }

    internal static JsonObject BuildBody(string model, AiRequest r, bool plan, bool schemaInText = false)
    {
        var content = new JsonArray();
        foreach (var p in r.Parts)
            content.Add(p.Png is { } png
                ? new JsonObject { ["type"] = "input_image", ["image_url"] = "data:image/png;base64," + Convert.ToBase64String(png), ["detail"] = "auto" }
                : new JsonObject { ["type"] = "input_text", ["text"] = p.Text });

        var instructions = r.Instructions;
        if (r.Schema is not null && schemaInText)
            instructions += "\n\nAnswer with only a JSON object that matches this JSON Schema, without code fences:\n" + r.Schema.ToJsonString();

        var body = new JsonObject
        {
            ["model"] = model,
            ["instructions"] = instructions,
            ["input"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = content }),
            ["reasoning"] = new JsonObject { ["effort"] = r.Effort.ToString().ToLowerInvariant() },
            ["store"] = false,
            ["stream"] = true,
        };
        if (!plan) body["max_output_tokens"] = r.MaxTokens;   // the plan route refuses this
        if (r.Schema is not null && !schemaInText)
            body["text"] = new JsonObject
            {
                ["format"] = new JsonObject
                {
                    ["type"] = "json_schema", ["name"] = "answer", ["strict"] = true, ["schema"] = r.Schema.DeepClone(),
                },
            };
        return body;
    }

    internal static async Task<AiReply> ReadAsync(IAsyncEnumerable<JsonObject> events, Action<string>? onText, bool plan)
    {
        var text = new StringBuilder();
        bool refused = false;
        await foreach (var e in events.ConfigureAwait(false))
        {
            switch (AiHttp.Str(e["type"]))
            {
                case "response.output_text.delta":
                    text.Append(AiHttp.Str(e["delta"]));
                    onText?.Invoke(text.ToString());
                    break;
                case "response.refusal.delta":
                    refused = true;
                    break;
                case "response.completed":
                    if (refused) throw Refused();
                    var usage = AiHttp.At(e, "response", "usage");
                    return new AiReply(text.ToString(), AiHttp.Num(AiHttp.At(usage, "input_tokens")), AiHttp.Num(AiHttp.At(usage, "output_tokens")));
                case "response.incomplete":
                    if (AiHttp.Str(AiHttp.At(e, "response", "incomplete_details", "reason")) == "content_filter") throw Refused();
                    throw new AiException(AiProblem.CutOff, "The answer was cut off. Try with less on the page.");
                case "response.failed":
                    throw Problem(0, new JsonObject { ["error"] = AiHttp.At(e, "response", "error")?.DeepClone() }, plan);
                case "error":
                    throw Problem(0, new JsonObject { ["error"] = (e["error"] ?? e).DeepClone() }, plan);
            }
        }
        // The stream must end with one of the events above.
        throw new AiException(AiProblem.Offline, "The connection dropped before the answer was finished. Please try again.");
    }

    private static AiException Refused() =>
        new(AiProblem.Refused, "ChatGPT wouldn't answer this one. Try selecting something else.");

    internal static AiException Problem(int status, JsonObject? body, bool plan)
    {
        var code = AiHttp.Str(AiHttp.At(body, "error", "code"));
        var type = AiHttp.Str(AiHttp.At(body, "error", "type"));
        var info = AiCatalog.For(AiProviderKind.ChatGpt);
        switch (code)
        {
            case "subscription_sharing_usage_limit_exceeded":
                return new(AiProblem.PlanLimit, "You've reached a limit on your ChatGPT plan, or the one you set for YuNotes.",
                           "Manage usage", AiCatalog.ChatGptUsagePage);
            case "subscription_sharing_user_not_eligible":
                return new(AiProblem.NotEligible, "This ChatGPT account can't be used in other apps. It needs ChatGPT Go, Plus, Pro or Business. You can connect with an API key instead.");
            case "subscription_sharing_usage_unavailable" or "subscription_sharing_user_unavailable":
                return new(AiProblem.Busy, "ChatGPT can't check your plan right now. Try again in a minute.");
            case "organization_spend_limit_exceeded" or "project_spend_limit_exceeded" or "api_key_spend_limit_exceeded" or "organization_usage_limit_exceeded":
                return new(AiProblem.NoCredit, "Your OpenAI account has reached its own spending limit.", "Open OpenAI billing", info.BillingPage);
            case "model_not_found":
                return ModelMissing();
            case "rate_limit_exceeded" or "slow_down":
                return RateLimited();
            case "server_is_overloaded" or "server_error":
                return Busy();
        }
        if (code is "credit_balance_exhausted" or "insufficient_quota" || type == "insufficient_quota")
            return new(AiProblem.NoCredit, "Your OpenAI account has no credit left. Add some, then try again.", "Add credit", info.BillingPage);
        return status switch
        {
            401 => plan
                ? new(AiProblem.BadKey, "ChatGPT didn't accept the sign-in. Connect again in Settings → AI.")
                : new(AiProblem.BadKey, "OpenAI didn't accept this key. Copy it again, or make a new one.", "Open OpenAI keys", info.KeyPage),
            403 => new(AiProblem.NotEligible, "OpenAI doesn't allow this from your account or country."),
            404 => ModelMissing(),
            429 => RateLimited(),
            >= 500 => Busy(),
            _ => new(AiProblem.Other, "ChatGPT couldn't answer" + (code.Length > 0 ? $" ({code})." : ". Please try again.")),
        };

        static AiException ModelMissing() => new(AiProblem.ModelMissing, "This model isn't available on your account. Pick another one in Settings → AI.");
        static AiException RateLimited() => new(AiProblem.RateLimited, "Too many requests in a short time. Wait a minute and try again.");
        static AiException Busy() => new(AiProblem.Busy, "ChatGPT is busy right now. Try again in a minute.");
    }
}
