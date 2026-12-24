using System.Globalization;
using Base.Core;
using Base.Service;
using Base.Ui;
using Calendar.Entries;
using Calendar.Planner;
using Calendar.Services;

namespace Calendar.Pages;

// A block dragged or stretched with the mouse (base's BlockMove). The page asks the same services as the sheet of an entry, so every rule of a write holds here too; the person is the caller and the services name the owner in every
// statement (DATA-03).

/// <summary>Which block of the calendar may be dragged, and what its form carries.</summary>
internal static class Moves
{
    public const string Action = "/entries/move", UndoAction = "/entries/move/undo";

    /// <summary>The fields beside the base's: the times the person saw (a stale page moves nothing), the date of a series of the app, and the view to go back to.</summary>
    public const string Was = "was", On = "on", From = "from";

    /// <summary>
    /// Whether the person may drag it: what the sheet would let them change (their own, not read only, not an entry somebody else organises), timed and on one local day. Feeds, birthdays, the family's times and all-day entries are not;
    /// a routine's block is, and moving it pins it.
    /// </summary>
    public static bool May(EntryDto e, TimeZoneInfo zone) =>
        e is { Mine: true, AllDay: false, Readonly: false, Fixed: null } && !(e.Foreign && e.Recur is not null)
        && EntryForm.LocalDay(e.End.AddTicks(-1), zone) == EntryForm.LocalDay(e.Start, zone);

    public static string WasOf(EntryDto e) => e.Start.UtcTicks.ToString(CultureInfo.InvariantCulture) + "-" + e.End.UtcTicks.ToString(CultureInfo.InvariantCulture);

    public static BlockMove Of(EntryDto e, string from) => new(Action, e.Id.ToString("D"))
    {
        Fields = e.SeriesId is not null && e.OccurrenceDate is { } on ? [(Was, WasOf(e)), (On, Days.Iso(on)), (From, from)] : [(Was, WasOf(e)), (From, from)],
    };
}

/// <summary>
/// The post of a drag: <c>id</c>, <c>day</c>, <c>start</c>, <c>end</c>. A series or guests bring the question first (<see cref="MoveQuestion"/>); then the change is written as the sheet writes it, and the toast takes it back with one tap.
/// A refused drag goes back to the view with the reason; the block is where it was.
/// </summary>
[Page(Moves.Action, "entries.write", PostOnly = true, MaxBody = 4096)]
[Budget(Calls = 8, Trips = 30)]          // the zone, the entry, its series (a read of Google), the journal before and after, the write and its sync
public sealed class MovePage(ReadEntry read, ReadPlanSettings readSettings, ReadSeries readSeries, MoveEntry move, MoveOccurrence moveOne, ChangeSeries changeSeries, ReadSteps steps, TextCatalog texts) : Page
{
    private DialogCard? _question;

    public override ValueTask Load(PageContext c) => ValueTask.CompletedTask;

    public override void Define(PageBody page)
    {
        if (_question is not null) page.Title("move.title").AddDialog(_question);
    }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        var back = FromView.Parse(form.Get(Moves.From)) ?? "/";
        var set = texts.For(c.Caller?.Language, c.Request.Headers.AcceptLanguage);
        PageResult Refused(string code) => PageResult.Redirect(back, set.Has("err." + code) ? "err." + code : "move.refused");
        if (!BlockMove.TryRead(form, out var to) || !Guid.TryParse(to.Id, out var id)) return Refused("validation_failed");

        var settings = await c.Run(readSettings, new None());
        if (!settings.Ok) return PageResult.From(settings.Error!);
        var zone = Days.Zone(settings.Value.Zone);
        var found = await c.Run(read, id);
        if (!found.Ok) return found.Error!.Kind == ErrorKind.NotFound ? Refused("not_found") : PageResult.From(found.Error);
        var series = found.Value;
        var entry = series;
        if (series.Recur is not null && !series.Foreign)
        {
            if (series.Zone is null || Days.Parse(form.Get(Moves.On)) is not { } date || Recurrence.On(series.Start, series.End, series.AllDay, series.Zone, series.Recur, series.Exdates ?? [], date) is not { } one) return Refused("move.changed");
            entry = series with { Start = one.Start, End = one.End, SeriesId = series.Id, OccurrenceDate = one.Date };
        }
        if (!Moves.May(entry, zone)) return Refused(entry.Fixed is null ? "entry.read_only" : "entry.fixed_" + entry.Fixed);
        if (form.Get(Moves.Was) != Moves.WasOf(entry)) return Refused("move.changed");

        var isSeries = entry.SeriesId is not null || entry.Foreign && entry.GoogleSeries is not null;
        SeriesFacts? facts = null;
        if (isSeries && await c.Run(readSeries, id) is { Ok: true } known) facts = known.Value;
        // as the sheet offers them: a rule the app cannot read exactly, or a series it could not read now, only this date; the app's series with guests only all of it
        string[] scopes = !isSeries ? [] : facts is not { Exact: true } ? ["this"] : !entry.Foreign && facts.Guests > 0 ? ["all"] : facts.NoFollowing is null ? ["this", "following", "all"] : ["this", "all"];
        var guests = entry.Guests > 0 || facts is { Guests: > 0 };
        var chosen = Array.IndexOf(scopes, form.Get(MoveQuestion.Scope)) >= 0 ? form.Get(MoveQuestion.Scope) : null;
        var notify = MoveQuestion.NotifyOf(form);
        if (scopes.Length > 1 && chosen is null || guests && notify is null) return Ask(form, back, scopes, guests);
        var scope = chosen ?? (scopes.Length > 0 ? scopes[0] : "this");

        var start = At(to.Day, to.Start, zone);
        var end = At(to.Day, to.End, zone);
        var before = await c.Run(steps, new StepsInput(0, []));
        if (!before.Ok) return PageResult.From(before.Error!);
        Error? failed;
        Guid? made = null;
        if (entry.Foreign)
            failed = isSeries && scope != "this" ? (await c.Run(changeSeries, new SeriesChangeInput(id, scope, Values(entry, start, end), KeepRepeat: true, null, notify))).Error
                : (await c.Run(move, Change(entry, start, end, notify))).Error;
        else if (isSeries && scope == "this")
        {
            var one = await c.Run(moveOne, new MoveOccurrenceInput(new OccurrenceRef(id, Days.Iso(entry.OccurrenceDate!.Value)), Values(entry, start, end)));
            (failed, made) = (one.Error, one.Ok ? one.Value.Id : null);
        }
        else if (isSeries && scope == "following")
        {
            failed = (await c.Run(changeSeries, new SeriesChangeInput(id, "following", Values(entry, start, end), KeepRepeat: true, Days.Iso(entry.OccurrenceDate!.Value), notify))).Error;
        }
        else if (isSeries)
        {
            // all of the app's series: the whole series moves by as many days as the date that was dragged, to the new times; a rule on a weekday moves with it, or nothing is guessed
            var days = to.Day.DayNumber - entry.OccurrenceDate!.Value.DayNumber;
            var first = EntryForm.LocalDay(series.Start, zone).AddDays(days);
            var rule = days == 0 ? null : Recurrence.Moved(series.Recur!, days, first.DayOfWeek);
            if (days != 0 && rule is null) return Refused("entry.series_day");
            var moved = Change(series, At(first, to.Start, zone), At(first, to.End, zone), notify);
            failed = (await c.Run(move, days == 0 ? moved with { KeepRepeat = true } : moved with { Recur = rule })).Error;
        }
        else failed = (await c.Run(move, Change(entry, start, end, notify))).Error;

        if (failed is { Code: "entry.ask_guests" }) return Ask(form, back, scopes, guests: true);
        if (failed is not null) return Refused(failed.Code);
        var written = await c.Run(steps, new StepsInput(before.Value.Last, made is { } newId ? [id, newId] : [id]));
        var undo = written is { Ok: true, Value.Ids.Count: > 0 }
            ? new HintAction(Moves.UndoAction + "?c=" + string.Join(',', written.Value.Ids.Select(i => i.ToString(CultureInfo.InvariantCulture))) + "&from=" + Uri.EscapeDataString(back), "common.undo", Post: true)
            : (HintAction?)null;
        return PageResult.Redirect(back, "move.done", null, undo);
    }

    private PageResult Ask(FormData form, string back, string[] scopes, bool guests)
    {
        var fields = new List<(string, string)>();
        foreach (var name in (string[])[BlockMove.IdField, BlockMove.DayField, BlockMove.StartField, BlockMove.EndField, Moves.Was, Moves.On, Moves.From])
            if (form.Get(name) is { Length: > 0 } value) fields.Add((name, value));
        _question = MoveQuestion.Card("move.title", back, Moves.Action, fields, scopes, guests, Form);
        return PageResult.Render();
    }

    private static DateTimeOffset At(DateOnly day, int minute, TimeZoneInfo zone) =>
        minute >= 24 * 60 ? Days.Start(day.AddDays(1), zone) : DayPlanner.ToInstant(day, new TimeOnly(minute / 60, minute % 60), zone);

    // what a drag does not say stays as it is
    private static EntryInput Values(EntryDto e, DateTimeOffset start, DateTimeOffset end) =>
        new(e.Title ?? "", start.ToString("o", CultureInfo.InvariantCulture), end.ToString("o", CultureInfo.InvariantCulture), false, e.Busy, EntryRules.Kinds.Contains(e.Kind) ? e.Kind : null,
            e.Location, e.Notes, e.Color, null, null, e.Reminders);

    private static MoveEntryInput Change(EntryDto e, DateTimeOffset start, DateTimeOffset end, string? notify)
    {
        var v = Values(e, start, end);
        return new MoveEntryInput(e.Id, v.Title, v.Start, v.End, v.AllDay, v.Busy, v.Kind, v.Location, v.Notes, v.Color, null, null, v.Reminders) { Notify = notify };
    }
}

/// <summary>"Undo" of the toast of a drag: takes the journal rows of the move back, newest first, through <see cref="UndoChange"/>. A change of an entry with guests asks what they are told.</summary>
[Page(Moves.UndoAction, "entries.write", PostOnly = true, MaxBody = 4096)]
[Budget(Calls = 9, Trips = 30)]
public sealed class MoveUndoPage(UndoChange undo, TextCatalog texts) : Page
{
    private DialogCard? _question;

    public override ValueTask Load(PageContext c) => ValueTask.CompletedTask;

    public override void Define(PageBody page)
    {
        if (_question is not null) page.Title("move.undo_title").AddDialog(_question);
    }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        var back = FromView.Parse(c.Query("from")) ?? "/";
        var ids = (c.Query("c") ?? "").Split(',').Take(8).Select(x => long.TryParse(x, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0).Where(n => n > 0).ToList();
        foreach (var id in ids)
        {
            var result = await c.Run(undo, new UndoChangeInput(id) { Notify = MoveQuestion.NotifyOf(form) });
            if (result.Error is { Code: "entry.ask_guests" })
            {
                _question = MoveQuestion.Card("move.undo_title", back, c.Here, [], [], guests: true, Form);
                return PageResult.Render();
            }
            if (result.Error is { Code: not "calendar.already_undone" } error)
            {
                var set = texts.For(c.Caller?.Language, c.Request.Headers.AcceptLanguage);
                return PageResult.Redirect(back, set.Has("err." + error.Code) ? "err." + error.Code : "move.refused");
            }
        }
        return ids.Count == 0 ? PageResult.Redirect(back, "move.refused") : PageResult.Redirect(back, "entry.undone");
    }
}
