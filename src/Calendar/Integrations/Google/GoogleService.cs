using System.Security.Cryptography;
using System.Text;
using Base.Core;
using Calendar.Entries;

namespace Calendar.Google;

/// <summary>
/// What the app does with a person's Google calendars around the base's connection (ARCHITECTURE.md): reading the calendar list, making the one own calendar, and what goes when a person disconnects or connects another account.
/// The connect, the tokens, the client and the revoke are the base's (<c>OutsideConnect</c>, <c>OutsideTokens</c>); here only the app's own calls to Google and the app's own rows. Failures are returned as errors with a fixed code (CODE-04);
/// the text of Google's answers is never kept.
/// </summary>
public sealed class GoogleService(GoogleStore store, GoogleClient client, GoogleAccess access, PlanSettingsStore plan, EntryStore entries, ILogger<GoogleService> log)
{
    public const string OwnCalendarName = "Plan";

    public static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    /// <summary>The marker in the description of the own calendar: a hash, never a name. It is informational only; a calendar is never adopted because of it.</summary>
    public static string Marker(Guid userId) => "calendar-app:" + Hash(userId.ToString())[..16];

    /// <summary>
    /// After the base finished a connect: another account than before is a disconnect plus a connect (what was read from the old account and the link to its own calendar go; the base queued the old grant for revoking), then the calendar list is read
    /// and the own calendar made or found again.
    /// </summary>
    public async Task<Result> AfterConnectAsync(Guid userId, bool switched, CancellationToken ct)
    {
        if (switched) await store.ForgetAllAsync(userId, dropOwnEntries: false, keepOwnCalendarId: null, ct: ct);
        return await RefreshCalendarsAsync(userId, (await plan.GetAsync(userId, ct)).Zone, ct);
    }

    /// <summary>
    /// The one lock of a person's Google work (F2, F3): the outbox round, the reading of her calendars and the making of the own calendar never run twice at once, here or in another instance. <paramref name="wait"/>: take the turn
    /// when the other is done (up to half a minute); else null at once when somebody holds it. Dispose it to let go.
    /// </summary>
    public Task<PersonLock?> LockPersonAsync(Guid userId, bool wait, CancellationToken ct) => store.LockPersonAsync(userId, wait ? TimeSpan.FromSeconds(30) : TimeSpan.Zero, ct);

    private static readonly Error Busy = Error.TooMany(10);

    /// <summary>Reads the calendar list and makes sure the own calendar exists (once). It takes the person's lock (waits for a round that is running); the worker's round, which holds it already, calls <see cref="RefreshCalendarsLockedAsync"/>.</summary>
    public async Task<Result> RefreshCalendarsAsync(Guid userId, string zone, CancellationToken ct)
    {
        await using var held = await LockPersonAsync(userId, wait: true, ct);
        return held is null ? Busy : await RefreshCalendarsLockedAsync(userId, zone, ct);
    }

    /// <summary>The body of <see cref="RefreshCalendarsAsync"/>; the caller holds the person's lock.</summary>
    public async Task<Result> RefreshCalendarsLockedAsync(Guid userId, string zone, CancellationToken ct)
    {
        try
        {
            var listed = await access.RunAsync(userId, token => client.ListCalendarsAsync(token, ct), ct);
            await store.UpsertCalendarsAsync(userId, listed, ct);
            // the lock is held, so nobody else makes the own calendar between this look at the row and the insert below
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
                    var made = await access.RunAsync(userId, token => client.InsertCalendar(token, OwnCalendarName, Marker(userId), zone, ct), ct);
                    await store.AddOwnCalendarAsync(userId, made.Id, OwnCalendarName, ct);
                }
                await store.SetKeptOwnCalendarAsync(userId, null, ct);
                if (await store.OwnCalendarAsync(userId, ct) is { } created)
                {
                    if (found is not null) await entries.AdoptKeptAsync(userId, created.Id, "own", ct);
                    else await entries.ForgetKeptAsync(userId, "own", ct);
                    await entries.AdoptLocalPlanAsync(userId, created.Id, ct);
                }
            }
            await RestoreAiCalendarAsync(userId, listed, ct);
            await store.MarkCalendarsSyncedAsync(userId, ct);
            return Result.Success;
        }
        catch (GoogleException e)
        {
            log.LogWarning("Reading the calendar list failed: {Failure}", e.Failure);
            return Failed(e);
        }
    }

    /// <summary>The AI's calendar kept at a disconnect is taken back like the own one, by the remembered id and only for the same account. Never made here: giving the AI a calendar is the person's act (<see cref="MakeAiCalendarAsync"/>).</summary>
    private async Task RestoreAiCalendarAsync(Guid userId, IReadOnlyList<GoogleCalendarInfo> listed, CancellationToken ct)
    {
        if (await store.KeptAiCalendarAsync(userId, ct) is not { } kept) return;
        var label = (await store.GetConnectionAsync(userId, ct))?.AccountLabel;
        var keptId = label is not null && kept.StartsWith(label + "\n", StringComparison.OrdinalIgnoreCase) ? kept[(label.Length + 1)..] : null;
        if (await store.AiCalendarAsync(userId, ct) is null && listed.FirstOrDefault(c => c.Id == keptId && c.AccessRole == "owner") is { } found)
        {
            await store.AddAiCalendarAsync(userId, found.Id, found.Summary, ct);
            var id = (await store.AiCalendarAsync(userId, ct))!.Id;
            await entries.AdoptKeptAsync(userId, id, "ai", ct);
            await entries.AdoptAiEntriesAsync(userId, id, ct);
        }
        else await entries.ForgetKeptAsync(userId, "ai", ct);
        await store.SetKeptAiCalendarAsync(userId, null, ct);
    }

    /// <summary>
    /// Makes the AI's calendar at Google, once: a second call finds the row and does nothing. The person's lock keeps two presses from making two. Only for a connected person.
    /// </summary>
    public async Task<Result> MakeAiCalendarAsync(Guid userId, string name, string zone, CancellationToken ct)
    {
        await using var held = await LockPersonAsync(userId, wait: true, ct);
        if (held is null) return Busy;
        if (await store.GetConnectionAsync(userId, ct) is not { Status: "connected" }) return Error.Conflict("google.not_connected", "Google is not connected.");
        if (await store.AiCalendarAsync(userId, ct) is not null) return Result.Success;
        try
        {
            var made = await access.RunAsync(userId, token => client.InsertCalendar(token, name, Marker(userId), zone, ct), ct);
            await store.AddAiCalendarAsync(userId, made.Id, name, ct);
            await entries.AdoptAiEntriesAsync(userId, (await store.AiCalendarAsync(userId, ct))!.Id, ct);
            return Result.Success;
        }
        catch (GoogleException e)
        {
            log.LogWarning("Making the AI's calendar failed: {Failure}", e.Failure);
            return Failed(e);
        }
    }

    /// <summary>A failed call as the error the person sees (a fixed code, never Google's text).</summary>
    private static Error Failed(GoogleException e) => e.Failure switch
    {
        GoogleFailure.NotConnected => Error.Conflict("google.not_connected", "Google is not connected."),
        GoogleFailure.Forbidden => Error.Forbidden("google.refused", "Google refused the request."),
        GoogleFailure.RateLimited => Error.TooMany(60),
        _ => Error.Conflict("google.unreachable", "Google is not reachable."),
    };

    /// <summary>
    /// F37: the own calendar is gone at Google, so a new one is made there (the one place besides the connect that makes it) and the local own row and the waiting entries are pointed to it (the entries are written again). Only after the caller's
    /// own rows say NotFound; a person whose writes fail for another reason, or who has none failing, gets a conflict and nothing changes.
    /// </summary>
    /// <remarks>The AI's calendar is made again only with <paramref name="aiToo"/> (the person on the page): a calendar for the AI is the person's to give.</remarks>
    public async Task<Result> RecreateOwnCalendarAsync(Guid userId, string zone, bool aiToo, CancellationToken ct)
    {
        if (await store.GetConnectionAsync(userId, ct) is not { Status: "connected" }) return Error.Conflict("google.not_connected", "Google is not connected.");
        await using var held = await LockPersonAsync(userId, wait: true, ct);
        if (held is null) return Busy;
        var notMissing = Error.Conflict("google.own_not_missing", "The own calendar is not missing.");
        if (!await entries.OwnCalendarMissingAsync(userId, ct)) return notMissing;
        var missing = await entries.MissingCalendarsAsync(userId, ct);
        var lost = (await store.ListCalendarsAsync(userId, ct)).Where(x => x.IsOwn && missing.Contains(x.Id) && (aiToo || !x.IsAi)).ToList();          // the own one, the AI's, or both; the AI's only when the person asks
        if (lost.Count == 0) return notMissing;
        try
        {
            foreach (var cal in lost)
            {
                var made = await access.RunAsync(userId, token => client.InsertCalendar(token, cal.IsAi ? cal.Summary : OwnCalendarName, Marker(userId), zone, ct), ct);
                if (!await store.RepointCalendarAsync(userId, cal.Id, made.Id, ct)) return notMissing;
            }
            return Result.Success;
        }
        catch (GoogleException e)
        {
            log.LogWarning("Making the own calendar again failed: {Failure}", e.Failure);
            return Failed(e);
        }
    }

    /// <summary>
    /// Before the base takes the connection back: optionally delete the own calendar at Google (best effort, it needs the token that is still there), then forget everything the app kept, in one transaction in any case. The own calendar that stays at Google
    /// is remembered by its id for a reconnect to the same account.
    /// </summary>
    public async Task ForgetAsync(Guid userId, bool deleteOwnCalendar, CancellationToken ct)
    {
        var conn = await store.GetConnectionAsync(userId, ct);
        var own = await store.OwnCalendarAsync(userId, ct);
        var ai = await store.AiCalendarAsync(userId, ct);
        if (conn is not null && deleteOwnCalendar)
            foreach (var cal in new[] { own, ai })          // every calendar the app made
            {
                if (cal is null) continue;
                try { await access.RunAsync(userId, token => client.DeleteCalendar(token, cal.GoogleId, ct), ct); }
                catch (GoogleException e) { log.LogWarning("Deleting the own calendar failed: {Failure}", e.Failure); }
            }
        string? Kept(CalendarRow? cal) => !deleteOwnCalendar && cal is not null && conn?.AccountLabel is { } label ? label + "\n" + cal.GoogleId : null;
        await store.ForgetAllAsync(userId, deleteOwnCalendar, Kept(own), Kept(ai), ct);
    }
}
