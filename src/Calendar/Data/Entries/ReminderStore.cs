using Base.Data;
using Calendar.Entries;
using Npgsql;

namespace Calendar.Reminders;

/// <summary>
/// The reminders of entries. The worker reads across people on purpose (every person's entries that have a reminder and could be due now), and each row is only ever told to its own owner (<c>user_id</c> of the row, DATA-03).
/// What was sent is kept per occurrence, so it comes once.
/// </summary>
public sealed class ReminderStore(NpgsqlDataSource db)
{
    /// <summary>Entries with a reminder that may be due in ($1, $2]: a single one whose start minus one of its reminders falls there, and every series (expanded by <see cref="ReminderRules"/>).</summary>
    public Task<List<EntryRow>> CandidatesAsync(DateTimeOffset after, DateTimeOffset until, CancellationToken ct) =>
        db.QueryAsync($"""
            select {EntryStore.Cols} from entry e left join google_calendar g on g.id = e.calendar_id
            where cardinality(e.reminders) > 0 and not e.readonly and e.deleted_at is null and e.state <> 'cancelled' and (g.id is null or g.hidden_at is null)
              and (e.recur is not null and e.starts_at <= $2 + interval '7 days 1 minute'
                   or e.recur is null and exists (select 1 from unnest(e.reminders) m where e.starts_at - make_interval(mins => m) > $1 and e.starts_at - make_interval(mins => m) <= $2))
            order by e.starts_at limit {ReminderRules.MaxPerRound}
            """, EntryStore.Read, ct, after, until);

    /// <summary>Marks one reminder of an occurrence as sent; false when it was marked before (then nothing is sent again).</summary>
    public async Task<bool> MarkSentAsync(Guid entryId, Guid userId, DateTimeOffset occurrenceStart, int minutesBefore, CancellationToken ct) =>
        await db.ExecAsync("insert into entry_reminder (entry_id, user_id, occurrence_start, minutes_before) values ($1, $2, $3, $4) on conflict do nothing", ct, entryId, userId, occurrenceStart, (short)minutesBefore) == 1;

    public Task PurgeOldAsync(CancellationToken ct) => db.ExecAsync("delete from entry_reminder where sent_at < now() - interval '30 days'", ct);

    /// <summary>The person's language (<c>de</c> or <c>en</c>) as they chose it, else null.</summary>
    public Task<string?> LanguageAsync(Guid userId, CancellationToken ct) =>
        db.ScalarAsync<string?>("select value #>> '{}' from user_settings where user_id = $1 and key = 'language'", ct, userId);
}
