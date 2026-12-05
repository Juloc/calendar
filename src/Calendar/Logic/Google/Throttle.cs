using System.Collections.Concurrent;

namespace Calendar.Google;

/// <summary>At most one call per person and kind within a wait (for the calls that make the server talk to Google). In memory: a restart forgets it, which is harmless.</summary>
public sealed class Throttle(TimeProvider clock)
{
    private readonly ConcurrentDictionary<(Guid, string), DateTimeOffset> _last = new();

    /// <returns>0 when the call may go on, else the seconds to wait.</returns>
    public int Check(Guid userId, string kind, TimeSpan wait)
    {
        var now = clock.GetUtcNow();
        var key = (userId, kind);
        while (true)
        {
            if (!_last.TryGetValue(key, out var last)) { if (_last.TryAdd(key, now)) return 0; continue; }
            if (now - last < wait) return (int)Math.Ceiling((wait - (now - last)).TotalSeconds);
            if (_last.TryUpdate(key, now, last)) return 0;
        }
    }
}
