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

/// <summary>One card of the Changes page: its day, its rows, and whether it is a run of the planner (which is never cut).</summary>
public sealed record ChangeCard(DateOnly Day, List<IComponent> Rows, bool Run);

/// <summary>Where the cards of the Changes page part into two columns, so that both are about equally high and the order by time reads down the first and on in the second.</summary>
public static class ChangeColumns
{
    /// <summary>
    /// How many cards stand in the first column. Between two days, as even as that allows, so a phone (one column) reads exactly as before. Only when everything is of one day, between any two cards (the day's title then stands over both
    /// columns); one card of single changes (at least four rows) is cut in two first, a run is never cut.
    /// </summary>
    public static int Split(List<ChangeCard> cards)
    {
        if (cards is [{ Run: false, Rows.Count: >= 4 } only])
        {
            var half = (only.Rows.Count + 1) / 2;
            cards[0] = only with { Rows = only.Rows.GetRange(0, half) };
            cards.Add(only with { Rows = only.Rows.GetRange(half, only.Rows.Count - half) });
        }
        var total = cards.Sum(c => c.Rows.Count);
        int best = cards.Count, bestHigh = int.MaxValue, day = 0, dayHigh = int.MaxValue;
        for (int i = 1, left = 0; i < cards.Count; i++)
        {
            left += cards[i - 1].Rows.Count;
            var high = Math.Max(left, total - left);
            if (high < bestHigh) (best, bestHigh) = (i, high);
            if (cards[i].Day != cards[i - 1].Day && high < dayHigh) (day, dayHigh) = (i, high);
        }
        return day > 0 ? day : best;
    }
}

/// <summary>
/// The Changes page (the approved mock <c>v-aenderungen.html</c>): everything that changed in the calendar, newest first and by day, who made it and what changed, with "Take back" per change and per run of the planner. The chips filter
/// by who, and "deleted" shows the bin. On a wide screen the cards stand in two columns (by time: a split by runs and single changes would change the order on a phone, and a filter that
/// leaves one kind would leave one column empty). Every button is a post, so it works without script. The person is the caller and the services name the owner in every statement (DATA-03).
/// </summary>
[Page("/changes", "plans.read", MaxBody = 4096)]
[Budget(Calls = 4, Trips = 9)]          // the plan settings (the zone), whether Google is in step, what was lost there, then what changed: its rows first, then what they hold (a fixed number of trips, not one per row)
public sealed class ChangesPage(ReadChanges read, ReadNotices readNotices, ReadSyncHealth readSync, UndoChange undo, ImportRunner runner, IClientReader clients, UndoDelete bringBack, ReadPlanSettings readSettings, TimeProvider clock, TextCatalog texts) : Page
{
    // a page stays small: this many items, and of a run this many changes before "show all"
    private const int PageItems = 15, RunLines = 5, MaxLost = 5;          // read ones make room for the next
    private const string ListId = "changes-list";

    private TextSet _texts = TextSet.Empty;
    private TimeZoneInfo _zone = TimeZoneInfo.Utc;
    private ChangesView _view = new([], null, 0);
    private bool _canWrite, _canPlan, _deleted;
    private (HashSet<Guid> Importing, HashSet<Guid> Undoing) _busy = ([], []);
    private string _who = "all", _here = "/changes";
    private DateOnly? _before;          // the day the piece before ended with: its name is not said again
    private string? _cursor;
    private DateOnly _today;
    private SyncHealth _sync = SyncHealth.Fine;
    private IReadOnlyList<Calendar.Entries.NoticeRow> _lost = [];
    private (string Name, string Value)[]? _ask;          // what was asked to be taken back, when the guests' question is open

    public override async ValueTask Load(PageContext c)
    {
        _texts = texts.For(c.Caller?.Language, c.Request.Headers.AcceptLanguage);
        _canWrite = c.Allows("entries.write");
        _canPlan = c.Allows("plans.write");
        _busy = runner.Busy(c.Caller!.UserId);
        _who = c.Query("who") is { } w && ChangesInput.Whos.Contains(w) ? w : "all";
        _deleted = c.QueryFlag("deleted") == true;
        // where a button leads back to: the list's own address, not the piece that was loaded later
        _here = _deleted ? "/changes?deleted=1" : _who == "all" ? "/changes" : "/changes?who=" + _who;
        _before = Days.Parse(c.Query("day"));
        _cursor = c.Query("cursor");
        var settings = await c.Run(readSettings, new None());
        if (!settings.Ok) { c.Fail(settings.Error!); return; }
        _zone = Days.Zone(settings.Value.Zone);
        var view = await c.Run(read, new ChangesInput(_who, _deleted, c.Query("cursor"), PageItems, c.QueryGuid("run")) { RunLines = RunLines });
        if (!view.Ok) { c.Fail(view.Error!); return; }
        _view = view.Value;
        // what did not arrive at Google stands on top of the whole list; a help: the list shows without it
        if (_cursor is not null || _deleted || _who != "all") return;
        _today = Days.Today(clock, _zone);
        if ((await c.Run(readSync, new None())) is { Ok: true } sync) _sync = sync.Value;
        if ((await c.Run(readNotices, new None())) is { Ok: true } notices) _lost = [.. notices.Value.Where(n => _texts.Has("notice." + n.Kind)).Take(MaxLost)];
    }

    /// <summary>The changes that were lost or replaced at Google, one line each, until the person says they have read it.</summary>
    private Card Lost() => new("change.lost", new RowList([.. _lost.Select(n =>
    {
        var title = n.Lost.ValueKind == System.Text.Json.JsonValueKind.Object && n.Lost.TryGetProperty("title", out var t) && t.ValueKind == System.Text.Json.JsonValueKind.String ? t.GetString()! : "";
        return (IComponent)new ListRow(new Lead(Ic.Alert, "d"), new Say("notice." + n.Kind, ("title", title)), n.Account is { } account ? new Say("notice.account", ("account", account)) : null,
            _canWrite ? [new PostButton("/notices/" + n.Id.ToString("D") + "/seen", "notice.ok") { Mini = true, Fields = [("next", "/changes")] }] : []);
    })]));

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        var next = RequestChecks.LocalOrNull(form.Get("next")) ?? "/changes";
        Error? error;
        var notify = EntryForm.Notify(form);
        (string, string)[] asked;
        if (form.Get("do") == "undoimport")
        {
            if (!Guid.TryParse(form.Get("import"), out var run)) return PageResult.Redirect(next);
            if (!_canWrite && !c.Allows("entries.write")) return PageResult.Fail(Error.Forbidden());
            var set = texts.For(c.Caller!.Language, c.Request.Headers.AcceptLanguage);
            if (await runner.StartUndoAsync(c.Caller, clients.Read(c.Request.HttpContext), run, DateWords.Plain(set, "files.job_undo")) is not { } work) return PageResult.Redirect(next, "files.busy_import_undo");
            // it runs to its end whether this page waits or not; a short one is answered with what it did
            await Task.WhenAny(work.Task, Task.Delay(TimeSpan.FromSeconds(3), c.Ct));
            if (work.Running) return PageResult.Redirect(next);
            return PageResult.Redirect(next, work.Why is not null ? "err.failed" : work.Kept > 0 ? "files.undone_partly" : "change.hint.undone");
        }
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
        page.Title("change.title").Layout("stack");
        if (_ask is { } asked)
            page.AddDialog(new ChangeQuestion("entry.restore_title", "/changes", _here, asked) { Guests = true, Back = _here, Over = true });
        Chip Who(string who, string key) => new(who == "all" ? "/changes" : "/changes?who=" + who, key, !_deleted && _who == who);
        page.Add(new Chips("change.filter", Who("all", "change.who.all"), Who("ai", "change.who.ai"), Who("planner", "change.who.planner"), Who("person", "change.who.person"),
            new Chip("/changes?deleted=1", "change.who.deleted", _deleted) { Count = _view.InBin > 0 ? _view.InBin : null }));

        if (_sync.Any) page.Add(SyncWords.Notice(_texts, _sync, _today, _zone, "/changes", _canPlan));
        if (_lost.Count > 0) page.Add(Lost());

        // the base keeps every call of the AI's tools (also what only read or was refused) and the changes of routines: its page is one row from here, at the foot of the last column of the last piece
        var ai = _view.Next is null ? new Card(null, new RowList([new ListRow(new Lead(Ic.Activity), new T("change.ai_row"), new T("change.ai_sub"), [new Icon(Ic.Right, "chev")]) { Href = "/settings/ai-activity" }])) : null;
        if (_view.Items.Count == 0 && _cursor is null)
        {
            page.Add(_deleted ? new EmptyState(Ic.Trash, "change.bin_empty_title", "change.bin_empty_text") : new EmptyState(Ic.List, "change.empty_title", "change.empty_text"));
            page.Add(ai!);
            return;
        }
        var cards = Cards();
        var split = ChangeColumns.Split(cards);
        // both columns begin with the same day: its name stands once above them
        DateOnly? shared = split > 0 && split < cards.Count && cards[0].Day == cards[split].Day ? cards[0].Day : null;
        var piece = new List<IComponent>(3);
        if (shared is { } common && common != _before) piece.Add(new BlockTitle(new Text(DayName(common))));
        var shown = shared ?? _before;
        List<IComponent> Column(IEnumerable<ChangeCard> column)
        {
            var parts = new List<IComponent>();
            foreach (var card in column)
            {
                if (card.Day != shown) parts.Add(new BlockTitle(new Text(DayName(card.Day))));
                shown = card.Day;
                parts.Add(new Card(null, new RowList(card.Rows)));
            }
            return parts;
        }
        var first = Column(cards.Take(split));
        // the second column starts with its own day, also when the day began in the first one
        if (split > 0) shown = shared;
        var second = Column(cards.Skip(split));
        if (ai is not null) (second.Count > 0 ? second : first).Add(ai);
        // from 1200 px two columns (base's grid of a page, here inside it), below one
        var left = new El(Tag.Div, [.. first]).Class("stack");
        piece.Add(second.Count > 0 ? new El(Tag.Div, left, new El(Tag.Div, [.. second]).Class("stack")).Class("page").Class("columns") : left);
        // endless (base's Pager): the pieces of the next pages are added to the list; each has an id of its own, or the pager would take it for one it holds
        page.Add(new El(Tag.Div, new El(Tag.Div, [.. piece]).Class("stack").Set(Attr.Id, "changes-" + (_cursor is null ? "0" : string.Concat(_cursor.Where(char.IsAsciiLetterOrDigit))))).Class("stack").Set(Attr.Id, ListId));
        if (_view.Next is { } next)
            page.Add(new Pager("/changes?" + (_deleted ? "deleted=1&" : _who == "all" ? "" : "who=" + _who + "&") + "cursor=" + Uri.EscapeDataString(next) + (cards.Count > 0 ? "&day=" + Days.Iso(cards[^1].Day) : "")) { Into = ListId });
    }

    private string DayName(DateOnly day)
    {
        var today = Day(clock.GetUtcNow());
        return day == today ? Say("change.today") : day == today.AddDays(-1) ? Say("change.yesterday") : DateWords.Long(_texts, day);
    }

    /// <summary>The cards in the order of the page: a run of the planner is a card of its own, the single changes between two runs of one day share one.</summary>
    private List<ChangeCard> Cards()
    {
        var cards = new List<ChangeCard>();
        ChangeCard? open = null;
        foreach (var item in _view.Items)
        {
            var day = Day(item.At);
            if (item.Import is { } read)
            {
                cards.Add(new ChangeCard(day, [ImportRow(item, read)], true));          // a card of its own, so that no single change reads as part of it
                open = null;
                continue;
            }
            if (item.RunId is { } run)
            {
                var rows = new List<IComponent> { RunHead(item, run) };
                rows.AddRange(item.Lines.Select(l => Line(item, l)));
                if (item.Total > item.Lines.Count)
                    rows.Add(new ListRow(null, new Text(Say("change.show_all", ("n", RunWords.N(item.Total)))), null, [new Icon(Ic.Right, "chev")]) { Href = "/changes?run=" + run.ToString("D") });
                cards.Add(new ChangeCard(day, rows, true));
                open = null;
                continue;
            }
            if (open is null || open.Day != day) cards.Add(open = new ChangeCard(day, [], false));
            open.Rows.AddRange(item.Lines.Select(l => Line(item, l)));
        }
        return cards;
    }

    /// <summary>A calendar file read in: one row for the whole of it, taken back as one.</summary>
    private ListRow ImportRow(ChangeItem item, ImportLine read)
    {
        var parts = new List<string> { EntryForm.Clock(item.At, _zone), By(item) };
        if (read.Created > 0 && read.Updated > 0) parts.Add(Say("change.import_updated", ("n", RunWords.N(read.Updated))));
        if (read.Kept > 0) parts.Add(Say("change.import_kept", ("n", RunWords.N(read.Kept))));
        var importing = _busy.Importing.Contains(read.Id);
        var undoing = _busy.Undoing.Contains(read.Id);
        var counted = (("done", RunWords.N(read.Processed)), ("total", RunWords.N(read.Total)));
        // said first: what the line's numbers are not the whole of
        if (!read.Undone && undoing) parts.Insert(0, Say("change.import_undoing"));
        else if (!read.Undone && read.UndoStarted) parts.Insert(0, Say("change.import_undone_partly"));
        else if (!read.Undone && importing) parts.Insert(0, Say("change.import_running", counted.Item1, counted.Item2));
        else if (!read.Undone && !read.Done) parts.Insert(0, Say("change.import_incomplete", counted.Item1, counted.Item2));
        var head = read.Created > 0 ? Say(DateWords.Form("change.import", read.Created), ("n", RunWords.N(read.Created)), ("calendar", read.Calendar)) : Say(DateWords.Form("change.import_only_updated", read.Updated), ("n", RunWords.N(read.Updated)), ("calendar", read.Calendar));
        IComponent[] end = read.Undone ? [new Badge("change.undone", BadgeKind.Wait)]
            : undoing ? [new Badge("change.undoing", BadgeKind.Wait)]
            : _canWrite ? [new PostButton("/changes", read.UndoStarted ? "change.undo_import_on" : "change.undo_import") { Kind = ButtonKind.Outline, Mini = true, IconName = Ic.Reply, Fields = [("do", "undoimport"), ("import", read.Id.ToString("D")), ("next", _here)] }] : [];
        return Row(new Lead(Ic.Download), head, string.Join(" · ", parts), end, importing ? "/settings/calendar-import" : null);
    }

    /// <summary>A row of the list. Its state ("taken back") stands under the words, not at the end: beside them it squeezed them on a phone.</summary>
    private static ListRow Row(Lead lead, string head, string sub, IComponent[] end, string? href = null) =>
        end is [Badge state]
            ? new ListRow(lead, new Text(head), new Text(sub)) { Href = href, Extra = [new El(Tag.Div, state)] }
            : new ListRow(lead, new Text(head), new Text(sub), end) { Href = href };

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
        return Row(new Lead(Ic.Spark), EntryForm.Clock(item.At, _zone) + " · " + By(item), Say("change.n_changes", ("n", RunWords.N(item.Total))), end);
    }

    private ListRow Line(ChangeItem item, ChangeLine line)
    {
        var title = line.Title is null ? Say("change.hidden_title") : line.Title;
        var parts = new List<string>();
        if (line.Birthday is { } born) return BirthdayLine(item, line, title, born);
        if (item.InBin) parts.Add(Say("change.deleted_at", ("when", When(item.At))));
        else if (item.RunId is null) { parts.Add(EntryForm.Clock(item.At, _zone)); parts.Add(By(item)); }
        // what really changed: the whole time moved, only the start or only the end
        var startMoved = line.OldStart is { } wasAt && line.Start is { } isAt && wasAt != isAt;
        if (line.OldStart is { } from && line.Start is { } to)
        {
            if (TimeChange(from, line.OldEnd, to, line.End, line.AllDay) is { } said) parts.Add(said);
        }
        else if (line.Start is { } start && line.End is { } end) parts.Add(Span(start, end, line.AllDay));
        if (line.OldTitle is { } old) parts.Add(Say("change.was_called", ("title", old)));
        if (line.Scope is "all" or "following") parts.Add(Say("change.series_" + line.Scope));
        var fields = line.Changed.Where(f => f is not ("start" or "end" or "title")).Select(f => Say("change.field." + f.ToLowerInvariant())).ToList();
        if (fields.Count > 0) parts.Add(Say("change.also", ("what", string.Join(", ", fields))));
        if (line.Reason is { } reason) parts.Add(_texts.Has("change.reason." + reason) ? Say("change.reason." + reason) : reason);
        if (line.Account is { } account) parts.Add(account);          // only with several accounts

        var end2 = RowEnd(item, line);
        var icon = item.InBin ? Ic.Trash : line.Action switch { "create" => Ic.Plus, "delete" or "remove" => Ic.Trash, "restore" => Ic.Refresh, _ => Ic.Edit };
        var head = item.InBin ? title : Say("change.t." + (line.OldStart is not null && line.Action is "change" or "move" ? startMoved ? "move" : "change" : line.Action), ("title", title));
        return Row(new Lead(icon), head, string.Join(" · ", parts), end2);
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

    /// <summary>The words for what changed of the time: "from a to b" when the whole moved, else the end or the start alone, else both spans; null when neither changed.</summary>
    private string? TimeChange(DateTimeOffset from, DateTimeOffset? oldEnd, DateTimeOffset to, DateTimeOffset? end, bool allDay)
    {
        string Two(string key, DateTimeOffset a, DateTimeOffset b) => Say(key, ("a", Moment(a, allDay)), ("b", !allDay && Day(a) == Day(b) ? EntryForm.Clock(b, _zone) : Moment(b, allDay)));
        var startSame = from == to;
        if (oldEnd is not { } was || end is not { } now || now - to == was - from) return startSame ? null : Two("change.from_to", from, to);
        // a whole day ends at the next midnight: its last day is the one said
        if (allDay) (was, now) = (was.AddDays(-1), now.AddDays(-1));
        if (startSame) return Two("change.end_from_to", was, now);
        if (end == oldEnd) return Two("change.start_from_to", from, to);
        return Say("change.from_to", ("a", Span(from, oldEnd.Value, allDay)), ("b", Span(to, end.Value, allDay)));
    }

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
