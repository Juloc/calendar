using Base.Core.Ics;
using System.Globalization;
using Base.Core;
using Base.Data;
using Calendar.Fixed;

namespace Calendar.Tasks;

/// <summary>What the person decides about one row read from Google Tasks; what is left out is taken from the row (or its proposal).</summary>
public sealed record AcceptInput(Guid Id, string? Title = null, int? Minutes = null, string? AreaId = null, string? AreaName = null, string? DueOn = null, int? Priority = null);

/// <summary>Which rows read from Google Tasks, a page at a time, optionally of one state (<c>new</c>, <c>proposed</c>, <c>accepted</c>, <c>skipped</c>).</summary>
public sealed record ImportQuery(string? State = null, int? Limit = null, string? Cursor = null);

/// <summary>What the person sees of the read-in: whether Google is connected, whether the permission to read tasks was given, and how many rows there are of each state.</summary>
public sealed record ImportStateView(bool Connected, bool HasPermission, IReadOnlyDictionary<string, int> Counts);

/// <summary>What the sorting did: how many rows got a proposal, how the AI went (<c>ok</c>, <c>not_configured</c>, <c>not_enabled</c>, <c>limit</c>, <c>unavailable</c>, or none when it was not asked) and how many proposals are the AI's.</summary>
public sealed record ProposeResult(int Proposed, string? Ai, int AiMade);

/// <summary>Whether the AI is asked, and whether notes go with the titles.</summary>
public sealed record ProposeInput(bool? UseAi, bool? IncludeNotes);

/// <summary>How many tasks "accept all" made and how many rows it could not make a task of.</summary>
public sealed record AcceptAllResult(int Made, int Failed);

/// <summary>The rules of the read-in that are more than one statement, in the transaction of the service that calls them (SVC-01).</summary>
public static class TaskImports
{
    public static readonly string[] States = ["new", "proposed", "accepted", "skipped"];
    public const int AcceptAllMax = 200;

    /// <summary>The one path from an imported row to a task: only here, only when the person accepts (one by one or all they have seen). The row is claimed first in the same transaction, so two requests make one task.</summary>
    public static async ValueTask<Result<Guid>> MakeTaskAsync(SqlTx tx, Guid me, ImportRow row, AcceptInput b, bool createAreas, CancellationToken ct)
    {
        if ((await tx.QueryAsync(TaskStore.OpenCountSql, r => r.GetInt64(0), ct, me))[0] >= TaskStore.MaxOpenTasks) return Error.Conflict("task.too_many", "That is enough open tasks.");
        var v = new Validator();
        var title = IcsText.Clean(v.Text("title", b.Title ?? row.Title, 200), 200);
        var minutes = v.Int("minutes", b.Minutes ?? 30, 5, 600);
        var priority = v.Int("priority", b.Priority ?? 2, 1, 3);
        DateOnly? due = row.DueOn;
        if (!string.IsNullOrEmpty(b.DueOn)) { if (DateOnly.TryParseExact(b.DueOn, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) due = d; else v.Fail("dueOn", Validator.NotValid); }
        Guid? area = null;
        if (!string.IsNullOrEmpty(b.AreaId))
        {
            if (Guid.TryParse(b.AreaId, out var g) && (await tx.QueryAsync(TaskStore.OwnsAreaSql, r => r.GetBoolean(0), ct, me, g))[0]) area = g;
            else v.Fail("areaId", Validator.NotValid);
        }
        else if (!string.IsNullOrWhiteSpace(b.AreaName))
        {
            var name = IcsText.Clean(b.AreaName, 50);
            area = (await tx.QueryAsync(TaskStore.AreaByNameSql, r => r.IsDBNull(0) ? (Guid?)null : r.GetGuid(0), ct, me, name)).FirstOrDefault();
            if (createAreas && area is null && name.Length > 0 && (await tx.QueryAsync(TaskStore.AreaCountSql, r => r.GetInt64(0), ct, me))[0] < TaskStore.MaxAreas)
            {
                var id = Ids.New();
                await tx.ExecAsync(TaskStore.AreaInsertSql, ct, id, me, name, 200);          // the person accepted a new area
                area = id;
            }
        }
        if (v.Error is { } error) return error;
        if (await tx.ExecAsync(TaskImportStore.ClaimSql, ct, me, row.Id) != 1) return Error.NotFound();          // somebody else was faster: one row, one task
        var taskId = Ids.New();
        await tx.ExecAsync(TaskStore.InsertSql, ct, taskId, me, area, title, row.Note, minutes, Math.Min(30, minutes), false, due, null, priority, "google_tasks", null, null);
        await tx.ExecAsync(TaskImportStore.LinkSql, ct, me, row.Id, taskId);
        return taskId;
    }
}
