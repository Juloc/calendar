using System.Text;
using System.Text.Json;
using Base.Core;
using Microsoft.Extensions.Logging;

namespace Calendar.Ai;

public sealed record AiHttp(HttpClient Client);

/// <summary>The fixed codes of everything that can go wrong with an AI call; each has a text in de.js and en.js as <c>err.&lt;code&gt;</c> (I18N-02).</summary>
public static class AiCodes
{
    public const string Off = "ai_off", Unavailable = "ai_unavailable", UsedUp = "ai_used_up", Limit = "ai_limit", Failed = "ai_failed", Refused = "ai_refused";

    // ErrorKind has no 503; the number is what the web layer answers with (Error.Status).
    public static Error Off503() => new((ErrorKind)503, Off, "The AI is off.");
    public static Error Unavailable503() => new((ErrorKind)503, Unavailable, "The AI is not available now.");
    public static Error LimitReached() => new(ErrorKind.TooMany, Limit, "The daily limit of AI calls is used up.");
    /// <summary>The answer was well formed but asks for something that may not be done (a time in the past, an unknown label); nothing is proposed.</summary>
    public static Error RefusedAnswer() => new((ErrorKind)422, Refused, "The AI proposed something that cannot be done.");
    public static Error Broken() => new((ErrorKind)502, Failed, "The AI did not give a usable answer.");

    /// <summary>The hub's budget is used up for now; <paramref name="resetsAt"/> (when the hub said) is when it comes back. Never retried.</summary>
    public static Error Used(DateTimeOffset? resetsAt) => new(ErrorKind.TooMany, UsedUp, "The AI is used up for now.",
        resetsAt is { } t ? new Dictionary<string, string> { ["resetsAt"] = t.ToUniversalTime().ToString("o") } : null);

    /// <summary>The address as typed, without a trailing "/api/ai/v1" (the form the hub shows for its AI gateway), so the root and the full form both work.</summary>
    public static string? HubRoot(string? input)
    {
        var text = (input ?? "").Trim().TrimEnd('/');
        return text.EndsWith("/api/ai/v1", StringComparison.OrdinalIgnoreCase) ? text[..^"/api/ai/v1".Length] : text;
    }

    /// <summary>The hub's error code (and its HTTP status) as one of ours.</summary>
    public static Error FromHub(int status, string? hubCode, DateTimeOffset? resetsAt)
    {
        if (hubCode is "budget_exceeded" or "rate_limited" or "too_many_requests" or "plan_limit") return Used(resetsAt);
        if (hubCode is "ai_disabled" or "provider_off" or "provider_unverified" or "provider_not_ready" or "not_signed_in" or "provider_unavailable" or "provider_error" or "timeout" || status >= 500) return Unavailable503();
        return Broken();
    }
}

/// <summary>
/// The one client of the hub's AI gateway (<c>POST /api/ai/v1/chat</c> with the key of this app), for every purpose (MILESTONE-5.md 6). It takes the texts
/// that <see cref="AiContext"/> and the purposes built, counts the call first, and gives back the answer text or one fixed error code. It never logs a text,
/// only the purpose and the code, and never repeats the key.
/// </summary>
public sealed class AiGateway(AiHttp http, AiSettings settings, ILogger<AiGateway> log)
{
    public const int MaxTokens = 2000, MaxAnswerBytes = 200_000, MaxRequestChars = 200_000;

    /// <summary>How long one call may take (the hub allows 5 minutes). Settable for tests only.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>True when the hub is set up and the person switched the AI on: otherwise no AI endpoint does anything (<c>ai_off</c>).</summary>
    public async Task<bool> AvailableAsync(Guid userId, CancellationToken ct) =>
        await settings.EnabledAsync(userId, ct) && await settings.GatewayAsync(ct) is { Url: not null, Key: not null };

    /// <summary>One call: availability, then the limit (counted before, so a failed call counts), then the hub. The caller's cancellation cancels the call.</summary>
    public async Task<Result<string>> AskAsync(Guid userId, string purpose, string system, string user, CancellationToken ct, int maxTokens = MaxTokens)
    {
        var result = await CallAsync(userId, system, user, Math.Clamp(maxTokens, 1, MaxTokens), ct);
        log.LogInformation("AI call {Purpose}: {Code}", purpose, result.Ok ? "ok" : result.Error!.Code);
        return result;
    }

    private async Task<Result<string>> CallAsync(Guid userId, string system, string user, int maxTokens, CancellationToken ct)
    {
        if (!await settings.EnabledAsync(userId, ct)) return AiCodes.Off503();
        var (url, key) = await settings.GatewayAsync(ct);
        if (url is null || key is null) return AiCodes.Off503();
        if (system.Length + user.Length > MaxRequestChars) return AiCodes.Broken();                 // never by construction (the context is capped); nothing is sent, nothing counted
        if (!await settings.TakeCallAsync(userId, ct)) return AiCodes.LimitReached();               // no call to the hub

        using var req = new HttpRequestMessage(HttpMethod.Post, url.TrimEnd('/') + "/api/ai/v1/chat")
        {
            Content = new StringContent(JsonSerializer.Serialize(new { model = "default", effort = "low", maxTokens, stream = false, messages = new[] { new { role = "system", content = system }, new { role = "user", content = user } } }), Encoding.UTF8, "application/json"),
        };
        req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Timeout);
        try
        {
            using var res = await http.Client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            var body = await ReadCappedAsync(res, cts.Token);
            if (!res.IsSuccessStatusCode)
            {
                string? code = null; DateTimeOffset? resetsAt = null;
                try
                {
                    using var err = JsonDocument.Parse(body ?? "");
                    if (err.RootElement.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.Object)
                    {
                        code = e.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
                        resetsAt = e.TryGetProperty("resetsAt", out var r) && r.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(r.GetString(), null, System.Globalization.DateTimeStyles.AssumeUniversal, out var t) ? t : null;
                    }
                }
                catch (JsonException) { }
                return AiCodes.FromHub((int)res.StatusCode, code, resetsAt);
            }
            if (body is null) return AiCodes.Broken();
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String && t.GetString() is { Length: > 0 } text) return text;
                return AiCodes.Broken();
            }
            catch (JsonException) { return AiCodes.Broken(); }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }              // the caller gave up: no code, the call is cancelled
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException) { return AiCodes.Unavailable503(); }       // network failure or our own timeout
    }

    /// <summary>The body as text, or null when it is longer than the cap (read with the limit, not after it).</summary>
    private static async Task<string?> ReadCappedAsync(HttpResponseMessage res, CancellationToken ct)
    {
        await using var s = await res.Content.ReadAsStreamAsync(ct);
        using var ms = new MemoryStream();
        var buffer = new byte[8192];
        int n;
        while ((n = await s.ReadAsync(buffer, ct)) > 0)
        {
            if (ms.Length + n > MaxAnswerBytes) return null;
            ms.Write(buffer, 0, n);
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }
}
