using Base.Core;
using Base.Data;
using Base.Service;
using Calendar.Entries;
using Calendar.Files;

namespace Calendar.Services;

/// <summary>What to export: one of the person's calendars, or everything (null); birthdays and the planner's blocks only when asked for (birthdays belong to no calendar: they come with everything only).</summary>
public sealed record ExportInput(Guid? CalendarId, bool Birthdays, bool Plan, string FallbackName);

public sealed record ExportFile(byte[] Data, string Name);

/// <summary>
/// The person's entries as a calendar file (ARCHITECTURE.md 3.12): what the app holds of one of their calendars, or of all of them. Of a calendar they only read, only what they see of it. Never another person's entries, never a feed's link.
/// At most <see cref="MaxEntries"/> entries in a file.
/// </summary>
[NoTool("the person takes their calendar out as a file, on the page")]
public sealed class ExportCalendar(TimeProvider clock) : Service<ExportInput, ExportFile>
{
    public const int MaxEntries = 20_000;
    public static readonly Error TooMany = Error.Conflict("calendar.export_too_many", "More than 20000 entries: export one calendar at a time.");

    public override ServiceInfo Info => new(Op.Read, "entries.read");

    protected override async ValueTask<Result<ExportFile>> Run(Call<ExportInput> c)
    {
        string? name = null;
        if (c.In.CalendarId is { } id)
        {
            var found = await c.Sql.QueryAsync("select summary from google_calendar where user_id = $1 and id = $2 and hidden_at is null and not twin", r => r.GetString(0), c.Ct, c.UserId, id);
            if (found.Count == 0) return Error.NotFound();
            name = found[0];
        }
        // fixed entries are birthdays and subscribed links: birthdays come from their own list, a subscription is not the person's calendar
        var rows = await c.Sql.QueryAsync("""
            select e.id, e.title, e.starts_at, e.ends_at, e.all_day, e.busy, e.zone, e.location, e.notes, e.recur, e.exdates, e.reminders, e.updated_at, i.uid, coalesce(i.rid, ''), i.rid_at
            from entry e left join google_calendar g on g.id = e.calendar_id and g.user_id = e.user_id left join import_entry i on i.entry_id = e.id and i.user_id = e.user_id
            where e.user_id = $1 and e.deleted_at is null and e.state <> 'cancelled' and e.origin <> 'fixed' and ($2::uuid is null or e.calendar_id = $2)
              and ($3 or e.origin not in ('routine', 'task')) and (g.id is null or g.hidden_at is null)
            order by e.starts_at, e.id limit $4
            """, r => new ExportRow(r.GetGuid(0), r.GetString(1), r.Time(2), r.Time(3), r.GetBoolean(4), r.GetBoolean(5), r.GetString(6), r.TextOrNull(7), r.TextOrNull(8), r.TextOrNull(9), r.GetFieldValue<DateOnly[]>(10),
                EntryStore.Minutes(r, 11), r.Time(12), r.TextOrNull(13), r.GetString(14), r.IsDBNull(15) ? null : r.Time(15)), c.Ct, c.UserId, c.In.CalendarId, c.In.Plan, MaxEntries + 1);
        if (rows.Count > MaxEntries) return TooMany;
        var birthdays = c.In is { Birthdays: true, CalendarId: null }
            ? await c.Sql.QueryAsync(Calendar.Fixed.FixedStore.BirthdaysSql, r => new ExportBirthday(r.GetGuid(0), r.GetString(1), r.GetInt16(2), r.GetInt16(3), r.IsDBNull(4) ? null : r.GetInt16(4)), c.Ct, c.UserId)
            : [];
        var shown = name is null || name.Contains('@') ? c.In.FallbackName : name;
        var text = IcsExport.Write(rows, birthdays, shown, clock.GetUtcNow());
        return new ExportFile(System.Text.Encoding.UTF8.GetBytes(text), IcsExport.FileName(shown, DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime)));
    }
}
