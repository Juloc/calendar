using System.Globalization;
using System.Text.Json;
using Base.Core;
using Base.Service;
using Base.Ui;
using Calendar.Components;
using Calendar.Plans;
using Calendar.Services;

namespace Calendar.Pages;

/// <summary>What a run says about itself: how many blocks it made, moved and removed (the <c>summary</c> the planner wrote), and who started it in words.</summary>
internal static class RunWords
{
    public static (int Made, int Moved, int Removed) Counts(RunRow run) => (Count(run, "created"), Count(run, "moved"), Count(run, "removed"));

    private static int Count(RunRow run, string name) =>
        run.Summary.ValueKind == JsonValueKind.Object && run.Summary.TryGetProperty(name, out var n) && n.ValueKind == JsonValueKind.Number && n.TryGetInt32(out var v) ? v : 0;

    /// <summary>"The morning plan": who started the run; a starter this version does not know is written as it is.</summary>
    public static string By(TextSet set, RunRow run) => set.Has("change.by." + run.By) ? DateWords.Plain(set, "change.by." + run.By) : run.By;

    public static string Counted(TextSet set, RunRow run)
    {
        var (c, m, r) = Counts(run);
        var counted = DateWords.Say(set, "change.counts", ("c", N(c)), ("m", N(m)), ("r", N(r)));
        return Count(run, "renamed") is > 0 and var n ? counted + DateWords.Say(set, "change.counts_renamed", ("n", N(n))) : counted;          // a run that only renamed blocks says so
    }

    public static string N(int n) => n.ToString(CultureInfo.InvariantCulture);
}

/// <summary>
/// The Changes page (the approved mock <c>live/calendar/changes.html</c>): the last thirty runs of the planner, newest first, who started each and what it made, moved and removed; a run that was taken back says so. The newest run that is still
/// standing has its undo as the first row (one tap). A row opens the run (<see cref="RunPage"/>). The person is the caller and the service names the owner in every statement (DATA-03).
/// </summary>
[Page("/changes", "plans.read")]
public sealed class ChangesPage(ReadPlanRuns read, TextCatalog texts) : Page
{
    private TextSet _texts = TextSet.Empty;
    private IReadOnlyList<RunRow> _runs = [];
    private bool _canWrite;

    public override async ValueTask Load(PageContext c)
    {
        _texts = texts.For(c.Caller?.Language, c.Request.Headers.AcceptLanguage);
        _canWrite = c.Allows("plans.write");
        var runs = await c.Run(read, new None());
        if (!runs.Ok) { c.Fail(runs.Error!); return; }
        _runs = runs.Value;
    }

    public override void Define(PageBody page)
    {
        page.Title("change.title").Layout("narrow stack");
        page.Add(new Muted("change.intro"));
        // what the AI changed is kept by the base (TOOL-06): its page shows every change with before and after, undo and restore; this is the way to it from here
        page.Add(new Card("change.ai", new RowList([new ListRow(null, new T("change.ai_row"), new T("change.ai_sub"), [new Icon(Ic.Right, "chev")]) { Href = "/settings/ai-activity" }])));
        if (_runs.Count == 0) { page.Add(new EmptyState(Ic.List, "change.empty_title", "change.empty_text")); return; }

        var rows = new List<IComponent>(_runs.Count + 1);
        // the undo of the newest run that is still standing and made something: the first row of the list (F27), one tap (a post, the same as the toast of the Day)
        if (_canWrite)
            foreach (var run in _runs)
            {
                if (run.UndoneAt is not null) continue;
                var (made, moved, removed) = RunWords.Counts(run);
                if (made + moved + removed > 0)
                    rows.Add(new ListRow(new Lead(Ic.Refresh), new Text(DateWords.Say(_texts, "change.last", ("by", RunWords.By(_texts, run)), ("c", RunWords.N(made)), ("m", RunWords.N(moved)))), null,
                        [new PostButton("/plan/runs/" + run.Id.ToString("D") + "/undo", "change.undo") { Kind = ButtonKind.Outline, Mini = true, Fields = [("next", "/changes")] }]));
                break;
            }

        foreach (var run in _runs)
            rows.Add(new ListRow(null, new El(Tag.Span, new Text(RunWords.By(_texts, run)), new Text(" · "), new Ago(run.CreatedAt)), new Text(RunWords.Counted(_texts, run)),
                run.UndoneAt is not null ? [new Badge("change.undone", "accent"), new Icon(Ic.Right, "chev")] : [new Icon(Ic.Right, "chev")]) { Href = "/plan/runs/" + run.Id.ToString("D") });
        page.Add(new Card("change.runs", new RowList(rows)));
    }
}

/// <summary>
/// One run opened (the approved mock <c>live/calendar/run.html</c>): who started it, when, what it came to, and every change with its reason; "Take back" takes the whole run back (it is shown while the run stands). A run of another person,
/// or one that does not exist, is not found.
/// </summary>
[Page("/plan/runs/{id:guid}", "plans.read")]
public sealed class RunPage(ReadPlanRun read, ReadPlanSettings readSettings, TextCatalog texts) : Page
{
    private TextSet _texts = TextSet.Empty;
    private TimeZoneInfo _zone = TimeZoneInfo.Utc;
    private PlanRunView _view = default!;
    private bool _canWrite;
    private string _here = "/changes";

    public override async ValueTask Load(PageContext c)
    {
        _texts = texts.For(c.Caller?.Language, c.Request.Headers.AcceptLanguage);
        _canWrite = c.Allows("plans.write");
        _here = c.Here;
        var settings = await c.Run(readSettings, new None());
        if (!settings.Ok) { c.Fail(settings.Error!); return; }
        _zone = Days.Zone(settings.Value.Zone);
        var run = await c.Run(read, c.RouteGuid("id") ?? Guid.Empty);
        if (!run.Ok) { c.Fail(run.Error!); return; }
        _view = run.Value;
    }

    public override void Define(PageBody page)
    {
        var run = _view.Run;
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(run.CreatedAt, _zone).DateTime);
        page.TitleOf(RunWords.By(_texts, run) + " · " + DateWords.Short(_texts, day) + " " + RunWords.N(day.Year)).Back("/changes").Layout("narrow stack");
        if (_canWrite && run.UndoneAt is null)
            page.Action(new PostButton("/plan/runs/" + run.Id.ToString("D") + "/undo", "change.undo") { Kind = ButtonKind.Danger, Mini = false, IconName = Ic.Refresh, Fields = [("next", _here)] });

        page.Add(new ValuesBox(
            new ValueLine(new T("run.by"), new Text(RunWords.By(_texts, run))),
            new ValueLine(new T("run.when"), new Moment(run.CreatedAt)),
            new ValueLine(new T("run.result"), new Text(RunWords.Counted(_texts, run)))) { Title = new T("run.box") });
        if (run.UndoneAt is not null) page.Add(new Muted("change.was_undone"));

        var rows = new List<IComponent>(_view.Changes.Count);
        foreach (var change in _view.Changes)
        {
            var shown = change.After ?? change.Before;
            var title = shown is { } s && s.ValueKind == JsonValueKind.Object && s.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString()! : "";
            var span = change.Action == "move" ? Span(change.Before) + " → " + Span(change.After) : Span(shown);
            var reason = _texts.Has("change.reason." + change.Reason) ? DateWords.Plain(_texts, "change.reason." + change.Reason) : change.Reason;
            var key = "change.action." + change.Action;
            var tone = change.Action switch { "create" => "ok", "remove" => "danger", _ => "accent" };
            rows.Add(new ListRow(null, new Text(title), new Text(DateWords.Plain(_texts, key) + ": " + span),
                change.Undone ? [new Badge("change.undone", "no")] : [new Badge(key, tone)]) { Extra = [new RowNote(new Text(reason))] });
        }
        page.Add(new Card("run.blocks", new RowList(rows)));
    }

    /// <summary>"07.12. 12:25–13:10" (the date short, the times in the person's zone) of a block as the run kept it.</summary>
    private string Span(JsonElement? block)
    {
        if (block is not { ValueKind: JsonValueKind.Object } b || !b.TryGetProperty("start", out var s) || !b.TryGetProperty("end", out var e) || !s.TryGetDateTimeOffset(out var from) || !e.TryGetDateTimeOffset(out var to)) return "";
        var local = TimeZoneInfo.ConvertTime(from, _zone);
        return DateWords.Short(_texts, DateOnly.FromDateTime(local.DateTime)) + " " + EntryForm.Clock(from, _zone) + "–" + EntryForm.Clock(to, _zone);
    }
}
