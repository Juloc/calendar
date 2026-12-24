using Base.Core;
using Base.Ui;
using Base.Web;
using Base.Web.Files;
using Calendar.Entries;
using Calendar.Services;

namespace Calendar.Pages;

// The attachments of one entry: the row in the entry's window, and the page of their own (the pick of base cannot stand in a dialog, GUIDE "Where the field may stand").

/// <summary>The size of a file in the words of the request.</summary>
internal sealed class FileSize(long bytes) : IComponent
{
    public void Write(ref Html h) => h.Bytes(bytes);
}

internal static class EntryFileParts
{
    /// <summary>A file opens as base serves it: a picture or a pdf in the browser, anything else as a download (FILE-03).</summary>
    private static string Address(EntryFile f) => FileMenu.OpensInBrowser(f.MediaType) ? FilePaths.Inline(f.Id) : FilePaths.Download(f.Id);

    private static ListRow Row(EntryFile f, params IComponent[] end) => new(new Lead("file"), new Text(f.Name), new FileSize(f.Size), end) { Href = Address(f) };

    public static string Page(Guid entry, string query, string? from) => FromView.Add("/entries/" + entry.ToString("D") + "/files" + query, from);

    /// <summary>"Anhang" in the entry's window: the files and the way to their page.</summary>
    public static IComponent FoldedRow(IReadOnlyList<EntryFile> files, string page)
    {
        var go = new LinkButton(page, "entry.files_go", ButtonKind.Neutral) { IconName = Ic.Folder };
        return new FoldRow("entry.files", files.Count == 0 ? [go] : [new RowList([.. files.Select(f => Row(f))]), go])
        { Icon = Ic.Paperclip, Value = files.Count == 0 ? null : string.Join(", ", files.Select(f => f.Name)) };
    }

    /// <summary>
    /// The saved files on their page, each once: a tap on the row opens it (the name's link covers the row, app.css), the menu holds the rest, "Remove" apart and last. The row itself is no link: a menu inside a link would break the page.
    /// </summary>
    public static IComponent List(Guid entry, IReadOnlyList<EntryFile> files, string query, string? from) => new El(Tag.Div, new RowList([.. files.Select(f =>
    {
        var items = new List<MenuItem>(5);
        if (FileMenu.OpensInBrowser(f.MediaType)) items.Add(MenuItem.Link("files.open", FilePaths.Inline(f.Id), Ic.External));
        items.Add(MenuItem.Link("files.download", FilePaths.Download(f.Id), "download"));
        items.Add(FilePick.SaveLine(f.Id.ToString("D")));
        items.Add(MenuItem.Separator());
        items.Add(MenuItem.Post("entry.file_remove", Step(entry, f.Id, "remove", query, from), Ic.Trash, danger: true));
        return new ListRow(new Lead("file"), new El(Tag.A, new Text(f.Name)).Set(Attr.Href, Address(f)), new FileSize(f.Size), new Menu("files.actions", [.. items]));
    })])).Class("entry-files");

    /// <summary>The address of "remove" or "undo" of one file.</summary>
    public static string Step(Guid entry, Guid file, string step, string query, string? from) => FromView.Add("/entries/" + entry.ToString("D") + "/files/" + file.ToString("D") + "/" + step + query, from);
}

/// <summary>"Anhang" of one entry on a page: what it has, each once with its menu, and below the pick to add (this device, the app Files). Only the person's own entry; another's is not found.</summary>
[Page("/entries/{id:guid}/files", "entries.write", MaxBody = MaxPost)]
[Budget(Calls = 2, Trips = 8)]
public sealed class EntryFilesPage(ReadEntryFiles read, WriteEntryFiles write, DeleteFile delete, PickedFiles picked, FileSaver saver) : Page
{
    private const int MaxPost = 256 << 20;
    private const string Field = "files";

    private IReadOnlyList<EntryFile> _files = [];
    private Guid _id;
    private string _back = "/", _query = "";
    private string? _from;

    public override async ValueTask Load(PageContext c)
    {
        _id = c.RouteGuid("id") ?? Guid.Empty;
        var result = await c.Run(read, _id);
        if (!result.Ok) { c.Fail(result.Error!); return; }
        _files = result.Value;
        _from = FromView.Of(c);
        _query = Days.Parse(c.Query("on")) is { } on ? "?on=" + Days.Iso(on) : "";
        _back = _from ?? "/";          // the calendar the person came from, not the entry as a page of its own
    }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        await Load(c);          // a post does not run it
        var mine = await c.Run(read, _id);
        if (!mine.Ok) return PageResult.Fail(mine.Error!);
        var chosen = await picked.ReadAsync(c.Request, form, Field, c.Caller!, c.Ct);
        if (!chosen.Ok) return PageResult.Again(chosen.Error!);
        var stored = new List<EntryFile>(chosen.Value.Count);
        var done = false;
        try
        {
            if (chosen.Value.Count == 0) return PageResult.Redirect(_back);          // only without script, where "Save" always stands
            if (mine.Value.Length + chosen.Value.Count > EntryFiles.Max) return Refused(WriteEntryFiles.TooMany);
            foreach (var file in chosen.Value)
            {
                var saved = await saver.SaveAsync(c.Caller!.UserId, file.Stream, file.Name, "entry:" + _id.ToString("N"), c.Ct);
                if (!saved.Ok) return Refused(saved.Error!.Code switch { "files.too_large" => "pick_too_large", "files.quota" or "files.too_many" => "entry_files_quota", _ => "pick_failed" });
                stored.Add(new EntryFile(saved.Value.Id, saved.Value.Name, saved.Value.Size, saved.Value.MediaType));
            }
            var written = await c.Run(write, new EntryFilesChange(_id, [], stored));
            if (!written.Ok) return written.Error!.Code == WriteEntryFiles.TooMany ? Refused(WriteEntryFiles.TooMany) : PageResult.Fail(written.Error!);
            done = true;
            return PageResult.Redirect(_back, "entry.files_saved");
        }
        finally
        {
            // what was stored for a save that did not happen goes again
            if (!done) foreach (var file in stored) await c.Run(delete, file.Id);
            foreach (var file in chosen.Value) await file.DisposeAsync();
        }
    }

    private static PageResult Refused(string code)
    {
        var v = new Validator();
        v.Fail(Field, code);
        return PageResult.From(v.Error!);
    }

    public override void Define(PageBody page)
    {
        page.Title("entry.files").Back(_back).Layout("narrow stack");
        if (_files.Count > 0) page.Add(new Card(null, EntryFileParts.List(_id, _files, _query, _from)));
        // "Save" stands only when something is picked (app.css); without script it always stands
        page.Add(new Card(null, new Form(EntryFileParts.Page(_id, _query, _from),
            FilePick.Field(Field, "entry.files_add"),
            new El(Tag.Div, new FormActions(new Button("common.save", ButtonKind.Primary) { IconName = Ic.Check })).Class("files-save"))
        { Multipart = true }));
    }
}

/// <summary>"Remove" in a file's menu: the file is off the entry at once; the toast's Undo brings it back (it waits in base's bin). A post with the form token; the services name the owner (DATA-03).</summary>
[Page("/entries/{id:guid}/files/{file:guid}/remove", "entries.write", PostOnly = true, MaxBody = 4096)]
public sealed class EntryFileRemovePage(ReadEntryFiles read, WriteEntryFiles write) : Page
{
    public override ValueTask Load(PageContext c) => ValueTask.CompletedTask;

    public override void Define(PageBody page) { }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        var id = c.RouteGuid("id") ?? Guid.Empty;
        var file = c.RouteGuid("file") ?? Guid.Empty;
        var held = await c.Run(read, id);
        if (!held.Ok) return PageResult.Fail(held.Error!);
        if (held.Value.All(f => f.Id != file)) return PageResult.Fail(Error.NotFound());
        var written = await c.Run(write, new EntryFilesChange(id, [file], []));
        if (!written.Ok) return PageResult.Fail(written.Error!);
        var from = FromView.Of(c);
        var query = Days.Parse(c.Query("on")) is { } on ? "?on=" + Days.Iso(on) : "";
        return PageResult.Redirect(EntryFileParts.Page(id, query, from), "entry.file_removed", null, new HintAction(EntryFileParts.Step(id, file, "undo", query, from), "common.undo", Post: true));
    }
}

/// <summary>"Undo" of the toast after "Remove": the caller's file leaves base's bin and is on the entry again.</summary>
[Page("/entries/{id:guid}/files/{file:guid}/undo", "entries.write", PostOnly = true, MaxBody = 4096)]
public sealed class EntryFileUndoPage(ReadEntryFiles read, WriteEntryFiles write, RestoreFile restore, OpenFile open) : Page
{
    public override ValueTask Load(PageContext c) => ValueTask.CompletedTask;

    public override void Define(PageBody page) { }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        var id = c.RouteGuid("id") ?? Guid.Empty;
        var file = c.RouteGuid("file") ?? Guid.Empty;
        var held = await c.Run(read, id);
        if (!held.Ok) return PageResult.Fail(held.Error!);
        await c.Run(restore, file);          // not in the bin when another entry still shows it
        var stored = await c.Run(open, file);
        if (!stored.Ok) return PageResult.Fail(stored.Error!);
        if (held.Value.All(f => f.Id != file))
        {
            var written = await c.Run(write, new EntryFilesChange(id, [], [new EntryFile(file, stored.Value.Name, stored.Value.Size, stored.Value.MediaType)]));
            if (!written.Ok) return PageResult.Fail(written.Error!);
        }
        var query = Days.Parse(c.Query("on")) is { } on ? "?on=" + Days.Iso(on) : "";
        return PageResult.Redirect(EntryFileParts.Page(id, query, FromView.Of(c)), "entry.file_back");
    }
}
