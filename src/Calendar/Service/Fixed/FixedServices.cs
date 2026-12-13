using Base.Core;
using Base.Service;
using Calendar.Google;

namespace Calendar.Fixed;

// Subscription links and birthdays as services (work package 3 of docs/migration-1.0.md). The person is c.UserId, never an input; every statement names the owner (DATA-03).
// A feed is fetched by Integrations/Fixed (FeedFetcher: the address is checked at every hop, at most three redirects, one megabyte, fifteen seconds, public addresses only); the services only decide when. What calls out to an outside address,
// or rebuilds the entries of a source in a transaction of its own, is an Execute service (SVC-01: nothing may sit in an open transaction while a server far away is waited for). stopgap (as in the plan services): the replacing of a source's
// entries holds the source's lock in a transaction of the store; the Google package does not touch it (fixed dates never go to Google).

/// <summary>The person's subscription links (waste collection, holidays): name, host only, when it was read, its error and how many dates it gives. The address itself is a secret and is never shown.</summary>
[NoTool("feed addresses are private")]
public sealed class ReadFixedSources(FixedStore store) : Service<None, IReadOnlyList<SourceView>>
{
    public override ServiceInfo Info => new(Op.Read, "fixed.read");

    protected override async ValueTask<Result<IReadOnlyList<SourceView>>> Run(Call<None> c) =>
        (await c.Sql.QueryAsync(FixedStore.ListSql, store.ReadSource, c.Ct, c.UserId)).Select(SourceView.From).ToList();
}

/// <summary>
/// Adds a link (at most <see cref="FixedStore.MaxSources"/> per person, one every three seconds). The link is tried first: one that does not give a calendar is told at once (<c>fixed.not_calendar</c>, <c>fixed.too_large</c>,
/// <c>fixed.bad_redirect</c> ...) and not kept. Execute: it calls an outside address, and its dates are written by the store in a transaction of its own.
/// </summary>
[NoTool("a feed address makes the server call out: SSRF, owner only")]
public sealed class AddFixedSource(FixedStore store, FixedService service, FeedHttp http, Throttle throttle) : Service<SourceInput, SourceView>
{
    public override ServiceInfo Info => new(Op.Execute, "fixed.write");

    protected override Error? Validate(SourceInput input) => FixedRules.Source(input, http.AllowLocal).V.Error;

    protected override async ValueTask<Result<SourceView>> Run(Call<SourceInput> c)
    {
        var (_, title, url) = FixedRules.Source(c.In, http.AllowLocal);
        if (await store.CountAsync(c.UserId, c.Ct) >= FixedStore.MaxSources) return Error.Conflict("fixed.too_many", "That is enough links.");
        if (throttle.Check(c.UserId, "fixed-add", TimeSpan.FromSeconds(FixedRules.AddSeconds)) is > 0 and var wait) return Error.TooMany(wait);
        List<Occurrence> items;
        try { items = await service.CheckAsync(url, c.UserId, c.Ct); }               // try it before it is kept: a link that does not work is told at once
        catch (FeedException e) { return Error.Invalid("fixed." + e.Code, "The link did not give a calendar."); }
        var id = await store.AddAsync(c.UserId, title, url, c.Ct);
        await service.RefreshAsync((await store.FindAsync(c.UserId, id, c.Ct))!, c.Ct, items);          // the feed just read is used, not fetched and read again
        c.Wrote();
        return SourceView.From((await store.FindAsync(c.UserId, id, c.Ct))!);
    }
}

/// <summary>Changes a link: the name, and the address when one is given (then it is throttled and tried like a new one; the old address and its state stay when the new one fails). One of another person is not found.</summary>
[NoTool("a feed address makes the server call out: SSRF, owner only")]
public sealed class UpdateFixedSource(FixedStore store, FixedService service, FeedHttp http, Throttle throttle) : Service<UpdateSourceInput, SourceView>
{
    public override ServiceInfo Info => new(Op.Execute, "fixed.write");

    protected override Error? Validate(UpdateSourceInput input) => FixedRules.SourceChange(input, http.AllowLocal).V.Error;

    protected override async ValueTask<Result<SourceView>> Run(Call<UpdateSourceInput> c)
    {
        var (_, title, url) = FixedRules.SourceChange(c.In, http.AllowLocal);
        if (await store.FindAsync(c.UserId, c.In.Id, c.Ct) is null) return Error.NotFound();
        List<Occurrence>? items = null;
        if (url is not null)           // a new link is treated like a new one: throttled, tried before it is kept
        {
            if (throttle.Check(c.UserId, "fixed-add", TimeSpan.FromSeconds(FixedRules.AddSeconds)) is > 0 and var wait) return Error.TooMany(wait);
            try { items = await service.CheckAsync(url, c.UserId, c.Ct); }
            catch (FeedException e) { return Error.Invalid("fixed." + e.Code, "The link did not give a calendar."); }
        }
        if (await store.UpdateAsync(c.UserId, c.In.Id, title, url, c.Ct) == 0) return Error.NotFound();
        if (items is not null) await service.RefreshAsync((await store.FindAsync(c.UserId, c.In.Id, c.Ct))!, c.Ct, items);
        c.Wrote();
        return SourceView.From((await store.FindAsync(c.UserId, c.In.Id, c.Ct))!);
    }
}

/// <summary>Removes a link; its dates disappear with it (nothing else is changed). One of another person, or one that does not exist, is not found.</summary>
[NoTool("delete; feeds are the person's setting")]
public sealed class DeleteFixedSource : Service<Guid, None>
{
    public override ServiceInfo Info => new(Op.Write, "fixed.write") { Danger = Danger.Dangerous };

    protected override async ValueTask<Result<None>> Run(Call<Guid> c) =>
        await c.Tx.ExecAsync(FixedStore.DeleteSourceSql, c.Ct, c.UserId, c.In) == 1 ? new None() : Error.NotFound();
}

/// <summary>Reads a link again now (one read per thirty seconds per person). A failure is kept on the link (<c>Error</c>) and answered as the link; one of another person is not found. Execute: it calls an outside address.</summary>
[NoTool("calls an outside address")]
public sealed class RefreshFixedSource(FixedStore store, FixedService service, Throttle throttle) : Service<Guid, SourceView>
{
    public override ServiceInfo Info => new(Op.Execute, "fixed.write");

    protected override async ValueTask<Result<SourceView>> Run(Call<Guid> c)
    {
        if (await store.FindAsync(c.UserId, c.In, c.Ct) is not { } row) return Error.NotFound();
        if (throttle.Check(c.UserId, "fixed-refresh", TimeSpan.FromSeconds(FixedRules.RefreshSeconds)) is > 0 and var wait) return Error.TooMany(wait);
        await service.RefreshAsync(row, c.Ct);
        c.Wrote();
        return SourceView.From((await store.FindAsync(c.UserId, c.In, c.Ct))!);
    }
}

/// <summary>The person's birthdays (name, day, month and, if known, the year), in the order of the year. They show in the day and week view as dates, with the age when the year is known.</summary>
[Tool]
public sealed class ReadFixedBirthdays : Service<None, IReadOnlyList<BirthdayRow>>
{
    public override ServiceInfo Info => new(Op.Read, "fixed.read");

    protected override async ValueTask<Result<IReadOnlyList<BirthdayRow>>> Run(Call<None> c) =>
        await c.Sql.QueryAsync(FixedStore.BirthdaysSql, FixedStore.ReadBirthday, c.Ct, c.UserId);
}

/// <summary>Adds a birthday (at most <see cref="FixedStore.MaxBirthdays"/> per person, one change a second); the dates of all the birthdays are made again. 29 February is allowed. Execute: the dates are rebuilt by the store in a transaction of its own.</summary>
[NoTool("personal dates of others: the person enters them")]
public sealed class AddFixedBirthday(FixedStore store, FixedService service, Throttle throttle) : Service<BirthdayInput, BirthdayRow>
{
    public override ServiceInfo Info => new(Op.Execute, "fixed.write");

    protected override Error? Validate(BirthdayInput input) => FixedRules.Birthday(input.Name, input.Month, input.Day, input.Year).V.Error;

    protected override async ValueTask<Result<BirthdayRow>> Run(Call<BirthdayInput> c)
    {
        if (throttle.Check(c.UserId, "birthday", TimeSpan.FromSeconds(FixedRules.BirthdaySeconds)) is > 0 and var slow) return Error.TooMany(slow);
        var (_, name, month, day, year) = FixedRules.Birthday(c.In.Name, c.In.Month, c.In.Day, c.In.Year);
        if (await store.BirthdayCountAsync(c.UserId, c.Ct) >= FixedStore.MaxBirthdays) return Error.Conflict("fixed.too_many", "That is enough birthdays.");
        var id = await store.AddBirthdayAsync(c.UserId, name, month, day, year, c.Ct);
        await service.RebuildBirthdaysAsync(c.UserId, c.Ct);
        c.Wrote();
        return new BirthdayRow(id, name, month, day, year);
    }
}

/// <summary>Changes a birthday: all the values it has afterwards. One of another person, or one that does not exist, is not found.</summary>
[NoTool("personal dates of others: the person enters them")]
public sealed class UpdateFixedBirthday(FixedStore store, FixedService service, Throttle throttle) : Service<UpdateBirthdayInput, BirthdayRow>
{
    public override ServiceInfo Info => new(Op.Execute, "fixed.write");

    protected override Error? Validate(UpdateBirthdayInput input) => FixedRules.Birthday(input.Name, input.Month, input.Day, input.Year).V.Error;

    protected override async ValueTask<Result<BirthdayRow>> Run(Call<UpdateBirthdayInput> c)
    {
        if (throttle.Check(c.UserId, "birthday", TimeSpan.FromSeconds(FixedRules.BirthdaySeconds)) is > 0 and var slow) return Error.TooMany(slow);
        var (_, name, month, day, year) = FixedRules.Birthday(c.In.Name, c.In.Month, c.In.Day, c.In.Year);
        if (await store.UpdateBirthdayAsync(c.UserId, c.In.Id, name, month, day, year, c.Ct) == 0) return Error.NotFound();
        await service.RebuildBirthdaysAsync(c.UserId, c.Ct);
        c.Wrote();
        return new BirthdayRow(c.In.Id, name, month, day, year);
    }
}

/// <summary>Deletes a birthday; its dates disappear. One of another person, or one that does not exist, is not found.</summary>
[NoTool("delete")]
public sealed class DeleteFixedBirthday(FixedStore store, FixedService service, Throttle throttle) : Service<Guid, None>
{
    public override ServiceInfo Info => new(Op.Execute, "fixed.write") { Danger = Danger.Dangerous };

    protected override async ValueTask<Result<None>> Run(Call<Guid> c)
    {
        if (throttle.Check(c.UserId, "birthday", TimeSpan.FromSeconds(FixedRules.BirthdaySeconds)) is > 0 and var slow) return Error.TooMany(slow);
        if (!await store.DeleteBirthdayAsync(c.UserId, c.In, c.Ct)) return Error.NotFound();
        await service.RebuildBirthdaysAsync(c.UserId, c.Ct);
        c.Wrote();
        return new None();
    }
}
