using Base.Ui;

namespace Calendar.Components;

// STOPGAPS for gaps of the kit that the Day and Week pages meet. Each is marked, small, and goes when the base has the part (C-14, CODE-07; the base chief chat is told in the report of this work).

/// <summary>One all-day thing for <see cref="AllDayChips"/>: the words (with the day in front on the week), its colour and, for an entry the person may open, where it leads.</summary>
public readonly record struct AllDayItem(string Text, int Cat, string? Href = null);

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
            h.Open(link ? Tag.A : Tag.Span); h.Class("chip"u8); if (link) h.Set(Attr.Href, item.Href!);
            new TintDot(item.Cat).Write(ref h);
            h.Text(item.Text);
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

/// <summary>One line of <see cref="WeekAgenda"/>: the time ("09:00–10:00"), the title, the colour and where it leads (null: nowhere).</summary>
public readonly record struct AgendaRow(string Time, string Title, int Cat, string? Href);

/// <summary>One day of <see cref="WeekAgenda"/>: its name (the weekday and date), where its page is, and its lines.</summary>
public readonly record struct AgendaDay(string Name, string Href, IReadOnlyList<AgendaRow> Rows);

/// <summary>
/// STOPGAP until base fixes: <c>WeekGrid</c> hides the titles of its blocks below 600 px (the columns are too narrow), so a phone sees coloured blocks and no words. Until the grid has a phone form of its own, the same entries stand
/// below it as a list for each day, shown only below 600 px (<c>WeekPage.css</c>). Server markup, no script.
/// </summary>
public sealed class WeekAgenda(string labelKey, IReadOnlyList<AgendaDay> days) : IComponent
{
    public void Write(ref Html h)
    {
        h.Open(Tag.Section); h.Class("wk-agenda"u8); h.AttrT(Attr.AriaLabel, labelKey);
        foreach (var day in days)
        {
            if (day.Rows.Count == 0) continue;
            h.Open(Tag.Div); h.Class("wk-ag-day"u8);
            h.Open(Tag.H3); h.Open(Tag.A); h.Set(Attr.Href, day.Href); h.Text(day.Name); h.Close(Tag.A); h.Close(Tag.H3);
            h.Open(Tag.Ul);
            foreach (var row in day.Rows)
            {
                h.Open(Tag.Li); h.Class("wk-ag-row"u8);
                new TintDot(row.Cat).Write(ref h);
                h.Open(Tag.Span); h.Class("wk-ag-time"u8); h.Text(row.Time); h.Close(Tag.Span);
                if (row.Href is null) { h.Open(Tag.Span); h.Class("wk-ag-title"u8); h.Text(row.Title); h.Close(Tag.Span); }
                else { h.Open(Tag.A); h.Class("wk-ag-title"u8); h.Set(Attr.Href, row.Href); h.Text(row.Title); h.Close(Tag.A); }
                h.Close(Tag.Li);
            }
            h.Close(Tag.Ul);
            h.Close(Tag.Div);
        }
        h.Close(Tag.Section);
    }
}
