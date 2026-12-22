using System.Globalization;
using Base.Core;
using Base.Service;
using Base.Ui;
using Calendar.Components;
using Calendar.Plans;
using Calendar.Services;

namespace Calendar.Pages;

/// <summary>Words about the planner's runs.</summary>
internal static class RunWords
{
    /// <summary>"The morning plan": who started a run; a starter this version does not know is written as it is.</summary>
    public static string ByName(TextSet set, string by) => set.Has("change.by." + by) ? DateWords.Plain(set, "change.by." + by) : by;

    public static string N(int n) => n.ToString(CultureInfo.InvariantCulture);
}

/// <summary>
/// The Changes page (the approved mock <c>v-aenderungen.html</c>): everything that changed in the calendar, newest first and by day, who made it and what changed, with "Take back" per change and per run of the planner. The chips filter
/// by who, and "deleted" shows the bin. Every button is a post, so it works without script. The person is the caller and the services name the owner in every statement (DATA-03).
/// </summary>
[Page("/changes", "plans.read", MaxBody = 4096)]
[Budget(Calls = 2, Trips = 5)]          // the plan settings (the zone), then what changed: its rows first, then what they hold (a fixed number of trips, not one per row)
public sealed class ChangesPage(ReadChanges read, UndoChange undo, UndoDelete bringBack, ReadPlanSettings readSettings, TimeProvider clock, TextCatalog texts) : Page
{
    // a page stays small: this many items, and of a run this many changes before "show all"
    private const int PageItems = 15, RunLines = 5;

    private TextSet _texts = TextSet.Empty;
    private TimeZoneInfo _zone = TimeZoneInfo.Utc;
    private ChangesView _view = new([], null, 0);
    private bool _canWrite, _canPlan, _deleted;
    private string _who = "all", _here = "/changes";
    private (string Name, string Value)[]? _ask;          // what was asked to be taken back, when the guests' question is open

    public override async ValueTask Load(PageContext c)
    {
        _texts = texts.For(c.Caller?.Language, c.Request.Headers.AcceptLanguage);
        _canWrite = c.Allows("entries.write");
        _canPlan = c.Allows("plans.write");
        _here = c.Here;
        _who = c.Query("who") is { } w && ChangesInput.Whos.Contains(w) ? w : "all";
        _deleted = c.QueryFlag("deleted") == true;
        var settings = await c.Run(readSettings, new None());
        if (!settings.Ok) { c.Fail(settings.Error!); return; }
        _zone = Days.Zone(settings.Value.Zone);
        var view = await c.Run(read, new ChangesInput(_who, _deleted, c.Query("cursor"), PageItems, c.QueryGuid("run")) { RunLines = RunLines });
        if (!view.Ok) { c.Fail(view.Error!); return; }
        _view = view.Value;
    }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        var next = RequestChecks.LocalOrNull(form.Get("next")) ?? "/changes";
        Error? error;
        var notify = EntryForm.Notify(form);
        (string, string)[] asked;
        if (form.Get("do") == "restore")
        {
            if (!Guid.TryParse(form.Get("entry"), out var entry)) return PageResult.Redirect(next);
            var done = await c.Run(bringBack, new UndoDeleteInput(entry, null) { Notify = notify });
            error = done.Error;
            asked = [("do", "restore"), ("entry", entry.ToString("D")), ("next", next)];
        }
        else
        {
            if (!long.TryParse(form.Get("id"), NumberStyles.None, CultureInfo.InvariantCulture, out var id)) return PageResult.Redirect(next);
            var done = await c.Run(undo, new UndoChangeInput(id, form.Get("planner") == "1") { Notify = notify });
            error = done.Error;
            asked = [("do", "undo"), ("id", id.ToString(CultureInfo.InvariantCulture)), ("step", form.Get("step") == "1" ? "1" : "0"), ("next", next)];
            // a step of a series is sent to Google first: nothing is said to be taken back before it arrived
            if (error is null && form.Get("step") == "1") return PageResult.Redirect(next, "change.hint.undoing");
        }
        // taking back an entry with guests asks as a change does: the question stands over the list, and its two answers send the same again
        if (error is { Code: "entry.ask_guests" }) { _ask = asked; await Load(c); return PageResult.Render(); }
        return error switch
        {
            null => PageResult.Redirect(next, "change.hint.undone"),
            { Code: "calendar.changed_since" } => PageResult.Redirect(next, "change.hint.changed"),
            { Code: "calendar.already_undone" } => PageResult.Redirect(next, "change.hint.already"),
            _ => PageResult.From(error),
        };
    }

    private string Say(string key, params (string Name, string Value)[] values) => DateWords.Say(_texts, key, values);
    private DateOnly Day(DateTimeOffset at) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, _zone).DateTime);

    public override void Define(PageBody page)
    {
        page.Title("change.title").Layout("narrow stack");
        if (_ask is { } asked)
            page.AddDialog(new DialogCard("entry.restore_title", "/changes",
                [new Notice("warn", new T("entry.guests_ask")), new Form("/changes", [.. asked.Select(a => (IComponent)new HiddenField(a.Name, a.Value))]) { Id = EntryForm.Id }], [],
                [new LinkButton("/changes", "common.cancel", ButtonKind.Quiet) { IconName = Ic.X }, .. EntryForm.GuestButtons(ButtonKind.Primary)]) { Over = true });
        page.Add(new Muted("change.intro"));
        Chip Who(string who, string key) => new(who == "all" ? "/changes" : "/changes?who=" + who, key, !_deleted && _who == who);
        page.Add(new Chips("change.filter", Who("all", "change.who.all"), Who("ai", "change.who.ai"), Who("planner", "change.who.planner"), Who("person", "change.who.person"),
            new Chip("/changes?deleted=1", "change.who.deleted", _deleted) { Count = _view.InBin > 0 ? _view.InBin : null }));

        if (_view.Items.Count == 0)
            page.Add(_deleted ? new EmptyState(Ic.Trash, "change.bin_empty_title", "change.bin_empty_text") : new EmptyState(Ic.List, "change.empty_title", "change.empty_text"));
        else
        {
            var today = Day(clock.GetUtcNow());
            DateOnly? day = null;
            var rows = new List<IComponent>();
            void Flush() { if (rows.Count > 0) page.Add(new Card(null, new RowList(rows.ToList()))); rows.Clear(); }
            foreach (var item in _view.Items)
            {
                var itemDay = Day(item.At);
                if (itemDay != day)
                {
                    Flush();
                    day = itemDay;
                    page.Add(new BlockTitle(new Text(itemDay == today ? Say("change.today") : itemDay == today.AddDays(-1) ? Say("change.yesterday") : DateWords.Long(_texts, itemDay))));
                }
                if (item.RunId is { } run)
                {
                    Flush();
                    rows.Add(RunHead(item, run));
                    rows.AddRange(item.Lines.Select(l => Line(item, l)));
                    if (item.Total > item.Lines.Count)
                        rows.Add(new ListRow(null, new Text(Say("change.show_all", ("n", RunWords.N(item.Total)))), null, [new Icon(Ic.Right, "chev")]) { Href = "/changes?run=" + run.ToString("D") });
                    Flush();
                }
                else rows.AddRange(item.Lines.Select(l => Line(item, l)));
            }
            Flush();
        }
        if (_view.Next is { } next) page.Add(new Pager("/changes?" + (_deleted ? "deleted=1&" : _who == "all" ? "" : "who=" + _who + "&") + "cursor=" + Uri.EscapeDataString(next)));
        // the base keeps every call of the AI's tools (also what only read or was refused) and the changes of routines: its page is one row from here
        page.Add(new Card(null, new RowList([new ListRow(new Lead(Ic.Activity), new T("change.ai_row"), new T("change.ai_sub"), [new Icon(Ic.Right, "chev")]) { Href = "/settings/ai-activity" }])));
    }

    private string By(ChangeItem item) => item.By switch
    {
        "person" => Say("change.by_you"),
        "ai" when item.RunId is null => item.Client is { Length: > 0 } client ? Say("change.by_ai_of", ("client", client)) : Say("change.by_ai"),
        _ => RunWords.ByName(_texts, item.By),
    };

    private ListRow RunHead(ChangeItem item, Guid run)
    {
        var standing = !item.Undone && item.Standing > 0;
        IComponent[] end = item.Undone ? [new Badge("change.undone", BadgeKind.Wait)]
            : standing && _canPlan ? [new PostButton("/plan/runs/" + run.ToString("D") + "/undo", "change.undo_run") { Kind = ButtonKind.Outline, Mini = true, IconName = Ic.Reply, Fields = [("next", _here)] }] : [];
        return new ListRow(new Lead(Ic.Spark), new Text(EntryForm.Clock(item.At, _zone) + " · " + By(item)), new Text(Say("change.n_changes", ("n", RunWords.N(item.Total)))), end);
    }

    private ListRow Line(ChangeItem item, ChangeLine line)
    {
        var title = line.Title is null ? Say("change.hidden_title") : line.Title;
        var parts = new List<string>();
        if (line.Birthday is { } born) return BirthdayLine(item, line, title, born);
        if (item.InBin) parts.Add(Say("change.deleted_at", ("when", When(item.At))));
        else if (item.RunId is null) { parts.Add(EntryForm.Clock(item.At, _zone)); parts.Add(By(item)); }
        if (line.OldStart is { } from && line.Start is { } to) parts.Add(Say("change.from_to", ("a", Moment(from, line.AllDay)), ("b", !line.AllDay && Day(from) == Day(to) ? EntryForm.Clock(to, _zone) : Moment(to, line.AllDay))));
        else if (line.Start is { } start && line.End is { } end) parts.Add(Span(start, end, line.AllDay));
        if (line.OldTitle is { } old) parts.Add(Say("change.was_called", ("title", old)));
        if (line.Scope is "all" or "following") parts.Add(Say("change.series_" + line.Scope));
        var fields = line.Changed.Where(f => f is not ("start" or "end" or "title")).Select(f => Say("change.field." + f.ToLowerInvariant())).ToList();
        if (fields.Count > 0) parts.Add(Say("change.also", ("what", string.Join(", ", fields))));
        if (line.Reason is { } reason) parts.Add(_texts.Has("change.reason." + reason) ? Say("change.reason." + reason) : reason);

        var end2 = RowEnd(item, line);
        var icon = item.InBin ? Ic.Trash : line.Action switch { "create" => Ic.Plus, "delete" or "remove" => Ic.Trash, "restore" => Ic.Refresh, _ => Ic.Edit };
        var head = item.InBin ? title : Say("change.t." + (line.Action == "change" && line.OldStart is not null ? "move" : line.Action), ("title", title));
        return new ListRow(new Lead(icon), new Text(head), new Text(string.Join(" · ", parts)), end2);
    }

    /// <summary>The button of a row: take back, bring back, or the badge of one taken back.</summary>
    private IComponent[] RowEnd(ChangeItem item, ChangeLine line)
    {
        if (line.Undone) return [new Badge("change.undone", BadgeKind.Wait)];
        if (line.Undoing) return [new Badge("change.undoing", BadgeKind.Wait)];
        if (!_canWrite || line.Final) return [];          // the taking back of a series step is not taken back itself
        return [item.InBin
            ? new PostButton("/changes", "change.bring_back") { Kind = ButtonKind.Outline, Mini = true, IconOnly = true, IconName = Ic.Reply, Fields = [("do", "restore"), ("entry", line.EntryId.ToString("D")), ("next", _here)] }
            : new PostButton("/changes", "change.undo") { Kind = ButtonKind.Outline, Mini = true, IconOnly = true,          // a symbol: on a phone the words took a line of their own under every row
                IconName = Ic.Reply, Fields = [("do", "undo"), ("id", line.Id.ToString(CultureInfo.InvariantCulture)), ("planner", line.Planner ? "1" : "0"), ("step", line.Step ? "1" : "0"), ("next", _here)] }];
    }

    private ListRow BirthdayLine(ChangeItem item, ChangeLine line, string name, string born)
    {
        var parts = new List<string> { EntryForm.Clock(item.At, _zone), By(item) };
        parts.Add(line.OldBirthday is { } was ? Say("change.from_to", ("a", Born(was)), ("b", Born(born))) : Born(born));
        if (line.OldTitle is { } old) parts.Add(Say("change.was_called", ("title", old)));
        return new ListRow(new Lead(line.Action switch { "create" => Ic.Plus, "delete" => Ic.Trash, "restore" => Ic.Refresh, _ => Ic.Edit }),
            new Text(Say("change.birthday." + line.Action, ("title", name))), new Text(string.Join(" · ", parts)), RowEnd(item, line));
    }

    /// <summary>"Dec 7" or "Dec 7 1990" of "--12-07" / "1990-12-07".</summary>
    private string Born(string date)
    {
        var month = int.Parse(date[^5..^3], CultureInfo.InvariantCulture);
        var day = DateWords.Short(_texts, new DateOnly(2000, month, int.Parse(date[^2..], CultureInfo.InvariantCulture)));
        return date.StartsWith('-') ? day : day + " " + date[..4];
    }

    private string When(DateTimeOffset at) => DateWords.WeekdayShort(_texts, Day(at)) + " " + EntryForm.Clock(at, _zone);
    private string Moment(DateTimeOffset at, bool allDay) => allDay ? DateWords.WeekdayShort(_texts, Day(at)) : When(at);

    private string Span(DateTimeOffset from, DateTimeOffset to, bool allDay) =>
        allDay ? DateWords.WeekdayShort(_texts, Day(from)) : When(from) + "–" + EntryForm.Clock(to, _zone);
}

/// <summary>The page of one run is part of the Changes page now: its old address leads there.</summary>
[Page("/plan/runs/{id:guid}", "plans.read")]
public sealed class RunPage : Page
{
    public override ValueTask Load(PageContext c) { c.Redirect(c.RouteGuid("id") is { } id ? "/changes?run=" + id.ToString("D") : "/changes"); return ValueTask.CompletedTask; }

    public override void Define(PageBody page) { }
}
