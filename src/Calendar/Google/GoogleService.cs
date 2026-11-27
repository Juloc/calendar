using System.Security.Cryptography;
using System.Text;
using Base.Core;
using Calendar.Entries;

namespace Calendar.Google;

public sealed record ConnectStart(string Url, string State);

/// <summary>
/// Connecting, listing calendars, creating the one own calendar, disconnecting (ARCHITECTURE.md 2.3 and 2.5). Failures are returned as errors with a fixed
/// code (CODE-04); the text of Google's answers is never kept. The sign-in is finished in two steps (security review of milestone 1): the return from Google only
/// stores the code in the flow; a POST under the person's own session finishes it, and only for the person and the session that started it.
/// </summary>
public sealed class GoogleService(GoogleStore store, GoogleClient client, GoogleTokens tokens, PlanSettingsStore plan, EntryStore entries, TimeProvider clock, ILogger<GoogleService> log)
{
    public const string OwnCalendarName = "Plan";

    public static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    /// <summary>The marker in the description of the own calendar: a hash, never a name. It is informational only; a calendar is never adopted because of it.</summary>
    public static string Marker(Guid userId) => "calendar-app:" + Hash(userId.ToString())[..16];

    private bool StandInOnly(GoogleClientRow cl) => client.Endpoints.IsStandIn && cl.ClientId != GoogleStandIn.ClientId;

    public async Task<Result<ConnectStart>> StartAsync(Guid userId, string sessionHash, string redirectUri, CancellationToken ct, bool forTasks = false)
    {
        if (forTasks && (await store.GetConnectionAsync(userId, ct)) is not { Status: "connected" }) return Error.Conflict("google.not_connected", "Google is not connected.");
        var cl = await store.GetClientAsync(ct);
        if (cl is null) return Error.Conflict("google.not_configured", "The administrator has not set up Google yet.");
        if (StandInOnly(cl)) return Error.Conflict("google.standin_only", "The stand-in for Google accepts only its own client.");
        var state = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        var verifier = Pkce.NewVerifier();
        await store.SaveFlowAsync(Hash(state), userId, verifier, Hash(sessionHash), forTasks ? "tasks" : "connect", ct);
        var hint = forTasks ? (await store.GetConnectionAsync(userId, ct))?.AccountLabel : null;
        return new ConnectStart(client.AuthorizeUrl(cl.ClientId, redirectUri, state, verifier, forTasks, hint), state);
    }

    /// <summary>
    /// The return from Google (a public route, no session): spends nothing it does not have to. It keeps the code in the flow when the browser is the one that started it;
    /// in every other case the flow is spent and nothing is connected.
    /// </summary>
    public async Task<bool> ReceiveAsync(string state, string code, bool boundToBrowser, CancellationToken ct)
    {
        var hash = Hash(state);
        if (!boundToBrowser) { await store.TakeFlowAsync(hash, ct); return false; }
        if (await store.FlowUserAsync(hash, ct) is not { } user) return false;
        return await store.SetFlowCodeAsync(hash, user, code, ct) == 1;
    }

    public Task SpendAsync(string state, CancellationToken ct) => store.TakeFlowAsync(Hash(state), ct);

    /// <summary>The second step: the person's own session finishes the flow. The flow must be theirs and from this session; it is spent by this first look.</summary>
    public async Task<Result> FinishAsync(Guid userId, string sessionHash, string state, string redirectUri, CancellationToken ct)
    {
        var flow = await store.TakeFlowAsync(Hash(state), ct);
        if (flow is null || flow.UserId != userId || flow.SessionHash != Hash(sessionHash) || flow.Code is null)
            return Error.Invalid("google.flow_expired", "The sign-in at Google took too long, was used twice or does not belong to this session.");
        var cl = await store.GetClientAsync(ct);
        if (cl is null) return Error.Conflict("google.not_configured", "The administrator has not set up Google yet.");
        if (StandInOnly(cl)) return Error.Conflict("google.standin_only", "The stand-in for Google accepts only its own client.");

        TokenResponse t;
        try { t = await client.ExchangeCodeAsync(cl.ClientId, cl.ClientSecret, flow.Code, redirectUri, flow.Verifier, ct); }
        catch (GoogleException e) { return e.Failure == GoogleFailure.Unavailable ? Error.Conflict("google.unreachable", "Google is not reachable.") : Error.Invalid("google.exchange_failed", "Google did not accept the sign-in."); }

        if (flow.Purpose == "tasks") return await FinishTasksAsync(userId, t, ct);          // its own checks: the account first, then the scopes

        var (missing, extra) = GoogleScopes.Compare(t.Scope);
        if (extra.Length > 0)                                      // never keep a token that can do more than we asked for
        {
            await client.RevokeAsync(t.RefreshToken ?? t.AccessToken, ct);
            return Error.Invalid("google.scope_too_wide", "Google granted more than was asked for.");
        }
        if (missing.Length > 0)
        {
            await client.RevokeAsync(t.RefreshToken ?? t.AccessToken, ct);
            return Error.Invalid("google.scope_missing", "Not every permission was granted.");
        }

        // which account is this? One Google account belongs to one person; another account than before is a disconnect plus a connect
        string? account;
        try { account = (await client.ListCalendarsAsync(t.AccessToken, ct)).FirstOrDefault(c => c.Primary)?.Id; }
        catch (GoogleException) { await client.RevokeAsync(t.RefreshToken ?? t.AccessToken, ct); return Error.Conflict("google.unreachable", "Google is not reachable."); }
        if (account is null) { await client.RevokeAsync(t.RefreshToken ?? t.AccessToken, ct); return Error.Invalid("google.exchange_failed", "Google did not say which account this is."); }
        if (await store.AccountHolderAsync(account, ct) is { } holder && holder != userId)
        {
            // not revoked: revoking would end the grant of that account for the person who holds it. The token is simply dropped here.
            return Error.Conflict("google.account_in_use", "This Google account is already connected for another person.");
        }
        var before = await store.GetConnectionAsync(userId, ct);
        if (before?.AccountLabel is { } old && !string.Equals(old, account, StringComparison.OrdinalIgnoreCase))
        {
            if (before.RefreshToken is { Length: > 0 } oldToken) await client.RevokeAsync(oldToken, ct);
            await store.ForgetAllAsync(userId, dropOwnEntries: false, keepOwnCalendarId: null, ct);
        }
        if (t.RefreshToken is null && (await store.GetConnectionAsync(userId, ct))?.RefreshToken is null)
        {
            await client.RevokeAsync(t.AccessToken, ct);
            return Error.Invalid("google.exchange_failed", "Google sent no long-lived access.");
        }

        await store.SaveTokensAsync(userId, t.RefreshToken, t.AccessToken, clock.GetUtcNow().AddSeconds(t.ExpiresIn), t.Scope, account, ct);
        var listed = await RefreshCalendarsAsync(userId, (await plan.GetAsync(userId, ct)).Zone, ct);
        return listed.Ok ? Result.Success : listed.Error!;
    }

    /// <summary>The second consent (the one-time read-in of Google Tasks): the grant must be the same account and now holds the tasks scope besides the three. Nothing else changes.</summary>
    private async Task<Result> FinishTasksAsync(Guid userId, TokenResponse t, CancellationToken ct)
    {
        // The second consent adds to an existing grant (include_granted_scopes), so a token from it belongs to the account's one grant: revoking it would end the
        // calendar connection too (or somebody else's, if another account was active on the device). Only a token that holds nothing but the tasks scope is revoked.
        async Task DropAsync() { if (!GoogleScopes.Compare(t.Scope).Missing.Length.Equals(GoogleScopes.Wanted.Length)) return; await client.RevokeAsync(t.RefreshToken ?? t.AccessToken, ct); }
        var before = await store.GetConnectionAsync(userId, ct);
        if (before is not { Status: "connected" }) { await DropAsync(); return Error.Conflict("google.not_connected", "Google is not connected."); }
        if (!GoogleScopes.HasTasks(t.Scope)) { await DropAsync(); return Error.Invalid("tasks.scope_missing", "The permission to read tasks was not granted."); }
        string? account;
        try { account = (await client.ListCalendarsAsync(t.AccessToken, ct)).FirstOrDefault(c => c.Primary)?.Id; }
        catch (GoogleException e) when (e.Failure == GoogleFailure.Forbidden) { await DropAsync(); return Error.Invalid("google.other_account", "That is another Google account than the connected one."); }   // the same account would hold the calendar permission too
        catch (GoogleException) { return Error.Conflict("google.unreachable", "Google is not reachable."); }
        if (!string.Equals(account, before.AccountLabel, StringComparison.OrdinalIgnoreCase)) { await DropAsync(); return Error.Invalid("google.other_account", "That is another Google account than the connected one."); }
        if (GoogleScopes.Compare(t.Scope) is var (missing, extra) && (extra.Length > 0 || missing.Length > 0)) return Error.Invalid(extra.Length > 0 ? "google.scope_too_wide" : "google.scope_missing", "The grant is not what was asked for.");
        await store.SaveTokensAsync(userId, t.RefreshToken, t.AccessToken, clock.GetUtcNow().AddSeconds(t.ExpiresIn), t.Scope, account, ct);
        return Result.Success;
    }

    /// <summary>Reads the calendar list and makes sure the own calendar exists (once).</summary>
    public async Task<Result> RefreshCalendarsAsync(Guid userId, string zone, CancellationToken ct)
    {
        var token = await tokens.AccessAsync(userId, ct);
        if (token is null) return Error.Conflict("google.not_connected", "Google is not connected.");
        try
        {
            var listed = await client.ListCalendarsAsync(token, ct);
            await store.UpsertCalendarsAsync(userId, listed, ct);
            if (await store.OwnCalendarAsync(userId, ct) is null)
            {
                // Only a calendar this person kept at a disconnect is taken back, by the id we remembered (never by a marker in its description: anybody
                // a calendar is shared with can read that). Otherwise a new calendar is made.
                // The remembered id carries the account it belonged to: another account never takes it back.
                var kept = await store.KeptOwnCalendarAsync(userId, ct);
                var label = (await store.GetConnectionAsync(userId, ct))?.AccountLabel;
                var keptId = kept is not null && label is not null && kept.StartsWith(label + "\n", StringComparison.OrdinalIgnoreCase) ? kept[(label.Length + 1)..] : null;
                var found = keptId is null ? null : listed.FirstOrDefault(c => c.Id == keptId && c.AccessRole == "owner");
                if (found is not null) await store.AddOwnCalendarAsync(userId, found.Id, found.Summary, ct);
                else
                {
                    var made = await client.InsertCalendar(token, OwnCalendarName, Marker(userId), zone, ct);
                    await store.AddOwnCalendarAsync(userId, made.Id, OwnCalendarName, ct);
                }
                await store.SetKeptOwnCalendarAsync(userId, null, ct);
                if (await store.OwnCalendarAsync(userId, ct) is { } created) await entries.AdoptLocalPlanAsync(userId, created.Id, ct);
            }
            await store.MarkCalendarsSyncedAsync(userId, ct);
            return Result.Success;
        }
        catch (GoogleException e)
        {
            log.LogWarning("Reading the calendar list failed: {Failure}", e.Failure);
            return e.Failure switch
            {
                GoogleFailure.Forbidden => Error.Forbidden("google.refused", "Google refused the request."),
                GoogleFailure.RateLimited => Error.TooMany(60),
                _ => Error.Conflict("google.unreachable", "Google is not reachable."),
            };
        }
    }

    /// <summary>Disconnect: optionally delete the own calendar at Google, revoke the token (best effort), then forget everything locally in one transaction in any case.</summary>
    public async Task DisconnectAsync(Guid userId, bool deleteOwnCalendar, CancellationToken ct)
    {
        var conn = await store.GetConnectionAsync(userId, ct);
        var own = await store.OwnCalendarAsync(userId, ct);
        if (conn?.RefreshToken is not null)
        {
            if (deleteOwnCalendar && own is not null && await tokens.AccessAsync(userId, ct) is { } token)
            {
                try { await client.DeleteCalendar(token, own.GoogleId, ct); }
                catch (GoogleException e) { log.LogWarning("Deleting the own calendar failed: {Failure}", e.Failure); }
            }
            await client.RevokeAsync(conn.RefreshToken, ct);
        }
        await store.ForgetAllAsync(userId, deleteOwnCalendar, !deleteOwnCalendar && own is not null && conn?.AccountLabel is { } label ? label + "\n" + own.GoogleId : null, ct);
    }

    /// <summary>Revokes the tokens of people who were deleted (a trigger left them in the queue); best effort.</summary>
    public async Task RevokeDeletedAsync(CancellationToken ct)
    {
        await store.PurgeRevokeQueueAsync(ct);
        foreach (var (_, token) in await store.TakeRevokeQueueAsync(ct)) await client.RevokeAsync(token, ct);
    }
}
