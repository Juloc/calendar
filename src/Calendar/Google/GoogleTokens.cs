using System.Collections.Concurrent;

namespace Calendar.Google;

/// <summary>
/// The access token of a person, refreshed when it runs out in less than two minutes. One refresh at a time per person, so two parallel calls do not both
/// ask Google. A refused refresh token (revoked, unused for six months, ...) sets the connection to "needs_reconnect" and stops everything for that person.
/// Tokens are never logged (ARCHITECTURE.md 2.5).
/// </summary>
public sealed class GoogleTokens(GoogleStore store, GoogleClient client, TimeProvider clock)
{
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _locks = new();

    public async Task<string?> AccessAsync(Guid userId, CancellationToken ct)
    {
        var conn = await store.GetConnectionAsync(userId, ct);
        if (conn is { Status: "connected", RefreshToken: "" }) { await store.SetStatusAsync(userId, "needs_reconnect", "token_unreadable", ct); return null; }   // stored under another key: a lost token
        if (conn is not { Status: "connected", RefreshToken.Length: > 0 }) return null;
        if (Fresh(conn)) return conn.AccessToken;
        var gate = _locks.GetOrAdd(userId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            conn = await store.GetConnectionAsync(userId, ct);           // another caller may have refreshed while we waited
            if (conn is not { Status: "connected", RefreshToken.Length: > 0 }) return null;
            if (Fresh(conn)) return conn.AccessToken;
            var cl = await store.GetClientAsync(ct);
            if (cl is null) { await store.SetStatusAsync(userId, "needs_reconnect", "client_missing", ct); return null; }
            try
            {
                var t = await client.RefreshAsync(cl.ClientId, cl.ClientSecret, conn.RefreshToken, ct);
                await store.SaveAccessTokenAsync(userId, t.AccessToken, clock.GetUtcNow().AddSeconds(t.ExpiresIn), ct);
                return t.AccessToken;
            }
            catch (GoogleException e) when (e.Failure is GoogleFailure.InvalidGrant or GoogleFailure.Auth)
            {
                await store.SetStatusAsync(userId, "needs_reconnect", "invalid_grant", ct);
                return null;
            }
        }
        finally { gate.Release(); }
    }

    private bool Fresh(ConnectionRow c) => c.AccessToken is { Length: > 0 } && c.AccessExpiresAt is { } e && e > clock.GetUtcNow().AddMinutes(2);
}
