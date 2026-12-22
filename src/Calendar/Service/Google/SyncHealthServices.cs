using Base.Core;
using Base.Service;

namespace Calendar.Services;

/// <summary>A calendar that is not up to date. <see cref="Code"/> is "error" (Google refuses it) or "stale" (no good read for a day); <see cref="Since"/> is the last good read, null when there was none.</summary>
public sealed record SyncProblemCalendar(Guid Id, string Name, string Code, DateTimeOffset? Since);

/// <summary>
/// What is wrong with the person's sync, in fixed codes: never a word of Google's and never a Google id. With the connection lost nothing else is listed (it is the cause of the rest).
/// </summary>
public sealed record SyncHealth(bool ConnectionLost, DateTimeOffset? LostSince, IReadOnlyList<SyncProblemCalendar> Calendars, DateTimeOffset? WritesSince)
{
    public static readonly SyncHealth Fine = new(false, null, [], null);

    public bool Any => ConnectionLost || Calendars.Count > 0 || WritesSince is not null;
}

/// <summary>
/// The one answer to "is anything not up to date?" (the calendar page and the settings page), in one statement over the person's own rows (DATA-03). A single failed round that repairs itself says nothing: a calendar in error is named only when its
/// last good read is older than <see cref="ErrorGrace"/> (the longest normal pause plus the wait after a failure), any calendar after <see cref="Stale"/>, a write only after <see cref="Entries.EntryStore.FailingAttempts"/> tries and <see cref="WriteGrace"/>.
/// </summary>
[NoTool("the warning on the calendar and settings pages; the AI reads each calendar's state through read_calendars")]
public sealed class ReadSyncHealth(TimeProvider clock) : Service<None, SyncHealth>
{
    public static readonly TimeSpan ErrorGrace = TimeSpan.FromMinutes(90);
    public static readonly TimeSpan Stale = TimeSpan.FromHours(24);
    public static readonly TimeSpan WriteGrace = TimeSpan.FromMinutes(15);

    private static readonly string Sql = $"""
        with conn as (select state from outside_accounts where user_id = $1 and provider = 'google')
        select 'lost', null::uuid, null::text, false, null::text, (select max(synced_at) from google_calendar where user_id = $1 and chosen and hidden_at is null), null::text
          from conn where state = 'needs_reconnect'
        union all
        select 'calendar', c.id, c.summary, c.is_own, c.ai_visibility, c.synced_at, c.sync_state
          from conn, google_calendar c
          where conn.state = 'connected' and c.user_id = $1 and c.chosen and c.hidden_at is null and (c.sync_state = 'error' or c.synced_at < $3)
        union all
        select 'writes', null, null, false, null, min(o.created_at), null
          from conn, outbox o
          where conn.state = 'connected' and o.user_id = $1 and o.attempts >= {Entries.EntryStore.FailingAttempts} and o.created_at < $2
          having count(*) > 0
        """;

    public override ServiceInfo Info => new(Op.Read, "plans.read");

    protected override async ValueTask<Result<SyncHealth>> Run(Call<None> c)
    {
        var now = clock.GetUtcNow();
        var rows = await c.Sql.QueryAsync(Sql,
            r => (Kind: r.GetString(0), Id: r.IsDBNull(1) ? Guid.Empty : r.GetGuid(1), Name: r.IsDBNull(2) ? "" : r.GetString(2), Own: r.GetBoolean(3), Ai: r.IsDBNull(4) ? "" : r.GetString(4),
                  At: r.IsDBNull(5) ? (DateTimeOffset?)null : r.GetFieldValue<DateTimeOffset>(5), State: r.IsDBNull(6) ? "" : r.GetString(6)),
            c.Ct, c.UserId, now - WriteGrace, now - Stale);
        var aiEyes = c.Caller.SeesAsAi();
        var lost = false;
        DateTimeOffset? lostSince = null, writes = null;
        var calendars = new List<SyncProblemCalendar>();
        foreach (var row in rows)
        {
            if (row.Kind == "lost") (lost, lostSince) = (true, row.At);
            else if (row.Kind == "writes") writes = row.At;
            // a calendar never read has no last good read: its age is the age of its row (the id is a UUID v7, which begins with the time it was made)
            else if (now - (row.At ?? MadeAt(row.Id)) > (row.State == "error" ? ErrorGrace : Stale))
                calendars.Add(new(row.Id, aiEyes && !row.Own && row.Ai != "all" ? "" : row.Name, row.State == "error" ? "error" : "stale", row.At));
        }
        calendars.Sort(static (a, b) => Nullable.Compare(a.Since, b.Since));
        return lost || calendars.Count > 0 || writes is not null ? new SyncHealth(lost, lostSince, calendars, writes) : SyncHealth.Fine;
    }

    private static DateTimeOffset MadeAt(Guid id) => DateTimeOffset.FromUnixTimeMilliseconds(Convert.ToInt64(id.ToString("N")[..12], 16));
}
