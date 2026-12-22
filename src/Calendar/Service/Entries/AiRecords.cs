using System.Text.Json;
using System.Text.Json.Nodes;
using Calendar.Entries;
using Calendar.Plans;

namespace Calendar.Services;

/// <summary>
/// What the write tools tell the base's "AI changes" part (TOOL-06): an entry or a routine as the person reads it on "what my AI did" (<see cref="Shown(EntryRow)"/>), and a deleted entry as the archive keeps it so that
/// <see cref="RestoreEntry"/> can put it back unchanged (<see cref="Archived"/>). Built only when the call is recorded (<c>c.Recording</c>), so a page's own writes cost nothing.
/// </summary>
internal static class AiRecords
{
    public const string EntryEntity = "entry", RoutineEntity = "routine", OccurrenceEntity = "occurrence";

    /// <summary>The id an archived date is kept under: the series and the day.</summary>
    public static string OccurrenceId(Guid series, DateOnly day) => series.ToString("D") + "|" + day.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>What <see cref="RestoreOccurrence"/> needs to put a date back into its series.</summary>
    public static JsonObject ArchivedOccurrence(Guid series, string title, DateOnly day) => new() { ["seriesId"] = series.ToString("D"), ["title"] = title, ["date"] = day.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) };

    /// <summary>The fields a person needs to see of an entry: no Google ids, no owner.</summary>
    public static JsonObject Shown(EntryRow e) => new()
    {
        ["title"] = e.Title, ["start"] = e.StartsAt.ToString("o"), ["end"] = e.EndsAt.ToString("o"), ["allDay"] = e.AllDay, ["busy"] = e.Busy,
        ["kind"] = e.Kind, ["origin"] = e.Origin, ["state"] = e.State, ["pinned"] = e.Pinned,
    };

    /// <summary>A routine as the person reads it: every value it has.</summary>
    public static JsonNode Shown(RoutineRow r) => JsonSerializer.SerializeToNode(r, JsonSerializerOptions.Web)!;

    /// <summary>Everything <see cref="RestoreEntry"/> needs to bring a deleted entry back as it was (the row is kept whole, never filtered).</summary>
    public static JsonObject Archived(EntryRow e) => new()
    {
        ["id"] = e.Id.ToString("D"), ["calendarId"] = e.CalendarId?.ToString("D"), ["origin"] = e.Origin, ["kind"] = e.Kind, ["title"] = e.Title,
        ["start"] = e.StartsAt.ToString("o"), ["end"] = e.EndsAt.ToString("o"), ["allDay"] = e.AllDay, ["zone"] = e.Zone, ["busy"] = e.Busy,
        ["pinned"] = e.Pinned, ["state"] = e.State,
        ["location"] = e.Location, ["notes"] = e.Notes, ["color"] = e.Color, ["recur"] = e.Recur, ["reminders"] = new JsonArray((e.Reminders ?? []).Select(m => (JsonNode)m).ToArray()),
        ["exdates"] = new JsonArray((e.Exdates ?? []).Select(d => (JsonNode)d.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)).ToArray()),
    };
}
