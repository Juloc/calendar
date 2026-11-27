using Base.Core;
using Base.Web;
using Base.Web.Auth;
using Calendar.Entries;
using Calendar.Sync;

namespace Calendar.Google;

public sealed record CalendarDto(Guid Id, string Summary, string Role, bool IsOwn, bool Chosen, string AiVisibility, bool SharedWithFamily, string FamilyVisibility, DateTimeOffset? SyncedAt, string SyncState)
{
    public static CalendarDto From(CalendarRow c) => new(c.Id, c.Summary, c.AccessRole, c.IsOwn, c.Chosen, c.AiVisibility, c.SharedWithFamily, c.FamilyVisibility, c.SyncedAt, c.SyncState);
}

public sealed record ClientRequest(string? ClientId, string? ClientSecret);
public sealed record DisconnectRequest(bool? DeleteOwnCalendar);
public sealed record CalendarRequest(bool? Chosen, string? AiVisibility, bool? SharedWithFamily, string? FamilyVisibility);
public sealed record FinishRequest(string? State);
public sealed record PlanSettingsRequest(string? Zone, string? DayStart, string? DayEnd, int? MaxPlannedMinutes, int? BufferEventBefore, int? BufferEventAfter, int? BufferAppointmentBefore, int? BufferAppointmentAfter, int? HorizonDays);

/// <summary>The endpoints of the Google connection, the calendar list and the person's planning settings. Every statement names the signed-in person (DATA-03).</summary>
internal static class GoogleApi
{
    private static readonly string[] Visibilities = ["all", "busy", "none"];
    public static readonly TimeSpan ActiveFor = TimeSpan.FromMinutes(10);

    public static string FlowCookieName(HttpRequest r) => r.IsHttps ? "__Host-calendar-flow" : "calendar-flow";

    /// <summary>The address Google returns to. It must equal the one registered in the console, so it is built from the address the person is using.</summary>
    public static string RedirectUri(HttpRequest r) => $"{r.Scheme}://{r.Host}/google/callback";

    public static void MapGoogle(this IEndpointRouteBuilder app)
    {
        // ---------- the installation's client: administrator only, the secret is write-only ----------
        app.MapGet("/api/google/client", async (GoogleStore store, CancellationToken ct) =>
            Results.Ok(new { set = await store.GetClientIdAsync(ct) is not null, clientId = await store.GetClientIdAsync(ct) })).RequireRole("admin");

        app.MapPut("/api/google/client", async (ClientRequest body, GoogleStore store, GoogleUrls urls, CancellationToken ct) =>
        {
            var v = new Validator();
            var id = v.Text("clientId", body.ClientId, 300, 3);
            var secret = v.Text("clientSecret", body.ClientSecret, 300, 3);
            if (v.Error is { } error) return error.ToHttp();
            // with the stand-in switched on a real client must never be stored: its secret would be sent to the stand-in's address
            if (urls.IsStandIn && id != GoogleStandIn.ClientId) return Error.Conflict("google.standin_only", "The stand-in for Google accepts only its own client.").ToHttp();
            await store.SetClientAsync(id, secret, ct);
            return Results.Ok(new { set = true, clientId = id });
        }).RequireRole("admin");

        // ---------- the person's connection ----------
        app.MapGet("/api/google/status", async (HttpContext ctx, GoogleStore store, EntryStore entries, CancellationToken ct) =>
        {
            var me = ctx.Person().UserId;
            await store.TouchActiveAsync(me, ActiveFor, ct);
            var c = await store.GetConnectionAsync(me, ct);
            var own = c is null ? null : await store.OwnCalendarAsync(me, ct);
            return Results.Ok(new
            {
                clientSet = await store.GetClientIdAsync(ct) is not null,
                status = c?.Status ?? "new", reason = c?.StatusReason, account = c?.AccountLabel, connectedAt = c?.ConnectedAt, lastOkAt = c?.LastOkAt,
                hasOwnCalendar = own is not null, waiting = await entries.OutboxCountAsync(me, ct),
            });
        });

        app.MapPost("/api/google/connect", async (HttpContext ctx, GoogleService google, CancellationToken ct) =>
        {
            var r = await google.StartAsync(ctx.Person().UserId, ctx.Person().Hash, RedirectUri(ctx.Request), ct);
            if (!r.Ok) return r.Error!.ToHttp();
            // binds the return to this browser (the return from Google is a cross-site navigation, so the cookie is Lax, not Strict)
            ctx.Response.Cookies.Append(FlowCookieName(ctx.Request), r.Value.State, new CookieOptions { HttpOnly = true, SameSite = SameSiteMode.Lax, Secure = ctx.Request.IsHttps, MaxAge = TimeSpan.FromMinutes(10), Path = "/" });
            return Results.Ok(new { url = r.Value.Url });
        });

        // the second step: finished by the person's own session (Strict cookie), only for the person and the session that started it
        app.MapPost("/api/google/finish", async (FinishRequest body, HttpContext ctx, GoogleService google, CancellationToken ct) =>
        {
            if (string.IsNullOrEmpty(body.State) || body.State.Length > 128) return Error.Invalid("google.flow_expired", "The sign-in at Google took too long or was used twice.").ToHttp();
            var who = ctx.Person();
            return (await google.FinishAsync(who.UserId, who.Hash, body.State, RedirectUri(ctx.Request), ct)).ToHttp();
        });

        app.MapPost("/api/google/disconnect", async (DisconnectRequest body, HttpContext ctx, GoogleService google, CancellationToken ct) =>
        {
            await google.DisconnectAsync(ctx.Person().UserId, body.DeleteOwnCalendar ?? false, ct);
            return Results.NoContent();
        });

        // ---------- calendars ----------
        app.MapGet("/api/calendars", async (HttpContext ctx, GoogleStore store, CancellationToken ct) =>
            Results.Ok((await store.ListCalendarsAsync(ctx.Person().UserId, ct)).Select(CalendarDto.From)));

        app.MapPut("/api/calendars/{id:guid}", async (Guid id, CalendarRequest body, HttpContext ctx, GoogleStore store, CancellationToken ct) =>
        {
            var me = ctx.Person().UserId;
            var v = new Validator();
            if (body.AiVisibility is not null) v.OneOf("aiVisibility", body.AiVisibility, Visibilities);
            if (body.FamilyVisibility is not null) v.OneOf("familyVisibility", body.FamilyVisibility, Visibilities);
            if (v.Error is { } error) return error.ToHttp();
            var cal = await store.FindCalendarAsync(me, id, ct);
            if (cal is null) return Error.NotFound().ToHttp();
            await store.SetCalendarFlagsAsync(me, id, body.Chosen, body.AiVisibility, body.SharedWithFamily, body.FamilyVisibility, ct);
            // un-ticking forgets what was read from the calendar, and the AI loses it too
            if (body.Chosen == false && !cal.IsOwn) { await store.ForgetCalendarContentAsync(me, id, ct); await store.SetCalendarFlagsAsync(me, id, null, "none", false, null, ct); }
            return Results.Ok(CalendarDto.From((await store.FindCalendarAsync(me, id, ct))!));
        });

        app.MapPost("/api/calendars/refresh", async (HttpContext ctx, GoogleService google, PlanSettingsStore plan, Throttle throttle, CancellationToken ct) =>
        {
            var me = ctx.Person().UserId;
            if (throttle.Check(me, "refresh", TimeSpan.FromSeconds(30)) is > 0 and var wait) return Error.TooMany(wait).ToHttp();
            return (await google.RefreshCalendarsAsync(me, (await plan.GetAsync(me, ct)).Zone, ct)).ToHttp();
        });

        app.MapPost("/api/sync", async (HttpContext ctx, GoogleStore store, GoogleSyncWorker worker, Throttle throttle, CancellationToken ct) =>
        {
            if (throttle.Check(ctx.Person().UserId, "sync", TimeSpan.FromSeconds(10)) is > 0 and var wait) return Error.TooMany(wait).ToHttp();
            await store.SyncNowAsync(ctx.Person().UserId, ct);
            worker.Nudge();
            return Results.NoContent();
        });

        // ---------- the person's planning settings ----------
        app.MapGet("/api/settings/plan", async (HttpContext ctx, PlanSettingsStore plan, CancellationToken ct) => Results.Ok(await plan.GetAsync(ctx.Person().UserId, ct)));

        app.MapPut("/api/settings/plan", async (PlanSettingsRequest body, HttpContext ctx, PlanSettingsStore plan, Calendar.Plans.PlanStore planStore, CancellationToken ct) =>
        {
            var me = ctx.Person().UserId;
            var now = await plan.GetAsync(me, ct);                       // what is not sent stays as it is
            var v = new Validator();
            var zone = v.Text("zone", body.Zone, 64);
            if (v.Ok && !TimeZoneInfo.TryFindSystemTimeZoneById(zone, out _)) v.Fail("zone", Validator.NotValid);
            var from = Time(v, "dayStart", body.DayStart);
            var to = Time(v, "dayEnd", body.DayEnd);
            if (v.Ok && string.CompareOrdinal(to, from) <= 0) v.Fail("dayEnd", Validator.OutOfRange);
            var max = v.Int("maxPlannedMinutes", body.MaxPlannedMinutes ?? now.MaxPlannedMinutes, 30, 960);
            var eb = v.Int("bufferEventBefore", body.BufferEventBefore ?? now.BufferEventBefore, 0, 240);
            var ea = v.Int("bufferEventAfter", body.BufferEventAfter ?? now.BufferEventAfter, 0, 240);
            var ab = v.Int("bufferAppointmentBefore", body.BufferAppointmentBefore ?? now.BufferAppointmentBefore, 0, 240);
            var aa = v.Int("bufferAppointmentAfter", body.BufferAppointmentAfter ?? now.BufferAppointmentAfter, 0, 240);
            var horizon = v.Int("horizonDays", body.HorizonDays ?? now.HorizonDays, 1, 42);
            if (v.Error is { } error) return error.ToHttp();
            await plan.SetAsync(me, new PlanSettings(zone, from, to, max, eb, ea, ab, aa, horizon), ct);
            await planStore.MarkDirtyAsync(me, ct);                      // the plan is made again with the new rules
            return Results.Ok(await plan.GetAsync(me, ct));
        });
    }

    private static string Time(Validator v, string field, string? value)
    {
        if (value is { Length: 5 } && TimeOnly.TryParseExact(value, "HH:mm", out _)) return value;
        v.Fail(field, Validator.NotValid);
        return "00:00";
    }

    /// <summary>
    /// The return from Google: a public route outside /api (the session cookie is Strict and is not sent on a cross-site navigation). The person is the one
    /// who started the flow: the state is looked up (single use, ten minutes) and must equal the Lax cookie that was set in this browser.
    /// </summary>
    public static void MapGoogleCallback(this IEndpointRouteBuilder app) =>
        app.MapGet("/google/callback", async (HttpContext ctx, GoogleService google, CancellationToken ct) =>
        {
            var q = ctx.Request.Query;
            var state = q["state"].ToString();
            ctx.Response.Cookies.Delete(FlowCookieName(ctx.Request), new CookieOptions { Path = "/", Secure = ctx.Request.IsHttps });
            // every way out of this route is a redirect into the app; nothing is connected here (that is the POST under the session, /api/google/finish)
            if (state.Length is 0 or > 128) return Results.Redirect("/?google=failed&code=google.flow_expired#/settings");
            var bound = ctx.Request.Cookies.TryGetValue(FlowCookieName(ctx.Request), out var cookie) && cookie == state;
            if (q.ContainsKey("error") || !q.TryGetValue("code", out var code) || code.ToString().Length is 0 or > 2048)
            {
                await google.SpendAsync(state, ct);
                return Results.Redirect("/?google=denied#/settings");
            }
            var kept = await google.ReceiveAsync(state, code.ToString(), bound, ct);
            return Results.Redirect(kept ? "/?google=pending&state=" + Uri.EscapeDataString(state) + "#/settings" : "/?google=failed&code=google.flow_expired#/settings");
        });
}
