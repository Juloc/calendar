using Base.Ui;

namespace Calendar.Components;

// STOPGAPS for gaps of the kit that the Day and Week pages meet. Each is marked, small, and goes when the base has the part (C-14, CODE-07; the base chief chat is told in the report of this work).

/// <summary>One all-day thing for <see cref="AllDayChips"/>: the words (with the day in front on the week), its colour and, for an entry the person may open, where it leads.</summary>
public readonly record struct AllDayItem(string Text, int Cat, string? Href = null, bool Todo = false, string? OpenTitle = null);

/// <summary>
/// STOPGAP until base fixes: <c>DayRail</c> and <c>WeekGrid</c> have no all-day row, so the all-day things of the shown days (fixed dates, birthdays, a day-long date) stand above the grid as chips with a dot in their colour, as the approved
/// mocks of Day and Week draw them.
/// </summary>
public sealed class AllDayChips(IReadOnlyList<AllDayItem> items) : IComponent
{
    public void Write(ref Html h)
    {
        if (items.Count == 0) return;
        h.Open(Tag.Div); h.Class("chips"u8);
        foreach (var item in items)
        {
            var link = item.Href is not null;
            h.Open(link ? Tag.A : Tag.Span); h.Class("chip"u8); if (item.Todo) h.Class("todo"u8); if (link) h.Set(Attr.Href, item.Href!);
            if (item.Todo && link) h.AttrT(Attr.AriaLabel, "todo.open_title", ("title", item.OpenTitle ?? item.Text));
            if (!item.Todo) new TintDot(item.Cat).Write(ref h);
            if (item.Todo) { h.Open(Tag.Span); h.Class("chip-t"u8); h.Text(item.Text); h.Close(Tag.Span); } else h.Text(item.Text);      // R3-1: the title is cut, the icon stays on its line
            if (item.Todo && link) Icon.Write(ref h, Ic.External);          // it leaves the calendar (C7)
            h.Close(link ? Tag.A : Tag.Span);
        }
        h.Close(Tag.Div);
    }
}

/// <summary>
/// STOPGAP until base fixes: <c>Card</c> has no <c>id</c>, so a link inside the page (<c>#new-link</c>) cannot lead to a card. This is the card of the base (<c>section.card.pad.stack</c> with its <c>h2.ct</c>) with an id on it.
/// </summary>
public sealed class AnchoredCard(string id, string titleKey, params IComponent[] children) : IComponent
{
    public void Write(ref Html h)
    {
        h.Open(Tag.Section); h.Set(Attr.Id, id); h.Class("card"u8); h.Class("pad"u8); h.Class("stack"u8);
        h.Open(Tag.H2); h.Class("ct"u8); h.T(titleKey); h.Close(Tag.H2);
        foreach (var c in children) c.Write(ref h);
        h.Close(Tag.Section);
    }
}

/// <summary>
/// STOPGAP until base fixes: <c>LinkButton</c> has no small size (<c>PostButton</c> has <c>Mini</c>), so a row with a small icon button that posts (read again) and one that only leads on (remove, after its question) has two sizes and wraps on a
/// phone. This is the small, quiet, icon-only link button of the kit's classes (<c>btn ghost icon-only sm</c>); <paramref name="danger"/> tints it red.
/// </summary>
public sealed class MiniIconLink(string href, string labelKey, string icon, bool danger = false) : IComponent
{
    public void Write(ref Html h)
    {
        h.Open(Tag.A); h.Class("btn"u8); h.Class("ghost"u8); if (danger) h.Class("dgo"u8); h.Class("icon-only"u8); h.Class("sm"u8); h.Set(Attr.Href, href);
        h.AttrT(Attr.AriaLabel, labelKey); h.AttrT(Attr.Title, labelKey);
        Icon.Write(ref h, icon);
        h.Close(Tag.A);
    }
}

/// <summary>
/// STOPGAP until base fixes: the choice "show the family" needs one control, not a switch with a button beside it (a switch in a get form needs its button without script). This is one link that looks like the kit's chip and toggles the
/// choice in the address; it works without script and says its state to a screen reader (<c>aria-pressed</c>).
/// </summary>
public sealed class FamilyToggle(string href, bool on) : IComponent
{
    public void Write(ref Html h)
    {
        h.Open(Tag.A); h.Class("chip"u8); h.Class("app-family"u8); if (on) h.Class("on"u8); h.Set(Attr.Href, href); h.Set(Attr.AriaPressed, on ? "true" : "false");
        Icon.Write(ref h, Ic.User);
        h.Open(Tag.Span); h.T("week.family"); h.Close(Tag.Span);
        h.Close(Tag.A);
    }
}

/// <summary>The class of a colour of a calendar (0 to 9), as the kit names it (<c>cat-N</c>; the kit's own helper is internal).</summary>
internal static class Cats
{
    public static string Class(int cat) => "cat-" + (((cat % 10) + 10) % 10).ToString(System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>One coloured chip of the schedule and the month: its words, its colour (0 to 9) and, for an entry the person may open, where it leads.</summary>
public readonly record struct ChipItem(string Text, int Cat, string? Href = null, bool Todo = false, string? OpenTitle = null);

/// <summary>One shown day of <see cref="ScheduleList"/>: the weekday, the date number, whether it is today, where its page is, the line of a new week above it (null: none) and its chips.</summary>
public readonly record struct ScheduleRow(string Weekday, int Number, bool Today, string Href, string? WeekLine, IReadOnlyList<ChipItem> Chips);

/// <summary>
/// The schedule (the list of days of the approved mockup, after the agenda of Google Calendar): each day a row, the weekday and the date number at the left (today's number filled) and the entries as coloured chips; a light line names each new
/// week. STOPGAP until base fixes: the kit has no schedule list (<c>DayList</c> is the rows of a person's day by hours); this is server markup only.
/// </summary>
public sealed class ScheduleList(string labelKey, IReadOnlyList<ScheduleRow> rows) : IComponent
{
    public void Write(ref Html h)
    {
        h.Open(Tag.Section); h.Class("sch"u8); h.AttrT(Attr.AriaLabel, labelKey);
        foreach (var row in rows)
        {
            if (row.WeekLine is not null) { h.Open(Tag.Div); h.Class("sch-week"u8); h.Text(row.WeekLine); h.Close(Tag.Div); }
            h.Open(Tag.Div); h.Class("sch-row"u8); if (row.Today) h.Class("today"u8);
            h.Open(Tag.A); h.Class("sch-dn"u8); h.Set(Attr.Href, row.Href); if (row.Today) h.Set(Attr.AriaCurrent, "date");
            h.Open(Tag.Span); h.Text(row.Weekday); h.Close(Tag.Span);
            h.Open(Tag.B); h.Number(row.Number); h.Close(Tag.B);
            h.Close(Tag.A);
            h.Open(Tag.Div); h.Class("sch-chips"u8);
            foreach (var chip in row.Chips) Chip(ref h, chip, "sch-chip");
            h.Close(Tag.Div);
            h.Close(Tag.Div);
        }
        h.Close(Tag.Section);
    }

    internal static void Chip(ref Html h, in ChipItem chip, string cls)
    {
        var link = chip.Href is not null;
        h.Open(link ? Tag.A : Tag.Span); h.Class(cls); h.Class(chip.Todo ? "todo" : Cats.Class(chip.Cat)); if (link) h.Set(Attr.Href, chip.Href!);
        if (chip.Todo && link) h.AttrT(Attr.AriaLabel, "todo.open_title", ("title", chip.OpenTitle ?? chip.Text));
        if (chip.Todo) { h.Open(Tag.Span); h.Class("chip-t"u8); h.Text(chip.Text); h.Close(Tag.Span); } else h.Text(chip.Text);      // R3-1: the title is cut, the icon stays on its line
        if (chip.Todo && link) Icon.Write(ref h, Ic.External);          // it leaves the calendar (C7)
        h.Close(link ? Tag.A : Tag.Span);
    }
}

/// <summary>One cell of <see cref="MonthChips"/>: the day, whether it belongs to the month and is today, where its day page is, the chips to show and how many more there are.</summary>
public readonly record struct MonthCell(DateOnly Day, bool InMonth, bool Today, string Href, IReadOnlyList<ChipItem> Chips, int More);

/// <summary>
/// STOPGAP until base fixes: <c>MonthGrid</c> shows only a count on a phone (its chips are cut away below 900 px) and has no colour on a chip. This month grid keeps the titled, coloured chips on every width (cut with an ellipsis), the "+n",
/// today marked, and a link to the day page in every cell. A real table, no script. The weekday heads are the base's own texts.
/// </summary>
public sealed class MonthChips(string labelKey, IReadOnlyList<MonthCell> cells) : IComponent
{
    public void Write(ref Html h)
    {
        h.Open(Tag.Table); h.Class("mc"u8); h.AttrT(Attr.AriaLabel, labelKey);
        h.Open(Tag.Thead); h.Open(Tag.Tr);
        for (var i = 1; i <= 7; i++) { h.Open(Tag.Th); h.Set(Attr.Scope, "col"); h.T("fmt.weekday." + i.ToString(System.Globalization.CultureInfo.InvariantCulture)); h.Close(Tag.Th); }
        h.Close(Tag.Tr); h.Close(Tag.Thead);
        h.Open(Tag.Tbody);
        for (var i = 0; i < cells.Count; i++)
        {
            if (i % 7 == 0) h.Open(Tag.Tr);
            var c = cells[i];
            h.Open(Tag.Td); h.Class("mc-cell"u8); if (!c.InMonth) h.Class("out"u8); if (c.Today) h.Class("today"u8);
            if (c.InMonth)
            {
                h.Open(Tag.A); h.Class("mc-day"u8); h.Set(Attr.Href, c.Href); if (c.Today) h.Set(Attr.AriaCurrent, "date");
                h.Open(Tag.B); h.Number(c.Day.Day); h.Close(Tag.B);
                foreach (var chip in c.Chips) { h.Open(Tag.Span); h.Class("mc-chip"u8); h.Class(chip.Todo ? "todo" : Cats.Class(chip.Cat)); h.Text(chip.Text); h.Close(Tag.Span); }
                if (c.More > 0) { h.Open(Tag.Span); h.Class("mc-more"u8); h.T("month.more", ("n", c.More)); h.Close(Tag.Span); }
                h.Close(Tag.A);
            }
            h.Close(Tag.Td);
            if (i % 7 == 6) h.Close(Tag.Tr);
        }
        h.Close(Tag.Tbody);
        h.Close(Tag.Table);
    }
}

/// <summary>
/// A form of one button like <c>PostButton</c> (full size), whose button also carries <c>formaction</c> = the form's own address.
/// </summary>
// Stopgap until base fixes DialogHost post() (formaction of the submitter); base chief told 12 Dec. Remove when base > dev.71 has the fix.
public sealed class ActionButton(string action, string labelKey) : IComponent
{
    public ButtonKind Kind { get; init; } = ButtonKind.Quiet;
    public string? IconName { get; init; }
    public bool IconOnly { get; init; }
    public (string Name, string Value)[] Fields { get; init; } = [];
    public string? Name { get; init; }
    public string? Value { get; init; }

    public void Write(ref Html h)
    {
        var children = new List<IComponent>();
        foreach (var f in Fields) children.Add(new HiddenField(f.Name, f.Value));
        children.Add(new Button(labelKey, Kind) { IconName = IconName, IconOnly = IconOnly, Name = Name, Value = Value, FormAction = action });
        new Form(action, [.. children]) { Layout = "" }.Write(ref h);
    }
}
