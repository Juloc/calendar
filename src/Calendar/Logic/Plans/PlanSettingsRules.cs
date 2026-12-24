using Base.Core;

namespace Calendar.Entries;

/// <summary>
/// The plan settings as a person sends them (work package 6): what is left out stays as it is. A time is "HH:mm"; the numbers are minutes, except <c>HorizonDays</c>.
/// </summary>
public sealed record PlanSettingsInput(string? Zone = null, string? DayStart = null, string? DayEnd = null, int? MaxPlannedMinutes = null, int? BufferEventBefore = null, int? BufferEventAfter = null, int? BufferAppointmentBefore = null, int? BufferAppointmentAfter = null, int? HorizonDays = null);

/// <summary>The bounds of the plan settings (ARCHITECTURE.md 1.4). Pure: no database. The same bounds as in 0.x: zone a known IANA name (64 characters at most), the day ends after it starts, 30 to 960 minutes a day, buffers 0 to 240, horizon 1 to 42 days.</summary>
public static class PlanSettingsRules
{
    /// <summary>The settings after the change: <paramref name="now"/> is what is stored (or the defaults), what is not sent stays as it is.</summary>
    public static (Validator V, PlanSettings Settings) Check(PlanSettingsInput b, PlanSettings now)
    {
        var v = new Validator();
        var zone = v.Text("zone", b.Zone ?? now.Zone, 64);
        if (v.Ok && !TimeZoneInfo.TryFindSystemTimeZoneById(zone, out _)) v.Fail("zone", Validator.NotValid);
        var from = Time(v, "dayStart", b.DayStart ?? now.DayStart);
        var to = Time(v, "dayEnd", b.DayEnd ?? now.DayEnd);
        if (v.Ok && string.CompareOrdinal(to, from) <= 0) v.Fail("dayEnd", Validator.OutOfRange);
        var max = v.Int("maxPlannedMinutes", b.MaxPlannedMinutes ?? now.MaxPlannedMinutes, 30, 960);
        var eb = v.Int("bufferEventBefore", b.BufferEventBefore ?? now.BufferEventBefore, 0, 240);
        var ea = v.Int("bufferEventAfter", b.BufferEventAfter ?? now.BufferEventAfter, 0, 240);
        var ab = v.Int("bufferAppointmentBefore", b.BufferAppointmentBefore ?? now.BufferAppointmentBefore, 0, 240);
        var aa = v.Int("bufferAppointmentAfter", b.BufferAppointmentAfter ?? now.BufferAppointmentAfter, 0, 240);
        var horizon = v.Int("horizonDays", b.HorizonDays ?? now.HorizonDays, 1, 42);
        return (v, new PlanSettings(zone, from, to, max, eb, ea, ab, aa, horizon));
    }

    private static string Time(Validator v, string field, string? value)
    {
        if (value is { Length: 5 } && TimeOnly.TryParseExact(value, "HH:mm", out _)) return value;
        v.Fail(field, Validator.NotValid);
        return "00:00";
    }
}
