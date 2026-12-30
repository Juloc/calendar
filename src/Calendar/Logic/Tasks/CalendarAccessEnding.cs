using Base.Accounts;
using Base.Data;

namespace Calendar.Tasks;

/// <summary>
/// A person whose access ends keeps no key for another app (AUTH-14): the keys are deleted, so none comes back with the person; what those apps delivered stays. The person's Google accounts stay their data, and nothing
/// is read or written there while the access does not hold: every background list of people and accounts asks for an active person without <c>hub_ended_at</c>.
/// </summary>
public sealed class CalendarAccessEnding : IAccessEnding
{
    public async Task EndAsync(SqlTx tx, Guid person, CancellationToken ct) => await tx.ExecAsync("delete from app_key where user_id = $1", ct, person);
}
