using Base.Web;

namespace Calendar.Google;

/// <summary>
/// The one way this app gets a Google token and uses it (AUTH-12; base GUIDE, "Connect an outside account", step 4): the access token comes from the base's <see cref="OutsideTokens"/>, never from a store of the app. A call that Google answers with 401 is told
/// to the base (<c>RejectedAsync</c>), which says whether to ask for a fresh token and try once more, or that the connection ended (<c>needs_reconnect</c>: nothing more is tried for this person until they connect again).
/// A failure is a <see cref="GoogleException"/> with a fixed class; the token is never logged, never kept here and never in an exception.
/// </summary>
public sealed class GoogleAccess(OutsideTokens tokens)
{
    public const string Provider = "google";

    /// <summary>
    /// Runs <paramref name="call"/> with the person's access token. <see cref="GoogleFailure.NotConnected"/> when there is no token to use (not connected, or the person must connect again), <see cref="GoogleFailure.Unavailable"/> when the
    /// provider could not be asked for a token right now; any failure of the call itself as it comes, after one retry on a 401.
    /// </summary>
    public async Task<T> RunAsync<T>(Guid userId, Func<string, Task<T>> call, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            string? token;
            try { token = await tokens.AccessTokenAsync(userId, Provider, ct); }
            catch (OutsideException) { throw new GoogleException(GoogleFailure.Unavailable, "token"); }
            if (token is null) throw new GoogleException(GoogleFailure.NotConnected, "no_token");
            try { return await call(token); }
            catch (GoogleException e) when (e.Failure == GoogleFailure.Auth)
            {
                var verdict = await tokens.RejectedAsync(userId, Provider, token, ct);
                if (verdict == OutsideRejection.Reconnect) throw new GoogleException(GoogleFailure.NotConnected, "reconnect");
                if (attempt >= 1) throw;                // a fresh token was refused too and the base does not end the connection yet: the caller backs off
            }
        }
    }

    public async Task RunAsync(Guid userId, Func<string, Task> call, CancellationToken ct) =>
        await RunAsync<bool>(userId, async token => { await call(token); return true; }, ct);
}
