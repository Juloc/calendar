using Base.Web;

namespace Calendar.Google;

/// <summary>
/// The one way this app gets a Google token and uses it (AUTH-12; base GUIDE, "Connect an outside account", step 4): the access token comes from the base's <see cref="OutsideTokens"/>, never from a store of the app, and always for ONE account
/// (<see cref="AccountKey"/>, taken from a calendar's row or the person's list of accounts, never from a request). A call that Google answers with 401 is told
/// to the base (<c>RejectedAsync</c>), which says whether to ask for a fresh token and try once more, or that this account's connection ended (<c>needs_reconnect</c>: nothing more is tried with it until the person connects it again).
/// A failure is a <see cref="GoogleException"/> with a fixed class; the token is never logged, never kept here and never in an exception.
/// </summary>
public sealed class GoogleAccess(OutsideTokens tokens)
{
    public const string Provider = "google";

    /// <summary>
    /// Runs <paramref name="call"/> with the access token of this account. <see cref="GoogleFailure.NotConnected"/> when there is no token to use (not connected, or it must be connected again), <see cref="GoogleFailure.Unavailable"/> when the
    /// provider could not be asked for a token right now; any failure of the call itself as it comes, after one retry on a 401.
    /// </summary>
    public async Task<T> RunAsync<T>(AccountKey account, Func<string, Task<T>> call, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            string? token;
            try { token = await tokens.AccessTokenAsync(account.UserId, Provider, account.Id, ct); }
            catch (OutsideException) { throw new GoogleException(GoogleFailure.Unavailable, "token"); }
            if (token is null) throw new GoogleException(GoogleFailure.NotConnected, "no_token");
            try { return await call(token); }
            catch (GoogleException e) when (e.Failure == GoogleFailure.Auth)
            {
                var verdict = await tokens.RejectedAsync(account.UserId, Provider, account.Id, token, ct);
                if (verdict == OutsideRejection.Reconnect) throw new GoogleException(GoogleFailure.NotConnected, "reconnect");
                if (attempt >= 1) throw;                // a fresh token was refused too and the base does not end the connection yet: the caller backs off
            }
        }
    }

    public async Task RunAsync(AccountKey account, Func<string, Task> call, CancellationToken ct) =>
        await RunAsync<bool>(account, async token => { await call(token); return true; }, ct);
}
