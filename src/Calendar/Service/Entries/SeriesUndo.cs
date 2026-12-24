using System.Text.Json.Nodes;
using Base.Core;
using Base.Data;
using Calendar.Entries;
using Calendar.Google;

namespace Calendar.Services;

/// <summary>
/// Taking back a step of a series or of "this and all following" (rule H). The journal row keeps what that needs (<c>entry_change.google</c>): a step that still waits is withdrawn; one that was sent is answered by the opposite step, which the
/// writer makes only while the event at Google is as the step left it. Only the person does this.
/// </summary>
internal static class SeriesUndo
{
    private static readonly Error ChangedSince = Error.Conflict("calendar.changed_since", "The entry was changed since, so nothing was undone.");
    private static readonly Error Already = Error.Conflict("calendar.already_undone", "This change was taken back already.");

    /// <summary>The kinds of a journal row that are a series step of a Google calendar.</summary>
    public static bool Is(string? kind) => kind is GoogleWrite.Series or GoogleWrite.SeriesDelete or GoogleWrite.Split or "series-insert";

    public static async ValueTask<Error?> RunAsync(SqlTx tx, Author by, long changeId, string? notify, CancellationToken ct)
    {
        var rows = await tx.QueryAsync("select entry_id, before_json::text, after_json::text, undone_at is not null, google::text, who from entry_change where user_id = $1 and id = $2 for update",
            r => (Entry: r.GetGuid(0), Before: r.TextOrNull(1), After: r.TextOrNull(2), Undone: r.GetBoolean(3), Google: r.TextOrNull(4), Who: r.GetString(5)), ct, by.UserId, changeId);
        if (rows.Count == 0 || rows[0].Google is null) return Error.NotFound();
        var row = rows[0];
        var keep = JsonNode.Parse(row.Google!)!.AsObject();
        var kind = (string?)keep["kind"];
        if (!Is(kind)) return Error.NotFound();
        if (row.Undone || keep.ContainsKey("undoing")) return Already;
        var entry = await EntryWrites.LockedAsync(tx, by.UserId, row.Entry, ct);
        if (entry is null) return Error.Conflict("entry.not_restorable", "This entry cannot be put back.");
        // the AI takes back only a series it added itself, where the person still allows it
        if (by.Who == Author.Ai && (kind != "series-insert" || row.Who != Author.Ai || entry.CalendarId is not { } calendar || !await EntryWrites.AiMayAsync(tx, by.UserId, calendar, ct))) return WriteGate.NotFreed;
        var waiting = (await tx.QueryAsync("select google::text, sent is not null from outbox where user_id = $1 and entry_id = $2 for update", r => (Google: r.TextOrNull(0), Begun: r.GetBoolean(1)), ct, by.UserId, row.Entry)).FirstOrDefault();
        var forward = GoogleWrite.From(waiting.Google) is { Change: var of } && of == changeId;
        // only a step that was never begun may simply be dropped: one that was begun may be at Google, whole or in part, and is answered by the opposite step
        var notBegun = forward && !waiting.Begun;
        // once Google may have the series, its dates may have been changed or moved, or hold guests, without the master saying so: the AI takes back only what never left
        if (by.Who == Author.Ai && !notBegun) return Error.Conflict("calendar.changed_since", "Google has this series already, and its dates may have been changed since, so nothing was undone. delete_entry asks the person.");
        if (!forward && await WriteGate.SeriesWaitsAsync(tx, by.UserId, row.Entry, ct)) return WriteGate.Pending;
        var guests = (int?)keep["guests"] ?? 0;
        if (guests > 0 && notify is null && !notBegun) return WriteGate.AskGuests;

        var action = kind switch { GoogleWrite.SeriesDelete => EntryJournal.Restore, "series-insert" => EntryJournal.Delete, _ => EntryJournal.Change };
        var undo = await tx.QueryAsync("""
            insert into entry_change (user_id, who, client, action, entry_id, before_json, after_json, undoes, google) values ($1, $2, $3, $4, $5, $6::jsonb, $7::jsonb, $8, $9::jsonb) returning id
            """, r => r.GetInt64(0), ct, by.UserId, by.Who, by.Client, action, row.Entry, row.After, row.Before, changeId, notBegun ? """{"kind":"undo"}""" : """{"kind":"undo","pending":true}""");
        // the row that stood for the series until Google's dates came goes too
        if (kind == "series-insert") await EntryWrites.DropSeriesStandInAsync(tx, by.UserId, row.Entry, ct);
        if (notBegun)
        {
            await tx.ExecAsync("update entry_change set undone_at = now() where user_id = $1 and id = $2", ct, by.UserId, changeId);
            await tx.ExecAsync("delete from outbox where user_id = $1 and entry_id = $2 and sent is null", ct, by.UserId, row.Entry);          // never begun: nothing to take back at Google
            return null;
        }
        // the journal says "taken back" only once the step arrived (EntryStore.ArrivedAsync); until then the change is being taken back
        await tx.ExecAsync("update entry_change set google = google || jsonb_build_object('undoing', $3::bigint) where user_id = $1 and id = $2", ct, by.UserId, changeId, undo[0]);
        var target = (string?)keep["target"];
        var etag = (string?)keep["etag"];
        var read = (string?)keep["read"];
        var forwardBody = keep["body"]?.DeepClone().AsObject();
        var write = kind switch
        {
            GoogleWrite.SeriesDelete => new GoogleWrite { Kind = GoogleWrite.SeriesRestore, Target = target, New = keep["copy"]?.DeepClone().AsObject() },
            // a series that was never confirmed made (its insert still waits, or its answer was lost) is looked for under the entry's id
            "series-insert" when etag is null => new GoogleWrite { Kind = GoogleWrite.Delete },
            "series-insert" => new GoogleWrite { Kind = GoogleWrite.SeriesDelete, Target = target, Etag = etag },
            GoogleWrite.Split when keep["newId"] is not null => new GoogleWrite
            {
                Kind = GoogleWrite.Unsplit, Target = target, Etag = etag, Was = read, Back = keep["back"]!.DeepClone().AsObject(), Forward = forwardBody,
                NewId = (string?)keep["newId"], New = keep["new"]?.DeepClone().AsObject(), NewEtag = (string?)keep["newEtag"],
            },
            _ => new GoogleWrite
            {
                Kind = GoogleWrite.Series, Target = target, Etag = etag, Was = read, Body = keep["back"]!.DeepClone().AsObject(), Forward = forwardBody,
                Fields = keep["fields"] is JsonArray f ? [.. f.Select(x => (string)x!)] : [],
            },
        };
        await EntryWrites.EnqueueGoogleAsync(tx, by.UserId, row.Entry, write with { By = by.Who, Notify = notify, Change = undo[0] }, ct);
        return null;
    }

    /// <summary>The newest standing series step of an entry of this action, for the toast's Undo and the bin.</summary>
    public static async ValueTask<long?> LastAsync(SqlTx tx, Guid userId, Guid entryId, string action, CancellationToken ct) =>
        (await tx.QueryAsync("""
            select case when google->>'kind' in ('series', 'series-delete', 'split', 'series-insert') then id end from entry_change
            where user_id = $1 and entry_id = $2 and action = $3 and undone_at is null and undoes is null order by id desc limit 1
            """, r => r.IsDBNull(0) ? (long?)null : r.GetInt64(0), ct, userId, entryId, action)).FirstOrDefault();
}
