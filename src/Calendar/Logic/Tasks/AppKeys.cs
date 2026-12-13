using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Base.Core;
using Base.Data;
using Base.Web;
using Base.Web.Auth;
using Npgsql;

namespace Calendar.Tasks;

public sealed record AppKeyRow(Guid Id, Guid UserId, string App, string KeyHash, Guid? AreaId, DateTimeOffset? LastUsedAt, int Calls, DateTimeOffset CreatedAt);

/// <summary>An identified caller of the small interface: the person and the app come from the key, never from the request.</summary>
public sealed record AppCaller(Guid KeyId, Guid UserId, string App, Guid? AreaId);

/// <summary>
/// The keys of other apps (a door, SEC-07). A key looks like <c>ck_&lt;id&gt;.&lt;secret&gt;</c>; only the SHA-256 of the secret is stored, compared in constant time, also for
/// an id that does not exist. Limits: 120 calls a minute per key, 10 wrong keys a minute per address, 200 changes an hour per key.
/// </summary>
public sealed class AppKeys(NpgsqlDataSource db, TimeProvider clock)
{
    public const int MaxKeysPerPerson = 10, CallsPerMinute = 120, WrongPerMinute = 10, ChangesPerHour = 200, MaxOpenTasksPerApp = 500, MaxDatesPerApp = 500;
    private static readonly byte[] Dummy = SHA256.HashData("no such key"u8.ToArray());
    private readonly ConcurrentDictionary<string, (DateTimeOffset Start, int Count)> _windows = new();

    public static bool AppOk(string app) => System.Text.RegularExpressions.Regex.IsMatch(app, "^[a-z][a-z0-9-]{1,30}$", System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromMilliseconds(50));

    private static string Hash(string secret) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret))).ToLowerInvariant();

    /// <returns>The key as it is shown once, and its id.</returns>
    public async Task<(Guid Id, string Key)?> CreateAsync(Guid userId, string app, Guid? areaId, CancellationToken ct = default)
    {
        var id = Ids.New();
        var secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var n = await db.ExecAsync("insert into app_key (id, user_id, app, key_hash, area_id) values ($1, $2, $3, $4, $5) on conflict (user_id, app) do nothing", ct, id, userId, app, Hash(secret), areaId);
        return n == 1 ? (id, $"ck_{id:N}.{secret}") : null;
    }

    /// <summary>The keys of a person (for a read service: <c>c.Sql</c>). Only the hash of the secret is in it, and no service shows it.</summary>
    public const string ListSql = "select id, user_id, app, key_hash, area_id, last_used_at, calls, created_at from app_key where user_id = $1 order by app";

    public Task<List<AppKeyRow>> ListAsync(Guid userId, CancellationToken ct = default) => db.QueryAsync(ListSql, Read, ct, userId);

    public async Task<long> CountAsync(Guid userId, CancellationToken ct = default) => await db.ScalarAsync<long>("select count(*) from app_key where user_id = $1", ct, userId);

    public static AppKeyRow Read(NpgsqlDataReader r) => new(r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetGuid(4), r.IsDBNull(5) ? null : r.Time(5), r.GetInt32(6), r.Time(7));

    /// <summary>Deletes a key; with <paramref name="withData"/> also the tasks and dates that app delivered (one tap for an app that sent wrong things).</summary>
    public async Task<bool> DeleteAsync(Guid userId, Guid id, bool withData, CancellationToken ct = default)
    {
        var row = (await ListAsync(userId, ct)).FirstOrDefault(k => k.Id == id);
        if (row is null) return false;
        await db.InTransactionAsync(async (conn, tx) =>
        {
            if (withData)
            {
                await conn.ExecAsync(tx, "delete from task where user_id = $1 and source_app = $2", ct, userId, row.App);
                await conn.ExecAsync(tx, "delete from fixed_source where user_id = $1 and kind = 'app' and title = $2", ct, userId, row.App);
            }
            await conn.ExecAsync(tx, "delete from app_key where user_id = $1 and id = $2", ct, userId, id);
        }, ct);
        return true;
    }

    // ---------- the check of the door ----------

    /// <summary>
    /// Runs before the app reads the body. True lets the request pass; the caller is in <c>ctx.Items["caller"]</c>. A request over the limit passes with
    /// <c>ctx.Items["limited"]</c> set, and the endpoints answer 429 (the door itself can only say 401).
    /// </summary>
    public async ValueTask<bool> CheckAsync(HttpContext ctx)
    {
        var ip = ctx.ClientIp();                       // the base's key for an address (an IPv6 network counts as one), behind the proxy rules of the app
        if (Over("ip:" + ip, WrongPerMinute, peek: true)) { ctx.Items["limited"] = true; return true; }      // too many wrong keys from this address: even a right key waits
        var header = ctx.Request.Headers.Authorization.ToString();
        var caller = header.StartsWith("Bearer ", StringComparison.Ordinal) ? await IdentifyAsync(header[7..].Trim(), ctx.RequestAborted) : null;
        if (caller is null) { Over("ip:" + ip, WrongPerMinute); return false; }
        ctx.Items["caller"] = caller;
        if (Over("key:" + caller.KeyId, CallsPerMinute)) ctx.Items["limited"] = true;
        else await db.ExecAsync("update app_key set last_used_at = now(), calls = case when calls_day = current_date then calls + 1 else 1 end, calls_day = current_date where id = $1 and user_id = $2", ctx.RequestAborted, caller.KeyId, caller.UserId);
        return true;
    }

    private async Task<AppCaller?> IdentifyAsync(string key, CancellationToken ct)
    {
        // ck_<32 hex>.<secret>: anything else (no dot, empty secret, a short or odd id) is refused before the database is asked
        var dot = key.IndexOf('.');
        if (!key.StartsWith("ck_", StringComparison.Ordinal) || dot != 3 + 32 || dot == key.Length - 1 || key.Length > 200 || !Guid.TryParseExact(key[3..dot], "N", out var id)) return null;
        var secret = key[(dot + 1)..];
        var row = (await db.QueryAsync("select k.id, k.user_id, k.app, k.key_hash, k.area_id, k.last_used_at, k.calls, k.created_at from app_key k join users u on u.id = k.user_id where k.id = $1 and u.state = 'active'", Read, ct, id)).FirstOrDefault();   // a person who is no longer active has no working key
        var expected = row is null ? Dummy : Convert.FromHexString(row.KeyHash);
        var given = SHA256.HashData(Encoding.UTF8.GetBytes(secret));
        var same = CryptographicOperations.FixedTimeEquals(expected, given);                 // the same work for a key that does not exist
        return row is not null && same ? new AppCaller(row.Id, row.UserId, row.App, row.AreaId) : null;
    }

    /// <summary>Counts a call in a window of a minute; true when the limit is over. <paramref name="peek"/> only looks.</summary>
    private bool Over(string key, int limit, bool peek = false, int windowSeconds = 60)
    {
        var now = clock.GetUtcNow();
        if (_windows.Count > 2_000) foreach (var k in _windows.Where(w => now - w.Value.Start > TimeSpan.FromHours(2)).Select(w => w.Key).ToList()) _windows.TryRemove(k, out _);
        var w = _windows.AddOrUpdate(key, _ => peek ? (now, 0) : (now, 1), (_, cur) => now - cur.Start >= TimeSpan.FromSeconds(windowSeconds) ? (now, peek ? 0 : 1) : (cur.Start, peek ? cur.Count : cur.Count + 1));
        return w.Count > limit;
    }

    /// <summary>Changes (put, delete) are limited to 200 an hour per key.</summary>
    public bool ChangeLimited(Guid keyId) => Over("chg:" + keyId, ChangesPerHour, windowSeconds: 3600);
}
