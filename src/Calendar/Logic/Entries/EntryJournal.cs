using System.Globalization;
using System.Text.Json.Nodes;
using Base.Data;

namespace Calendar.Entries;

/// <summary>Who writes an entry: the owner, and whether it is the person (a browser) or the AI (a tool, with the name of its client).</summary>
public readonly record struct Author(Guid UserId, string Who, string? Client = null)
{
    public const string Person = "person", Ai = "ai";
}

/// <summary>
/// The journal of what a person or a tool changed in entries (<c>entry_change</c>). Only <see cref="EntryWrites"/> and the planner's "take back" write here, in the transaction of the write itself, one row per entry written.
/// It stores the entry's own values and nothing else. What comes from Google and what the planner lays is not here.
/// </summary>
public static class EntryJournal
{
    public const string Create = "create", Change = "change", Delete = "delete", Restore = "restore";

    /// <summary>How long a row is kept, like the planner's runs.</summary>
    public const string PurgeSql = "delete from entry_change where at < now() - interval '90 days'";

    /// <summary>The values of an entry as the journal keeps them: every value a person or a tool can change, and what goes to Google with it.</summary>
    public static JsonObject Snapshot(EntryRow e) => new()
    {
        ["calendarId"] = e.CalendarId?.ToString("D"), ["origin"] = e.Origin, ["kind"] = e.Kind, ["title"] = e.Title,
        ["start"] = e.StartsAt.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture), ["end"] = e.EndsAt.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture),
        ["allDay"] = e.AllDay, ["zone"] = e.Zone, ["busy"] = e.Busy, ["pinned"] = e.Pinned, ["state"] = e.State,
        ["location"] = e.Location, ["notes"] = e.Notes, ["color"] = e.Color, ["recur"] = e.Recur, ["reminders"] = new JsonArray((e.Reminders ?? []).Select(m => (JsonNode)m).ToArray()),
        ["exdates"] = new JsonArray((e.Exdates ?? []).Select(d => (JsonNode)d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).ToArray()),
        ["googleColor"] = e.GoogleColor, ["remindDefault"] = e.RemindDefault, ["deleted"] = e.DeletedAt is not null,
    };

    /// <summary>Whether the entry is still as <paramref name="snapshot"/> says. The calendar row and the zone are not compared (a reconnect makes a new row for the same calendar).</summary>
    public static bool Same(JsonObject a, JsonObject b)
    {
        static JsonObject Values(JsonObject o)
        {
            var copy = (JsonObject)JsonNode.Parse(o.ToJsonString())!;
            copy.Remove("calendarId");
            copy.Remove("zone");
            copy.Remove("gcal");
            return copy;
        }
        return JsonNode.DeepEquals(Values(a), Values(b));
    }

    /// <summary>
    /// Whether the entry is still in the calendar <paramref name="snapshot"/> names: the same row, or the same Google calendar (<c>gcal</c>, which a reconnect keeps while the row is new). <see cref="Same"/> does not say.
    /// </summary>
    public static async ValueTask<bool> SameCalendarAsync(SqlTx tx, Guid userId, Guid? calendar, JsonObject snapshot, CancellationToken ct)
    {
        if (calendar?.ToString("D") == (string?)snapshot["calendarId"]) return true;
        return calendar is { } now && (string?)snapshot["gcal"] is { } google
            && (await tx.QueryAsync("select 1 from google_calendar where user_id = $1 and id = $2 and google_id = $3", r => r.GetInt32(0), ct, userId, now, google)).Count > 0;
    }

    /// <summary>The kind of a journal row that is a birthday; every other row is an entry.</summary>
    public const string Birthday = "birthday";

    /// <summary>A birthday as the journal keeps it.</summary>
    public static JsonObject Snapshot(Calendar.Fixed.BirthdayRow b) => new() { ["name"] = b.Name, ["month"] = b.Month, ["day"] = b.Day, ["year"] = b.Year };

    /// <summary>One row for a birthday that was added, changed or deleted; feeds are not journalled. <paramref name="undoes"/> as in <see cref="WriteAsync"/>.</summary>
    public static async ValueTask WriteBirthdayAsync(SqlTx tx, Author by, string action, Guid id, Calendar.Fixed.BirthdayRow? before, Calendar.Fixed.BirthdayRow? after, CancellationToken ct, long? undoes = null)
    {
        var b = before is null ? null : Snapshot(before);
        var a = after is null ? null : Snapshot(after);
        if (b is not null && a is not null && JsonNode.DeepEquals(b, a)) return;
        await tx.ExecAsync("insert into entry_change (user_id, who, client, action, entry_id, before_json, after_json, undoes, kind) values ($1, $2, $3, $4, $5, $6::jsonb, $7::jsonb, $8, 'birthday')", ct,
            by.UserId, by.Who, by.Client, action, id, b?.ToJsonString(), a?.ToJsonString(), undoes);
        if (undoes is { } row) await tx.ExecAsync("update entry_change set undone_at = now() where user_id = $1 and id = $2", ct, by.UserId, row);
    }

    // a snapshot with the Google id of its calendar beside the row id
    private static string Calendared(string value) =>
        $"{value}::jsonb || coalesce((select jsonb_build_object('gcal', g.google_id) from google_calendar g where g.user_id = $1 and g.id = ({value}::jsonb->>'calendarId')::uuid), '{{}}'::jsonb)";

    /// <summary>
    /// One row. A write that changed nothing leaves none. <paramref name="undoes"/> is the row this write takes back: it is marked taken back. <paramref name="google"/> (a series step or a split) is what taking it back needs
    /// besides the entry's values; such a row is written also when the entry here did not change. Answers the row's id, or null when none was written.
    /// </summary>
    public static async ValueTask<long?> WriteAsync(SqlTx tx, Author by, string action, Guid entryId, EntryRow? before, EntryRow? after, CancellationToken ct, long? undoes = null, string? google = null)
    {
        var b = before is null ? null : Snapshot(before);
        var a = after is null ? null : Snapshot(after);
        if (google is null && b is not null && a is not null && JsonNode.DeepEquals(b, a)) return null;
        var id = (await tx.QueryAsync("insert into entry_change (user_id, who, client, action, entry_id, before_json, after_json, undoes, google) values ($1, $2, $3, $4, $5, " + Calendared("$6") + ", " + Calendared("$7") + ", $8, $9::jsonb) returning id", r => r.GetInt64(0), ct,
            by.UserId, by.Who, by.Client, action, entryId, b?.ToJsonString(), a?.ToJsonString(), undoes, google))[0];
        if (undoes is { } row) await tx.ExecAsync("update entry_change set undone_at = now() where user_id = $1 and id = $2", ct, by.UserId, row);
        return id;
    }

    /// <summary>
    /// For a write that takes something back without naming the row (the toast's Undo, a restore): the newest standing change of this entry that ended where this one began is marked taken back.
    /// </summary>
    public static async ValueTask<long?> ReversedAsync(SqlTx tx, Guid userId, Guid entryId, string action, CancellationToken ct) =>
        (await tx.QueryAsync("select id from entry_change where user_id = $1 and entry_id = $2 and action = $3 and undone_at is null and undoes is null order by id desc limit 1", r => (long?)r.GetInt64(0), ct, userId, entryId, action)).FirstOrDefault();

    /// <summary>The newest standing change that took this date out of the series.</summary>
    public static async ValueTask<long?> TookOutAsync(SqlTx tx, Guid userId, Guid entryId, DateOnly date, CancellationToken ct) =>
        (await tx.QueryAsync("""
            select id from entry_change where user_id = $1 and entry_id = $2 and action = 'change' and undone_at is null and undoes is null
              and jsonb_exists(after_json->'exdates', $3) and not jsonb_exists(before_json->'exdates', $3) order by id desc limit 1
            """, r => (long?)r.GetInt64(0), ct, userId, entryId, date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))).FirstOrDefault();
}
