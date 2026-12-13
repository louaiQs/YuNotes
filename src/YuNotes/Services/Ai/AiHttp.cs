using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace YuNotes.Services.Ai;

/// <summary>Shared plumbing for the services YuNotes calls over plain HTTP.</summary>
internal static class AiHttp
{
    // No overall timeout: answers stream in and can take a while. A stalled
    // connection is caught by StallTimeout instead.
    public static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        ConnectTimeout = TimeSpan.FromSeconds(20),
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        AllowAutoRedirect = false,   // never carry a key to another address
    })
    { Timeout = Timeout.InfiniteTimeSpan };

    public static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(150);

    public static StringContent Json(JsonNode body) => new(body.ToJsonString(), Encoding.UTF8, "application/json");

    public static AiException Offline(Exception inner) =>
        new(AiProblem.Offline, "Couldn't reach the internet. Check your connection and try again.", inner: inner);

    /// <summary>Sends a request, turning network trouble into a readable message.</summary>
    public static async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, bool stream, CancellationToken ct)
    {
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stall.CancelAfter(StallTimeout);
        try
        {
            return await Client.SendAsync(request,
                stream ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead, stall.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested) { throw Offline(ex); }
        catch (HttpRequestException ex) { throw Offline(ex); }
    }

    /// <summary>The data of each server-sent event, until the stream ends.</summary>
    public static async IAsyncEnumerable<JsonObject> EventsAsync(HttpResponseMessage response,
        [EnumeratorCancellation] CancellationToken ct)
    {
        using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await foreach (var e in ReadEventsAsync(stream, ct).ConfigureAwait(false)) yield return e;
    }

    internal static async IAsyncEnumerable<JsonObject> ReadEventsAsync(Stream stream,
        [EnumeratorCancellation] CancellationToken ct)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var data = new StringBuilder();
        while (true)
        {
            string? line;
            using (var stall = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                stall.CancelAfter(StallTimeout);
                try { line = await reader.ReadLineAsync(stall.Token).ConfigureAwait(false); }
                catch (OperationCanceledException ex) when (!ct.IsCancellationRequested) { throw Offline(ex); }
                catch (IOException ex) { throw Offline(ex); }
            }
            if (line is { Length: > 0 })
            {
                if (line.StartsWith("data:", StringComparison.Ordinal))
                {
                    if (data.Length > 0) data.Append('\n');
                    data.Append(line.AsSpan(line.Length > 5 && line[5] == ' ' ? 6 : 5));
                }
                continue;   // event names, ids and comments aren't needed
            }
            // A blank line (or the end) finishes an event.
            if (data.Length > 0)
            {
                if (Parse(data.ToString()) is { } node) yield return node;
                data.Clear();
            }
            if (line is null) yield break;
        }
    }

    public static JsonObject? Parse(string text)
    {
        try { return JsonNode.Parse(text) as JsonObject; }
        catch (System.Text.Json.JsonException) { return null; }   // "[DONE]", or an HTML error page
    }

    public static async Task<JsonObject?> BodyAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try { return Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false)); }
        catch (HttpRequestException) { return null; }
        catch (IOException) { return null; }
    }

    // Reading values that may be missing or of another type never throws.
    public static string Str(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
    public static long Num(JsonNode? node) =>
        node is JsonValue v ? v.TryGetValue<long>(out var l) ? l : v.TryGetValue<double>(out var d) ? (long)d : 0 : 0;
    public static JsonNode? At(JsonNode? node, params string[] path)
    {
        foreach (var p in path) node = node is JsonObject o ? o[p] : null;
        return node;
    }
}
