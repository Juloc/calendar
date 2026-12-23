using System.Globalization;
using Base.Core;
using Base.Ui;
using Calendar.Entries;
using Calendar.Plans;
using Calendar.Services;

namespace Calendar.Pages;

/// <summary>
/// The forms of the plan settings (the day window; the limit and the days ahead; the buffers around dates; the buffers around appointments away), of the area "Time and day": one small form per group, each saves at once and sends only its own
/// fields. The fields are named as the service names them, so an error of the service lands at its field (FORM-02).
/// </summary>
internal static class PlanSettingsForm
{
    /// <summary>The groups in the order of the page: the key of the title (its sentence is <c>key_text</c>) and the id of the form.</summary>
    public static readonly (string Key, string Id)[] Groups =
        [("plan.group.window", "plan-window"), ("plan.group.limit", "plan-limit"), ("plan.group.date", "plan-date"), ("plan.group.away", "plan-away")];

    /// <summary>The fields of one group.</summary>
    public static IComponent[] Fields(FormState state, PlanSettings s, string id)
    {
        IComponent Number(string name, string label, int value, string min, string max) =>
            new FormControl(name, label, state, ControlKind.Number, start: value.ToString(CultureInfo.InvariantCulture)).Required().Range(min, max).Hints(null, "numeric");
        return id switch
        {
            "plan-window" =>
            [
                new FormControl("zone", "plan.zone", state, maxLength: 64, start: s.Zone).Required().Hint("plan.zone_hint").Hints("off"),
                new FieldPair(new FormControl("dayStart", "plan.day_start", state, ControlKind.Time, start: s.DayStart).Required(), new FormControl("dayEnd", "plan.day_end", state, ControlKind.Time, start: s.DayEnd).Required()),
            ],
            "plan-limit" => [new FieldPair(Number("maxPlannedMinutes", "plan.limit", s.MaxPlannedMinutes, "30", "960"), Number("horizonDays", "plan.horizon", s.HorizonDays, "1", "42"))],
            "plan-date" => [new FieldPair(Number("bufferEventBefore", "plan.buf_before", s.BufferEventBefore, "0", "240"), Number("bufferEventAfter", "plan.buf_after", s.BufferEventAfter, "0", "240"))],
            _ => [new FieldPair(Number("bufferAppointmentBefore", "plan.buf_before", s.BufferAppointmentBefore, "0", "240"), Number("bufferAppointmentAfter", "plan.buf_after", s.BufferAppointmentAfter, "0", "240"))],
        };
    }

    /// <summary>What the form says, as the input of the service; a field the form does not have stays as it is. A number that is not one is named at its field; the bounds, the zone and the order of the day are the service's to say.</summary>
    public static (PlanSettingsInput? Input, Error? Error) Read(FormData form)
    {
        var v = new Validator();
        int? limit = Int(v, form, "maxPlannedMinutes"), eb = Int(v, form, "bufferEventBefore"), ea = Int(v, form, "bufferEventAfter"), ab = Int(v, form, "bufferAppointmentBefore"), aa = Int(v, form, "bufferAppointmentAfter"), horizon = Int(v, form, "horizonDays");
        if (v.Error is { } bad) return (null, bad);
        return (new PlanSettingsInput(Sent(form, "zone"), Sent(form, "dayStart"), Sent(form, "dayEnd"), limit, eb, ea, ab, aa, horizon), null);
    }

    private static string? Sent(FormData form, string field) => form.GetAll(field).Count == 0 ? null : form.Get(field);

    private static int? Int(Validator v, FormData form, string field)
    {
        if (Sent(form, field) is not { } sent) return null;
        var text = sent.Trim();
        if (int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n)) return n;
        v.Fail(field, text.Length == 0 ? Validator.Required : Validator.NotValid);
        return null;
    }
}
