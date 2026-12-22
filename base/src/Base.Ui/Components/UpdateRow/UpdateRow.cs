using System.Globalization;
using Base.Service;

namespace Base.Ui;

/// <summary>Where one update is: <c>Ready</c> (the button is there), <c>Running</c> (the live area), <c>Done</c> (current, with a badge) or <c>Failed</c> (put back, with the step that failed).</summary>
public enum UpdateRowState { Ready, Running, Done, Failed }

/// <summary>The picture of an update in a row: the family picture, or the symbol in a tile.</summary>
internal static class UpdatePicture
{
    public static void Write(ref Html h, string? image, string symbol)
    {
        h.Open(Tag.Span); h.Class("ur-pic"u8);
        if (image is not null)
        {
            h.Open(Tag.Img); h.Class("ur-img"u8); h.Set(Attr.Src, image); h.Set(Attr.Alt, ""); h.Set(Attr.Width, "128"); h.Set(Attr.Height, "128"); h.Close(Tag.Img);
        }
        else
        {
            h.Class("sym"u8); h.Set(Attr.AriaHidden, "true"); Icon.Write(ref h, IconSprite.Has(symbol) ? symbol : "upload");
        }
        h.Close(Tag.Span);
    }
}

/// <summary>The two tags of an update, in <see cref="UpdateRow"/> and <see cref="UpdateHead"/>: security (warn tone, shield), restart (info tone, power).</summary>
internal static class UpdateTags
{
    public static void Write(ref Html h, bool security, bool restart)
    {
        if (security) Badge.WarnTone(ref h, "updaterow.tag_security", Ic.Shield);
        if (restart) new Badge("updaterow.tag_restart", BadgeKind.Info) { IconName = "power" }.Write(ref h);
    }
}

/// <summary>
/// One update in the list of an updates page (the owner's design of 22 December): the family picture (or a symbol tile), the name as a link to the detail page, "from to" and the size, small tags (security, restart), a live area
/// (five step marks and the words of the step now, written hidden until it runs), the percent, a state badge, on a wide screen the white raised key "Update" (the owner's one exception to "no action buttons in list rows": this list only) and,
/// on every screen, a menu whose first line is the same action on a phone. The row is 64 px high in every state: it only changes what is shown inside, never its size. Texts: <c>updaterow.*</c>; names, versions and the
/// live words are the app's data (encoded). The whole row opens the detail page; the button and the menu sit above that link. Put the rows in an <see cref="UpdateList"/>.
/// </summary>
/// <param name="name">The name of what is updated ("Finanzen", "Heimserver", "Agent").</param>
/// <param name="detailHref">The detail page of this update (a path of this server): its timeline.</param>
public sealed class UpdateRow(string name, string detailHref) : IComponent
{
    private readonly string _detail = RequestChecks.LocalOrNull(detailHref) ?? throw new ArgumentException("An update's detail page is a path of this server.", nameof(detailHref));
    private string? _image, _action;

    /// <summary>The id of the update (<c>data-id</c>), for a page's script or a test.</summary>
    public string? Id { get; init; }

    public UpdateRowState State { get; init; }

    /// <summary>The version now and the version it becomes (words of the app); both null writes no version line.</summary>
    public string? From { get; init; }
    public string? To { get; init; }

    /// <summary>The size of the download in bytes (written as "84 MB" in the person's language); null writes none.</summary>
    public long? SizeBytes { get; init; }

    /// <summary>The family picture (a path of this server, <c>IsOwnImagePath</c>); null draws the symbol of <see cref="Symbol"/> in a tile.</summary>
    public string? ImageHref { get => _image; init => _image = value is null || RequestChecks.IsOwnImagePath(value) ? value : throw new ArgumentException("The picture is a path of this server (KIT-04).", nameof(ImageHref)); }

    public string Symbol { get; init; } = "upload";

    /// <summary>Tags: this update closes a security hole; this update restarts what it updates.</summary>
    public bool Security { get; init; }
    public bool Restart { get; init; }

    /// <summary>The step that runs (0 to 4: backup, download, install, restart, check); for Failed the step that failed. The marks before it are done.</summary>
    public int Step { get; init; }

    /// <summary>How far the step that runs is, 0 to 100 (drawn in steps of ten).</summary>
    public int StepPercent { get; init; }

    /// <summary>The whole update, 0 to 100, written beside the live area while Running.</summary>
    public int Percent { get; init; }

    /// <summary>The words of what is going on now ("Herunterladen · 40 von 72 MB"), while Running or Failed (encoded).</summary>
    public string? Now { get; init; }

    /// <summary>Done: the line that replaces the version ("2.3.0 läuft · gerade eben"); null says "{to} runs".</summary>
    public string? Note { get; init; }

    /// <summary>Where the button and the first menu line post to (a path of this server, with the session's token); null writes no button and no such line (a row that cannot be started by this person).</summary>
    public string? ActionAddress { get => _action; init => _action = value is null || RequestChecks.IsLocalPath(value) ? value : throw new ArgumentException("The action is a path of this server.", nameof(ActionAddress)); }

    /// <summary>Hidden fields that travel with the post (which update).</summary>
    public (string Name, string Value)[] ActionFields { get; init; } = [];

    /// <summary>More lines of the menu after "Details" (skip this version, ...).</summary>
    public MenuItem[] MoreItems { get; init; } = [];

    private static readonly Attr DataId = Attr.Data("id"), DataState = Attr.Data("state");

    public void Write(ref Html h)
    {
        h.Use("c/UpdateRow.css");
        h.Use("c/Menu.js");
        var running = State == UpdateRowState.Running;
        var live = running || State == UpdateRowState.Failed;
        h.Open(Tag.Li); h.Class("ur-row"u8); if (running) h.Class("is-run"u8); else if (State == UpdateRowState.Failed) h.Class("is-fail"u8); else if (State == UpdateRowState.Done) h.Class("is-ok"u8);
        if (Id is not null) h.Set(DataId, Id);
        h.Set(DataState, State.ToString().ToLowerInvariant());
        h.Open(Tag.Div); h.Class("row"u8);
        // the picture
        UpdatePicture.Write(ref h, _image, Symbol);
        // name, version line, live area
        h.Open(Tag.Div); h.Class("g"u8);
        h.Open(Tag.A); h.Class("rn"u8); h.Class("ur-name"u8); h.Set(Attr.Href, _detail); h.Text(name); h.Close(Tag.A);
        h.Open(Tag.Span); h.Class("rm"u8); h.Class("ur-sub"u8); if (live) h.Flag(Attr.Hidden);
        WriteSub(ref h);
        h.Close(Tag.Span);
        h.Open(Tag.Span); h.Class("ur-live"u8); if (!live) h.Flag(Attr.Hidden);
        h.Open(Tag.Span); h.Class("ur-strip"u8); h.Set(Attr.AriaHidden, "true");
        var step = Math.Clamp(Step, 0, 4);
        for (var i = 0; i < 5; i++)
        {
            h.Open(Tag.I);
            if (live)
            {
                if (i < step || (State == UpdateRowState.Done)) h.Class("ok"u8);
                else if (i == step) { h.Class(State == UpdateRowState.Failed ? "fail" : "run"); if (State == UpdateRowState.Running) h.Class(Share[Math.Clamp(StepPercent, 0, 100) / 10]); }
            }
            h.Close(Tag.I);
        }
        h.Close(Tag.Span);
        h.Open(Tag.Span); h.Class("ur-now"u8); h.Text(Now ?? ""); h.Close(Tag.Span);
        h.Close(Tag.Span);
        h.Close(Tag.Div);
        // tags: written for wide screens only (the stylesheet hides them on a phone)
        h.Open(Tag.Span); h.Class("ur-tags"u8);
        UpdateTags.Write(ref h, Security, Restart);
        h.Close(Tag.Span);
        // the end: percent, state, button, menu
        h.Open(Tag.Span); h.Class("row-end"u8);
        h.Open(Tag.Span); h.Class("ur-pct"u8); if (!running) h.Flag(Attr.Hidden); h.Text(PartWords.PercentText[Math.Clamp(Percent, 0, 100)]); h.Close(Tag.Span);
        h.Open(Tag.Span); h.Class("ur-state"u8);
        if (State == UpdateRowState.Done) Badge.Ok("updaterow.state_done").Write(ref h);
        else if (State == UpdateRowState.Failed) Badge.Gone("updaterow.state_failed").Write(ref h);
        h.Close(Tag.Span);
        if (State == UpdateRowState.Ready && _action is not null)
        {
            h.Open(Tag.Span); h.Class("ur-one"u8);
            PostButton.Write(ref h, _action, "updaterow.go", ButtonKind.Outline, "upload", false, ActionFields);
            h.Close(Tag.Span);
        }
        WriteMenu(ref h);
        h.Close(Tag.Span);
        h.Close(Tag.Div);
        h.Close(Tag.Li);
    }

    private static readonly string[] Share = [.. Enumerable.Range(0, 11).Select(n => "ur-sp-" + n * 10)];

    private void WriteSub(ref Html h)
    {
        if (State == UpdateRowState.Done)
        {
            if (Note is not null) h.Text(Note); else if (To is not null) h.T("updaterow.runs", "to", To);
            return;
        }
        var any = false;
        if (From is not null || To is not null)
        {
            if (From is not null) h.Text(From);
            if (From is not null && To is not null) { h.Gap(); h.Open(Tag.Span); h.Class("ur-arrow"u8); h.Set(Attr.AriaHidden, "true"); h.Text("\u2192"); h.Close(Tag.Span); h.Gap(); }
            if (To is not null) { h.Open(Tag.B); h.Text(To); h.Close(Tag.B); }
            any = true;
        }
        if (SizeBytes is { } size) { if (any) h.Text(" \u00b7 "); h.Bytes(size); }
    }

    private void WriteMenu(ref Html h)
    {
        h.Open(Tag.BMenu);
        Menu.Begin(ref h, false);
        h.Open(Tag.Summary); ButtonLook.Classes(ref h, ButtonKind.Quiet, iconOnly: true, wide: false);
        h.AttrT(Attr.AriaLabel, "updaterow.more"); h.AttrT(Attr.Title, "updaterow.more");
        Icon.Write(ref h, Ic.More);
        h.Close(Tag.Summary);
        h.Open(Tag.Div); h.Class("menu"u8);
        if (State == UpdateRowState.Ready && _action is not null)
        {
            // the same action as the button, for a phone (the stylesheet takes this line away on a wide screen)
            h.Open(Tag.Div); h.Class("ur-menu-go"u8);
            Menu.Lines(ref h, [MenuItem.Post("updaterow.go", _action, "upload", false, ActionFields)]);
            h.Close(Tag.Div);
        }
        var rest = new List<MenuItem> { MenuItem.Link("updaterow.details", _detail, Ic.Info) };
        if (MoreItems.Length > 0) { rest.Add(MenuItem.Separator()); rest.AddRange(MoreItems); }
        Menu.Lines(ref h, [.. rest]);
        h.Close(Tag.Div);
        h.Close(Tag.Details);
        h.Close(Tag.BMenu);
    }
}

/// <summary>
/// The updates of one place (a machine, "Apps"): a card with an optional head (a symbol tile, the name, a second line and the count) and the <see cref="UpdateRow"/>s as a list. Every row keeps its 64 px, so a list does not jump
/// when one of its rows starts to run. Texts: <c>updatelist.*</c>.
/// </summary>
public sealed class UpdateList(IReadOnlyList<UpdateRow> rows) : IComponent
{
    /// <summary>The head: the name of the place (words of the app), a second line ("Debian 13 · Docker"), the symbol of its tile; a null title writes no head.</summary>
    public string? Title { get; init; }
    public string? Subtitle { get; init; }
    public string Symbol { get; init; } = "monitor";

    /// <summary>Nothing waits here: only the head, with the tag "up to date" in place of the count; rows are not written. Needs a <see cref="Title"/>.</summary>
    public bool Current { get; init; }

    public void Write(ref Html h)
    {
        h.Use("c/UpdateRow.css");
        h.Open(Tag.Section); h.Class("card"u8); h.Class("pad"u8); h.Class("stack"u8); h.Class("ur-group"u8); if (Current) h.Class("ur-current"u8);
        if (Title is not null)
        {
            h.Open(Tag.Div); h.Class("ur-gh"u8);
            h.Open(Tag.Span); h.Class("ur-gpic"u8); h.Set(Attr.AriaHidden, "true"); Icon.Write(ref h, IconSprite.Has(Symbol) ? Symbol : "monitor"); h.Close(Tag.Span);
            h.Open(Tag.Div); h.Class("ur-gt"u8);
            h.Open(Tag.H2); h.Class("ct"u8); h.Text(Title); h.Close(Tag.H2);
            if (Subtitle is not null) { h.Open(Tag.Span); h.Class("muted"u8); h.Text(Subtitle); h.Close(Tag.Span); }
            h.Close(Tag.Div);
            if (Current) Badge.Ok("updaterow.state_done").Write(ref h);
            else
            {
                h.Open(Tag.Span); h.Class("ur-gn"u8);
                var waiting = rows.Count(r => r.State != UpdateRowState.Done);     // a row that is up to date is no update any more
                if (waiting == 0) h.T("updaterow.state_done"); else if (waiting == 1) h.T("updatelist.count_one"); else h.T("updatelist.count", ("n", waiting));
                h.Close(Tag.Span);
            }
            h.Close(Tag.Div);
        }
        if (Current) { h.Close(Tag.Section); return; }
        h.Open(Tag.Ul); h.Class("list"u8); h.Class("ur-list"u8);
        foreach (var row in rows) row.Write(ref h);
        h.Close(Tag.Ul);
        h.Close(Tag.Section);
    }
}
