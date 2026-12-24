using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Base.Core;
using Base.Data;
using Npgsql;
using Calendar.Entries;

namespace Calendar.Google;

/// <summary>
/// What the app does with a person's Google calendars around the base's connection (ARCHITECTURE.md): reading the calendar list, making the one own calendar, and what goes when a person disconnects or connects another account.
/// The connect, the tokens, the client and the revoke are the base's (<c>OutsideConnect</c>, <c>OutsideTokens</c>); here only the app's own calls to Google and the app's own rows. Failures are returned as errors with a fixed code (CODE-04);
/// the text of Google's answers is never kept.
/// </summary>
public sealed class GoogleService(GoogleStore store, GoogleClient client, GoogleAccess access, PlanSettingsStore plan, EntryStore entries, NpgsqlDataSource db, TimeProvider clock, ILogger<GoogleService> log)
{
    public const string OwnCalendarName = "Plan";

    public static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    /// <summary>The marker in the description of the own calendar: a hash, never a name. It is informational only; a calendar is never adopted because of it.</summary>
    public static string Marker(Guid userId) => "calendar-app:" + Hash(userId.ToString())[..16];

    /// <summary>
    /// After the base finished a connect (of a further account, or of one again): that account's calendar list is read, and the own calendar made or found again when this is the account it belongs in. Other accounts are not touched.
    /// </summary>
    public async Task<Result> AfterConnectAsync(Guid userId, Guid accountId, CancellationToken ct) =>
        await RefreshAccountAsync(new(userId, accountId), (await plan.GetAsync(userId, ct)).Zone, ct);

    /// <summary>
    /// The lock over a person's calendar rows (F2, F3): the list, making, renaming and deleting a calendar never run twice at once, here or in another instance. <paramref name="wait"/>: take the turn
    /// when the other is done (up to half a minute); else null at once when somebody holds it. Dispose it to let go. Whoever needs the lock of an account too takes that one first.
    /// </summary>
    public Task<PersonLock?> LockPersonAsync(Guid userId, bool wait, CancellationToken ct) => store.LockPersonAsync(userId, wait ? Patience : TimeSpan.Zero, ct);

    private Task<PersonLock?> LockAccountAsync(AccountKey account, CancellationToken ct) => store.LockAccountAsync(account, Patience, ct);

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);
    private static readonly Error Busy = Error.TooMany(10);

    /// <summary>Reads the calendar list of every connected account of the person; the answer is the first failure, the other accounts are read all the same.</summary>
    public async Task<Result> RefreshCalendarsAsync(Guid userId, string zone, CancellationToken ct)
    {
        var connected = (await store.AccountsAsync(userId, ct)).Where(a => a.Connected).OrderByDescending(a => a.IsDefault).ToList();
        if (connected.Count == 0) return NotConnected;
        var result = Result.Success;
        foreach (var account in connected)
            if (await RefreshAccountAsync(account.Key, zone, ct) is { Ok: false } failed && result.Ok) result = failed;
        return result;
    }

    /// <summary>
    /// Reads the calendar list of ONE account and takes it over, then makes sure what the app keeps in that account is there: the calendars kept at a disconnect are taken back, and the own calendar is made where it belongs. The call to Google for the
    /// list is made before the person's lock is taken, so a slow account holds up nobody.
    /// </summary>
    public async Task<Result> RefreshAccountAsync(AccountKey account, string zone, CancellationToken ct)
    {
        try
        {
            var listed = await access.RunAsync(account, token => client.ListCalendarsAsync(token, ct), ct);
            await using var held = await LockPersonAsync(account.UserId, wait: true, ct);
            if (held is null) return Busy;
            // disconnected while the list was on its way: nothing of it is taken
            if (await store.FindAccountAsync(account.UserId, account.Id, ct) is not { Connected: true } row) return NotConnected;
            await store.EnsureAccountAsync(account, row.Label, ct);
            await store.UpsertCalendarsAsync(account, listed, ct);
            var kept = await store.KeptAsync(account.UserId, row.Label, ct);
            // the lock is held, so nobody else makes the own calendar between this look at the row and the insert below
            var own = await store.OwnCalendarAsync(account.UserId, ct);
            if (own is null) await OwnCalendarAsync(row, kept, listed, zone, ct);
            else if (own.AccountId == account.Id && kept?.Own == own.GoogleId)          // a restore that stopped half way is finished
            {
                await entries.AdoptKeptAsync(account.UserId, own.Id, "own", ct, own.GoogleId);
                await store.ClearKeptOwnAsync(account.UserId, ct);
            }
            await RestoreAiCalendarAsync(row, kept, listed, ct);
            await RestoreExtraCalendarsAsync(row, kept, listed, ct);
            await store.ForgetKeptIdsAsync(account, ct);
            await store.MarkCalendarsSyncedAsync(account, ct);
            return Result.Success;
        }
        catch (GoogleException e)
        {
            log.LogWarning("Reading the calendar list failed: {Failure}", e.Failure);
            return Failed(e);
        }
    }

    /// <summary>
    /// The own calendar, when there is none: the one kept at a disconnect of this very account is taken back (by the id we remembered, never by a marker in its description: anybody a calendar is shared with can read that). Else one is made here only
    /// when it belongs here: in the account it was in before, or, when none ever left, in the default account. When it was in an account that is gone while others stay, nothing is made: the person is asked in the settings.
    /// </summary>
    private async Task OwnCalendarAsync(AccountRow account, KeptCalendars? kept, IReadOnlyList<GoogleCalendarInfo> listed, string zone, CancellationToken ct)
    {
        var found = kept?.Own is { } id ? listed.FirstOrDefault(c => c.Id == id && c.AccessRole == "owner") : null;
        if (found is null)
        {
            var left = await store.OwnLeftAsync(account.UserId, ct);
            var here = left is not null ? string.Equals(left, account.Label, StringComparison.OrdinalIgnoreCase)
                : account.IsDefault || !(await store.AccountsAsync(account.UserId, ct)).Any(a => a.IsDefault && a.Connected);
            if (!here) return;
        }
        if (found is not null) await store.AddOwnCalendarAsync(account.Key, found.Id, found.Summary, ct);
        else
        {
            var made = await access.RunAsync(account.Key, token => client.InsertCalendar(token, OwnCalendarName, Marker(account.UserId), zone, ct), ct);
            await store.AddOwnCalendarAsync(account.Key, made.Id, OwnCalendarName, ct);
        }
        if (await store.OwnCalendarAsync(account.UserId, ct) is not { } created) return;
        if (found is not null) await entries.AdoptKeptAsync(account.UserId, created.Id, "own", ct, found.Id);
        // any other own calendar that was waited for is not coming back as the own one
        await entries.ForgetKeptAsync(account.UserId, "own", ct);
        await store.ClearKeptOwnAsync(account.UserId, ct);
        await store.SetOwnLeftAsync(account.UserId, null, ct);
        await entries.AdoptLocalPlanAsync(account.UserId, created.Id, ct);
    }

    /// <summary>The AI's calendar kept at a disconnect is taken back like the own one, by the remembered id and only for the same account. Never made here: giving the AI a calendar is the person's act (<see cref="MakeAiCalendarAsync"/>).</summary>
    private async Task RestoreAiCalendarAsync(AccountRow account, KeptCalendars? kept, IReadOnlyList<GoogleCalendarInfo> listed, CancellationToken ct)
    {
        if (kept?.Ai is not { } keptId) return;
        if (await store.AiCalendarAsync(account.UserId, ct) is { } there && there.GoogleId == keptId) await entries.AdoptKeptAsync(account.UserId, there.Id, "ai", ct, keptId);          // stopped half way
        else if (await store.AiCalendarAsync(account.UserId, ct) is null && listed.FirstOrDefault(c => c.Id == keptId && c.AccessRole == "owner") is { } found)
        {
            await store.AddAiCalendarAsync(account.Key, found.Id, found.Summary, ct);
            var id = (await store.AiCalendarAsync(account.UserId, ct))!.Id;
            await entries.AdoptKeptAsync(account.UserId, id, "ai", ct, found.Id);
            await entries.AdoptAiEntriesAsync(account.UserId, id, ct);
        }
        else await entries.ForgetKeptAsync(account.UserId, "ai", ct, keptId);
        await store.ClearKeptAiAsync(account.UserId, account.Label, ct);
    }

    /// <summary>The kept calendars of the person are taken back like the own one (only for the same account); entries of one that is gone stay in the app without a calendar.</summary>
    private async Task RestoreExtraCalendarsAsync(AccountRow account, KeptCalendars? kept, IReadOnlyList<GoogleCalendarInfo> listed, CancellationToken ct)
    {
        if (kept?.Extras is not { } json || JsonSerializer.Deserialize<List<KeptExtra>>(json) is not { } extras) return;
        foreach (var k in extras)
        {
            if (listed.FirstOrDefault(c => c.Id == k.Id && c.AccessRole == "owner") is { } found)
            {
                var id = await store.AddExtraCalendarAsync(account.Key, found.Id, found.Summary, k.Colour, k.Shown, ct);
                await entries.AdoptKeptAsync(account.UserId, id, "extra", ct, k.Id);
            }
            await entries.ForgetKeptAsync(account.UserId, "extra", ct, k.Id);
        }
        await store.ClearKeptExtrasAsync(account.UserId, account.Label, ct);
    }

    private static readonly Error NotConnected = Error.Conflict("google.not_connected", "Google is not connected.");
    private static readonly Error NoAccount = Error.NotFound("google.no_account", "This account is not connected.");

    /// <summary>The account a new calendar is made in: the one the person chose (only one of their own), else the default one. It must be connected.</summary>
    private async Task<Result<AccountRow>> TargetAsync(Guid userId, Guid? chosen, CancellationToken ct)
    {
        var accounts = await store.AccountsAsync(userId, ct);
        var account = chosen is { } id ? accounts.FirstOrDefault(a => a.Id == id) : accounts.FirstOrDefault(a => a.IsDefault);
        if (account is null) return chosen is null || accounts.Count == 0 ? NotConnected : NoAccount;
        return account.Connected ? account : NotConnected;
    }

    /// <summary>Makes another calendar of the person's own at Google (the app made it, so it may write there). At most <see cref="GoogleStore.MaxExtraCalendars"/>.</summary>
    public async Task<Result<Guid>> MakeCalendarAsync(Guid userId, Guid? accountId, string name, int? colour, string zone, CancellationToken ct)
    {
        var target = await TargetAsync(userId, accountId, ct);
        if (!target.Ok) return target.Error!;
        var account = target.Value.Key;
        await using var reading = await LockAccountAsync(account, ct);
        await using var held = await LockPersonAsync(userId, wait: true, ct);
        if (reading is null || held is null) return Busy;
        if (await store.ExtraCountAsync(userId, ct) >= GoogleStore.MaxExtraCalendars) return Error.Conflict("calendar.too_many", "That is enough calendars.");
        try
        {
            var made = await access.RunAsync(account, token => client.InsertCalendar(token, name, Marker(userId), zone, ct), ct);
            return await store.AddExtraCalendarAsync(account, made.Id, name, colour, ct: ct);
        }
        catch (GoogleException e)
        {
            log.LogWarning("Making a calendar failed: {Failure}", e.Failure);
            return Failed(e);
        }
    }

    /// <summary>Renames a calendar the person made, at Google and here. Any other calendar, or one of another person, is not found.</summary>
    public async Task<Result> RenameCalendarAsync(Guid userId, Guid id, string name, CancellationToken ct)
    {
        if (await store.FindCalendarAsync(userId, id, ct) is not { IsExtra: true } cal) return Error.NotFound();
        if (cal.Summary == name) return Result.Success;
        if (cal.AccountId is not { } of || await store.FindAccountAsync(userId, of, ct) is not { Connected: true } account) return NotConnected;
        await using var held = await LockPersonAsync(userId, wait: true, ct);
        if (held is null) return Busy;
        try
        {
            await access.RunAsync(account.Key, token => client.RenameCalendar(token, cal.GoogleId, name, ct), ct);
            await store.SetSummaryAsync(userId, id, name, ct);
            return Result.Success;
        }
        catch (GoogleException e)
        {
            log.LogWarning("Renaming a calendar failed: {Failure}", e.Failure);
            return Failed(e);
        }
    }

    /// <summary>
    /// Deletes a calendar the person made: at Google for good, then here. Its entries are not lost: each is deleted like any entry (listed on the Changes page), and waits in the bin for 30 days as one of the own calendar, from where it can be brought back.
    /// </summary>
    public async Task<Result> DeleteCalendarAsync(Author by, Guid id, CancellationToken ct)
    {
        var userId = by.UserId;
        if (await store.FindCalendarAsync(userId, id, ct) is not { IsExtra: true, AccountId: { } of }) return Error.NotFound();
        var account = new AccountKey(userId, of);
        await using var reading = await LockAccountAsync(account, ct);
        await using var held = await LockPersonAsync(userId, wait: true, ct);
        if (reading is null || held is null) return Busy;
        if (await store.FindCalendarAsync(userId, id, ct) is not { IsExtra: true } cal) return Error.NotFound();
        if (await store.FindAccountAsync(userId, of, ct) is not { Connected: true }) return NotConnected;
        if (await store.OwnCalendarAsync(userId, ct) is not { } own) return NotConnected;
        try { await access.RunAsync(account, token => client.DeleteCalendar(token, cal.GoogleId, ct), ct); }
        catch (GoogleException e) when (e.Failure is GoogleFailure.NotFound or GoogleFailure.Gone) { /* gone already */ }
        catch (GoogleException e)
        {
            log.LogWarning("Deleting a calendar failed: {Failure}", e.Failure);
            return Failed(e);
        }
        await db.InTransactionAsync(async (conn, tx) =>
        {
            await using var sql = SqlTx.Over(conn, tx);
            await EntryWrites.LeaveCalendarAsync(sql, by, id, own.Id, clock.GetUtcNow(), ct);
            await sql.ExecAsync("delete from google_removal where user_id = $1 and calendar_id = $2", ct, userId, id);
            await sql.ExecAsync("delete from google_calendar where user_id = $1 and (id = $2 or google_id = $3 and twin)", ct, userId, id, cal.GoogleId);
        }, ct);
        return Result.Success;
    }

    /// <summary>
    /// Makes the AI's calendar at Google, once: a second call finds the row and does nothing. The person's lock keeps two presses from making two. Only for a connected account.
    /// </summary>
    public async Task<Result> MakeAiCalendarAsync(Guid userId, Guid? accountId, string name, string zone, CancellationToken ct)
    {
        var target = await TargetAsync(userId, accountId, ct);
        if (!target.Ok) return target.Error!;
        var account = target.Value.Key;
        await using var reading = await LockAccountAsync(account, ct);
        await using var held = await LockPersonAsync(userId, wait: true, ct);
        if (reading is null || held is null) return Busy;
        if (await store.AiCalendarAsync(userId, ct) is not null) return Result.Success;
        try
        {
            var made = await access.RunAsync(account, token => client.InsertCalendar(token, name, Marker(userId), zone, ct), ct);
            await store.AddAiCalendarAsync(account, made.Id, name, ct);
            // one kept in an account that is gone is not waited for any more
            await entries.ForgetKeptAsync(userId, "ai", ct);
            await db.ExecAsync("update google_account set kept_ai_calendar_id = null where user_id = $1", ct, userId);
            await entries.AdoptAiEntriesAsync(userId, (await store.AiCalendarAsync(userId, ct))!.Id, ct);
            return Result.Success;
        }
        catch (GoogleException e)
        {
            log.LogWarning("Making the AI's calendar failed: {Failure}", e.Failure);
            return Failed(e);
        }
    }

    /// <summary>
    /// "Make the own calendar here": after the account that held it was disconnected while others stayed, the person says in which account it is made anew. Nothing happens when there is one.
    /// </summary>
    public async Task<Result> MakeOwnCalendarAsync(Guid userId, Guid accountId, string zone, CancellationToken ct)
    {
        var target = await TargetAsync(userId, accountId, ct);
        if (!target.Ok) return target.Error!;
        var account = target.Value;
        // the list first: a calendar kept at a disconnect of this account is found there; without the list nothing is made, or there would be two
        IReadOnlyList<GoogleCalendarInfo> listed;
        try { listed = await access.RunAsync(account.Key, token => client.ListCalendarsAsync(token, ct), ct); }
        catch (GoogleException e)
        {
            log.LogWarning("Reading the calendar list failed: {Failure}", e.Failure);
            return Error.Conflict("google.own_list", "The calendar list of this account cannot be read right now, so nothing is made.");
        }
        await using var held = await LockPersonAsync(userId, wait: true, ct);
        if (held is null) return Busy;
        if (await store.OwnCalendarAsync(userId, ct) is not null) return Result.Success;
        try
        {
            await store.EnsureAccountAsync(account.Key, account.Label, ct);
            await store.UpsertCalendarsAsync(account.Key, listed, ct);
            await store.SetOwnLeftAsync(userId, account.Label, ct);
            await OwnCalendarAsync(account, await store.KeptAsync(userId, account.Label, ct), listed, zone, ct);
            return Result.Success;
        }
        catch (GoogleException e)
        {
            log.LogWarning("Making the own calendar failed: {Failure}", e.Failure);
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
        var accounts = await store.AccountsAsync(userId, ct);
        if (!accounts.Any(a => a.Connected)) return NotConnected;
        await using var held = await LockPersonAsync(userId, wait: true, ct);
        if (held is null) return Busy;
        var notMissing = Error.Conflict("google.own_not_missing", "The own calendar is not missing.");
        var missing = await entries.MissingCalendarsAsync(userId, ct);
        // the own one, the AI's, or both, each in the account it is in; the AI's only when the person asks
        var lost = (await store.ListCalendarsAsync(userId, ct)).Where(x => x.IsOwn && missing.Contains(x.Id) && (aiToo || !x.IsAi && x.AiEdit) && accounts.Any(a => a.Id == x.AccountId && a.Connected)).ToList();
        if (lost.Count == 0) return notMissing;
        try
        {
            foreach (var cal in lost)
            {
                var account = new AccountKey(userId, cal.AccountId!.Value);
                var made = await access.RunAsync(account, token => client.InsertCalendar(token, cal.IsAi || cal.IsExtra ? cal.Summary : OwnCalendarName, Marker(userId), zone, ct), ct);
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
    /// Disconnects ONE account on the app's side, before the base takes its connection back: optionally the app's calendars in this account are deleted at Google (best effort, it needs the token that is still there), then what the app keeps of this account
    /// goes in one transaction. What stays at Google is remembered for a reconnect of the same account. Every other account goes on as before. <paramref name="disconnect"/> (the base takes the connection back) runs while the locks are still
    /// held, so no round reads the account again, or makes a calendar in it, between the two.
    /// </summary>
    public async Task<Result> ForgetAsync(AccountKey account, bool deleteOwnCalendar, Func<Task> disconnect, CancellationToken ct)
    {
        await using var reading = await LockAccountAsync(account, ct);
        await using var held = await LockPersonAsync(account.UserId, wait: true, ct);
        if (reading is null || held is null) return Busy;
        if (deleteOwnCalendar)
            foreach (var cal in (await store.ListCalendarsAsync(account.UserId, ct)).Where(c => c.IsOwn && c.AccountId == account.Id))          // every calendar the app made in this account
                try { await access.RunAsync(account, token => client.DeleteCalendar(token, cal.GoogleId, ct), ct); }
                catch (GoogleException e) { log.LogWarning("Deleting the own calendar failed: {Failure}", e.Failure); }
        await store.ForgetAccountAsync(account, deleteOwnCalendar, ct);
        await disconnect();
        return Result.Success;
    }
}
