using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace YuNotes.Services.Ai;

/// <summary>
/// "Continue with ChatGPT": signs in through the browser and lets YuNotes use
/// the ChatGPT plan the user already has, so there is no key to copy and no
/// extra bill. Follows OpenAI's flow for locally run apps
/// (developers.openai.com/siwc/token-sharing-open-source): a public client with
/// PKCE, a callback on 127.0.0.1, and a client id OpenAI issues on first use.
/// </summary>
public sealed class ChatGptSignIn
{
    private const string Issuer = "https://auth.openai.com";
    private const string AuthorizeUrl = Issuer + "/api/accounts/authorize";
    private const string TokenUrl = Issuer + "/api/accounts/oauth/token";
    private const string RevokeUrl = Issuer + "/api/accounts/oauth/revoke";
    private const string JwksUrl = Issuer + "/.well-known/jwks.json";
    private const string Resource = "https://api.openai.com/v1";
    internal const string PlanScope = "chatgpt.tokens.use.direct";
    private const string Scopes = "openid profile email offline_access resource.invoke " + PlanScope;
    private const string NewClient = "dynamic_agent_client";
    private const string CallbackPath = "/auth/callback";
    private const int PreferredPort = 1455;

    private readonly AiCredentials _store;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);

    public ChatGptSignIn(AiCredentials store) => _store = store;

    /// <summary>Runs one sign-in. `open` shows the page in the browser.
    /// `returning` signs in to an account used before; null adds one.</summary>
    public async Task<ChatGptAccount> SignInAsync(ChatGptAccount? returning, Action<Uri> open, CancellationToken ct)
    {
        var listener = Listen(out int port);
        var redirect = $"http://127.0.0.1:{port}{CallbackPath}";
        string state = RandomText(), nonce = RandomText(), verifier = RandomText(48);
        try
        {
            open(AuthorizeUri(returning, _store.HostId, redirect, state, nonce, verifier));
            var callback = await WaitForCallbackAsync(listener, state, ct).ConfigureAwait(false);

            if (callback.TryGetValue("error", out var error))
                throw new AiException(AiProblem.NotConnected, error == "access_denied"
                    ? "ChatGPT didn't get your OK, so nothing was connected."
                    : "ChatGPT couldn't finish the sign-in. Please try again.");

            var clientId = ResolveClientId(returning?.ClientId, callback.GetValueOrDefault("client_id"));
            var code = callback.GetValueOrDefault("code");
            if (string.IsNullOrEmpty(code)) throw Incomplete();

            var tokens = await PostTokenAsync(new()
            {
                ["grant_type"] = "authorization_code",
                ["client_id"] = clientId,
                ["code"] = code,
                ["code_verifier"] = verifier,
                ["redirect_uri"] = redirect,
                ["resource"] = Resource,
            }, ct).ConfigureAwait(false);

            var keys = await GetKeysAsync(ct).ConfigureAwait(false);
            var claims = ValidateIdToken(AiHttp.Str(tokens["id_token"]), keys, clientId, nonce, DateTimeOffset.UtcNow);
            var subject = AiHttp.Str(claims["sub"]);
            if (returning is { Subject.Length: > 0 } && returning.Subject != subject)
                throw new AiException(AiProblem.NotConnected,
                    "That's a different ChatGPT account. Choose “Use a different account” to switch.");

            var account = new ChatGptAccount
            {
                ClientId = clientId,
                Subject = subject,
                Email = AiHttp.Str(claims["email"]),
            };
            Apply(account, tokens);
            if (!HasPlanScope(account.Scope))
                throw new AiException(AiProblem.NotEligible,
                    "You're signed in, but YuNotes wasn't allowed to use your ChatGPT plan. Try again and allow plan use, or connect with an API key.");
            ct.ThrowIfCancellationRequested();
            _store.SaveChatGpt(account);
            return account;
        }
        finally { listener.Stop(); }
    }

    /// <summary>A working access token, renewed when it is about to run out.
    /// `rejected` is a token the service just turned down, if any.</summary>
    public async Task<string> AccessTokenAsync(string? rejected, CancellationToken ct)
    {
        bool Good(ChatGptAccount a) =>
            a.AccessToken.Length > 0 && a.AccessToken != rejected && a.ExpiresUtc > DateTime.UtcNow.AddMinutes(3);

        if ((_store.ChatGpt ?? throw SignInAgain()) is var now && Good(now)) return now.AccessToken;

        // Each refresh token works once, so only one renewal may run at a time.
        await _refreshGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var account = _store.ChatGpt ?? throw SignInAgain();
            if (Good(account)) return account.AccessToken;   // another request just renewed it
            // Once sent, the old refresh token is spent: the answer must be
            // saved even if the user cancels meanwhile, so no `ct` here.
            var tokens = await PostTokenAsync(new()
            {
                ["grant_type"] = "refresh_token",
                ["client_id"] = account.ClientId,
                ["refresh_token"] = account.RefreshToken,
                ["resource"] = Resource,
            }, CancellationToken.None).ConfigureAwait(false);
            // Signed out while this was on its way: don't bring the account back.
            if (_store.ChatGpt?.ClientId != account.ClientId) throw SignInAgain();
            Apply(account, tokens);
            _store.SaveChatGpt(account);
            return account.AccessToken;
        }
        catch (AiException ex) when (ex.Problem == AiProblem.BadKey)
        {
            _store.SignOutChatGpt();
            throw SignInAgain();
        }
        finally { _refreshGate.Release(); }
    }

    /// <summary>Signs out here and at OpenAI. Returns false when OpenAI couldn't
    /// be told (offline); the sign-in is gone from this PC either way.</summary>
    public async Task<bool> SignOutAsync()
    {
        var account = _store.ChatGpt;
        string token = account?.RefreshToken ?? "", client = account?.ClientId ?? "";
        _store.SignOutChatGpt();
        if (token.Length == 0) return true;
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var request = new HttpRequestMessage(HttpMethod.Post, RevokeUrl)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["token"] = token,
                    ["token_type_hint"] = "refresh_token",
                    ["client_id"] = client,
                }),
            };
            using var response = await AiHttp.SendAsync(request, stream: false, limit.Token).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is AiException or OperationCanceledException) { return false; }
    }

    // ── Pieces (checked by the unit tests) ──────────────────────────────────

    internal static Uri AuthorizeUri(ChatGptAccount? returning, string hostId, string redirect, string state, string nonce, string verifier)
    {
        var q = new List<(string Name, string Value)>
        {
            ("client_id", returning?.ClientId is { Length: > 0 } id ? id : NewClient),
            ("ext_agent_host_id", hostId),
            ("response_type", "code"),
            ("redirect_uri", redirect),
            ("scope", Scopes),
            ("resource", Resource),
            ("state", state),
            ("nonce", nonce),
            ("code_challenge_method", "S256"),
            ("code_challenge", Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)))),
        };
        if (returning is null) q.Add(("agent_name_hint", "YuNotes"));
        else
        {
            // Only saves a click, and Windows can't open very long addresses.
            if (returning.IdToken.Length is > 0 and < 1100) q.Add(("id_token_hint", returning.IdToken));
            if (returning.Email.Length > 0) q.Add(("login_hint", returning.Email));
        }
        return new Uri(AuthorizeUrl + "?" + string.Join("&", q.Select(p => p.Name + "=" + Uri.EscapeDataString(p.Value))));
    }

    // First sign-in: the callback must bring the id OpenAI issued. Later ones
    // may leave it out, but may never swap it for another.
    internal static string ResolveClientId(string? known, string? fromCallback)
    {
        if (string.IsNullOrEmpty(known))
            return string.IsNullOrEmpty(fromCallback) || fromCallback == NewClient ? throw Incomplete() : fromCallback;
        if (!string.IsNullOrEmpty(fromCallback) && fromCallback != known) throw Incomplete();
        return known;
    }

    internal static bool HasPlanScope(string scope) => scope.Split(' ').Contains(PlanScope);

    /// <summary>Checks the ID token's signature, issuer, audience, expiry and
    /// nonce, and returns its claims.</summary>
    internal static JsonObject ValidateIdToken(string token, JsonObject jwks, string clientId, string nonce, DateTimeOffset now)
    {
        var bad = new AiException(AiProblem.NotConnected, "ChatGPT's answer couldn't be verified. Please try again.");
        var parts = token.Split('.');
        if (parts.Length != 3) throw bad;
        try
        {
            var header = AiHttp.Parse(Encoding.UTF8.GetString(FromBase64Url(parts[0])));
            var claims = AiHttp.Parse(Encoding.UTF8.GetString(FromBase64Url(parts[1])));
            if (header is null || claims is null || AiHttp.Str(header["alg"]) != "RS256") throw bad;
            var kid = AiHttp.Str(header["kid"]);
            var key = (jwks["keys"] as JsonArray)?.OfType<JsonObject>()
                .FirstOrDefault(k => AiHttp.Str(k["kid"]) == kid && AiHttp.Str(k["kty"]) == "RSA") ?? throw bad;

            using var rsa = RSA.Create(new RSAParameters
            {
                Modulus = FromBase64Url(AiHttp.Str(key["n"])),
                Exponent = FromBase64Url(AiHttp.Str(key["e"])),
            });
            if (!rsa.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), FromBase64Url(parts[2]),
                                HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)) throw bad;

            bool audience = claims["aud"] is JsonArray many
                ? many.Any(a => AiHttp.Str(a) == clientId)
                : AiHttp.Str(claims["aud"]) == clientId;
            // Two minutes of slack for a PC clock that is a little off.
            if (AiHttp.Str(claims["iss"]).TrimEnd('/') != Issuer || !audience
                || AiHttp.Num(claims["exp"]) < now.ToUnixTimeSeconds() - 120
                || AiHttp.Str(claims["nonce"]) != nonce
                || AiHttp.Str(claims["sub"]).Length == 0) throw bad;
            return claims;
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException) { throw bad; }
    }

    /// <summary>Reads the query of a "GET /auth/callback?… HTTP/1.1" line; null
    /// for any other request.</summary>
    internal static Dictionary<string, string>? ParseCallback(string? requestLine)
    {
        var parts = (requestLine ?? "").Split(' ');
        if (parts.Length < 2 || parts[0] != "GET") return null;
        int q = parts[1].IndexOf('?');
        if (q < 0 || parts[1][..q] != CallbackPath) return null;
        var result = new Dictionary<string, string>();
        foreach (var pair in parts[1][(q + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=');
            var name = eq < 0 ? pair : pair[..eq];
            result[WebUtility.UrlDecode(name)] = eq < 0 ? "" : WebUtility.UrlDecode(pair[(eq + 1)..]);
        }
        return result;
    }

    // Answers that mean the saved sign-in is used up and a new one is needed.
    internal static bool IsSpent(string code) => code is "invalid_grant" or "invalid_refresh_token" or "token_expired"
        or "refresh_token_expired" or "refresh_token_invalidated" or "refresh_token_reused";

    // ── Network ─────────────────────────────────────────────────────────────

    private static TcpListener Listen(out int port)
    {
        // Only this PC can reach 127.0.0.1. Any free port will do if the usual
        // one is taken.
        foreach (var p in new[] { PreferredPort, 0 })
        {
            var l = new TcpListener(IPAddress.Loopback, p);
            try
            {
                l.Start();
                port = ((IPEndPoint)l.LocalEndpoint).Port;
                return l;
            }
            catch (SocketException) { }
        }
        throw new AiException(AiProblem.Other, "Windows didn't let YuNotes wait for the browser. Restart YuNotes and try again.");
    }

    private static async Task<Dictionary<string, string>> WaitForCallbackAsync(TcpListener listener, string state, CancellationToken ct)
    {
        while (true)
        {
            using var client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(TimeSpan.FromSeconds(10));
                var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, false, 4096, leaveOpen: true);
                var query = ParseCallback(await reader.ReadLineAsync(limit.Token).ConfigureAwait(false));
                while (await reader.ReadLineAsync(limit.Token).ConfigureAwait(false) is { Length: > 0 }) { }

                // Ignore anything that isn't the answer to this very attempt
                // (the browser asking for an icon, an old tab, another program).
                bool ours = query is not null && CryptographicOperations.FixedTimeEquals(
                    Encoding.UTF8.GetBytes(query.GetValueOrDefault("state") ?? ""), Encoding.UTF8.GetBytes(state));
                try { await ReplyAsync(stream, ours, query?.ContainsKey("error") == true, limit.Token).ConfigureAwait(false); }
                catch (IOException) { }   // the tab was closed already; the answer still counts
                if (ours) return query!;
            }
            catch (IOException) { }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        }
    }

    private static async Task ReplyAsync(Stream stream, bool ours, bool failed, CancellationToken ct)
    {
        var text = !ours ? "Nothing to see here."
            : failed ? "Nothing was connected. You can close this tab and go back to YuNotes."
            : "Almost done. You can close this tab and go back to YuNotes.";
        var body = Encoding.UTF8.GetBytes("<!doctype html><html lang=\"en\"><meta charset=\"utf-8\"><title>YuNotes</title>"
            + "<style>:root{color-scheme:light dark}body{font:18px 'Segoe UI',sans-serif;display:grid;place-items:center;min-height:90vh;margin:0;padding:24px;text-align:center}</style>"
            + $"<p>{text}</p></html>");
        var head = $"HTTP/1.1 {(ours ? "200 OK" : "404 Not Found")}\r\nContent-Type: text/html; charset=utf-8\r\n"
            + $"Content-Length: {body.Length}\r\nCache-Control: no-store\r\nReferrer-Policy: no-referrer\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head), ct).ConfigureAwait(false);
        await stream.WriteAsync(body, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task<JsonObject> PostTokenAsync(Dictionary<string, string> form, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, TokenUrl) { Content = new FormUrlEncodedContent(form) };
        using var response = await AiHttp.SendAsync(request, stream: false, ct).ConfigureAwait(false);
        var body = await AiHttp.BodyAsync(response, ct).ConfigureAwait(false);
        if (response.IsSuccessStatusCode && body is not null && AiHttp.Str(body["access_token"]).Length > 0) return body;
        // `error` is a plain code (OAuth) or an object with one.
        var code = AiHttp.Str(body?["error"]) is { Length: > 0 } e ? e : AiHttp.Str(AiHttp.At(body, "error", "code"));
        if ((int)response.StatusCode >= 500)
            throw new AiException(AiProblem.Busy, "ChatGPT's sign-in isn't answering right now. Try again in a minute.");
        throw new AiException(IsSpent(code) ? AiProblem.BadKey : AiProblem.NotConnected,
            "ChatGPT couldn't finish the sign-in. Please try again.");
    }

    private static async Task<JsonObject> GetKeysAsync(CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, JwksUrl);
        using var response = await AiHttp.SendAsync(request, stream: false, ct).ConfigureAwait(false);
        return (response.IsSuccessStatusCode ? await AiHttp.BodyAsync(response, ct).ConfigureAwait(false) : null)
               ?? throw new AiException(AiProblem.Busy, "ChatGPT's sign-in isn't answering right now. Try again in a minute.");
    }

    private static void Apply(ChatGptAccount account, JsonObject tokens)
    {
        account.AccessToken = AiHttp.Str(tokens["access_token"]);
        if (AiHttp.Str(tokens["refresh_token"]) is { Length: > 0 } refresh) account.RefreshToken = refresh;
        if (AiHttp.Str(tokens["id_token"]) is { Length: > 0 } id) account.IdToken = id;
        if (AiHttp.Str(tokens["scope"]) is { Length: > 0 } scope) account.Scope = scope;
        long seconds = AiHttp.Num(tokens["expires_in"]);
        account.ExpiresUtc = DateTime.UtcNow.AddSeconds(seconds > 0 ? seconds : 3600);
    }

    private static AiException Incomplete() =>
        new(AiProblem.NotConnected, "ChatGPT didn't finish setting up YuNotes. Please try again.");

    private static AiException SignInAgain() =>
        new(AiProblem.NotConnected, "Your ChatGPT sign-in has ended. Connect again to carry on.");

    private static string RandomText(int bytes = 32) => Base64Url(RandomNumberGenerator.GetBytes(bytes));

    internal static string Base64Url(byte[] data) =>
        Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    internal static byte[] FromBase64Url(string s)
    {
        s = s.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(s.PadRight(s.Length + (4 - s.Length % 4) % 4, '='));
    }
}
