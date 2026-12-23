using System.Globalization;
using System.Text;
using Base.Data;
using Calendar.Entries;
using Calendar.Google;
using Calendar.Planner;
using Npgsql;

namespace Calendar.Ai;

/// <summary>What an AI request is for; it decides which parts of the person's data go into the prompt (only what that purpose needs).</summary>
public enum AiContextPurpose { Parse, Week, Day }

/// <summary>The range of the request, as instants. It is cut to 45 days.</summary>
public sealed record AiRange(DateTimeOffset From, DateTimeOffset To);

/// <summary>The data block for a prompt and the table of labels the server resolves answers with (the table never leaves the server).</summary>
public sealed record AiContextResult(string Text, IReadOnlyDictionary<string, LabelRef> Labels, bool Truncated);

/// <summary>
/// The ONLY way data reaches a prompt (MILESTONE-5.md 4, ARCHITECTURE.md 6.2). Every statement here names the person (DATA-03) and selects only the columns that may go out;
/// what a calendar's visibility hides is hidden in SQL, so it never reaches this code. Texts are cleaned (<see cref="AiText"/>), lists are capped.
/// Never given: tokens, account labels, calendar names or ids, Google ids, attendees, descriptions, locations, links, task notes, source references, app names, the names in birthdays,
/// and any entry, task, routine or setting of the other person.
/// </summary>
public sealed class AiContext(NpgsqlDataSource db, PlanSettingsStore plan, TimeProvider clock)
{
    public const int MaxEntries = 200, MaxTasks = 100, MaxTitle = 100;
    private static readonly string[] Days = ["Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun"];

    public async Task<AiContextResult> BuildAsync(Guid userId, AiRange range, AiContextPurpose purpose, CancellationToken ct)
    {
        var s = await plan.GetAsync(userId, ct);
        var zone = GoogleWriter.Zone(s.Zone);
        var now = clock.GetUtcNow();
        var from = range.From; var to = range.To > range.From.AddDays(45) ? range.From.AddDays(45) : range.To;
        if (to <= from) to = from.AddDays(1);
        string Local(DateTimeOffset t) => TimeZoneInfo.ConvertTime(t, zone).ToString("yyyy-MM-dd'T'HH:mm", CultureInfo.InvariantCulture);
        string Clock(DateTimeOffset t) => TimeZoneInfo.ConvertTime(t, zone).ToString("HH:mm", CultureInfo.InvariantCulture);
        string Day(DateTimeOffset t) => TimeZoneInfo.ConvertTime(t, zone).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        var labels = new Dictionary<string, LabelRef>(StringComparer.Ordinal);
        var truncated = false;
        var data = new StringBuilder();

        // the person's own entries: the own calendar's blocks and hand entries, and fixed dates (no calendar of Google behind them)
        var ownRows = await db.QueryAsync($"""
            select e.id, e.starts_at, e.ends_at, e.all_day, e.kind, e.origin, e.state, e.pinned, e.title, e.busy, e.recur, e.zone, e.exdates
            from entry e left join google_calendar g on g.id = e.calendar_id
            where e.user_id = $1 and e.deleted_at is null and e.state <> 'cancelled' and e.starts_at < $3 and (e.ends_at > $2 or e.recur is not null)
              and ({GoogleStore.AiLoose} or (g.user_id = $1 and g.is_own and {GoogleStore.AiAll} and g.hidden_at is null))
            order by e.starts_at, e.id limit $4
            """, r => new EntryDto(r.GetGuid(0), r.GetString(8), r.Time(1), r.Time(2), r.GetBoolean(3), r.GetBoolean(9), r.GetString(5), r.GetString(4), false, true, true, false, r.GetBoolean(7), r.GetString(6), null,
                Recur: r.TextOrNull(10), Zone: r.GetString(11), Exdates: r.GetFieldValue<DateOnly[]>(12)),
            ct, userId, from, to, MaxEntries + 1);
        var own = EntryStore.Occurrences(ownRows, from, to, MaxEntries + 1);                                    // a series is replaced by its occurrences, the same expansion every view uses
        if (own.Count > MaxEntries) { truncated = true; own.RemoveAt(own.Count - 1); }
        data.Append("# own entries: label|start|end|all day|kind|origin|state|title\n");
        for (var i = 0; i < own.Count; i++)
        {
            var e = own[i];
            // an occurrence of a series is nameable but never resolvable: moving a series from the AI is out of scope
            labels["e" + (i + 1)] = e.SeriesId is null ? new(LabelKind.Own, e.Id, e.Origin, e.Pinned, e.State) : new(LabelKind.Series, Guid.Empty, e.Origin, e.Pinned, e.State);
            var title = e.Kind == "birthday" ? "Birthday" : AiText.Plain(e.Title, MaxTitle);               // the name in a birthday is the name of a person: never sent
            data.Append($"e{i + 1}|{Time(e.AllDay, e.Start, Local, Day)}|{Time(e.AllDay, e.End, Local, Day)}|{(e.AllDay ? "yes" : "no")}|{e.Kind}|{e.Origin}|{e.State}|{title}\n");
        }

        // events of the read calendars, as far as each calendar's ai_visibility goes; 'none' is not even asked for
        var room = MaxEntries - own.Count;
        var readRows = await db.QueryAsync("""
            select e.starts_at, e.ends_at, e.all_day, case when g.ai_visibility = 'all' then e.title else null end, e.busy, e.recur, e.zone, e.exdates
            from entry e join google_calendar g on g.id = e.calendar_id
            where e.user_id = $1 and g.user_id = $1 and not (g.is_own and (g.is_ai or g.ai_visibility = 'all')) and g.chosen and g.hidden_at is null and g.ai_visibility in ('all', 'busy')
              and (g.ai_visibility = 'all' or e.busy)
              and e.deleted_at is null and e.state <> 'cancelled' and e.starts_at < $3 and (e.ends_at > $2 or e.recur is not null)
            order by e.starts_at, e.id limit $4
            """, r => ListedDto(r), ct, userId, from, to, room + 1);                                           // always asked for room + 1: a full list before it must still say "cut"
        var read = EntryStore.Occurrences(readRows, from, to, room + 1);
        if (read.Count > room) { truncated = true; read.RemoveAt(read.Count - 1); }
        room -= read.Count;
        data.Append("# events of other calendars: label|start|end|all day|title\n");
        for (var i = 0; i < read.Count; i++)
        {
            labels["r" + (i + 1)] = new(LabelKind.Read, Guid.Empty, "google", true);                           // nameable, never resolvable; no id is kept
            data.Append($"r{i + 1}|{Time(read[i].AllDay, read[i].Start, Local, Day)}|{Time(read[i].AllDay, read[i].End, Local, Day)}|{(read[i].AllDay ? "yes" : "no")}|{(read[i].Title is null ? "Busy" : AiText.Plain(read[i].Title, MaxTitle))}\n");
        }

        // the other person's shared calendars: at most what the owner lets their AI see AND what the owner shares with the family; busy entries only
        var familyRows = await db.QueryAsync("""
            select e.starts_at, e.ends_at, e.all_day,
                   case when g.ai_visibility = 'all' and g.family_visibility = 'all' then e.title else null end, e.busy, e.recur, e.zone, e.exdates
            from entry e join google_calendar g on g.id = e.calendar_id
            where e.user_id <> $1 and g.user_id = e.user_id and g.shared_with_family and g.chosen and g.hidden_at is null and not g.is_own
              and g.family_visibility in ('all', 'busy') and g.ai_visibility in ('all', 'busy')
              and e.busy and e.deleted_at is null and e.state <> 'cancelled' and e.starts_at < $3 and (e.ends_at > $2 or e.recur is not null)
            order by e.starts_at, e.id limit $4
            """, r => ListedDto(r), ct, userId, from, to, room + 1);
        var family = EntryStore.FamilyOccurrences(familyRows, from, to, room + 1);
        if (family.Count > room) { truncated = true; family.RemoveAt(family.Count - 1); }
        data.Append("# shared dates of the family: label|start|end|all day|title\n");
        for (var i = 0; i < family.Count; i++)
        {
            labels["f" + (i + 1)] = new(LabelKind.Family, Guid.Empty, "family", true);
            data.Append($"f{i + 1}|{Time(family[i].AllDay, family[i].Start, Local, Day)}|{Time(family[i].AllDay, family[i].End, Local, Day)}|{(family[i].AllDay ? "yes" : "no")}|{(family[i].Title is null ? "Busy" : AiText.Plain(family[i].Title, MaxTitle))}\n");
        }

        if (purpose == AiContextPurpose.Parse)
        {
            // a short summary of the first day of the range: when the person is free inside the day window (dates of every list above, planner blocks included; skipped blocks do not count)
            var date = DayPlanner.LocalDate(from, zone);
            var open = DayPlanner.ToInstant(date, TimeOnly.ParseExact(s.DayStart, "HH:mm", CultureInfo.InvariantCulture), zone);
            var close = DayPlanner.ToInstant(date, TimeOnly.ParseExact(s.DayEnd, "HH:mm", CultureInfo.InvariantCulture), zone);
            var busy = own.Where(e => !e.AllDay && e.Busy && e.State != "skipped").Select(e => (e.Start, e.End))
                .Concat(read.Where(e => !e.AllDay && e.Busy).Select(e => (e.Start, e.End))).Concat(family.Where(e => !e.AllDay).Select(e => (e.Start, e.End)));
            var free = AiFreeTime.Gaps(open, close, busy, 15).Select(g => $"{Clock(g.Start)}-{Clock(g.End)}").ToList();
            data.Append($"# free time on {date:yyyy-MM-dd} inside the day window\n{(free.Count == 0 ? "none" : string.Join(", ", free.Take(8)))}\n");
            var areas = await db.QueryAsync("select name from area where user_id = $1 order by name limit 50", r => r.GetString(0), ct, userId);
            data.Append("# areas of the person's tasks (names)\n" + string.Join("; ", areas.Select(a => AiText.Plain(a, 50))) + "\n");
        }

        if (purpose == AiContextPurpose.Week)
        {
            var routines = await db.QueryAsync("""
                select title, kind, minutes, per_period, times, days_of_week, to_char(window_from, 'HH24:MI'), to_char(window_to, 'HH24:MI')
                from routine where user_id = $1 and active order by id limit 50
                """, r => (Title: r.GetString(0), Kind: r.GetString(1), Minutes: r.GetInt32(2), Per: r.GetString(3), Times: r.GetInt32(4), Mask: (int)r.GetInt16(5), From: r.GetString(6), To: r.GetString(7)), ct, userId);
            data.Append("# routines: title|kind|minutes|times|per|days|window\n");
            foreach (var r in routines)
                data.Append($"{AiText.Plain(r.Title, MaxTitle)}|{r.Kind}|{r.Minutes}|{r.Times}|{r.Per}|{string.Join(',', Days.Where((_, d) => (r.Mask & (1 << d)) != 0))}|{r.From}-{r.To}\n");
        }

        if (purpose is AiContextPurpose.Week or AiContextPurpose.Day)
        {
            var tasks = await db.QueryAsync("""
                select t.title, a.name, t.minutes - t.minutes_done, t.due_on, t.skip_count
                from task t left join area a on a.id = t.area_id and a.user_id = t.user_id
                where t.user_id = $1 and t.state = 'open'
                order by t.due_on nulls last, t.priority, t.id limit $2
                """, r => (Title: r.GetString(0), Area: r.TextOrNull(1), Minutes: r.GetInt32(2), Due: r.IsDBNull(3) ? (DateOnly?)null : r.GetFieldValue<DateOnly>(3), Skips: r.GetInt32(4)), ct, userId, MaxTasks + 1);
            if (tasks.Count > MaxTasks) { truncated = true; tasks.RemoveAt(tasks.Count - 1); }
            data.Append("# open tasks: title|area|minutes left|due|skipped\n");
            foreach (var t in tasks)
                data.Append($"{AiText.Plain(t.Title, MaxTitle)}|{AiText.Plain(t.Area, 50)}|{Math.Max(0, t.Minutes)}|{(t.Due is { } d ? d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : "")}|{t.Skips}\n");
        }

        var local = TimeZoneInfo.ConvertTime(now, zone);
        var head = new StringBuilder()
            .Append($"Today: {local:yyyy-MM-dd} ({local.DayOfWeek}), now {local:HH:mm}, time zone {zone.Id}. Times below are local times.\n")
            .Append($"Plan settings: day {s.DayStart}-{s.DayEnd}, at most {s.MaxPlannedMinutes} planned minutes a day, buffer around events {s.BufferEventBefore}/{s.BufferEventAfter} minutes, around appointments {s.BufferAppointmentBefore}/{s.BufferAppointmentAfter} minutes, planning {s.HorizonDays} days ahead.\n")
            .Append($"Range: {Day(from)} to {Day(to)}.{(truncated ? " The lists are cut: not everything is shown." : "")}\n");
        return new(head + "<data>\n" + data + "</data>", labels, truncated);
    }

    /// <summary>A row of a read or family list (columns: start, end, all day, title, busy, recur, zone, exdates) as the shared entry shape, so the shared expansion can run on it.</summary>
    private static EntryDto ListedDto(NpgsqlDataReader r) =>
        new(Guid.NewGuid(), r.TextOrNull(3), r.Time(0), r.Time(1), r.GetBoolean(2), r.GetBoolean(4), "google", "event", true, false, false, false, true, "planned", null,
            Recur: r.TextOrNull(5), Zone: r.GetString(6), Exdates: r.GetFieldValue<DateOnly[]>(7));

    private static string Time(bool allDay, DateTimeOffset t, Func<DateTimeOffset, string> local, Func<DateTimeOffset, string> day) => allDay ? day(t) : local(t);
}
