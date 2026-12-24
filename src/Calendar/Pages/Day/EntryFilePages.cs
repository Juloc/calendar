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

    /// <summary>The saved files, each with its menu.</summary>
    public static IComponent List(IReadOnlyList<EntryFile> files) => new RowList([.. files.Select(f =>
    {
        var items = new List<MenuItem>(3);
        if (FileMenu.OpensInBrowser(f.MediaType)) items.Add(MenuItem.Link("files.open", FilePaths.Inline(f.Id), Ic.External));
        items.Add(MenuItem.Link("files.download", FilePaths.Download(f.Id), "download"));
        items.Add(FilePick.SaveLine(f.Id.ToString("D")));
        return Row(f, new Menu("files.actions", [.. items]));
    })]);
}

/// <summary>"Anhang" of one entry on a page: the pick (this device, the app Files), what it has (keep or remove) and Save. Only the person's own entry; another's is not found.</summary>
[Page("/entries/{id:guid}/files", "entries.write", MaxBody = MaxPost)]
[Budget(Calls = 2, Trips = 8)]
public sealed class EntryFilesPage(ReadEntryFiles read, WriteEntryFiles write, DeleteFile delete, PickedFiles picked, FileSaver saver) : Page
{
    private const int MaxPost = 256 << 20;
    private const string Field = "files";

    private IReadOnlyList<EntryFile> _files = [];
    private Guid _id;
    private string _back = "/", _here = "/";

    public override async ValueTask Load(PageContext c)
    {
        _id = c.RouteGuid("id") ?? Guid.Empty;
        var result = await c.Run(read, _id);
        if (!result.Ok) { c.Fail(result.Error!); return; }
        _files = result.Value;
        var from = FromView.Of(c);
        var query = Days.Parse(c.Query("on")) is { } on ? "?on=" + Days.Iso(on) : "";
        _back = FromView.Add("/entries/" + _id.ToString("D") + query, from);
        _here = EntryFileParts.Page(_id, query, from);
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
            // only what this page offered can be taken off: a file added elsewhere meanwhile stays
            var kept = form.GetAll(Field + FilePick.KeepSuffix);
            Guid[] remove = [.. form.GetAll("offered").Where(o => !kept.Contains(o)).Select(o => Guid.TryParse(o, out var g) ? g : Guid.Empty).Where(g => g != Guid.Empty)];
            if (mine.Value.Count(f => !remove.Contains(f.Id)) + chosen.Value.Count > EntryFiles.Max) return Refused(WriteEntryFiles.TooMany);
            foreach (var file in chosen.Value)
            {
                var saved = await saver.SaveAsync(c.Caller!.UserId, file.Stream, file.Name, "entry:" + _id.ToString("N"), c.Ct);
                if (!saved.Ok) return Refused(saved.Error!.Code switch { "files.too_large" => "pick_too_large", "files.quota" or "files.too_many" => "entry_files_quota", _ => "pick_failed" });
                stored.Add(new EntryFile(saved.Value.Id, saved.Value.Name, saved.Value.Size, saved.Value.MediaType));
            }
            var written = await c.Run(write, new EntryFilesChange(_id, remove, stored));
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
        List<IComponent> fields = [FilePick.Field(Field, "entry.files_add", [.. _files.Select(f => new HeldFile(f.Id.ToString("D"), f.Name, f.Size))])];
        fields.AddRange(_files.Select(f => new HiddenField("offered", f.Id.ToString("D"))));
        fields.Add(new Button("common.save", ButtonKind.Primary) { IconName = Ic.Check });
        page.Title("entry.files").Back(_back);
        page.Add(new Card(null, new Form(_here, [.. fields]) { Multipart = true }));
        if (_files.Count > 0) page.Add(new Card(null, EntryFileParts.List(_files)));
    }
}
