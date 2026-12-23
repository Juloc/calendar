using Base.Core;
using Base.Data;
using Base.Service;
using Base.Web;
using Npgsql;
using Microsoft.Extensions.Hosting;

namespace Calendar.Services;

/// <summary>
/// "Einlesen" and taking an import back, once started, run to their end in the app, not on the person's request: a page left or a lost connection changes nothing, the app's own stopping does (ARCHITECTURE.md 3.12). One import at a
/// time for a person, and no take back of another line while it runs (nor an import while a take back runs): a later batch would bring back what was just taken. Each batch is a call of its service like any other (its own scope and
/// transaction), with the session the work was started in: a sign-out, a blocked person or a changed role stops it at the next batch, and the line says how far it came. The progress is a job of base's (<see cref="JobRuns"/>).
/// </summary>
public sealed class ImportRunner(IServiceScopeFactory scopes, IHostApplicationLifetime life, JobRuns jobs, NpgsqlDataSource db, TimeProvider clock, ILogger<ImportRunner> log)
{
    public const string JobKind = "calendar.import", StepKey = "write";
    /// <summary>How long a finished work is remembered, for the page that shows its result.</summary>
    public static readonly TimeSpan Remember = TimeSpan.FromMinutes(30);

    public sealed class Work
    {
        public required long Job { get; init; }
        /// <summary>Of an import: the token of its preview. Of a take back: empty.</summary>
        public string Token { get; init; } = "";
        /// <summary>The entries of the file while they are being written; dropped when the work is over.</summary>
        public ImportDraft? Draft { get; set; }
        public Guid? UndoRun { get; init; }
        /// <summary>The line of the journal an import writes into; none before its first write.</summary>
        public Guid? ImportRun { get; set; }
        public Task Task { get; set; } = Task.CompletedTask;
        public ImportProgress? Result { get; set; }
        /// <summary>Entries gone through by batches that stand, of how many.</summary>
        public long Done { get; set; }
        public long Total { get; set; }
        public int Kept { get; set; }
        /// <summary>Why it did not reach the end, as the key of a text; null while it runs and when it did.</summary>
        public string? Why { get; set; }
        public DateTimeOffset? Finished { get; set; }
        public bool Running => Finished is null;
        public Guid? Run => UndoRun ?? Draft?.RunId ?? ImportRun;
    }

    private readonly Dictionary<(Guid User, string What), Work> _work = [];
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Under the lock of <c>_work</c>: what is over for long is forgotten.</summary>
    private void Forget()
    {
        var before = clock.GetUtcNow() - Remember;
        foreach (var key in _work.Where(w => w.Value.Finished < before).Select(w => w.Key).ToList()) _work.Remove(key);
    }

    /// <summary>The person's import, running or the last one.</summary>
    public Work? Import(Guid userId) { lock (_work) { Forget(); return _work.GetValueOrDefault((userId, "import")); } }

    /// <summary>The runs of the journal the person has work on right now.</summary>
    public (HashSet<Guid> Importing, HashSet<Guid> Undoing) Busy(Guid userId)
    {
        lock (_work)
        {
            var running = _work.Where(w => w.Key.User == userId && w.Value.Running).Select(w => w.Value).ToList();
            return (running.Where(w => w.UndoRun is null && w.Run is not null).Select(w => w.Run!.Value).ToHashSet(), running.Where(w => w.UndoRun is not null).Select(w => w.UndoRun!.Value).ToHashSet());
        }
    }

    /// <summary>
    /// Starts the import of a preview, or answers the one of the same preview that runs or ran. <c>Refused</c> (the key of a text): something else runs, the preview is kept for later; or the preview is gone.
    /// </summary>
    public async Task<(Work? Work, string? Refused)> StartImportAsync(Caller caller, ClientInfo client, ImportDrafts drafts, string token, string title)
    {
        await _gate.WaitAsync();
        try
        {
            var last = Import(caller.UserId);
            if (last?.Token == token) return (last, null);
            if (last is { Running: true }) return (null, "files.busy_import");
            if (Busy(caller.UserId).Undoing.Count > 0) return (null, "files.busy_undo");
            if (drafts.Take(caller.UserId, token) is not { } draft) return (null, "files.gone");
            // the line it goes on writing into is settled now: taken back from here on, the import ends; taken back before, it is a new reading
            draft.RunId = (await db.QueryAsync(ImportMatch.OpenRunSql, r => (Guid?)r.GetGuid(0), default, caller.UserId, draft.CalendarId, draft.FileHash)).FirstOrDefault();
            var work = new Work { Job = await jobs.StartAsync(JobKind, title, [new(StepKey, 1)], actor: caller.UserId.ToString()), Token = token, Draft = draft, Total = draft.File.Items.Count };
            Start(caller.UserId, "import", work, caller, client, async (rs, provider, ct) =>
            {
                var result = await rs.Run(provider.GetRequiredService<ImportStep>(), draft, ct);
                if (!result.Ok) return result.Error!;
                work.Result = result.Value;
                work.ImportRun = draft.RunId;
                work.Done = draft.File.Items.Count - result.Value.Remaining;
                return null;
            });
            return (work, null);
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// Starts taking a run back (also one that was broken off: it goes on), or answers the take back of it that runs. Null: a file is being read into another line; take back afterwards. The line that is being written is taken back
    /// at once: its import ends at the next batch.
    /// </summary>
    public async Task<Work?> StartUndoAsync(Caller caller, ClientInfo client, Guid run, string title)
    {
        await _gate.WaitAsync();
        try
        {
            var what = "undo:" + run.ToString("N");
            lock (_work) if (_work.GetValueOrDefault((caller.UserId, what)) is { Running: true } running) return running;
            if (Import(caller.UserId) is { Running: true } importing && importing.Run != run) return null;
            var work = new Work { Job = await jobs.StartAsync(JobKind, title, [new(StepKey, 1)], actor: caller.UserId.ToString()), UndoRun = run };
            Start(caller.UserId, what, work, caller, client, async (rs, provider, ct) =>
            {
                var result = await rs.Run(provider.GetRequiredService<UndoImport>(), new UndoImportInput(run), ct);
                if (!result.Ok) return result.Error!;
                work.Kept = result.Value.Kept;
                work.Total = Math.Max(work.Total, result.Value.Total);
                work.Done = work.Total - result.Value.Remaining;
                return null;
            });
            return work;
        }
        finally { _gate.Release(); }
    }

    /// <summary>One batch: null when it stands (and the work says how far it is), else why it was refused.</summary>
    private delegate Task<Error?> Batch(RequestScope scope, IServiceProvider services, CancellationToken ct);

    private void Start(Guid userId, string what, Work work, Caller caller, ClientInfo client, Batch batch)
    {
        lock (_work) { Forget(); _work[(userId, what)] = work; }
        // nothing of the request flows into the work: it outlives it
        using (ExecutionContext.SuppressFlow()) work.Task = Task.Run(() => RunAsync(work, caller, client, batch));
    }

    private async Task RunAsync(Work work, Caller caller, ClientInfo client, Batch batch)
    {
        var stopping = life.ApplicationStopping;
        try
        {
            await jobs.StepAsync(work.Job, StepKey, "running", stopping);
            while (true)
            {
                await using var scope = scopes.CreateAsyncScope();
                var rs = scope.ServiceProvider.GetRequiredService<RequestScope>();
                rs.Enter();
                rs.SetClient(client);
                rs.UseCaller(caller);
                if (await batch(rs, scope.ServiceProvider, stopping) is { } refused)
                {
                    work.Why = refused.Kind switch { ErrorKind.NotFound => "files.why.calendar", ErrorKind.Unauthorized or ErrorKind.Forbidden => "files.why.access", _ => "files.why.error" };
                    await jobs.EndAsync(work.Job, "failed", stopping);
                    return;
                }
                await jobs.ProgressAsync(work.Job, StepKey, work.Done, work.Total, ct: stopping);
                if (work.Done >= work.Total) break;
            }
            await jobs.StepAsync(work.Job, StepKey, "done", stopping);
            await jobs.EndAsync(work.Job, ct: stopping);
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { work.Why = "files.why.stopped"; }          // the job is marked as interrupted at the next start
        catch (Exception e)
        {
            work.Why = "files.why.error";
            log.LogError("An import stopped: {Type}", e.GetType().Name);
            await jobs.EndAsync(work.Job, "failed", CancellationToken.None);
        }
        finally
        {
            work.ImportRun ??= work.Draft?.RunId;
            work.Draft = null;          // the file's entries are not kept beyond the work
            work.Finished = clock.GetUtcNow();
        }
    }
}

/// <summary>
/// What the progress bar of a running import asks (base's <c>JobPanel</c>): the events of one job as base writes them, for the person whose job it is and nobody else. The session and the right are checked before anything is read.
/// </summary>
public static class ImportProgressDoor
{
    public const string Path = "/settings/calendar-import/progress";

    public static void Map(IEndpointRouteBuilder app) => app.MapGet(Path, async (HttpContext ctx) =>
    {
        var services = ctx.RequestServices;
        var scope = services.GetRequiredService<RequestScope>();
        scope.Enter();
        scope.SetClient(services.GetRequiredService<IClientReader>().Read(ctx));
        ctx.Response.Headers.CacheControl = "no-store";
        var caller = await scope.ResolveCallerAsync(Cookies.ReadSession(services.GetRequiredService<AppId>(), ctx.Request).Value, ctx.RequestAborted);
        if (caller is null) { ctx.Response.StatusCode = StatusCodes.Status401Unauthorized; return; }
        if (!scope.Allows("entries.write")) { ctx.Response.StatusCode = StatusCodes.Status403Forbidden; return; }
        var jobs = services.GetRequiredService<JobRuns>();
        if (!long.TryParse(ctx.Request.Query["job"], out var id) || await jobs.FindAsync(id, ctx.RequestAborted) is not { Kind: ImportRunner.JobKind } run || run.Actor != caller.UserId.ToString())
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;          // another person's job is no job
            return;
        }
        await jobs.WriteAnswerAsync(ctx, id);
    });
}
