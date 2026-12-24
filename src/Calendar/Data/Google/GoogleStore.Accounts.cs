using System.Text.Json;
using Base.Data;
using Npgsql;

namespace Calendar.Google;

/// <summary>A calendar the person made, as a disconnect remembers it.</summary>
public sealed record KeptExtra(string Id, string Name, int? Colour, bool Shown);

// Several accounts: which account each shared calendar is read through, and what goes when one account is disconnected. Both run inside a transaction of the caller (the base's disconnect runs the app's part in its own).
public sealed partial class GoogleStore
{
    private sealed record Sighting(Guid Id, string GoogleId, Guid? AccountId, bool IsOwn, bool Twin, bool Picked, bool Chosen, string Role, bool Owned, short[] Reminders, string? Hex, string Summary, bool Connected, bool IsDefault, DateTimeOffset? Since, bool Kept)
    {
        public int Rank => Role switch { "owner" => Owned ? 4 : 3, "writer" => 2, "reader" => 1, _ => 0 };
    }

    /// <summary>
    /// The same Google calendar seen through two accounts is read through one: the one the person picked, else the larger right (owner before writer before reader), else the default account; an account that works before one that must be
    /// connected again; a calendar the app made stays with the account that made it, also while it is on its way back after a disconnect (<c>Kept</c>: that account's row is the calendar again, never a view of another account that read it meanwhile). The row that holds the calendar (its id, its entries, the person's choices) stays the same: only the account it is read through changes; the other rows
    /// are marked <c>twin</c> and hold nothing. <paramref name="leaving"/>: rows whose account does not see the calendar any more (it left the list, the account is being disconnected): they give way to another one that does.
    /// </summary>
    public async Task SettleAsync(SqlTx tx, Guid userId, IReadOnlyCollection<Guid> leaving, CancellationToken ct)
    {
        var rows = await tx.QueryAsync("""
            select g.id, g.google_id, g.account_id, g.is_own, g.twin, g.picked, g.chosen, g.access_role, g.owned, g.default_reminders, g.google_color_hex, g.summary, coalesce(a.state = 'connected', false), coalesce(a.is_default, false), a.connected_at,
              exists (select 1 from google_account x where x.user_id = g.user_id and x.account_id = g.account_id
                      and (x.kept_own_calendar_id = g.google_id or x.kept_ai_calendar_id = g.google_id or x.kept_extra_calendars @> jsonb_build_array(jsonb_build_object('Id', g.google_id))))
            from google_calendar g left join outside_accounts a on a.id = g.account_id and a.user_id = g.user_id
            where g.user_id = $1 and g.hidden_at is null
              and g.google_id in (select google_id from google_calendar where user_id = $1 and hidden_at is null group by google_id having count(*) > 1 or bool_or(twin))
            """, r => new Sighting(r.GetGuid(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetGuid(2), r.GetBoolean(3), r.GetBoolean(4), r.GetBoolean(5), r.GetBoolean(6), r.GetString(7), r.GetBoolean(8),
                r.GetFieldValue<short[]>(9), r.TextOrNull(10), r.GetString(11), r.GetBoolean(12), r.GetBoolean(13), r.IsDBNull(14) ? null : r.Time(14), r.GetBoolean(15)), ct, userId);
        foreach (var group in rows.GroupBy(r => r.GoogleId))
        {
            var seeing = group.Where(r => !leaving.Contains(r.Id)).ToList();
            if (seeing.Count == 0) continue;
            var holder = group.OrderByDescending(r => r.IsOwn).ThenByDescending(r => r.Kept).ThenBy(r => r.Twin).ThenByDescending(r => r.Chosen).ThenBy(r => r.Id).First();
            var best = seeing.OrderByDescending(r => r.IsOwn).ThenByDescending(r => r.Kept).ThenByDescending(r => r.Connected).ThenByDescending(r => r.Picked).ThenByDescending(r => r.Rank).ThenByDescending(r => r.IsDefault).ThenBy(r => r.Since ?? DateTimeOffset.MaxValue).ThenBy(r => r.Id).First();
            // the app's calendar stays with its account: when that one goes, what another account sees of it is an ordinary calendar of that account
            var moves = !(holder.IsOwn && leaving.Contains(holder.Id));
            var reads = best.Id;
            if (moves && best.Id != holder.Id)
            {
                await SwapAsync(tx, userId, holder, best, ct);
                reads = holder.Id;
            }
            foreach (var row in group)
            {
                if (!moves && row.Id == holder.Id) continue;
                var twin = row.Id != reads;
                if (!twin) { await tx.ExecAsync("update google_calendar set twin = false where id = $1 and twin", ct, row.Id); continue; }
                // a row that gives way holds nothing any more: what was read through it goes (a change that still waited is told), and its choices with it, so it counts nowhere
                await Calendar.Entries.EntryStore.DroppedAsync(tx, userId, "e.readonly and e.calendar_id = $2", [row.Id], ct);
                await tx.ExecAsync("delete from entry where user_id = $1 and calendar_id = $2 and readonly", ct, userId, row.Id);
                await tx.ExecAsync("""
                    update google_calendar set twin = true, chosen = false, ai_edit = false, ai_visibility = 'none', shared_with_family = false, sync_token = null, sync_state = 'needs_full', synced_at = null
                    where id = $1 and not is_own
                    """, ct, row.Id);
            }
        }
    }

    // the two rows change accounts: everything Google says of one account's view goes over; the calendar's row keeps its id, its entries and the person's choices, but never a right of the AI: nothing is freed by itself, so through another account
    // both AI switches are off
    private static async Task SwapAsync(SqlTx tx, Guid userId, Sighting holder, Sighting best, CancellationToken ct)
    {
        const string Put = "update google_calendar set account_id = $3, access_role = $4, owned = $5, default_reminders = $6, google_color_hex = coalesce($7, google_color_hex), summary = $8, picked = $9, ai_edit = false, ai_visibility = 'none' where user_id = $1 and id = $2";
        // the other row is parked under another name for the moment of the change: one row per account and calendar
        await tx.ExecAsync("update google_calendar set google_id = google_id || ' swap' where user_id = $1 and id = $2", ct, userId, best.Id);
        await tx.ExecAsync(Put, ct, userId, holder.Id, best.AccountId, best.Role, best.Owned, best.Reminders, best.Hex, best.Summary, best.Picked);
        await tx.ExecAsync(Put, ct, userId, best.Id, holder.AccountId, holder.Role, holder.Owned, holder.Reminders, holder.Hex, holder.Summary, holder.Picked);
        await tx.ExecAsync("update google_calendar set google_id = $3 where user_id = $1 and id = $2", ct, userId, best.Id, holder.GoogleId);
        // the calendar is read whole again through the other account; what may be written may differ
        await tx.ExecAsync("update google_calendar set sync_token = null, sync_state = 'needs_full', synced_at = null, next_sync_at = now() where user_id = $1 and id = $2", ct, userId, holder.Id);
        if (holder.Owned != best.Owned) await tx.ExecAsync("update entry set google_etag = null where user_id = $1 and calendar_id = $2 and readonly", ct, userId, holder.Id);
    }

    /// <summary>Whether this row is one of the app's calendars of a disconnected account: it gets the same id back at the reconnect.</summary>
    public Task<bool> IsKeptCalendarAsync(Guid userId, Guid calendarId, CancellationToken ct = default) =>
        db.ScalarAsync<bool>("select exists (select 1 from google_account x, jsonb_each_text(coalesce(x.kept_ids, '{}'::jsonb)) k where x.user_id = $1 and k.value = $2)", ct, userId, calendarId.ToString("D"));

    /// <summary>The people with a shared calendar that is read through an account that must be connected again, while another account of theirs that works sees it too.</summary>
    public Task<List<Guid>> UnsettledAsync(CancellationToken ct = default) =>
        db.QueryAsync("""
            select distinct g.user_id from google_calendar g
            join outside_accounts a on a.id = g.account_id and a.user_id = g.user_id and a.state <> 'connected'
            join google_calendar t on t.user_id = g.user_id and t.google_id = g.google_id and t.twin and t.hidden_at is null
            join outside_accounts b on b.id = t.account_id and b.user_id = t.user_id and b.state = 'connected'
            where not g.twin and not g.is_own and g.hidden_at is null
            """, r => r.GetGuid(0), ct);

    /// <summary>Settles which account each shared calendar of the person is read through, in a transaction of its own.</summary>
    public async Task SettleAsync(Guid userId, CancellationToken ct = default)
    {
        await using var tx = await SqlTx.BeginAsync(db, ct);
        await SettleAsync(tx, userId, [], ct);
        await tx.CommitAsync(ct);
    }

    /// <summary>The person reads a shared calendar through this account instead (<paramref name="twinId"/>: the row of that account's card). False when it is not theirs or not a second view.</summary>
    public async Task<bool> PickAsync(Guid userId, Guid twinId, CancellationToken ct = default)
    {
        await using var tx = await SqlTx.BeginAsync(db, ct);
        var google = (await tx.QueryAsync("select google_id from google_calendar where user_id = $1 and id = $2 and twin and hidden_at is null for update", r => r.GetString(0), ct, userId, twinId)).FirstOrDefault();
        if (google is null) return false;
        await tx.ExecAsync("update google_calendar set picked = (id = $3) where user_id = $1 and google_id = $2", ct, userId, google, twinId);
        await SettleAsync(tx, userId, [], ct);
        await tx.CommitAsync(ct);
        return true;
    }

    /// <summary>
    /// What the app keeps of ONE account goes, inside the caller's transaction (before or during the base's disconnect): the cached events of the calendars read through it, their notices and their rows. A calendar another account of the
    /// person sees too goes on through that one. The app's calendars in this account keep their entries as plain entries (unless <paramref name="dropOwnEntries"/>: the person deletes them at Google too) and are remembered for a reconnect
    /// of the same account, with what still waits to be written. Nothing of another account is touched. Calling it again changes nothing.
    /// </summary>
    public async Task ForgetAccountAsync(SqlTx tx, AccountKey account, bool dropOwnEntries, CancellationToken ct)
    {
        var (userId, id) = (account.UserId, account.Id);
        var others = (await tx.QueryAsync("select 1 from outside_accounts where user_id = $1 and provider = 'google' and id <> $2 limit 1", r => r.GetInt32(0), ct, userId, id)).Count > 0;
        var leaving = await tx.QueryAsync("select id from google_calendar where user_id = $1 and account_id = $2", r => r.GetGuid(0), ct, userId, id);
        await SettleAsync(tx, userId, leaving, ct);
        await tx.ExecAsync("delete from google_calendar where user_id = $1 and account_id = $2 and twin", ct, userId, id);
        var mine = await tx.QueryAsync("select id, google_id, is_own, is_ai, is_extra, summary, color_choice, shown from google_calendar where user_id = $1 and account_id = $2",
            r => (Id: r.GetGuid(0), Google: r.GetString(1), Own: r.GetBoolean(2), Ai: r.GetBoolean(3), Extra: r.GetBoolean(4), Name: r.GetString(5), Colour: r.IsDBNull(6) ? (int?)null : r.GetInt16(6), Shown: r.GetBoolean(7)), ct, userId, id);
        if (mine.Count > 0)
        {
            var ids = mine.Select(c => c.Id).ToArray();
            var label = (await tx.QueryAsync("select label from google_account where user_id = $1 and account_id = $2", r => r.GetString(0), ct, userId, id)).FirstOrDefault();
            if (others) await tx.ExecAsync("delete from sync_notice n using entry e where n.user_id = $1 and e.id = n.entry_id and e.user_id = n.user_id and e.calendar_id = any($2)", ct, userId, ids);
            else await tx.ExecAsync("delete from sync_notice where user_id = $1", ct, userId);
            if (dropOwnEntries)
            {
                // an entry that moved here and goes with this account: its event in the calendar of another account it came from goes all the same
                await tx.ExecAsync("""
                    insert into google_removal (user_id, calendar_id, event_id, notify)
                    select o.user_id, (x->>'C')::uuid, x->>'E', o.google->>'notify' from outbox o join entry e on e.id = o.entry_id and e.user_id = o.user_id, jsonb_array_elements(o.removals) x
                    where o.user_id = $1 and e.calendar_id = any($2) and o.removals is not null and not ((x->>'C')::uuid = any($2))
                    on conflict do nothing
                    """, ct, userId, ids);
                await tx.ExecAsync("delete from google_removal where user_id = $1 and calendar_id = any($2)", ct, userId, ids);
            }
            // what still waits and will not be sent is told: the writes into the person's own Google calendars
            await Calendar.Entries.EntryStore.DroppedAsync(tx, userId, "e.readonly and e.calendar_id = any($2)", [ids], ct);
            await tx.ExecAsync("delete from entry where user_id = $1 and readonly and fixed_source_id is null and (calendar_id = any($2) or ($3 and calendar_id is null))", ct, userId, ids, !others);
            if (dropOwnEntries) await tx.ExecAsync("delete from entry where user_id = $1 and calendar_id = any($2)", ct, userId, ids);
            // kept: the event ids stay, with the mark which calendar they belong to; EntryStore.AdoptKeptAsync takes them back (or ForgetKeptAsync forgets them)
            else await tx.ExecAsync("""
                update entry e set kept_calendar = case when g.is_ai then 'ai' when g.is_extra then 'extra' else 'own' end, kept_google_calendar = g.google_id, kept_at = now(), calendar_id = null
                from google_calendar g where g.id = e.calendar_id and g.user_id = e.user_id and e.user_id = $1 and g.id = any($2)
                """, ct, userId, ids);
            if (label is not null)
            {
                var app = mine.Where(c => c.Own && !dropOwnEntries).ToList();
                string? own = app.Where(c => !c.Ai && !c.Extra).Select(c => c.Google).FirstOrDefault(), ai = app.Where(c => c.Ai).Select(c => c.Google).FirstOrDefault();
                var extras = app.Where(c => c.Extra).Select(c => new KeptExtra(c.Google, c.Name, c.Colour, c.Shown)).ToList();
                var kept = app.ToDictionary(c => c.Google, c => c.Id);
                await tx.ExecAsync("update google_account set kept_own_calendar_id = $3, kept_ai_calendar_id = $4, kept_extra_calendars = $5::jsonb, kept_ids = $6::jsonb where user_id = $1 and label = $2", ct,
                    userId, label, own, ai, extras.Count == 0 ? null : JsonSerializer.Serialize(extras), kept.Count == 0 ? null : JsonSerializer.Serialize(kept));
            }
            // the own calendar was here and other accounts stay: nothing is made a second time elsewhere by itself, the person is asked
            if (others && label is not null && mine.Any(c => c.Own && !c.Ai && !c.Extra))
                await tx.ExecAsync("insert into google_state (user_id, own_left) values ($1, $2) on conflict (user_id) do update set own_left = $2", ct, userId, label);
            await tx.ExecAsync("delete from google_calendar where user_id = $1 and id = any($2)", ct, userId, ids);
        }
        await tx.ExecAsync("update google_account set account_id = null, calendars_synced_at = null where user_id = $1 and account_id = $2", ct, userId, id);
        if (!others) await tx.ExecAsync("update google_state set own_left = null where user_id = $1", ct, userId);
    }

    /// <summary>The app's own path of <see cref="ForgetAccountAsync(SqlTx, AccountKey, bool, CancellationToken)"/>, in a transaction of its own.</summary>
    public async Task ForgetAccountAsync(AccountKey account, bool dropOwnEntries, CancellationToken ct = default)
    {
        await using var tx = await SqlTx.BeginAsync(db, ct);
        await ForgetAccountAsync(tx, account, dropOwnEntries, ct);
        await tx.CommitAsync(ct);
    }

    /// <summary>
    /// The base's hook for every connection it ends (disconnect, the client removed, the hub's order): what the app keeps of that account goes in the same transaction, the app's calendars are kept for a reconnect.
    /// </summary>
    internal static Task ForgottenByTheBaseAsync(SqlTx tx, Guid userId, Guid accountId, CancellationToken ct) =>
        new GoogleStore(null!, TimeProvider.System).ForgetAccountAsync(tx, new(userId, accountId), dropOwnEntries: false, ct);
}
