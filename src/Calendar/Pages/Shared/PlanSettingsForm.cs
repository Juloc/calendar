using System.Globalization;
using Base.Core;
using Base.Ui;
using Calendar.Entries;
using Calendar.Plans;
using Calendar.Services;

namespace Calendar.Pages;

/// <summary>
/// The form of the plan settings (time zone, the day, the limit, the buffers, how far ahead), shared by the Plan page and the Settings page so both say the same thing at the same fields. The fields are named as the service names them, so an
/// error of the service lands at its field (FORM-02).
/// </summary>
internal static class PlanSettingsForm
{
    public const string Id = "plan-settings";

    /// <summary>The fields; with <paramref name="saveInForm"/> false the page brings Save and Cancel itself (<c>ActionBar.ShowOnChangeOf</c>, UI-12: they appear once something changed).</summary>
    public static IComponent[] Fields(FormState state, PlanSettings s, bool canWrite, bool saveInForm = true)
    {
        IComponent Number(string name, string label, int value, string min, string max) =>
            new FormControl(name, label, state, ControlKind.Number, start: value.ToString(CultureInfo.InvariantCulture)).Required().Range(min, max).Hints(null, "numeric");
        var fields = new List<IComponent>
        {
            new FormControl("zone", "plan.zone", state, maxLength: 64, start: s.Zone).Required().Hint("plan.zone_hint").Hints("off"),
            new FieldPair(new FormControl("dayStart", "plan.day_start", state, ControlKind.Time, start: s.DayStart).Required(), new FormControl("dayEnd", "plan.day_end", state, ControlKind.Time, start: s.DayEnd).Required()),
            Number("maxPlannedMinutes", "plan.limit", s.MaxPlannedMinutes, "30", "960"),
            new FieldPair(Number("bufferEventBefore", "plan.buf_event_before", s.BufferEventBefore, "0", "240"), Number("bufferEventAfter", "plan.buf_event_after", s.BufferEventAfter, "0", "240")),
            new FieldPair(Number("bufferAppointmentBefore", "plan.buf_appt_before", s.BufferAppointmentBefore, "0", "240"), Number("bufferAppointmentAfter", "plan.buf_appt_after", s.BufferAppointmentAfter, "0", "240")),
            Number("horizonDays", "plan.horizon", s.HorizonDays, "1", "42"),
        };
        if (canWrite && saveInForm) fields.Add(new Button("common.save", ButtonKind.Primary) { IconName = Ic.Check, Wide = true });
        return [.. fields];
    }

    /// <summary>What the form says, as the input of the service. A number that is not one is named at its field; the bounds, the zone and the order of the day are the service's to say.</summary>
    public static (PlanSettingsInput? Input, Error? Error) Read(FormData form)
    {
        var v = new Validator();
        int? limit = Int(v, form, "maxPlannedMinutes"), eb = Int(v, form, "bufferEventBefore"), ea = Int(v, form, "bufferEventAfter"), ab = Int(v, form, "bufferAppointmentBefore"), aa = Int(v, form, "bufferAppointmentAfter"), horizon = Int(v, form, "horizonDays");
        if (v.Error is { } bad) return (null, bad);
        return (new PlanSettingsInput(form.Get("zone"), form.Get("dayStart"), form.Get("dayEnd"), limit, eb, ea, ab, aa, horizon), null);
    }

    private static int? Int(Validator v, FormData form, string field)
    {
        var text = form.Get(field).Trim();
        if (int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n)) return n;
        v.Fail(field, text.Length == 0 ? Validator.Required : Validator.NotValid);
        return null;
    }
}
