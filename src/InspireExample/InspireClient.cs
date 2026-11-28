// Copyright 2025-2026 Fulfillment WMS
// Licensed under the Apache License, Version 2.0: http://www.apache.org/licenses/LICENSE-2.0

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace FulfillmentWms.Examples;

/// <summary>What a refused call said: its HTTP status, INSPIRE's code (NoPermission, NotFound, RateLimited…) and message.</summary>
public sealed class InspireApiException(int status, string code, string message) : Exception($"{status} {code}: {message}")
{
    public int Status { get; } = status;
    public string Code { get; } = code;
}

/// <summary>
/// A small client for the INSPIRE public REST API, using only .NET's HttpClient and System.Text.Json.
/// <list type="number">
///   <item>The API key. An INSPIRE administrator makes it in Admin › Security › Users › (a user) › API keys. It is one value,
///         "INSPIRE-...": base64url of four lines — the API's address, the token address, the client id and the secret.
///         Keep it like a password (an environment variable, never in code).</item>
///   <item>An access token. POST &lt;token address&gt; with grant_type=client_credentials, the client id and the secret answers
///         an access token good for expires_in seconds (15 minutes). This client asks for a new one a minute before it runs
///         out, and once more if a call says the token is no longer good (401).</item>
///   <item>Calls. "Authorization: Bearer &lt;token&gt;" on every call. The program acts as the key's user: it sees only that
///         user's accounts and warehouses and needs the same permissions the user's screens need.</item>
/// </list>
/// Every refusal is JSON {"code": "...", "message": "..."}; this client throws it as <see cref="InspireApiException"/>.
/// A call over the license's rate limit answers 429 with a Retry-After header: this client waits that long and tries
/// again (up to 3 times).
/// </summary>
public sealed class InspireClient : IDisposable
{
    private const int MaxRateRetries = 3;
    private readonly string _tokenUrl;
    private readonly string _clientId;
    private readonly string _secret;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(60) };
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _token;
    private DateTimeOffset _renewAt = DateTimeOffset.MinValue;

    /// <summary>The API's address the key names (e.g. https://api.example.com/rest/api).</summary>
    public string ApiBase { get; }

    /// <summary>RateLimit-Remaining of the last answer: calls left in this minute.</summary>
    public string? RateLimitRemaining { get; private set; }

    private InspireClient(string apiBase, string tokenUrl, string clientId, string secret)
    {
        ApiBase = apiBase.TrimEnd('/');
        _tokenUrl = tokenUrl;
        _clientId = clientId;
        _secret = secret;
    }

    /// <summary>A client from the API key (the INSPIRE-... value shown once when the key was made).</summary>
    public static InspireClient FromApiKey(string apiKey)
    {
        if (string.IsNullOrWhiteSpace(apiKey) || !apiKey.Trim().StartsWith("INSPIRE-"))
            throw new ArgumentException("An INSPIRE API key starts with INSPIRE-");
        string raw = apiKey.Trim()["INSPIRE-".Length..].Replace('-', '+').Replace('_', '/');
        raw = raw.PadRight(raw.Length + (4 - raw.Length % 4) % 4, '=');
        string[] lines;
        try { lines = Encoding.UTF8.GetString(Convert.FromBase64String(raw)).Split('\n'); }
        catch (FormatException e) { throw new ArgumentException("The API key isn't complete: copy it again from INSPIRE.", e); }
        if (lines.Length != 4) throw new ArgumentException("The API key isn't complete: copy it again from INSPIRE.");
        return new InspireClient(lines[0], lines[1], lines[2], lines[3]);
    }

    /// <summary>GET a path under the API (e.g. "v1/api/pub/lists/facilities/query") with optional query parameters.</summary>
    public Task<JsonNode?> GetAsync(string path, IDictionary<string, string?>? query = null)
    {
        if (query is { Count: > 0 })
            path += "?" + string.Join("&", query.Where(q => q.Value != null).Select(q => $"{Uri.EscapeDataString(q.Key)}={Uri.EscapeDataString(q.Value!)}"));
        return SendAsync(HttpMethod.Get, path, null);
    }

    /// <summary>POST a JSON body (any object System.Text.Json can write) to a path under the API.</summary>
    public Task<JsonNode?> PostAsync(string path, object body) => SendAsync(HttpMethod.Post, path, JsonSerializer.Serialize(body));

    private async Task<JsonNode?> SendAsync(HttpMethod method, string path, string? json)
    {
        bool renewed = false;
        for (int attempt = 0; ; attempt++)
        {
            using var req = new HttpRequestMessage(method, $"{ApiBase}/{path.TrimStart('/')}");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await GetTokenAsync());
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            if (json != null) req.Content = new StringContent(json, Encoding.UTF8, "application/json");
            using var r = await _http.SendAsync(req);
            if (r.Headers.TryGetValues("RateLimit-Remaining", out var left)) RateLimitRemaining = left.FirstOrDefault();
            if (r.StatusCode == HttpStatusCode.Unauthorized && !renewed)
            {
                // the token ended early (the key's session was ended, or it expired in between): one new token, then again
                renewed = true;
                _renewAt = DateTimeOffset.MinValue;
                continue;
            }
            if ((int)r.StatusCode == 429 && attempt < MaxRateRetries)
            {
                int wait = r.Headers.RetryAfter?.Delta is { } d ? (int)d.TotalSeconds : 5;
                Console.Error.WriteLine($"  (rate limit reached: waiting {wait} s as INSPIRE asks)");
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, wait)));
                continue;
            }
            string text = await r.Content.ReadAsStringAsync();
            if (!r.IsSuccessStatusCode) throw Refusal((int)r.StatusCode, text);
            return string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text);
        }
    }

    /// <summary>A token good for at least another minute: asked for at the first call and a minute before each one runs out.</summary>
    private async Task<string> GetTokenAsync()
    {
        await _tokenLock.WaitAsync();
        try
        {
            if (_token != null && DateTimeOffset.UtcNow < _renewAt) return _token;
            using var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials",
                ["client_id"] = _clientId,
                ["client_secret"] = _secret,
            });
            using var r = await _http.PostAsync(_tokenUrl, form);
            string text = await r.Content.ReadAsStringAsync();
            if (!r.IsSuccessStatusCode)
            {
                // OAuth answers {"error": "...", "error_description": "..."}
                var e = SafeJson(text);
                throw new InspireApiException((int)r.StatusCode, e?["error"]?.GetValue<string>() ?? "token_refused",
                    e?["error_description"]?.GetValue<string>() ?? "The API key was refused. Check it is still turned on in INSPIRE.");
            }
            var t = JsonNode.Parse(text)!;
            _token = t["access_token"]!.GetValue<string>();
            int seconds = t["expires_in"]?.GetValue<int>() ?? 900;
            _renewAt = DateTimeOffset.UtcNow.AddSeconds(Math.Max(30, seconds - 60));
            return _token;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private static InspireApiException Refusal(int status, string text)
    {
        var e = SafeJson(text);
        string code = e?["code"]?.GetValue<string>() ?? e?["error"]?.GetValue<string>() ?? $"Http{status}";
        string message = e?["message"]?.GetValue<string>() ?? e?["error_description"]?.GetValue<string>() ?? text;
        return new InspireApiException(status, code, message);
    }

    private static JsonObject? SafeJson(string text)
    {
        try { return string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text) as JsonObject; }
        catch (JsonException) { return null; }
    }

    public void Dispose()
    {
        _http.Dispose();
        _tokenLock.Dispose();
    }
}
