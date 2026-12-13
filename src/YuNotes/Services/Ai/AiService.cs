using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace YuNotes.Services.Ai;

/// <summary>
/// The one door to AI for the rest of the app: which service is connected,
/// connecting and disconnecting, sending a request, and keeping to the monthly
/// limit. Nothing here runs unless the user pressed something.
/// </summary>
public sealed class AiService
{
    private readonly SettingsService _settings;
    private readonly AiCredentials _store;
    private readonly ChatGptSignIn _signIn;

    public AiService(SettingsService settings, AiCredentials? store = null)
    {
        _settings = settings;
        _store = store ?? new AiCredentials();
        _signIn = new ChatGptSignIn(_store);
    }

    /// <summary>Raised when a service is connected, switched or disconnected, or
    /// the model changes. Can come from any thread.</summary>
    public event Action? Changed;

    // ── What is connected ───────────────────────────────────────────────────

    /// <summary>The service in use; None when nothing is connected.</summary>
    public AiProviderKind Provider
    {
        get
        {
            var chosen = _store.Read(d => d.Provider);
            if (chosen != AiProviderKind.None && _store.IsConnected(chosen)) return chosen;
            return AiCatalog.All.FirstOrDefault(_store.IsConnected);
        }
    }

    public bool Enabled => _settings.Current.AiEnabled;
    public bool Ready => Enabled && Provider != AiProviderKind.None;
    public bool IsConnected(AiProviderKind kind) => _store.IsConnected(kind);

    /// <summary>ChatGPT through the user's plan rather than a key.</summary>
    public bool UsesPlan(AiProviderKind kind) =>
        kind == AiProviderKind.ChatGpt && _store.ChatGpt is not null;

    /// <summary>"name@example.com" or "Key ending in a1b2".</summary>
    public string AccountText(AiProviderKind kind)
    {
        if (UsesPlan(kind)) return _store.ChatGpt is { Email.Length: > 0 } a ? a.Email : "Signed in";
        var key = _store.KeyFor(kind);
        return key.Length > 4 ? "Key ending in " + key[^4..] : "Not connected";
    }

    /// <summary>A ChatGPT account used here before, to sign in to again.</summary>
    public ChatGptAccount? LastChatGptAccount => _store.LastChatGpt;

    public bool PlanNoteSeen
    {
        get => _store.Read(d => d.PlanNoteSeen);
        set => _store.Update(d => d.PlanNoteSeen = value);
    }

    // ── Models ──────────────────────────────────────────────────────────────

    private string ModelSlot(AiProviderKind kind) => UsesPlan(kind) ? "ChatGptPlan" : kind.ToString();

    public IReadOnlyList<AiModel> ModelsFor(AiProviderKind kind)
    {
        if (UsesPlan(kind) && _store.Read(d => d.PlanModels.ToArray()) is { Length: > 0 } plan) return plan;
        return AiCatalog.For(kind).Models;
    }

    public AiModel ModelFor(AiProviderKind kind)
    {
        var id = _store.Read(d => d.ModelIds.GetValueOrDefault(ModelSlot(kind)));
        var models = ModelsFor(kind);
        return models.FirstOrDefault(m => m.Id == id) ?? models[0];
    }

    public void SetModel(AiProviderKind kind, string id)
    {
        if (ModelFor(kind).Id == id) return;
        _store.Update(d => d.ModelIds[ModelSlot(kind)] = id);
        Changed?.Invoke();
    }

    // ── Connecting ──────────────────────────────────────────────────────────

    /// <summary>Tries the key and, when it works, saves it and switches to that
    /// service. Throws AiException when it doesn't.</summary>
    public async Task ConnectKeyAsync(AiProviderKind kind, string key, CancellationToken ct)
    {
        key = key.Trim();
        await Create(kind, key).CheckAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (UsesPlan(kind)) await _signIn.SignOutAsync().ConfigureAwait(false);   // one way in at a time
        _store.SetKey(kind, key);
        Use(kind);
    }

    /// <summary>Signs in to ChatGPT in the browser and switches to it.</summary>
    public async Task ConnectChatGptAsync(ChatGptAccount? returning, Action<Uri> open, CancellationToken ct)
    {
        await _signIn.SignInAsync(returning, open, ct).ConfigureAwait(false);
        _store.SetKey(AiProviderKind.ChatGpt, "");
        // The plan decides which models there are. Without the list the usual
        // one is used, so a hiccup here doesn't undo the sign-in.
        try
        {
            var models = await new OpenAiProvider(_signIn).ModelsAsync(ct).ConfigureAwait(false);
            _store.Update(d => d.PlanModels = models);
        }
        catch (AiException ex) when (ex.Problem == AiProblem.NotEligible)
        {
            await _signIn.SignOutAsync().ConfigureAwait(false);
            throw;
        }
        catch (Exception ex) when (ex is AiException or OperationCanceledException) { }
        Use(AiProviderKind.ChatGpt);
    }

    public void Use(AiProviderKind kind)
    {
        _store.Update(d => d.Provider = kind);
        Changed?.Invoke();
    }

    /// <summary>Forgets the key or sign-in. False when ChatGPT couldn't be told
    /// about the sign-out because there was no connection.</summary>
    public async Task<bool> DisconnectAsync(AiProviderKind kind)
    {
        _store.SetKey(kind, "");
        var told = kind != AiProviderKind.ChatGpt || await _signIn.SignOutAsync().ConfigureAwait(false);
        Changed?.Invoke();
        return told;
    }

    private IAiProvider Create(AiProviderKind kind, string? key = null) => kind switch
    {
        AiProviderKind.ChatGpt when key is null && UsesPlan(kind) => new OpenAiProvider(_signIn),
        AiProviderKind.ChatGpt => new OpenAiProvider(key ?? _store.KeyFor(kind)),
        AiProviderKind.Gemini => new GeminiProvider(key ?? _store.KeyFor(kind)),
        AiProviderKind.Claude => new ClaudeProvider(key ?? _store.KeyFor(kind)),
        _ => throw NotConnected(),
    };

    private static AiException NotConnected() => new(AiProblem.NotConnected, "Connect ChatGPT, Gemini or Claude first.");

    // ── Sending ─────────────────────────────────────────────────────────────

    public async Task<AiReply> SendAsync(AiRequest request, Action<string>? onText, CancellationToken ct)
    {
        if (!Ready) throw NotConnected();
        var kind = Provider;
        bool plan = UsesPlan(kind);
        double limit = _settings.Current.AiMonthlyLimit;
        if (!plan && limit > 0 && SpentThisMonth >= limit)
            throw new AiException(AiProblem.MonthlyLimit,
                $"You've reached the {Dollars(limit)} limit you set for AI this month. You can raise it in Settings → AI.");
        var model = ModelFor(kind);
        try
        {
            var reply = await Create(kind).SendAsync(model, request, onText, ct).ConfigureAwait(false);
            if (!plan) AddSpend(model.Cost(reply.InTokens, reply.OutTokens));
            return reply;
        }
        catch (AiException) when (plan && !UsesPlan(kind))
        {
            Changed?.Invoke();   // the sign-in ran out: buttons go back to "Set up AI"
            throw;
        }
    }

    // ── Cost ────────────────────────────────────────────────────────────────

    internal static string Month(DateTime now) => now.ToString("yyyy-MM", CultureInfo.InvariantCulture);

    /// <summary>Estimated from token counts and list prices, in dollars.</summary>
    public double SpentThisMonth => _store.Read(d => d.SpendMonth == Month(DateTime.Now) ? d.SpendUsd : 0);

    private void AddSpend(double usd) => _store.Update(d =>
    {
        var month = Month(DateTime.Now);
        if (d.SpendMonth != month) { d.SpendMonth = month; d.SpendUsd = 0; }
        d.SpendUsd += usd;
    });

    /// <summary>What a request will roughly cost, for the line above the button.</summary>
    public string CostText(long inputTokens, long outputTokens)
    {
        var kind = Provider;
        if (kind == AiProviderKind.None) return "";
        if (UsesPlan(kind)) return "Uses your ChatGPT plan";
        var model = ModelFor(kind);
        var cost = model.Cost(inputTokens, outputTokens);
        var text = cost < 0.01 ? "Less than 1 cent" : "About " + Dollars(cost);
        return kind == AiProviderKind.Gemini && model.Note.Contains("free tier", StringComparison.Ordinal)
            ? text + ", or nothing on Google's free tier"
            : text;
    }

    internal static string Dollars(double usd) =>
        usd == Math.Floor(usd) ? "$" + usd.ToString("0", CultureInfo.InvariantCulture)
                               : "$" + usd.ToString("0.00", CultureInfo.InvariantCulture);

    /// <summary>"ChatGPT plan", "Claude Opus 5.5"…: who answers, for the panel.</summary>
    public string SenderText
    {
        get
        {
            var kind = Provider;
            if (kind == AiProviderKind.None) return "";
            return UsesPlan(kind) ? "ChatGPT" : ModelFor(kind).Name;
        }
    }
}
