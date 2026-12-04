using System.Globalization;
using Base.Core;
using Base.Web;
using Base.Web.Auth;
using Calendar.Google;
using Calendar.Sync;

namespace Calendar.Entries;

public sealed record EntryRequest(string? Title, string? Start, string? End, bool? AllDay, bool? Busy, string? Kind);

/// <summary>The day and week views' data and the editing of the person's own entries (ARCHITECTURE.md 10).</summary>
internal static class EntryApi
{
    public const int MaxRangeDays = 42, MaxRows = 1000;
    private static readonly string[] Kinds = ["event", "appointment", "other"];

    public static void MapEntries(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/entries", async (string? from, string? to, string? scope, HttpContext ctx, EntryStore entries, GoogleStore google, CancellationToken ct) =>
        {
            var v = new Validator();
            var f = Instant(v, "from", from);
            var t = Instant(v, "to", to);
            if (v.Ok && (t <= f || t - f > TimeSpan.FromDays(MaxRangeDays))) v.Fail("to", Validator.OutOfRange);
            if (v.Error is { } error) return error.ToHttp();
            var me = ctx.Person().UserId;
            await google.TouchActiveAsync(me, GoogleApi.ActiveFor, ct);
            var mine = await entries.ListMineAsync(me, f, t, MaxRows, ct);
            var family = scope == "family" ? await entries.ListFamilyAsync(me, f, t, MaxRows, ct) : [];
            return Results.Ok(new { mine, family, truncated = mine.Count >= MaxRows || family.Count >= MaxRows });
        });

        app.MapPost("/api/entries", async (EntryRequest body, HttpContext ctx, EntryStore entries, GoogleStore google, PlanSettingsStore plan, Plans.PlanStore planStore, GoogleSyncWorker worker, CancellationToken ct) =>
        {
            var me = ctx.Person().UserId;
            var (v, title, start, end, allDay, busy, kind) = Check(body);
            if (v.Error is { } error) return error.ToHttp();
            var own = await google.OwnCalendarAsync(me, ct);
            if (own is null) return Error.Conflict("google.not_connected", "Connect Google first: entries live in your own calendar.").ToHttp();
            var row = await entries.CreateHandAsync(me, own.Id, title, start, end, allDay, busy, kind, (await plan.GetAsync(me, ct)).Zone, ct);
            await planStore.MarkDirtyAsync(me, ct);
            worker.Nudge();
            return Results.Ok(EntryDtos.Own(row));
        });

        app.MapPut("/api/entries/{id:guid}", async (Guid id, EntryRequest body, HttpContext ctx, EntryStore entries, GoogleSyncWorker worker, Plans.PlanStore plan, CancellationToken ct) =>
        {
            var me = ctx.Person().UserId;
            var (v, title, start, end, allDay, busy, kind) = Check(body);
            if (v.Error is { } error) return error.ToHttp();
            var existing = await entries.FindAsync(me, id, ct);
            if (existing is null || existing.DeletedAt is not null) return Error.NotFound().ToHttp();
            if (existing.Readonly) return Error.Conflict("entry.read_only", "This entry belongs to a calendar that is only read.").ToHttp();
            var row = await entries.UpdateAsync(me, id, title, start, end, allDay, busy, existing.Origin is "routine" or "task" ? existing.Kind : kind, ct);     // a block of a routine keeps its kind; moving it pins it
            await plan.MarkDirtyAsync(me, ct);
            worker.Nudge();
            return row is null ? Error.NotFound().ToHttp() : Results.Ok(EntryDtos.Own(row));
        });

        app.MapDelete("/api/entries/{id:guid}", async (Guid id, HttpContext ctx, EntryStore entries, GoogleSyncWorker worker, Plans.PlanStore plan, CancellationToken ct) =>
        {
            var me = ctx.Person().UserId;
            var existing = await entries.FindAsync(me, id, ct);
            if (existing is null || existing.DeletedAt is not null) return Error.NotFound().ToHttp();
            if (existing.Readonly) return Error.Conflict("entry.read_only", "This entry belongs to a calendar that is only read.").ToHttp();
            await entries.DeleteAsync(me, id, ct);
            await plan.MarkDirtyAsync(me, ct);
            worker.Nudge();
            return Results.NoContent();
        });

        app.MapGet("/api/notices", async (HttpContext ctx, EntryStore entries, CancellationToken ct) => Results.Ok(await entries.UnseenNoticesAsync(ctx.Person().UserId, ct)));
        app.MapPost("/api/notices/{id:guid}/seen", async (Guid id, HttpContext ctx, EntryStore entries, CancellationToken ct) =>
            await entries.MarkNoticeSeenAsync(ctx.Person().UserId, id, ct) ? Results.NoContent() : Error.NotFound().ToHttp());
    }

    private static DateTimeOffset Instant(Validator v, string field, string? value)
    {
        if (value is not null && DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) && t.Year is >= 2000 and <= 2100) return t.ToUniversalTime();      // the database takes UTC only
        v.Fail(field, value is null ? Validator.Required : Validator.NotValid);
        return default;
    }

    internal static (Validator V, string Title, DateTimeOffset Start, DateTimeOffset End, bool AllDay, bool Busy, string Kind) Check(EntryRequest b)
    {
        var v = new Validator();
        var title = v.Text("title", b.Title, 200);
        var start = Instant(v, "start", b.Start);
        var end = Instant(v, "end", b.End);
        if (v.Ok && (end <= start || end - start > TimeSpan.FromDays(14))) v.Fail("end", Validator.OutOfRange);
        var kind = b.Kind is null ? "event" : v.OneOf("kind", b.Kind, Kinds);
        return (v, title, start, end, b.AllDay ?? false, b.Busy ?? true, kind);
    }
}
