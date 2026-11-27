using System.Text.Json;
using Base.Accounts;
using Base.Core;
using Base.Data;
using Base.Web.Settings;
using Calendar.Entries;
using Calendar.Google;
using Npgsql;

namespace Calendar.Ai;

/// <summary>
/// Where the hub's AI gateway is (instance settings of this app; the key is encrypted and never shown again) and how a person's use is counted
/// (MILESTONE-5.md 6): a limit per person and a cap for everybody together, both counted BEFORE the call.
/// </summary>
public sealed class AiSettings(SettingsStore store, SecretBox box, NpgsqlDataSource db, TimeProvider clock, PlanSettingsStore plan)
{
    public const string UrlKey = "ai.hub_url", KeyKey = "ai.hub_key", PersonKey = "ai.enabled", CallsKey = "ai.daily_calls", CapKey = "ai.daily_calls_cap";
    public const int DefaultCalls = 20, DefaultCap = 60;
    private static readonly Guid KeyOwner = new("3f6c2c4a-5f0e-4f4b-9d5e-0b0a4f1c7a12");

    public static IEnumerable<SettingRule> Rules =>
    [
        SettingRule.Bool(PersonKey, SettingScope.Person),
        SettingRule.Int(CallsKey, SettingScope.Person, 1, 100),
        SettingRule.Int(CapKey, SettingScope.Instance, 1, 1000),
    ];

    public async Task<(string? Url, string? Key)> GatewayAsync(CancellationToken ct)
    {
        var all = await store.GetInstanceAsync(ct);
        string? Text(string k) => all.TryGetValue(k, out var j) && JsonDocument.Parse(j).RootElement is { ValueKind: JsonValueKind.String } e ? e.GetString() : null;
        string? key = null;
        if (Text(KeyKey) is { Length: > 0 } sealedKey) { try { key = box.Decrypt(Convert.FromBase64String(sealedKey), KeyOwner); } catch (FormatException) { } }
        return (Text(UrlKey), key);
    }

    public async Task SaveGatewayAsync(string url, string key, CancellationToken ct)
    {
        await store.SetInstanceAsync(UrlKey, JsonSerializer.Serialize(url), ct);
        await store.SetInstanceAsync(KeyKey, JsonSerializer.Serialize(Convert.ToBase64String(box.Encrypt(key, KeyOwner))), ct);
    }

    public async Task ClearGatewayAsync(CancellationToken ct) { await store.DeleteInstanceAsync(UrlKey, ct); await store.DeleteInstanceAsync(KeyKey, ct); }

    public async Task<bool> EnabledAsync(Guid userId, CancellationToken ct) => (await store.GetAllAsync(userId, ct)).TryGetValue(PersonKey, out var v) && v == "true";

    /// <summary>The person's own limit of calls a day (their setting, 1 to 100; 20 when none).</summary>
    public async Task<int> LimitAsync(Guid userId, CancellationToken ct) =>
        (await store.GetAllAsync(userId, ct)).TryGetValue(CallsKey, out var v) && int.TryParse(v, out var n) && n is >= 1 and <= 100 ? n : DefaultCalls;

    /// <summary>The cap for everybody together (the administrator's setting; 60 when none).</summary>
    public async Task<int> CapAsync(CancellationToken ct) =>
        (await store.GetInstanceAsync(ct)).TryGetValue(CapKey, out var v) && int.TryParse(v, out var n) && n is >= 1 and <= 1000 ? n : DefaultCap;

    /// <summary>The day of the person's own clock: the day the limit is counted by.</summary>
    public async Task<DateOnly> LocalDayAsync(Guid userId, CancellationToken ct) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), GoogleWriter.Zone((await plan.GetAsync(userId, ct)).Zone)).DateTime);

    public async Task<int> UsedTodayAsync(Guid userId, CancellationToken ct) =>
        await db.ScalarAsync<int>("select coalesce((select calls from ai_usage where user_id = $1 and day = $2), 0)", ct, userId, await LocalDayAsync(userId, ct));

    /// <summary>
    /// Counts a call before it is made (a failed call counts too). False when the person's limit or the cap of the day is used up.
    /// One statement does the check and the count; the cap spans rows of both people, so the statements of a day follow each other (an advisory lock for that day).
    /// </summary>
    public async Task<bool> TakeCallAsync(Guid userId, CancellationToken ct)
    {
        var day = await LocalDayAsync(userId, ct);
        int limit = await LimitAsync(userId, ct), cap = await CapAsync(ct);
        return await db.InTransactionAsync(async (conn, tx) =>
        {
            await conn.ExecAsync(tx, "select pg_advisory_xact_lock(hashtextextended('ai_usage:' || $1::text, 13))", ct, day);
            await using var cmd = conn.Cmd(tx, """
                insert into ai_usage (user_id, day, calls)
                select $1, $2, 1 where (select coalesce(sum(calls), 0) from ai_usage where day = $2) < $4
                on conflict (user_id, day) do update set calls = ai_usage.calls + 1
                  where ai_usage.calls < $3 and (select coalesce(sum(calls), 0) from ai_usage where day = $2) < $4
                returning calls
                """, userId, day, limit, cap);
            return await cmd.ExecuteScalarAsync(ct) is int;
        }, ct);
    }
}
