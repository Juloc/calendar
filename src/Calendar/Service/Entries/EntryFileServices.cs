using Base.Accounts;
using Base.Core;
using Base.Data;
using Base.Service;
using Base.Web;
using Base.Web.Files;
using Calendar.Entries;
using Npgsql;

namespace Calendar.Services;

/// <summary>The files an entry of the caller shows, in the order they were added. Another person's entry, a gone one and a subscription's date are not found. The AI never reads them: attachments stay in this app (ARCHITECTURE 3.13).</summary>
[NoTool("attachments are the person's own and stay in this app")]
public sealed class ReadEntryFiles : Service<Guid, EntryFile[]>
{
    public override ServiceInfo Info => new(Op.Read, "entries.read");

    protected override async ValueTask<Result<EntryFile[]>> Run(Call<Guid> c)
    {
        if (c.Caller.SeesAsAi()) return Error.NotFound();
        var batch = c.Sql.Batch();
        var holder = batch.Add(EntryFiles.HolderSql, static _ => true, c.UserId, c.In);
        var files = batch.Add(EntryFiles.ListSql, EntryFiles.Read, c.UserId, c.In);
        await batch.RunAsync(c.Ct);
        return holder.Items.Count == 0 ? Error.NotFound() : files.Items.ToArray();
    }
}

/// <summary>What changes on one entry: files to take off, and stored files of the caller (base's <c>FileSaver</c>) to put on.</summary>
public sealed record EntryFilesChange(Guid Entry, IReadOnlyList<Guid> Remove, IReadOnlyList<EntryFile> Add);

/// <summary>Puts files on an entry and takes them off, under the entry's lock, never more than <see cref="EntryFiles.Max"/>. A file taken off goes (the trigger of migration 037).</summary>
[NoTool("attachments are the person's own and stay in this app")]
public sealed class WriteEntryFiles : Service<EntryFilesChange, None>
{
    public const string TooMany = "entry_files_max";

    public override ServiceInfo Info => new(Op.Write, "entries.write");

    protected override async ValueTask<Result<None>> Run(Call<EntryFilesChange> c)
    {
        if (c.Caller.SeesAsAi()) return Error.NotFound();
        var holder = await c.Tx.QueryAsync(EntryFiles.HolderSql + " for update", r => r.TextOrNull(0), c.Ct, c.UserId, c.In.Entry);
        if (holder.Count == 0) return Error.NotFound();
        if (c.In.Remove.Count > 0) await c.Tx.ExecAsync(EntryFiles.RemoveSql, c.Ct, c.UserId, c.In.Entry, c.In.Remove.ToArray());
        if (c.In.Add.Count == 0) return new None();
        if (await Calendar.TodoLine.TodoTicks.IsBlockAsync(c.Tx, c.UserId, c.In.Entry, c.Ct)) return Calendar.TodoLine.TodoTicks.BlockFixed;
        var held = await c.Tx.QueryAsync(EntryFiles.ListSql, EntryFiles.Read, c.Ct, c.UserId, c.In.Entry);
        if (held.Count + c.In.Add.Count > EntryFiles.Max) return Error.Conflict(TooMany, "At most 10 files per entry.");
        foreach (var file in c.In.Add)
        {
            // only a stored file of this person (DATA-03)
            if ((await c.Tx.QueryAsync("select 1 from files where id = $1 and user_id = $2 and deleted_at is null", r => r.GetInt32(0), c.Ct, file.Id, c.UserId)).Count == 0) return Error.NotFound();
            await c.Tx.ExecAsync(EntryFiles.AddSql, c.Ct, c.UserId, c.In.Entry, file.Id, holder[0], file.Name, file.Size);
        }
        return new None();
    }
}

/// <summary>"In Dateien speichern" (decision 888) for an attachment: only a file that a live entry of the caller shows; anything else is gone.</summary>
public sealed class EntryFileSaveSource(NpgsqlDataSource db, FileDisk disk) : IFileSaveSource
{
    private const string Sql = """
        select f.name, f.size, f.file_id from entry_file f
        join entry h on h.id = f.entry_id and h.user_id = f.user_id
        join files s on s.id = f.file_id and s.user_id = f.user_id and s.deleted_at is null
        where f.user_id = $1 and f.file_id = $2 and exists (select 1 from entry e where e.user_id = f.user_id and e.deleted_at is null
          and (e.id = f.entry_id or f.series is not null and e.g_series = f.series and e.calendar_id = h.calendar_id))
        limit 1
        """;

    private async Task<(string Name, long Size, Guid Id)?> FindAsync(Caller caller, string fileRef, CancellationToken ct)
    {
        if (!Guid.TryParse(fileRef, out var id)) return null;
        var rows = await db.QueryAsync(Sql, r => (r.GetString(0), r.GetInt64(1), r.GetGuid(2)), ct, caller.UserId, id);
        return rows.Count == 0 ? null : rows[0];
    }

    public async Task<FileSaveName?> DescribeAsync(Caller caller, string fileRef, CancellationToken ct) =>
        await FindAsync(caller, fileRef, ct) is { } f ? new FileSaveName(f.Name, f.Size) : null;

    public async Task<FileToSave?> OpenAsync(Caller caller, string fileRef, CancellationToken ct) =>
        await FindAsync(caller, fileRef, ct) is { } f && disk.Open(f.Id) is { } stream ? new FileToSave(stream, stream.Length) : null;
}
