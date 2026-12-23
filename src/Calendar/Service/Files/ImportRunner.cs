using Base.Service;
using Base.Web;
using Microsoft.Extensions.Hosting;

namespace Calendar.Services;

/// <summary>
/// "Einlesen" and taking an import back, once started, run to their end in the app, not on the person's request: a page left or a lost connection changes nothing, only the app's own stopping does (ARCHITECTURE.md 3.12). One import
/// and one take back per run at a time for a person; a second tap finds the running one. Each batch is a call of its service like any other (its own scope and transaction, the person's session and right checked), and the progress is
/// a job of base's (<see cref="JobRuns"/>), which the page shows. What was done is in the database batch by batch, so a stop in the middle is told as it is.
/// </summary>
public sealed class ImportRunner(IServiceScopeFactory scopes, IHostApplicationLifetime life, JobRuns jobs, ILogger<ImportRunner> log)
{
    public const string JobKind = "calendar.import", StepKey = "write";

    public sealed class Work
    {
        public required long Job { get; init; }
        /// <summary>Of an import: the token of its preview. Of a take back: empty.</summary>
        public string Token { get; init; } = "";
        public ImportDraft? Draft { get; init; }
        public Guid? UndoRun { get; init; }
        public Task Task { get; set; } = Task.CompletedTask;
        public ImportProgress? Result { get; set; }
        public int Kept { get; set; }
        public bool Failed { get; set; }
        public bool Running => !Task.IsCompleted;
        /// <summary>The run of the journal this work writes or takes back; an import has none before its first write.</summary>
        public Guid? Run => UndoRun ?? Draft?.RunId;
    }

    private readonly Dictionary<(Guid User, string What), Work> _work = [];
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>The person's import, running or the last one.</summary>
    public Work? Import(Guid userId) { lock (_work) return _work.GetValueOrDefault((userId, "import")); }

    /// <summary>The runs of the journal the person has work on right now.</summary>
    public (HashSet<Guid> Importing, HashSet<Guid> Undoing) Busy(Guid userId)
    {
        lock (_work)
        {
            var running = _work.Where(w => w.Key.User == userId && w.Value.Running).Select(w => w.Value).ToList();
            return (running.Where(w => w.UndoRun is null && w.Run is not null).Select(w => w.Run!.Value).ToHashSet(), running.Where(w => w.UndoRun is not null).Select(w => w.UndoRun!.Value).ToHashSet());
        }
    }

    /// <summary>Starts the import of a preview, or answers the one that runs (then nothing is started). Null: the preview is gone.</summary>
    public async Task<Work?> StartImportAsync(Caller caller, ClientInfo client, ImportDrafts drafts, string token, string title)
    {
        await _gate.WaitAsync();
        try
        {
            var last = Import(caller.UserId);
            if (last is { Running: true }) return last;
            if (drafts.Take(caller.UserId, token) is not { } draft) return last?.Token == token ? last : null;
            var work = new Work { Job = await jobs.StartAsync(JobKind, title, [new(StepKey, 1)], actor: caller.UserId.ToString()), Token = token, Draft = draft };
            Start(caller.UserId, "import", work, caller, client, async (rs, provider, ct) =>
            {
                var result = await rs.Run(provider.GetRequiredService<ImportStep>(), draft, ct);
                if (!result.Ok) return null;
                work.Result = result.Value;
                return (result.Value.Remaining, draft.Next, draft.File.Items.Count);
            });
            return work;
        }
        finally { _gate.Release(); }
    }

    /// <summary>Starts taking a run back (also one that was broken off: it goes on), or answers the take back of it that runs.</summary>
    public async Task<Work> StartUndoAsync(Caller caller, ClientInfo client, Guid run, string title)
    {
        await _gate.WaitAsync();
        try
        {
            var what = "undo:" + run.ToString("N");
            lock (_work) if (_work.GetValueOrDefault((caller.UserId, what)) is { Running: true } running) return running;
            var work = new Work { Job = await jobs.StartAsync(JobKind, title, [new(StepKey, 1)], actor: caller.UserId.ToString()), UndoRun = run };
            var total = 0;
            Start(caller.UserId, what, work, caller, client, async (rs, provider, ct) =>
            {
                var result = await rs.Run(provider.GetRequiredService<UndoImport>(), new UndoImportInput(run), ct);
                if (!result.Ok) return null;
                work.Kept = result.Value.Kept;
                total = Math.Max(total, result.Value.Total);
                return (result.Value.Remaining, total - result.Value.Remaining, total);
            });
            return work;
        }
        finally { _gate.Release(); }
    }

    private delegate Task<(int Remaining, long Done, long Total)?> Batch(RequestScope scope, IServiceProvider services, CancellationToken ct);

    private void Start(Guid userId, string what, Work work, Caller caller, ClientInfo client, Batch batch)
    {
        // nothing of the request flows into the work: it outlives it
        using (ExecutionContext.SuppressFlow()) work.Task = Task.Run(() => RunAsync(work, caller, client, batch));
        lock (_work) _work[(userId, what)] = work;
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
                if (await batch(rs, scope.ServiceProvider, stopping) is not { } done) { work.Failed = true; await jobs.EndAsync(work.Job, "failed", stopping); return; }
                await jobs.ProgressAsync(work.Job, StepKey, done.Done, done.Total, ct: stopping);
                if (done.Remaining == 0) break;
            }
            await jobs.StepAsync(work.Job, StepKey, "done", stopping);
            await jobs.EndAsync(work.Job, ct: stopping);
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { work.Failed = true; }          // the job is marked as interrupted at the next start
        catch (Exception e)
        {
            work.Failed = true;
            log.LogError("An import stopped: {Type}", e.GetType().Name);
            await jobs.EndAsync(work.Job, "failed", CancellationToken.None);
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
