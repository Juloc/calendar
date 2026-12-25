using Base.Core;
using Base.Data;
using Base.Service;
using Calendar.Entries;
using Calendar.Google;
using Calendar.Plans;
using Calendar.Views;
using Npgsql;

namespace Calendar.Services;

/// <summary>One calendar of the person for the calendar list: the app's own ones (<c>Made</c>: "Plan", the AI's, those the person made) or one of their Google account.</summary>
public sealed record SideCalendar(Guid Id, string Name, bool Made, bool Shown, int Colour, Guid? AccountId = null);

/// <summary>A Google account for the calendar list: its number and address.</summary>
public sealed record SideAccount(Guid Id, string Label);

/// <summary>A source of fixed dates for the calendar list: a subscription link ("ics"), another app of the family ("app") or the birthdays.</summary>
public sealed record SideFeed(Guid Id, string Kind, string Title, bool Shown);

/// <summary>
/// What the calendar list shows: the Google accounts (none without a connection), the calendars, the sources of fixed dates, and whether there is anything of routines, of tasks and of a family.
/// </summary>
public sealed record SideSources(IReadOnlyList<SideAccount> Accounts, IReadOnlyList<SideCalendar> Calendars, IReadOnlyList<SideFeed> Feeds, bool Routines, bool Tasks, bool Family)
{
    public static readonly SideSources None = new([], [], [], false, false, false);
}

/// <summary>What the calendar page needs before it reads entries: the person's day window and zone, their view choices and what their calendar list holds.</summary>
public sealed record ViewSetup(PlanSettings Plan, ViewSettings View)
{
    public SideSources Sources { get; init; } = SideSources.None;
}

/// <summary>The person's plan settings, view choices and calendar list in one trip. Every statement names the person (DATA-03); of the others only whether anybody shares a calendar at all.</summary>
[NoTool("how the calendar looks on the person's own screen")]
public sealed class ReadViewSetup : Service<None, ViewSetup>
{
    private const string AccountSql = "select id, account_label from outside_accounts where user_id = $1 and provider = 'google' order by connected_at, id";

    // a calendar that is not read has nothing to show, so it has no box; the order is that of the settings
    private const string CalendarsSql = """
        select id, summary, is_own, shown, color_choice, google_color_hex, account_id from google_calendar
        where user_id = $1 and hidden_at is null and (chosen or is_own) order by is_own desc, is_ai, is_extra, lower(summary), id
        """;

    private const string FeedsSql = "select id, kind, title, shown from fixed_source where user_id = $1 order by kind = 'birthdays', lower(title), id";

    private const string HasSql = """
        select exists (select 1 from routine where user_id = $1 and deleted_at is null) or exists (select 1 from entry where user_id = $1 and origin = 'routine' and deleted_at is null),
               exists (select 1 from entry where user_id = $1 and origin = 'task' and deleted_at is null),
               exists (select 1 from google_calendar where user_id <> $1 and shared_with_family and family_visibility <> 'none' and chosen and hidden_at is null)
        """;

    public override ServiceInfo Info => new(Op.Read, "plans.read");

    protected override async ValueTask<Result<ViewSetup>> Run(Call<None> c)
    {
        var batch = c.Sql.Batch();
        var setup = batch.Add(ViewSettingsStore.ReadSql, ViewSettingsStore.Read, c.UserId);
        var accounts = batch.Add(AccountSql, r => new SideAccount(r.GetGuid(0), r.GetString(1)), c.UserId);
        var calendars = batch.Add(CalendarsSql, Row, c.UserId);
        var feeds = batch.Add(FeedsSql, r => new SideFeed(r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetBoolean(3)), c.UserId);
        var has = batch.Add(HasSql, r => (Routines: r.GetBoolean(0), Tasks: r.GetBoolean(1), Family: r.GetBoolean(2)), c.UserId);
        await batch.RunAsync(c.Ct);
        var (plan, view) = setup.Items[0];
        var (routines, tasks, family) = has.Items[0];
        return new ViewSetup(plan, view) { Sources = new SideSources(accounts.Items, calendars.Items, feeds.Items, routines, tasks, family) };
    }

    private static SideCalendar Row(NpgsqlDataReader r)
    {
        var made = r.GetBoolean(2);
        return new SideCalendar(r.GetGuid(0), r.GetString(1), made, r.GetBoolean(3), CalendarColours.OfCalendar(CalendarColours.Of(r.IsDBNull(4) ? null : r.GetInt16(4), r.TextOrNull(5)), made), r.IsDBNull(6) ? null : r.GetGuid(6));
    }
}

/// <summary>One or more view choices; what is left out stays as it is.</summary>
public sealed record ViewChoiceInput(bool? Weekend = null, int? Days = null, bool? Done = null, bool? Routines = null, bool? Tasks = null, bool? Family = null);

/// <summary>Saves the person's view choices. Days is 2 to 7.</summary>
[NoTool("how the calendar looks on the person's own screen")]
public sealed class SetViewSettings : Service<ViewChoiceInput, None>
{
    public override ServiceInfo Info => new(Op.Write, "plans.read");

    protected override Error? Validate(ViewChoiceInput input)
    {
        var v = new Validator();
        if (input.Days is < ViewSettings.MinDays or > ViewSettings.MaxDays) v.Fail("days", Validator.NotValid);
        return v.Error;
    }

    protected override async ValueTask<Result<None>> Run(Call<ViewChoiceInput> c)
    {
        await c.Tx.ExecAsync(ViewSettingsStore.SetSql, c.Ct, c.UserId, c.In.Weekend, c.In.Days, c.In.Done, c.In.Routines, c.In.Tasks, c.In.Family);
        return new None();
    }
}

/// <summary>Draws a source of fixed dates (a link, another app's dates, the birthdays) or not.</summary>
public sealed record FeedShownInput(Guid Id, bool Shown);

/// <summary>Draws one of the person's sources of fixed dates or not; its dates stay busy for the planner. Another person's source is not found.</summary>
[NoTool("what the person sees on their own screen")]
public sealed class SetFeedShown : Service<FeedShownInput, None>
{
    public override ServiceInfo Info => new(Op.Write, "plans.write");

    protected override async ValueTask<Result<None>> Run(Call<FeedShownInput> c) =>
        await c.Tx.ExecAsync("update fixed_source set shown = $3 where user_id = $1 and id = $2", c.Ct, c.UserId, c.In.Id, c.In.Shown) == 1 ? new None() : Error.NotFound();
}

/// <summary>Draws one source of the calendar list alone: <c>cal-</c> or <c>feed-</c> with the id, or <c>routines</c>, <c>tasks</c>, <c>family</c>. Answers what was drawn before, for the Undo.</summary>
public sealed record ShowOnlyInput(string Source);

/// <summary>What the calendar list drew, as <see cref="ShownSources"/> writes it.</summary>
public sealed record ShownBefore(string Mask);

/// <summary>Ticks one source of the calendar list and unticks all others, in one transaction. Every statement names the person (DATA-03): another person's source is not found.</summary>
[NoTool("what the person sees on their own screen")]
public sealed class ShowOnly : Service<ShowOnlyInput, ShownBefore>
{
    public override ServiceInfo Info => new(Op.Write, "plans.write");

    protected override async ValueTask<Result<ShownBefore>> Run(Call<ShowOnlyInput> c)
    {
        var sources = await ShownSources.ReadAsync(c.Tx, c.UserId, c.Ct);
        if (!sources.Any(s => s.Name == c.In.Source)) return Error.NotFound();
        await ShownSources.WriteAsync(c.Tx, c.UserId, [.. sources.Select(s => s with { Shown = s.Name == c.In.Source })], c.Ct);
        return new ShownBefore(ShownSources.Mask(sources));
    }
}

/// <summary>Draws again what was drawn before <see cref="ShowOnly"/>. A list that has changed meanwhile is left as it is.</summary>
[NoTool("what the person sees on their own screen")]
public sealed class ShowAgain : Service<ShownBefore, None>
{
    public override ServiceInfo Info => new(Op.Write, "plans.write");

    protected override async ValueTask<Result<None>> Run(Call<ShownBefore> c)
    {
        var sources = await ShownSources.ReadAsync(c.Tx, c.UserId, c.Ct);
        if (ShownSources.Apply(sources, c.In.Mask) is not { } before) return Error.Conflict("calendar.changed_since", "The list of calendars has changed since.");
        await ShownSources.WriteAsync(c.Tx, c.UserId, before, c.Ct);
        return new None();
    }
}

/// <summary>The sources the calendar list has ticks for, in a fixed order (calendars and feeds by id, then routines, tasks, family), and their ticks as a short text: a cookie carries it for the Undo.</summary>
internal static class ShownSources
{
    public sealed record Source(string Name, Guid? Id, bool Shown);

    public static async Task<List<Source>> ReadAsync(SqlTx tx, Guid user, CancellationToken ct)
    {
        var list = await tx.QueryAsync("select id, shown from google_calendar where user_id = $1 and hidden_at is null and (chosen or is_own) order by id",
            r => new Source("cal-" + r.GetGuid(0).ToString("N"), r.GetGuid(0), r.GetBoolean(1)), ct, user);
        list.AddRange(await tx.QueryAsync("select id, shown from fixed_source where user_id = $1 order by id", r => new Source("feed-" + r.GetGuid(0).ToString("N"), r.GetGuid(0), r.GetBoolean(1)), ct, user));
        var view = await tx.QueryAsync("select routines, tasks, family from view_settings where user_id = $1", r => (r.GetBoolean(0), r.GetBoolean(1), r.GetBoolean(2)), ct, user);
        var (routines, tasks, family) = view.Count > 0 ? view[0] : (true, true, false);
        list.Add(new Source("routines", null, routines));
        list.Add(new Source("tasks", null, tasks));
        list.Add(new Source("family", null, family));
        return list;
    }

    public static async Task WriteAsync(SqlTx tx, Guid user, IReadOnlyList<Source> sources, CancellationToken ct)
    {
        Guid[] Ids(string prefix, bool shown) => [.. sources.Where(s => s.Name.StartsWith(prefix, StringComparison.Ordinal) && s.Shown == shown).Select(s => s.Id!.Value)];
        foreach (var shown in new[] { true, false })
        {
            await tx.ExecAsync("update google_calendar set shown = $3 where user_id = $1 and id = any($2)", ct, user, Ids("cal-", shown), shown);
            await tx.ExecAsync("update fixed_source set shown = $3 where user_id = $1 and id = any($2)", ct, user, Ids("feed-", shown), shown);
        }
        bool On(string name) => sources.First(s => s.Name == name).Shown;
        await tx.ExecAsync(ViewSettingsStore.SetSql, ct, user, null, null, null, On("routines"), On("tasks"), On("family"));
    }

    /// <summary>"11.5ff": how many sources, then their ticks, four to a hex digit.</summary>
    public static string Mask(IReadOnlyList<Source> sources)
    {
        var text = new System.Text.StringBuilder(sources.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append('.');
        for (var i = 0; i < sources.Count; i += 4)
        {
            var bits = 0;
            for (var k = 0; k < 4 && i + k < sources.Count; k++) if (sources[i + k].Shown) bits |= 1 << k;
            text.Append("0123456789abcdef"[bits]);
        }
        return text.ToString();
    }

    /// <summary>The sources with the ticks of <paramref name="mask"/>; null when it is not one of a list of this length.</summary>
    public static List<Source>? Apply(IReadOnlyList<Source> sources, string mask)
    {
        var parts = mask.Split('.');
        if (parts.Length != 2 || parts[0] != sources.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) || parts[1].Length != (sources.Count + 3) / 4 || !parts[1].All(char.IsAsciiHexDigitLower)) return null;
        return [.. sources.Select((s, i) => s with { Shown = (Convert.ToInt32(parts[1].Substring(i / 4, 1), 16) & (1 << (i % 4))) != 0 })];
    }
}
