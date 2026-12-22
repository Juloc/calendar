using Base.Service;

namespace Calendar.Services;

/// <summary>What a caller may see of a calendar ("What the AI may see", <c>google_calendar.ai_visibility</c>; ARCHITECTURE.md 6.6).</summary>
internal static class AiSight
{
    /// <summary>Whether this caller sees with the AI's eyes: everybody who did not come in a browser (token, hub, rule, platform). The one place of this condition.</summary>
    public static bool SeesAsAi(this Caller caller) => caller.Via != Via.Browser;
}
