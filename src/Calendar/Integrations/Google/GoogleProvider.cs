using Base.Web;

namespace Calendar.Google;

/// <summary>
/// Google as the base's outside provider for this app (decision 367, docs/ARCHITECTURE.md): the addresses, the offline access and the consent are the base's (<see cref="OutsideProviders.Google"/>); the app adds its three scopes
/// (<see cref="GoogleScopes.Wanted"/>: the base refuses a grant with more or fewer), where the person lands again (Settings), the permission to connect (a person who may write: entries are sent out to Google), and the hook that tells which account a grant is for.
/// </summary>
public static class GoogleProvider
{
    /// <summary>The provider's name in the base's paths and tables: <c>/outside/google/connect</c>, <c>outside_accounts.provider</c>.</summary>
    public const string Name = OutsideProviders.GoogleName;

    /// <summary>Where the person lands after Google sends the browser back (with <c>?outside=google&amp;result=ready|denied|failed|noclient</c>).</summary>
    public const string ReturnPath = "/settings/google";

    /// <summary>
    /// The account hook: the account is told by the id of its primary calendar (an address, the same for the same account every time), which the calendar list names. It asks Google through the base's own client of the network (no redirect, a time limit);
    /// an answer without a primary calendar, or a failure, makes the account "unknown" and nothing is kept. The label is personal: it is never logged.
    /// </summary>
    public static OutsideProvider Of(GoogleUrls urls) =>
        OutsideProviders.Google(GoogleScopes.Wanted, ReturnPath, async (r, ct) =>
        {
            try { return (await new GoogleClient(r.Http, urls).ListCalendarsAsync(r.AccessToken, ct)).FirstOrDefault(c => c.Primary)?.Id is { Length: > 0 } id ? new OutsideIdentity(id) : null; }
            catch (GoogleException) { return null; }
        }, permission: "plans.write") with
        {
            MaxAccounts = GoogleStore.MaxAccounts,
            // whatever ends a connection (disconnect, the client removed, the hub's order) takes what the app keeps of that account with it, in the same transaction
            OnDisconnect = (gone, ct) => GoogleStore.ForgottenByTheBaseAsync(gone.Tx, gone.UserId, gone.Account, ct),
        };
}
