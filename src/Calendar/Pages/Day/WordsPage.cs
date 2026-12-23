using System.Globalization;
using Base.Core;
using Base.Service;
using Base.Ui;
using Base.Web;
using Calendar.Ai;
using Calendar.Components;
using Calendar.Entries;
using Calendar.Services;

namespace Calendar.Pages;

/// <summary>
/// The Words sheet (the approved mock <c>live/calendar/words.html</c>): the person says what they plan in one sentence (the field of the sheet), the AI's suggestion is shown beside their own words, and NOTHING is made until the person presses
/// "Confirm" (docs/DECISIONS.md). The suggestion is a preview of <see cref="ParseWords"/> (it writes nothing but the count of AI calls); Confirm sends the proposed values to the normal service of the thing (<see cref="AddEntry"/> or
/// <see cref="MoveEntry"/>), so every normal rule applies to them as to anything the person types. A routine or a task proposed is shown and handed over by hand (tasks live in the todo app, docs/DECISIONS.md). Without the hub's AI
/// (<c>ai_off</c> and the other codes) the sheet says why in the text of the code, and the form for an entry by hand stays one tap away (PAGE-01: it works without script).
/// </summary>
// BUDGET (PERF-02): a get calls nothing; a post asks the settings and the AI once (the AI service reaches the hub through the base's client).
[Page("/words", "entries.write")]
public sealed class WordsPage(HubAi hubAi, ParseWords parse, ReadPlanSettings readSettings, AddEntry add, MoveEntry move, TextCatalog texts, TimeProvider clock) : Page
{
    private const string AskForm = "words-ask", ConfirmForm = "words-confirm";

    private TextSet _texts = TextSet.Empty;
    private TimeZoneInfo _zone = TimeZoneInfo.Utc;
    private DateOnly _day;
    private string _said = "";
    private ParsePreview? _preview;
    private Error? _error;

    public override async ValueTask Load(PageContext c)
    {
        _texts = texts.For(c.Caller?.Language, c.Request.Headers.AcceptLanguage);
        var settings = await c.Run(readSettings, new None());
        if (!settings.Ok) { c.Fail(settings.Error!); return; }
        _zone = Days.Zone(settings.Value.Zone);
        _day = Days.Parse(c.Query("day")) ?? Days.Today(clock, _zone);
        if (!await Available(c)) c.Redirect(ByHand(c.Query("text")));
    }

    private async Task<bool> Available(PageContext c) => c.Caller is { } me && await hubAi.AvailableAsync(me.UserId, c.Ct);

    /// <summary>Without the AI there is one way to make an entry: the form, with what was typed as the title (C1).</summary>
    internal string ByHand(string? typed) => FromView.Add("/entries/new?day=" + Days.Iso(_day) + (string.IsNullOrWhiteSpace(typed) ? "" : "&title=" + Uri.EscapeDataString(typed.Trim().Length > 200 ? typed.Trim()[..200] : typed.Trim())), CalendarViews.Url(CalView.Day, _day));

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        _texts = texts.For(c.Caller?.Language, c.Request.Headers.AcceptLanguage);
        var settings = await c.Run(readSettings, new None());
        if (!settings.Ok) return PageResult.Fail(settings.Error!);
        _zone = Days.Zone(settings.Value.Zone);
        _day = Days.Parse(form.Get("day")) ?? Days.Today(clock, _zone);
        if (!await Available(c)) return PageResult.Redirect(ByHand(form.Get("text")));
        if (form.Get(FormState.FormField) == ConfirmForm) return await Confirm(c, form);

        _said = form.Get("text").Trim();
        var result = await c.Run(parse, new ParseInput(_said, Days.Iso(_day), _texts.Language == "de" ? "de" : "en"));
        if (!result.Ok)
        {
            if (result.Error!.Fields is { Count: > 0 }) return PageResult.From(result.Error);      // no sentence, or too long: named at the field
            _error = result.Error;                                                                  // ai_off, ai_limit, ai_failed ...: the sheet says why, the manual form is one tap away
            return PageResult.Render();
        }
        _preview = result.Value;
        return PageResult.Render();
    }

    /// <summary>The person's yes: the proposed values go to the normal service. Only an entry or a move is confirmed here.</summary>
    private async ValueTask<PageResult> Confirm(PageContext c, FormData form)
    {
        var input = new EntryInput(form.Get("title"), form.Get("start"), form.Get("end"), null, null, null);
        DateTimeOffset start;
        if (form.Get("kind") == "move_entry")
        {
            var id = Guid.TryParse(form.Get("id"), out var g) ? g : Guid.Empty;
            var moved = await c.Run(move, new MoveEntryInput(id, input.Title, input.Start, input.End));
            if (!moved.Ok) return PageResult.From(moved.Error!);
            start = moved.Value.Start;
        }
        else
        {
            var added = await c.Run(add, AddEntryInput.From(input));
            if (!added.Ok) return PageResult.From(added.Error!);
            start = added.Value.Start;
        }
        return PageResult.Redirect(CalendarViews.Url(CalView.Day, DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(start, _zone).DateTime)), "ai.parse.done");
    }

    public override void Define(PageBody page)
    {
        var close = CalendarViews.Url(CalView.Day, _day);
        page.Title("ai.words.title");
        if (_preview is { } p) { Proposal(page, p, close); return; }

        var before = new List<IComponent>();
        if (_error is not null)
        {
            before.Add(new QuietLine(Ic.Bolt, new Say("ai.words.said", ("text", _said))));
            before.Add(new ProblemNotice(_error));
        }
        else before.Add(new Muted("ai.words.intro"));
        page.AddDialog(new DialogCard("ai.words.title", close,
            [.. before, new Form("/words", new FormControl("text", "ai.parse.label", Form, ControlKind.Multiline, 500, _said).Required().Placeholder("ai.parse.example"), new HiddenField("day", Days.Iso(_day))) { Id = AskForm }],
            [new LinkButton(FromView.Add("/entries/new?day=" + Days.Iso(_day), CalendarViews.Url(CalView.Day, _day)), "ai.words.by_hand", ButtonKind.Quiet) { IconName = Ic.Plus }],
            [new LinkButton(close, "common.cancel", ButtonKind.Quiet) { IconName = Ic.X }, new Button("ai.parse.go", ButtonKind.Primary) { FormId = AskForm, IconName = Ic.Bolt }]));
    }

    private void Proposal(PageBody page, ParsePreview p, string close)
    {
        var lines = new List<ValueLine>();
        IComponent[] foot = [new LinkButton(close, "common.cancel", ButtonKind.Quiet) { IconName = Ic.X }];
        var form = new List<IComponent>();
        var title = "";
        if (p.Kind == "question") lines.Add(new ValueLine(new T("ai.parse.question"), new Text(p.Question ?? "")));
        else if (p.Request is EntryInput e)
        {
            title = e.Title;
            var (s, t) = (DateTimeOffset.Parse(e.Start, CultureInfo.InvariantCulture), DateTimeOffset.Parse(e.End, CultureInfo.InvariantCulture));
            lines.Add(new ValueLine(new T("ai.parse.what"), new Text(e.Title)));
            if (p.Kind == "move_entry" && p.OldStart is { } os && p.OldEnd is { } oe) lines.Add(new ValueLine(new T("ai.parse.was"), new Text(Span(os, oe))));
            lines.Add(new ValueLine(new T("ai.parse.when"), new Text(Span(s, t))));
            lines.Add(new ValueLine(new T("ai.parse.length"), new Duration((int)(t - s).TotalMinutes)));
            form = [new HiddenField("kind", p.Kind), new HiddenField("id", p.Id?.ToString("D") ?? ""), new HiddenField("title", e.Title), new HiddenField("start", e.Start), new HiddenField("end", e.End), new HiddenField("day", Days.Iso(_day))];
            foot = [.. foot, new Button("ai.parse.confirm", ButtonKind.Primary) { FormId = ConfirmForm, IconName = Ic.Check }];
        }
        else if (p.Kind == "add_routine") foot = [.. foot, new LinkButton("/routines/new", "ai.words.routine_by_hand", ButtonKind.Primary) { IconName = Ic.Plus }];
        if (p.Kind == "add_task") { lines.Add(new ValueLine(new T("ai.parse.what"), new Text(TaskTitle(p)))); }
        if (p.Kind == "add_routine") lines.Add(new ValueLine(new T("ai.parse.what"), new Text("")));
        if (p.Reason.Length > 0) lines.Add(new ValueLine(new T("ai.parse.why"), new Text(p.Reason)));

        var body = new List<IComponent>
        {
            new QuietLine(Ic.Bolt, new Say("ai.words.said", ("text", _said))),
            new El(Tag.P, new Badge("ai.parse." + p.Kind, "") { IconName = Ic.Bolt }),
            new ValuesBox([.. lines]) { Title = new T("ai.parse.title") },
        };
        if (p.Kind == "add_task") body.Add(new Muted("ai.words.task_note"));
        else if (p.Kind == "add_routine") body.Add(new Muted("ai.words.routine_note"));
        else if (p.Kind != "question") body.Add(new Notice("info", new T("ai.parse.hint")));
        if (form.Count > 0) body.Add(new Form("/words", [.. form]) { Id = ConfirmForm });
        page.AddDialog(new DialogCard("ai.words.title", close, [.. body], [new LinkButton(FromView.Add("/entries/new?day=" + Days.Iso(_day), CalendarViews.Url(CalView.Day, _day)), "ai.words.by_hand", ButtonKind.Quiet) { IconName = Ic.Plus }], foot));
    }

    private string Span(DateTimeOffset from, DateTimeOffset to)
    {
        var (a, b) = (TimeZoneInfo.ConvertTime(from, _zone), TimeZoneInfo.ConvertTime(to, _zone));
        return DateWords.WeekdayShort(_texts, DateOnly.FromDateTime(a.DateTime)) + " · " + a.ToString("HH:mm", CultureInfo.InvariantCulture) + "–" + b.ToString("HH:mm", CultureInfo.InvariantCulture);
    }

    private static string TaskTitle(ParsePreview p) => p.Request?.GetType().GetProperty("Title")?.GetValue(p.Request) as string ?? "";
}
