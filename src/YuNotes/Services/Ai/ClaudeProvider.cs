using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Anthropic;
using Anthropic.Exceptions;
using Anthropic.Models.Beta.Messages;

namespace YuNotes.Services.Ai;

/// <summary>Claude, through Anthropic's own C# library with the user's key.
/// Anthropic doesn't let other apps use a Claude subscription, so a key is the
/// only way in.</summary>
public sealed class ClaudeProvider : IAiProvider
{
    private readonly string _key;

    public ClaudeProvider(string key) => _key = key;

    // AuthToken is cleared on purpose: the library would otherwise pick up a
    // developer's ANTHROPIC_AUTH_TOKEN from the environment.
    private AnthropicClient Client() => new() { ApiKey = _key, AuthToken = null, Timeout = TimeSpan.FromMinutes(5) };

    public async Task CheckAsync(CancellationToken ct)
    {
        try { await Client().Models.List(cancellationToken: ct).ConfigureAwait(false); }
        catch (Exception ex) when (Translate(ex, ct) is { } known) { throw known; }
    }

    public async Task<AiReply> SendAsync(AiModel model, AiRequest request, Action<string>? onText, CancellationToken ct)
    {
        var text = new StringBuilder();
        long input = 0, output = 0;
        string stop = "";
        try
        {
            await foreach (var e in Client().Beta.Messages.CreateStreaming(Build(model.Id, request), ct).ConfigureAwait(false))
            {
                if (e.TryPickContentBlockDelta(out var block))
                {
                    if (!block.Delta.TryPickText(out var t)) continue;
                    text.Append(t.Text);
                    onText?.Invoke(text.ToString());
                }
                else if (e.TryPickStart(out var start)) input = start.Message.Usage.InputTokens;
                else if (e.TryPickDelta(out var delta))
                {
                    output = delta.Usage.OutputTokens;
                    if (delta.Delta.StopReason is { } reason) stop = reason.Raw();
                }
            }
        }
        catch (Exception ex) when (Translate(ex, ct) is { } known) { throw known; }
        return stop switch
        {
            "end_turn" or "stop_sequence" => new AiReply(text.ToString(), input, output),
            "refusal" => throw new AiException(AiProblem.Refused, "Claude wouldn't answer this one. Try selecting something else."),
            "max_tokens" or "model_context_window_exceeded" =>
                throw new AiException(AiProblem.CutOff, "The answer was cut off. Try with less on the page."),
            _ => throw new AiException(AiProblem.Offline, "The connection dropped before the answer was finished. Please try again."),
        };
    }

    internal static MessageCreateParams Build(string model, AiRequest r)
    {
        var content = new List<BetaContentBlockParam>();
        foreach (var p in r.Parts)
        {
            if (p.Png is { } png)
                content.Add(new BetaImageBlockParam { Source = new BetaBase64ImageSource { Data = Convert.ToBase64String(png), MediaType = MediaType.ImagePng } });
            else
                content.Add(new BetaTextBlockParam { Text = p.Text ?? "" });
        }

        var effort = r.Effort switch { AiEffort.High => Effort.High, AiEffort.Medium => Effort.Medium, _ => Effort.Low };
        var config = r.Schema is null
            ? new BetaOutputConfig { Effort = effort }
            : new BetaOutputConfig
            {
                Effort = effort,
                Format = new BetaJsonOutputFormat
                {
                    Schema = r.Schema.ToDictionary(p => p.Key, p => JsonSerializer.SerializeToElement(p.Value)),
                },
            };
        var messages = new List<BetaMessageParam> { new BetaUserMessageParam { Content = content } };

        // If a safety check declines a harmless page, Anthropic answers it with
        // another of its models in the same call. Haiku has no such fallback.
        return model.StartsWith("claude-haiku", StringComparison.Ordinal)
            ? new MessageCreateParams
            {
                Model = model, MaxTokens = r.MaxTokens, System = r.Instructions, Messages = messages, OutputConfig = config,
            }
            : new MessageCreateParams
            {
                Model = model, MaxTokens = r.MaxTokens, System = r.Instructions, Messages = messages, OutputConfig = config,
                Betas = ["server-side-fallback-2026-07-01"],
                Fallbacks = new Default(),
            };
    }

    private static AiException? Translate(Exception ex, CancellationToken ct)
    {
        var info = AiCatalog.For(AiProviderKind.Claude);
        switch (ex)
        {
            case AiException known: return known;
            case OperationCanceledException: return ct.IsCancellationRequested ? null : AiHttp.Offline(ex);
            case AnthropicIOException or HttpRequestException or System.IO.IOException: return AiHttp.Offline(ex);
            case AnthropicUnauthorizedException:
                return new(AiProblem.BadKey, "Anthropic didn't accept this key. Copy it again, or make a new one.", "Open Claude keys", info.KeyPage, ex);
            case AnthropicNotFoundException:
                return new(AiProblem.ModelMissing, "This model isn't available with your key. Pick another one in Settings → AI.", inner: ex);
            case AnthropicRateLimitException:
                return new(AiProblem.RateLimited, "You've reached Anthropic's limit for your key. Wait a minute and try again.", inner: ex);
            case AnthropicContentTooLargeException:
                return new(AiProblem.CutOff, "That's too much to send at once. Try with fewer pages.", inner: ex);
            case Anthropic4xxException e when (int)e.StatusCode == 402
                || ex.Message.Contains("credit balance", StringComparison.OrdinalIgnoreCase):
                return new(AiProblem.NoCredit, "Your Anthropic account has no credit left. Add some, then try again.", "Add credit", info.BillingPage, ex);
            case AnthropicForbiddenException:
                return new(AiProblem.NotEligible, "Anthropic doesn't allow this with your key.", inner: ex);
            case Anthropic4xxException:
                return new(AiProblem.Other, "Claude couldn't answer. Please try again.", inner: ex);
            case AnthropicException:
                return new(AiProblem.Busy, "Claude is busy right now. Try again in a minute.", inner: ex);
            default: return null;
        }
    }
}
