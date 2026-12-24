using Base.Core;
using Base.Service;

namespace Calendar.Services;

/// <summary>A calendar that is not up to date. <see cref="Code"/> is "error" (Google refuses it) or "stale" (no good read for a day); <see cref="Since"/> is the last good read, null when there was none.</summary>
public sealed record SyncProblemCalendar(Guid Id, string Name, string Code, DateTimeOffset? Since);

/// <summary>An account that must be connected again, by its address (of the person's own page only), and since when nothing of it was read.</summary>
public sealed record LostAccount(Guid Id, string Label, DateTimeOffset? Since);

/// <summary>
/// What is wrong with the person's sync, in fixed codes: never a word of Google's and never a Google id. <c>Lost</c>: the accounts that must be connected again; of the other accounts the calendars and the writes are listed as ever. With the only
/// account lost nothing else is listed (it is the cause of the rest).
/// </summary>
public sealed record SyncHealth(IReadOnlyList<LostAccount> Lost, int Accounts, IReadOnlyList<SyncProblemCalendar> Calendars, DateTimeOffset? WritesSince)
{
    public static readonly SyncHealth Fine = new([], 0, [], null);

    public bool ConnectionLost => Lost.Count > 0;

    /// <summary>When the first of the lost accounts was last read.</summary>
    public DateTimeOffset? LostSince => Lost.Count == 0 ? null : Lost[0].Since;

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
        with acc as (select id, account_label, state from outside_accounts where user_id = $1 and provider = 'google')
        select 'total', null::uuid, null::text, false, null::text, null::timestamptz, (select count(*) from acc)::text
        union all
        select 'lost', a.id, a.account_label, false, null, (select max(synced_at) from google_calendar g where g.user_id = $1 and g.account_id = a.id and g.chosen and g.hidden_at is null), null
          from acc a where a.state = 'needs_reconnect'
        union all
        select 'calendar', c.id, c.summary, c.is_ai, c.ai_visibility, c.synced_at, c.sync_state
          from acc, google_calendar c
          where acc.state = 'connected' and c.account_id = acc.id and c.user_id = $1 and c.chosen and c.hidden_at is null and (c.sync_state = 'error' or c.synced_at < $3)
        union all
        select 'writes', null, null, false, null, min(o.created_at), null
          from outbox o join entry e on e.id = o.entry_id and e.user_id = o.user_id join google_calendar g on g.id = e.calendar_id and g.user_id = e.user_id join acc on acc.id = g.account_id and acc.state = 'connected'
          where o.user_id = $1 and o.attempts >= {Entries.EntryStore.FailingAttempts} and o.created_at < $2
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
        var lost = new List<LostAccount>();
        var accounts = 0;
        DateTimeOffset? writes = null;
        var calendars = new List<SyncProblemCalendar>();
        foreach (var row in rows)
        {
            if (row.Kind == "total") accounts = int.Parse(row.State, System.Globalization.CultureInfo.InvariantCulture);
            else if (row.Kind == "lost") lost.Add(new(row.Id, aiEyes ? "" : row.Name, row.At));
            else if (row.Kind == "writes") writes = row.At;
            // a calendar never read has no last good read: its age is the age of its row (the id is a UUID v7, which begins with the time it was made)
            else if (now - (row.At ?? MadeAt(row.Id)) > (row.State == "error" ? ErrorGrace : Stale))
                calendars.Add(new(row.Id, aiEyes && !row.Own && row.Ai != "all" ? "" : row.Name, row.State == "error" ? "error" : "stale", row.At));
        }
        calendars.Sort(static (a, b) => Nullable.Compare(a.Since, b.Since));
        lost.Sort(static (a, b) => Nullable.Compare(a.Since, b.Since));
        return lost.Count > 0 || calendars.Count > 0 || writes is not null ? new SyncHealth(lost, accounts, calendars, writes) : SyncHealth.Fine with { Accounts = accounts };
    }

    private static DateTimeOffset MadeAt(Guid id) => DateTimeOffset.FromUnixTimeMilliseconds(Convert.ToInt64(id.ToString("N")[..12], 16));
}
