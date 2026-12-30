using Base.Data;
using Npgsql;

namespace Calendar.Notices;

/// <summary>Who is told what, and what was told (table <c>day_notice</c>).</summary>
public sealed class NoticeStore(NpgsqlDataSource db)
{
    public Task<List<Guid>> ActiveUsersAsync(CancellationToken ct) => db.QueryAsync("select id from users where state = 'active' and hub_ended_at is null", r => r.GetGuid(0), ct);

    /// <summary>Marks a notice as told; false when it already was. Marked before it is sent: a crash loses one, it never doubles it.</summary>
    public async Task<bool> MarkAsync(Guid userId, string kind, string key, CancellationToken ct) =>
        await db.ExecAsync("insert into day_notice (user_id, kind, key) values ($1, $2, $3) on conflict do nothing", ct, userId, kind, key) == 1;

    public Task<bool> ToldAsync(Guid userId, string kind, string key, CancellationToken ct) =>
        db.ScalarAsync<bool>("select exists (select 1 from day_notice where user_id = $1 and kind = $2 and key = $3)", ct, userId, kind, key);

    /// <summary>The accounts whose Google connection was lost and that were not told yet (with how many accounts their person has). A connection the person ended is gone, not lost.</summary>
    public Task<List<(Guid User, Guid Account, string Label, int Accounts)>> LostConnectionsAsync(CancellationToken ct) =>
        db.QueryAsync("""
            select a.user_id, a.id, a.account_label, (select count(*) from outside_accounts x where x.user_id = a.user_id and x.provider = 'google')::int
            from outside_accounts a join users u on u.id = a.user_id
            where a.provider = 'google' and a.state = 'needs_reconnect' and u.state = 'active' and u.hub_ended_at is null
              and not exists (select 1 from day_notice n where n.user_id = a.user_id and n.kind = 'google' and n.key = a.id::text)
            """, r => (r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.GetInt32(3)), ct);

    /// <summary>A connection that is back (or gone) may be told again the next time it is lost.</summary>
    public Task ForgetBackConnectionsAsync(CancellationToken ct) =>
        db.ExecAsync("delete from day_notice n where n.kind = 'google' and not exists (select 1 from outside_accounts a where a.user_id = n.user_id and a.id::text = n.key and a.provider = 'google' and a.state = 'needs_reconnect')", ct);

    /// <summary>The edits that were lost or replaced at Google (<c>sync_notice</c>) that the person has not seen and was not told of. Only of the last 30 days, so what was told is still remembered (<see cref="PurgeOldAsync"/>).</summary>
    public Task<List<(Guid User, Guid Notice, string Kind, string Title)>> LostEditsAsync(CancellationToken ct) =>
        db.QueryAsync("""
            select n.user_id, n.id, n.kind, coalesce(n.lost ->> 'title', '') from sync_notice n join users u on u.id = n.user_id
            where n.seen_at is null and u.state = 'active' and u.hub_ended_at is null and n.created_at > now() - interval '30 days'
              and not exists (select 1 from day_notice d where d.user_id = n.user_id and d.kind = 'lost' and d.key = replace(n.id::text, '-', ''))
            order by n.created_at limit 100
            """, r => (r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.GetString(3)), ct);

    public Task PurgeOldAsync(CancellationToken ct) => db.ExecAsync("delete from day_notice where kind <> 'google' and sent_at < now() - interval '40 days'", ct);
}
