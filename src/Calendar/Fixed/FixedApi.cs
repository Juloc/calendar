using Base.Core;
using Base.Web;
using Base.Web.Auth;
using Calendar.Google;

namespace Calendar.Fixed;

public sealed record SourceRequest(string? Title, string? Url);
public sealed record BirthdayRequest(string? Name, int? Month, int? Day, int? Year);
public sealed record SourceDto(Guid Id, string Title, string Host, DateTimeOffset? FetchedAt, string? Error, int Entries)
{
    /// <summary>The link is never returned: only the host it points to.</summary>
    public static SourceDto From(SourceRow s) => new(s.Id, s.Title, FeedUrl.Host(s.Url), s.FetchedAt, s.Error, s.Entries);
}

/// <summary>The endpoints for subscription links and birthdays. Every statement names the signed-in person (DATA-03).</summary>
internal static class FixedApi
{
    public static void MapFixed(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/fixed/sources", async (HttpContext ctx, FixedStore store, CancellationToken ct) =>
            Results.Ok((await store.ListAsync(ctx.Person().UserId, ct)).Select(SourceDto.From)));

        app.MapPost("/api/fixed/sources", async (SourceRequest body, HttpContext ctx, FixedStore store, FixedService service, FeedHttp http, Throttle throttle, CancellationToken ct) =>
        {
            var me = ctx.Person().UserId;
            var v = new Validator();
            var title = v.Text("title", body.Title, 100);
            var url = v.Text("url", body.Url, FeedUrl.MaxLength);
            if (v.Ok && FeedUrl.Check(url, http.AllowLocal) is null) v.Fail("url", Validator.NotValid);
            if (v.Error is { } error) return error.ToHttp();
            if (await store.CountAsync(me, ct) >= FixedStore.MaxSources) return Error.Conflict("fixed.too_many", "That is enough links.").ToHttp();
            if (throttle.Check(me, "fixed-add", TimeSpan.FromSeconds(3)) is > 0 and var wait) return Error.TooMany(wait).ToHttp();
            string text;
            try { text = await service.CheckAsync(url.Trim(), me, ct); }       // try it before it is kept: a link that does not work is told at once
            catch (FeedException e) { return Error.Invalid("fixed." + e.Code, "The link did not give a calendar.").ToHttp(); }
            var id = await store.AddAsync(me, title, url.Trim(), ct);
            var row = (await store.FindAsync(me, id, ct))!;
            await service.RefreshAsync(row, ct, text);                          // the text just fetched is used, not fetched again
            return Results.Ok(SourceDto.From((await store.FindAsync(me, id, ct))!));
        });

        app.MapPut("/api/fixed/sources/{id:guid}", async (Guid id, SourceRequest body, HttpContext ctx, FixedStore store, FixedService service, FeedHttp http, Throttle throttle, CancellationToken ct) =>
        {
            var me = ctx.Person().UserId;
            var v = new Validator();
            var title = v.Text("title", body.Title, 100);
            string? url = null;
            if (!string.IsNullOrWhiteSpace(body.Url))
            {
                url = v.Text("url", body.Url, FeedUrl.MaxLength).Trim();
                if (v.Ok && FeedUrl.Check(url, http.AllowLocal) is null) v.Fail("url", Validator.NotValid);
            }
            if (v.Error is { } error) return error.ToHttp();
            if (await store.FindAsync(me, id, ct) is null) return Error.NotFound().ToHttp();
            string? text = null;
            if (url is not null)           // a new link is treated like a new one: throttled, tried before it is kept
            {
                if (throttle.Check(me, "fixed-add", TimeSpan.FromSeconds(3)) is > 0 and var wait) return Error.TooMany(wait).ToHttp();
                try { text = await service.CheckAsync(url, me, ct); }
                catch (FeedException e) { return Error.Invalid("fixed." + e.Code, "The link did not give a calendar.").ToHttp(); }
            }
            if (await store.UpdateAsync(me, id, title, url, ct) == 0) return Error.NotFound().ToHttp();
            if (text is not null) await service.RefreshAsync((await store.FindAsync(me, id, ct))!, ct, text);
            return Results.Ok(SourceDto.From((await store.FindAsync(me, id, ct))!));
        });

        app.MapDelete("/api/fixed/sources/{id:guid}", async (Guid id, HttpContext ctx, FixedStore store, CancellationToken ct) =>
            await store.DeleteAsync(ctx.Person().UserId, id, ct) ? Results.NoContent() : Error.NotFound().ToHttp());

        app.MapPost("/api/fixed/sources/{id:guid}/refresh", async (Guid id, HttpContext ctx, FixedStore store, FixedService service, Throttle throttle, CancellationToken ct) =>
        {
            var me = ctx.Person().UserId;
            if (await store.FindAsync(me, id, ct) is not { } row) return Error.NotFound().ToHttp();
            if (throttle.Check(me, "fixed-refresh", TimeSpan.FromSeconds(30)) is > 0 and var wait) return Error.TooMany(wait).ToHttp();
            await service.RefreshAsync(row, ct);
            return Results.Ok(SourceDto.From((await store.FindAsync(me, id, ct))!));
        });

        // ---------- birthdays ----------
        app.MapGet("/api/fixed/birthdays", async (HttpContext ctx, FixedStore store, CancellationToken ct) => Results.Ok(await store.BirthdaysAsync(ctx.Person().UserId, ct)));

        app.MapPost("/api/fixed/birthdays", async (BirthdayRequest body, HttpContext ctx, FixedStore store, FixedService service, Throttle throttle, CancellationToken ct) =>
        {
            var me = ctx.Person().UserId;
            if (throttle.Check(me, "birthday", TimeSpan.FromSeconds(1)) is > 0 and var slow) return Error.TooMany(slow).ToHttp();
            var (v, name, month, day, year) = Check(body);
            if (v.Error is { } error) return error.ToHttp();
            if (await store.BirthdayCountAsync(me, ct) >= FixedStore.MaxBirthdays) return Error.Conflict("fixed.too_many", "That is enough birthdays.").ToHttp();
            var id = await store.AddBirthdayAsync(me, name, month, day, year, ct);
            await service.RebuildBirthdaysAsync(me, ct);
            return Results.Ok(new BirthdayRow(id, name, month, day, year));
        });

        app.MapPut("/api/fixed/birthdays/{id:guid}", async (Guid id, BirthdayRequest body, HttpContext ctx, FixedStore store, FixedService service, Throttle throttle, CancellationToken ct) =>
        {
            var me = ctx.Person().UserId;
            if (throttle.Check(me, "birthday", TimeSpan.FromSeconds(1)) is > 0 and var slow) return Error.TooMany(slow).ToHttp();
            var (v, name, month, day, year) = Check(body);
            if (v.Error is { } error) return error.ToHttp();
            if (await store.UpdateBirthdayAsync(me, id, name, month, day, year, ct) == 0) return Error.NotFound().ToHttp();
            await service.RebuildBirthdaysAsync(me, ct);
            return Results.Ok(new BirthdayRow(id, name, month, day, year));
        });

        app.MapDelete("/api/fixed/birthdays/{id:guid}", async (Guid id, HttpContext ctx, FixedStore store, FixedService service, Throttle throttle, CancellationToken ct) =>
        {
            var me = ctx.Person().UserId;
            if (throttle.Check(me, "birthday", TimeSpan.FromSeconds(1)) is > 0 and var slow) return Error.TooMany(slow).ToHttp();
            if (!await store.DeleteBirthdayAsync(me, id, ct)) return Error.NotFound().ToHttp();
            await service.RebuildBirthdaysAsync(me, ct);
            return Results.NoContent();
        });
    }

    private static (Validator V, string Name, int Month, int Day, int? Year) Check(BirthdayRequest b)
    {
        var v = new Validator();
        var name = IcsParser.Clean(v.Text("name", b.Name, 100));
        if (v.Ok && name.Length == 0) v.Fail("name", Validator.Required);
        var month = v.Int("month", b.Month, 1, 12);
        var day = v.Int("day", b.Day, 1, 31);
        int? year = null;
        if (b.Year is { } y) year = v.Int("year", y, 1900, 2100);
        if (v.Ok && day > DateTime.DaysInMonth(2000, month)) v.Fail("day", Validator.OutOfRange);       // 2000 is a leap year: 29 February is allowed
        return (v, name, month, day, year);
    }
}
