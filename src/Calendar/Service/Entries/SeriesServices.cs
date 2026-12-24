using System.Text.Json;
using System.Text.Json.Nodes;
using Base.Core;
using Base.Data;
using Base.Service;
using Calendar.Entries;
using Calendar.Google;
using Calendar.Plans;
using Calendar.Sync;
using Npgsql;

namespace Calendar.Services;

// Rule F, "like Google": a date of a series is changed or deleted alone (MoveEntry/DeleteEntry for a Google calendar, MoveOccurrence/DeleteOccurrence for the app's), with all following, or with all. These services do the last two, and the
// deletes of entries with guests. They are the pages' (no tools): the person chooses. Every statement names the owner (DATA-03).

/// <summary>A series as the entry sheet needs it. <c>Exact</c>: the app reads its rule as Google does (else only one date can be changed). <c>NoFollowing</c>: why "this and all following" is not offered. <c>Changed</c>: single dates were changed or taken out.</summary>
public sealed record SeriesFacts(string? Rule, bool Exact, string? NoFollowing, bool Changed, int Guests, DateOnly First);

/// <summary>A change of more than one date: <c>Scope</c> is "following" or "all", <c>Values</c> the values of the date that was open, <c>Date</c> that date (of a series of the app).</summary>
public sealed record SeriesChangeInput(Guid Id, string Scope, EntryInput Values, bool KeepRepeat = false, string? Date = null, string? Notify = null);

public sealed record SeriesDeleteInput(Guid Id, string Scope, string? Date = null, string? Notify = null);

/// <summary>An entry with guests is deleted: <c>Notify</c> is what the person chose for them; <c>Date</c> takes one date out of a series of the app.</summary>
public sealed record DeleteAskedInput(Guid Id, string Notify, string? Date = null);

/// <summary>What reads of a series at Google need (a read; no write goes from here).</summary>
internal static class SeriesReads
{
    public static readonly Error Gone = Error.Conflict("entry.series_gone", "Google does not have this series any more.");
    public static readonly Error Unreachable = Error.Conflict("google.unreachable", "Google is not reachable.");
    public static readonly Error Inexact = Error.Conflict("entry.series_rule", "The app cannot read the rule of this series exactly, so only one date of it can be changed here.");
    public static readonly Error TooLong = Error.Conflict("entry.too_long", "Google holds a longer note or place than the app shows, so it is not written over. Change it at Google.");
    public static readonly Error Reminders = Error.Conflict("entry.reminders", "This series has reminders the app does not show; together with these it would be more than five.");

    public static DateOnly? Day(string? text) => text is null ? null : new OccurrenceRef(Guid.Empty, text).Day;

    /// <summary>The event as Google holds it now.</summary>
    public static async Task<(JsonElement? Event, Error? Error)> RawAsync(GoogleStore store, GoogleAccess access, GoogleClient client, EntryRow row, string eventId, CancellationToken ct)
    {
        if (row.CalendarId is not { } id || await store.FindCalendarAsync(row.UserId, id, ct) is not { IsOwn: false } calendar) return (null, WriteGate.ReadOnly);
        if (calendar.AccountId is not { } of) return (null, Unreachable);
        try
        {
            var found = await access.RunAsync(new(row.UserId, of), t => client.GetRawAsync(t, calendar.GoogleId, eventId, ct), ct);          // the calendar row's own account
            return found is { } e && !(e.TryGetProperty("status", out var s) && s.GetString() == "cancelled") ? (e, null) : (null, Gone);
        }
        catch (GoogleException) { return (null, Unreachable); }
    }
}

/// <summary>What is known of the series an entry is a date of, for the sheet and its questions.</summary>
[NoTool("the entry sheet's own read")]
public sealed class ReadSeries(EntryStore entries, GoogleStore store, GoogleAccess access, GoogleClient client, PlanSettingsStore settings, NpgsqlDataSource db) : Service<Guid, SeriesFacts>
{
    // Execute: a read of Google must not sit inside a transaction
    public override ServiceInfo Info => new(Op.Execute, "entries.read");

    protected override async ValueTask<Result<SeriesFacts>> Run(Call<Guid> c)
    {
        var row = await entries.FindAsync(c.UserId, c.In, c.Ct);
        if (row is null || row.DeletedAt is not null) return Error.NotFound();
        if (!row.Readonly)
        {
            if (row.Recur is null) return Error.NotFound();
            var first = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(row.StartsAt, GoogleWriter.Zone(row.Zone)).DateTime);
            var exact = Recurrence.Exact(row.Recur, row.StartsAt, row.AllDay, row.Zone);
            return new SeriesFacts(row.Recur, exact, row.Guests > 0 ? "guests" : null, false, row.Guests, first);
        }
        if (row.GSeries is null || !row.Editable) return Error.NotFound();
        var (raw, error) = await SeriesReads.RawAsync(store, access, client, row, row.GSeries, c.Ct);
        if (error is not null) return error;
        var master = SeriesRules.Read(raw!.Value, GoogleWriter.Zone((await settings.GetAsync(c.UserId, c.Ct)).Zone));
        if (master is null) return SeriesReads.Inexact;
        var changed = await db.ScalarAsync<bool>("""
            select exists (select 1 from entry where user_id = $1 and calendar_id = $2 and g_series = $3 and (deleted_at is not null or g_original is distinct from starts_at or title <> $4))
            """, c.Ct, c.UserId, row.CalendarId, row.GSeries, raw.Value.TryGetProperty("summary", out var s) ? EventJson.Clean(s.GetString()) : "");
        var (_, guests) = WriteRules.Facts(raw.Value);
        return new SeriesFacts(master.Rule, master.Exact, SeriesRules.CannotSplit(raw.Value), changed, guests, master.FirstDate);
    }
}

/// <summary>"This and all following" or "all": changes a series. In a Google calendar of the person's own the series is read now and the steps are queued; they are sent at once when Google answers.</summary>
[NoTool("which dates of a series are changed is the person's choice on the page")]
public sealed class ChangeSeries(EntryStore entries, GoogleStore store, GoogleAccess access, GoogleClient client, PlanSettingsStore settings, PlanStore plans, NpgsqlDataSource db, GoogleSyncWorker worker) : Service<SeriesChangeInput, None>
{
    public override ServiceInfo Info => new(Op.Execute, "entries.write");

    protected override Error? Validate(SeriesChangeInput input)
    {
        var v = EntryRules.Check(input.Values).V;
        v.OneOf("scope", input.Scope, ["following", "all"]);
        if (!WriteGate.NotifyOk(input.Notify)) v.Fail("notify", Validator.NotValid);
        return v.Error;
    }

    protected override async ValueTask<Result<None>> Run(Call<SeriesChangeInput> c)
    {
        if (c.Caller.SeesAsAi()) return WriteGate.NotFreed;
        var (_, next) = EntryRules.Check(c.In.Values);
        var row = await entries.FindAsync(c.UserId, c.In.Id, c.Ct);
        if (row is null || row.DeletedAt is not null) return Error.NotFound();
        next = next with { Kind = row.Origin is "routine" or "task" ? row.Kind : next.Kind };
        var error = row.Readonly ? await TheirsAsync(c, row, next) : await OursAsync(c, row, next);
        if (error is not null) return error;
        await plans.MarkDirtyAsync(c.UserId, c.Ct);
        c.Wrote();
        try { await worker.SyncPersonAsync(c.UserId, c.Ct, wait: true); }          // sent and read back at once, so the page shows what Google holds
        catch (Exception e) when (e is not OperationCanceledException) { /* it stays queued */ }
        return new None();
    }

    /// <summary>A series of the app's own calendars: only "this and all following" comes here (all dates are a change of the entry, <see cref="MoveEntry"/>).</summary>
    private async Task<Error?> OursAsync(Call<SeriesChangeInput> c, EntryRow row, CheckedEntry next)
    {
        if (row.Recur is null || SeriesReads.Day(c.In.Date) is not { } at || c.In.Scope != "following") return Error.NotFound();
        if (EntryWrites.CannotSplit(row, at) is { } why) return why == "series_rule" ? SeriesReads.Inexact : Error.Conflict("entry." + why, "This and all following cannot be changed here.");
        if (row.Guests > 0) return Error.Conflict("entry.series_guests", "This series has guests: a new series would lose them.");
        return await db.InTransactionAsync<Error?>(async (conn, tx) =>
        {
            await PlanStore.LockAsync(conn, tx, c.UserId, c.Ct);
            await using var sql = SqlTx.Over(conn, tx);
            return await EntryWrites.SplitAsync(sql, Writers.By(c), row.Id, at, next, c.In.KeepRepeat, c.Ct) is null
                ? Error.Conflict("entry.series_day", "This rule cannot be moved to other days. Choose a new repeat.") : null;
        }, c.Ct);
    }

    /// <summary>A series in a Google calendar of the person's own (or a single event there that gets a repeat).</summary>
    private async Task<Error?> TheirsAsync(Call<SeriesChangeInput> c, EntryRow row, CheckedEntry next)
    {
        if (row.GFixed is { } fixedWhy) return WriteGate.Fixed(fixedWhy);
        if (!row.Editable) return WriteGate.ReadOnly;
        if (row.Recur is not null) return WriteGate.Pending;
        next = WriteGate.KeepTimes(next, row);
        var fields = EntryWrites.Differences(row, next with { Recur = null }).ToList();
        var person = GoogleWriter.Zone((await settings.GetAsync(c.UserId, c.Ct)).Zone);

        string target; SeriesPlan plan; string? etag; int guests; string? newId = null; JsonObject? copy = null; JsonElement there;
        if (row.GSeries is { } series)
        {
            var (raw, error) = await SeriesReads.RawAsync(store, access, client, row, series, c.Ct);
            if (error is not null) return error;
            var master = SeriesRules.Read(raw!.Value, person);
            if (master is null || !master.Exact) return SeriesReads.Inexact;
            var (notTheirs, count) = WriteRules.Facts(raw.Value);
            if (notTheirs is not null) return WriteGate.Fixed(notTheirs);
            string? rule = null;
            if (!c.In.KeepRepeat && (next.Recur ?? "") != (Recurrence.Check(master.Rule, fromGoogle: true) ?? "")) { fields.Add(EventBody.Recur); rule = next.Recur ?? ""; }
            if (fields.Count == 0) return null;
            var at = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(row.GOriginal ?? row.StartsAt, master.Zone).DateTime);
            var following = c.In.Scope == "following" && at > master.FirstDate;
            if (following && SeriesRules.CannotSplit(raw.Value) is { } lost)
                return lost == "guests" ? Error.Conflict("entry.series_guests", "This series has guests: a new series would lose them.")
                    : Error.Conflict("entry.series_extras", "This series holds something a new series cannot take along (an attachment, a video call): change one date, or all.");
            var old = new SeriesRules.Dates(row.StartsAt, row.EndsAt, row.AllDay);
            if (following) newId = GoogleClient.EventId(Ids.New());
            var (why, made) = following ? SeriesRules.Following(master, at, old, next, [.. fields], rule, newId!) : SeriesRules.All(master, old, next, [.. fields], rule);
            if (made is null) return why == "series_day" ? Error.Conflict("entry.series_day", "This rule cannot be moved to other days. Choose a new repeat.") : Error.Conflict("entry.cannot_split", "This and all following cannot be changed here.");
            (target, plan, etag, guests, there) = (series, made, master.Etag, count, raw.Value);
        }
        else
        {
            // a single event that becomes a series: the event itself is the series
            if (next.Recur is null || row.GoogleEventId is null) return Error.Conflict("entry.one_date", "This entry is one date: change it as it is.");
            var (raw, error) = await SeriesReads.RawAsync(store, access, client, row, row.GoogleEventId, c.Ct);
            if (error is not null) return error;
            var (notTheirs, count) = WriteRules.Facts(raw!.Value);
            if (notTheirs is not null) return WriteGate.Fixed(notTheirs);
            if ((raw.Value.TryGetProperty("etag", out var t) ? t.GetString() : null) != row.GoogleEtag) return Error.Conflict("calendar.changed_since", "Google has a newer version of this entry. Open it again.");
            fields.Add(EventBody.Recur);
            var changed = row with { Title = next.Title, StartsAt = next.Start, EndsAt = next.End, AllDay = next.AllDay, Busy = next.Busy, Location = next.Location, Notes = next.Notes, Color = next.Color, Reminders = next.Reminders, Recur = next.Recur, GoogleColor = next.Color == row.Color ? row.GoogleColor : null };
            var body = EventBody.Changed(changed, [.. fields.Where(f => f is not (EventBody.Time or EventBody.Recur))], person);
            body["start"] = EventBody.Moment(next.Start, next.AllDay, person, next.AllDay ? null : row.Zone, patch: true);
            body["end"] = EventBody.Moment(next.End, next.AllDay, person, next.AllDay ? null : row.Zone, patch: true);
            body["recurrence"] = new JsonArray(Recurrence.GoogleLines(next.Recur, [], next.Start, next.AllDay, row.Zone).Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());
            (target, plan, etag, guests, there) = (row.GoogleEventId, new SeriesPlan(body, SeriesRules.Before(raw.Value, body), null, [.. fields]), row.GoogleEtag, count, raw.Value);
        }
        if (guests > 0 && c.In.Notify is null && (plan.New is not null || EventBody.Tells(plan.Fields))) return WriteGate.AskGuests;
        // what the app does not show is not written over, also not by a change of a series
        if (!EventBody.SeenWhole(there, plan.Fields)) return SeriesReads.TooLong;
        if (plan.Fields.Contains(EventBody.Reminders) && !EventBody.KeepOtherReminders(plan.New ?? plan.Body, there)) return SeriesReads.Reminders;

        var keep = new JsonObject
        {
            ["kind"] = plan.New is null ? GoogleWrite.Series : GoogleWrite.Split, ["scope"] = plan.New is null && c.In.Scope == "following" ? "following" : c.In.Scope, ["target"] = target,
            ["back"] = plan.Back.DeepClone(), ["newId"] = newId, ["guests"] = guests, ["fields"] = new JsonArray(plan.Fields.Select(f => (JsonNode?)JsonValue.Create(f)).ToArray()), ["copy"] = copy,
            ["body"] = plan.Body.DeepClone(), ["new"] = plan.New?.DeepClone(), ["read"] = etag,          // the way back tells by these whether the step arrived
        };
        var write = new GoogleWrite { Kind = plan.New is null ? GoogleWrite.Series : GoogleWrite.Split, Target = target, Etag = etag, Body = plan.Body, Back = plan.Back, New = plan.New, NewId = newId, Fields = plan.Fields, Notify = c.In.Notify };
        var queued = await SeriesQueue.AddAsync(db, c, row, EntryJournal.Change,
            row with { Title = next.Title, StartsAt = next.Start, EndsAt = next.End, AllDay = next.AllDay, Busy = next.Busy, Location = next.Location, Notes = next.Notes, Color = next.Color, Reminders = next.Reminders }, keep, write);
        // the attachments stay here; they follow the dates that get a new series (ARCHITECTURE 3.13)
        if (queued is null && plan.New is not null && row.GSeries is { } split) await EntryFiles.SplitSeriesAsync(db, c.UserId, row.Id, row.CalendarId!.Value, split, newId!, c.Ct);
        else if (queued is null && row.GSeries is null) await EntryFiles.BecameSeriesAsync(db, c.UserId, row.Id, target, c.Ct);
        return queued;
    }
}

/// <summary>Queues one step of a series of a Google calendar with its way back, under the person's lock, only while the entry is as it was read.</summary>
internal static class SeriesQueue
{
    public static Task<Error?> AddAsync<T>(NpgsqlDataSource db, Call<T> c, EntryRow read, string action, EntryRow after, JsonObject keep, GoogleWrite write) =>
        db.InTransactionAsync<Error?>(async (conn, tx) =>
        {
            await PlanStore.LockAsync(conn, tx, c.UserId, c.Ct);
            await using var sql = SqlTx.Over(conn, tx);
            var now = await EntryWrites.LockedAsync(sql, c.UserId, read.Id, c.Ct);
            if (now is null || !now.Editable || now.DeletedAt is not null) return WriteGate.ReadOnly;
            if (now.Pending || await WriteGate.SeriesWaitsAsync(sql, c.UserId, now.Id, c.Ct)) return WriteGate.Pending;
            if (now.GoogleEtag != read.GoogleEtag) return Error.Conflict("calendar.changed_since", "Google has a newer version of this entry. Open it again.");
            var by = Writers.By(c);
            var change = await EntryJournal.WriteAsync(sql, by, action, now.Id, now, after, c.Ct, google: keep.ToJsonString());
            await EntryWrites.EnqueueGoogleAsync(sql, c.UserId, now.Id, write with { By = by.Who, Change = change }, c.Ct);
            return null;
        }, c.Ct);
}

/// <summary>Deletes "this and all following" or all dates of a series.</summary>
[NoTool("which dates of a series are deleted is the person's choice on the page")]
public sealed class DeleteSeries(EntryStore entries, GoogleStore store, GoogleAccess access, GoogleClient client, PlanSettingsStore settings, PlanStore plans, NpgsqlDataSource db, GoogleSyncWorker worker, TimeProvider clock) : Service<SeriesDeleteInput, None>
{
    public override ServiceInfo Info => new(Op.Execute, "entries.write") { Danger = Danger.Dangerous, NoUndo = true };

    protected override Error? Validate(SeriesDeleteInput input)
    {
        var v = new Validator();
        v.OneOf("scope", input.Scope, ["following", "all"]);
        if (!WriteGate.NotifyOk(input.Notify)) v.Fail("notify", Validator.NotValid);
        return v.Error;
    }

    protected override async ValueTask<Result<None>> Run(Call<SeriesDeleteInput> c)
    {
        if (c.Caller.SeesAsAi()) return WriteGate.NotFreed;
        var row = await entries.FindAsync(c.UserId, c.In.Id, c.Ct);
        if (row is null || row.DeletedAt is not null) return Error.NotFound();
        var error = row.Readonly ? await TheirsAsync(c, row) : await OursAsync(c, row);
        if (error is not null) return error;
        await plans.MarkDirtyAsync(c.UserId, c.Ct);
        c.Wrote();
        try { await worker.SyncPersonAsync(c.UserId, c.Ct, wait: true); }
        catch (Exception e) when (e is not OperationCanceledException) { /* it stays queued */ }
        return new None();
    }

    private async Task<Error?> OursAsync(Call<SeriesDeleteInput> c, EntryRow row)
    {
        if (row.Recur is null) return Error.NotFound();
        if (row.GFixed is { } why) return WriteGate.Fixed(why);
        if (row.Guests > 0 && c.In.Notify is null) return WriteGate.AskGuests;
        var first = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(row.StartsAt, GoogleWriter.Zone(row.Zone)).DateTime);
        var at = SeriesReads.Day(c.In.Date);
        var all = c.In.Scope == "all" || at is { } day && day <= first;
        if (!all && at is null) return Error.NotFound();
        if (!all && EntryWrites.CannotSplit(row, at!.Value) is { } cannot) return cannot == "series_rule" ? SeriesReads.Inexact : Error.Conflict("entry.cannot_split", "This and all following cannot be deleted here.");
        return await db.InTransactionAsync<Error?>(async (conn, tx) =>
        {
            await PlanStore.LockAsync(conn, tx, c.UserId, c.Ct);
            await using var sql = SqlTx.Over(conn, tx);
            var done = all ? await EntryWrites.DeleteAsync(sql, Writers.By(c), row.Id, clock.GetUtcNow(), c.Ct, notify: c.In.Notify)
                : await EntryWrites.EndSeriesAsync(sql, Writers.By(c), row.Id, at!.Value, c.In.Notify, c.Ct);
            return done ? null : Error.NotFound();
        }, c.Ct);
    }

    private async Task<Error?> TheirsAsync(Call<SeriesDeleteInput> c, EntryRow row)
    {
        if (row.GFixed is { } fixedWhy) return WriteGate.Fixed(fixedWhy);
        if (!row.Editable) return WriteGate.ReadOnly;
        if (row.GSeries is not { } series) return Error.NotFound();
        var (raw, error) = await SeriesReads.RawAsync(store, access, client, row, series, c.Ct);
        if (error is not null) return error;
        var master = SeriesRules.Read(raw!.Value, GoogleWriter.Zone((await settings.GetAsync(c.UserId, c.Ct)).Zone));
        if (master is null || !master.Exact) return SeriesReads.Inexact;
        var (notTheirs, guests) = WriteRules.Facts(raw.Value);
        if (notTheirs is not null) return WriteGate.Fixed(notTheirs);
        if (guests > 0 && c.In.Notify is null) return WriteGate.AskGuests;
        var at = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(row.GOriginal ?? row.StartsAt, master.Zone).DateTime);
        if (c.In.Scope == "all" || at <= master.FirstDate)
        {
            var keep = new JsonObject { ["kind"] = GoogleWrite.SeriesDelete, ["scope"] = "all", ["target"] = series, ["copy"] = SeriesRules.Copy(master), ["guests"] = guests };
            return await SeriesQueue.AddAsync(db, c, row, EntryJournal.Delete, row with { DeletedAt = clock.GetUtcNow() }, keep,
                new GoogleWrite { Kind = GoogleWrite.SeriesDelete, Target = series, Etag = master.Etag, Notify = c.In.Notify });
        }
        var (why, plan) = SeriesRules.Following(master, at, new SeriesRules.Dates(row.StartsAt, row.EndsAt, row.AllDay), null, [], null, "");
        if (plan is null) return Error.Conflict("entry.cannot_split", "This and all following cannot be deleted here.");
        var back = new JsonObject
        {
            ["kind"] = GoogleWrite.Series, ["scope"] = "following", ["target"] = series, ["back"] = plan.Back.DeepClone(), ["guests"] = guests, ["fields"] = new JsonArray(EventBody.Recur),
            ["body"] = plan.Body.DeepClone(), ["read"] = master.Etag,
        };
        return await SeriesQueue.AddAsync(db, c, row, EntryJournal.Delete, row with { DeletedAt = clock.GetUtcNow() }, back,
            new GoogleWrite { Kind = GoogleWrite.Series, Target = series, Etag = master.Etag, Body = plan.Body, Fields = plan.Fields, Notify = c.In.Notify });
    }
}

/// <summary>Deletes an entry with guests (or one date of a series of the app), after the person chose whether Google tells them (rule E). An entry of a Google calendar or of the app's.</summary>
[NoTool("an entry with guests is deleted by the person, who chooses whether they are told")]
public sealed class DeleteAsked(PlanStore plans, TimeProvider clock) : Service<DeleteAskedInput, None>
{
    public override ServiceInfo Info => new(Op.Write, "entries.write") { Danger = Danger.Dangerous, NoUndo = true };

    protected override Error? Validate(DeleteAskedInput input)
    {
        var v = new Validator();
        v.OneOf("notify", input.Notify, ["all", "none"]);
        if (input.Date is not null && SeriesReads.Day(input.Date) is null) v.Fail("date", Validator.NotValid);
        return v.Error;
    }

    protected override async ValueTask<Result<None>> Run(Call<DeleteAskedInput> c)
    {
        if (c.Caller.SeesAsAi()) return WriteGate.HasGuests;
        var existing = await EntryWrites.FirstAsync(c.Tx, c.UserId, c.In.Id, c.Ct);
        if (existing is null || existing.DeletedAt is not null) return Error.NotFound();
        if (await WriteGate.CheckAsync(c.Tx, Writers.By(c), existing, tells: true, c.In.Notify, c.Ct) is { } closed) return closed;
        var done = SeriesReads.Day(c.In.Date) is { } date
            ? await EntryWrites.AddExdateAsync(c.Tx, Writers.By(c), existing.Id, date, c.Ct, c.In.Notify)
            : await EntryWrites.DeleteAsync(c.Tx, Writers.By(c), existing.Id, clock.GetUtcNow(), c.Ct, notify: c.In.Notify);
        if (!done) return Error.NotFound();
        await plans.MarkDirtyAsync(c.UserId, c.Ct);
        return new None();
    }
}
