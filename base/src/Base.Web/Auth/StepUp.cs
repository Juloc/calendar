using Base.Accounts;
using Base.Core;

namespace Base.Web.Auth;

/// <summary>How the person confirms and whether a proof of the last minutes stands (<c>GET /api/auth/step-up</c>); <c>Hub</c> is the name of the hub for its button.</summary>
public sealed record StepUpDto(string Way, bool Fresh, DateTimeOffset? Until, string? Hub);
public sealed record StepUpRequest(string? Proof, string? Purpose);
public sealed record HubConfirmRequest(string? Purpose, string? Back);

/// <summary>
/// "Confirm it is you" before a dangerous step of an app (AUTH-15), e.g. a bank key or the keys of a DNS provider. Two ways to use it in an endpoint:
///  <c>.RequireStepUp("bank.key")</c>   the request passes only while the person confirmed in the last five minutes, else 403 <c>stepup.needed</c>;
///                                      the page asks with <c>confirmIdentity()</c> (or <c>withStepUp()</c>) of <c>account.js</c> and tries again;
///  <c>await stepUp.RequireAsync(ctx, "bank.key", body.Current)</c>   the same, and a password (or code) sent with the request confirms first.
/// A wrong password counts against the account and the address like a sign-in (AUTH-05) and both outcomes are written to the account's history.
/// A person of the hub without a password here confirms with a fresh sign-in at the hub (<c>POST /api/auth/hub/confirm</c>).
/// </summary>
public sealed class StepUp(AccountService accounts)
{
    public Task<Result> RequireAsync(HttpContext ctx, string purpose, string? proof = null) =>
        accounts.RequireConfirmedAsync(ctx.Person(), proof, ctx.ClientIp(), purpose, ctx.RequestAborted);
}

public static class StepUpEndpoints
{
    /// <summary>The endpoint runs only while the person confirmed it is them in the last <see cref="AccountService.StepUpWindow"/> (AUTH-15); else 403 <c>stepup.needed</c>.</summary>
    public static TBuilder RequireStepUp<TBuilder>(this TBuilder builder, string purpose) where TBuilder : IEndpointConventionBuilder =>
        builder.AddEndpointFilter(async (inv, next) =>
        {
            var done = await inv.HttpContext.RequestServices.GetRequiredService<StepUp>().RequireAsync(inv.HttpContext, purpose);
            return done.Ok ? await next(inv) : done.Error!.ToHttp();
        });

    internal static void MapBaseStepUp(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/auth/step-up", async (HttpContext ctx, AccountService accounts, HubSettingsStore hub) =>
        {
            if (await accounts.StepUpStateAsync(ctx.Person(), ctx.RequestAborted) is not { } state) return Error.Unauthorized().ToHttp();
            var name = state.Way == StepUpWays.Hub && await hub.GetAsync(ctx.RequestAborted) is { Active: true } cfg ? cfg.DisplayName : null;
            return Results.Ok(new StepUpDto(state.Way, state.Fresh, state.Until, name));
        });

        app.MapPost("/api/auth/step-up", async (StepUpRequest body, HttpContext ctx, AccountService accounts) =>
            (await accounts.ConfirmAsync(ctx.Person(), body.Proof, ctx.ClientIp(), body.Purpose, ctx.RequestAborted)).ToHttp());

        // a person of the hub: the page goes to the hub, which signs them in again; back here their new session carries the proof (HubSignIn)
        app.MapPost(HubPaths.Confirm, async (HubConfirmRequest body, HttpContext ctx, AccountService accounts, HubSignIn hub) =>
        {
            var who = ctx.Person();
            if (!who.ViaHub || await accounts.StepUpStateAsync(who, ctx.RequestAborted) is not { Way: StepUpWays.Hub })
                return Error.Conflict("stepup.way", "This person confirms with the password or the code, not at the hub.").ToHttp();
            var purpose = body.Purpose is null ? null : new string([.. body.Purpose.Where(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-').Take(60)]);
            return (await hub.BeginAsync(ctx, new HubConfirm(who.UserId, who.Id, purpose), HubSignIn.SafeBack(body.Back))).ToHttp(url => Results.Ok(new HubBeginDto(url)));
        });
    }
}
