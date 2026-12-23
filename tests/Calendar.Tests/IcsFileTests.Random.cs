using System.Text.Json.Nodes;
using Base.Core;
using Base.Data;
using Calendar.Entries;
using Calendar.Services;

namespace Calendar.Tests;

/// <summary>
/// Short random sequences over one series with changed dates and two single entries: read a file (new, older or the same; broken off after any batch), the person edits, deletes and restores, imports are taken back (broken off too).
/// After every act: no date of a series twice, no hole in a living series, nothing the person typed is lost, and taking back twice is taking back once.
/// </summary>
public partial class IcsFileTests
{
    private static readonly string[] Dates = ["20270104", "20270111", "20270118", "20270125"];

    private sealed record Version(string Text, HashSet<string> Excluded);

    /// <summary>Version k of the file: every date of the series as the rule says, changed, cancelled or taken out, decided by chance; a higher k is newer.</summary>
    private static Version Make(Random r, int k)
    {
        var excluded = new HashSet<string>();
        var events = new List<string>();
        var taken = new List<string>();
        foreach (var date in Dates.Skip(1))
            switch (r.Next(5))
            {
                case 0: events.Add(Event("s", "C" + date + " v" + k, date + "T140000Z", date + "T150000Z", "RECURRENCE-ID:" + date + "T100000Z", "SEQUENCE:" + k)); break;
                case 1: events.Add(Event("s", "gone", date + "T140000Z", date + "T150000Z", "RECURRENCE-ID:" + date + "T100000Z", "STATUS:CANCELLED", "SEQUENCE:" + k)); excluded.Add(date); break;
                case 2: taken.Add("EXDATE:" + date + "T100000Z"); excluded.Add(date); break;
            }
        var series = Event("s", "S v" + (r.Next(2) == 0 ? k : 0), "20270104T100000Z", "20270104T110000Z", ["RRULE:FREQ=WEEKLY;COUNT=4", "SEQUENCE:" + k, .. taken]);
        var singles = new[] { Event("a", "A v" + (r.Next(2) == 0 ? k : 0), "20270201T100000Z", "20270201T110000Z", "SEQUENCE:" + k), Event("b", "B", "20270202T100000Z", "20270202T110000Z", "SEQUENCE:" + k) };
        return new Version(File([series, .. events, .. singles.Take(1 + r.Next(2))]), excluded);
    }

    private sealed record Row(Guid Id, string Title, bool Alive, string? Recur, string[] Exdates, string Uid, string Rid);

    private static Task<List<Row>> Rows(World w) => w.Db.Data.QueryAsync("""
        select e.id, e.title, e.deleted_at is null, e.recur, array(select to_char(d, 'YYYYMMDD') from unnest(e.exdates) d order by d), coalesce(i.uid, ''), coalesce(i.rid, '')
        from entry e left join import_entry i on i.entry_id = e.id where e.user_id = $1 order by e.id
        """, r => new Row(r.GetGuid(0), r.GetString(1), r.GetBoolean(2), r.IsDBNull(3) ? null : r.GetString(3), r.GetFieldValue<string[]>(4), r.GetString(5), r.GetString(6)), Ct, w.Anna.Id);

    [Fact]
    public async Task Random_sequences_keep_every_date_once_and_nothing_of_the_persons_lost()
    {
        await using var w = await StartAsync();
        var sequences = int.TryParse(Environment.GetEnvironmentVariable("ICS_SEQUENCES"), out var set) ? set : 300;
        var from = int.TryParse(Environment.GetEnvironmentVariable("ICS_SEED"), out var seed) ? seed : 1;
        for (var s = from; s < from + sequences; s++) await Sequence(w, s);
    }

    private static async Task Sequence(World w, int seed)
    {
        var r = new Random(seed);
        await w.Db.Data.ExecAsync("delete from import_run", Ct);
        await w.Db.Data.ExecAsync("delete from entry", Ct);
        await w.Db.Data.ExecAsync("delete from outbox", Ct);
        var versions = new List<Version>();
        var excluded = new HashSet<string>();          // by any file read so far
        var removedByPerson = new HashSet<string>();   // changed dates the person deleted
        var mine = new Dictionary<Guid, string>();
        var trace = new List<string>();
        var typed = 0;

        var own = new HashSet<Guid>();          // entries the person typed here
        var exports = 0;

        for (var act = 0; act < 10; act++)
        {
            var rows = await Rows(w);
            var pick = act == 0 ? 0 : r.Next(13);
            if (pick == 10)
            {
                var title = "own " + (++typed);
                var day = "2027-03-" + (1 + r.Next(28)).ToString("00");
                trace.Add("add " + title);
                var made = Ok(await w.Anna.Run(w.Svc<AddEntry>(), new AddEntryInput(title, day + "T10:00:00Z", day + "T11:00:00Z")));
                own.Add(made.Id);
                mine[made.Id] = title;
            }
            else if (pick == 11 && rows.Any(x => x.Alive))
            {
                // a file of the person's own: it is read in later like any other; the dates it takes out count as a file's
                if (rows.FirstOrDefault(x => x.Alive && x.Uid == "s" && x.Rid.Length == 0) is { } out_) excluded.UnionWith(out_.Exdates.Where(d => !rows.Any(x => x.Alive && x.Uid == "s" && x.Rid == d)));
                versions.Add(new Version(await w.Export(w.Anna), []));
                exports++;
                trace.Add("export as v" + versions.Count);
            }
            else if (pick == 12 && exports > 0)
            {
                var last = versions.Count - 1;
                var k = versions.FindLastIndex(v => v.Text.Contains("@calendar") || v.Text.Contains("-//Calendar//Export"));
                trace.Add($"read the export v{k + 1}");
                await w.Import(w.Anna, versions[k].Text);
            }
            else if (pick <= 3)
            {
                if (versions.Count == 0 || r.Next(2) == 0) versions.Add(Make(r, versions.Count + 1));
                var k = r.Next(3) == 0 ? r.Next(versions.Count) : versions.Count - 1;
                excluded.UnionWith(versions[k].Excluded);
                var preview = await w.Look(w.Anna, versions[k].Text);
                var draft = w.Drafts.Take(w.Anna.Id, preview.Token)!;
                draft.Batch = 1 + r.Next(3);
                var stop = r.Next(3) == 0 ? 1 + r.Next(2) : int.MaxValue;
                trace.Add($"read v{k + 1} batch {draft.Batch}{(stop == int.MaxValue ? "" : " stop after " + stop)}\n{versions[k].Text}");
                for (var n = 0; n < stop; n++) if (Ok(await w.Anna.Run(w.Svc<ImportStep>(), draft)).Remaining == 0) break;
            }
            else if (pick == 4 && rows.Where(x => x.Alive).ToList() is { Count: > 0 } editable)
            {
                var row = editable[r.Next(editable.Count)];
                var title = "mine " + (++typed);
                trace.Add($"edit '{row.Title}' -> {title}");
                await w.Db.Data.ExecAsync("update entry set title = $2 where id = $1", Ct, row.Id, title);
                mine[row.Id] = title;
            }
            else if (pick == 5 && rows.Where(x => x.Alive).ToList() is { Count: > 0 } living)
            {
                var row = living[r.Next(living.Count)];
                trace.Add($"delete '{row.Title}' {row.Rid}");
                Ok(await w.Anna.Run(w.Svc<DeleteEntry>(), row.Id));
                if (row.Rid.Length > 0) removedByPerson.Add(row.Rid);
            }
            else if (pick == 6 && rows.Where(x => !x.Alive).ToList() is { Count: > 0 } binned)
            {
                var row = binned[r.Next(binned.Count)];
                trace.Add($"restore '{row.Title}' {row.Rid}");
                await w.Anna.Run(w.Svc<UndoDelete>(), new UndoDeleteInput(row.Id, null));
            }
            else
            {
                var runs = await w.Db.Data.QueryAsync("select id from import_run where user_id = $1 and undone_at is null order by at, id", x => x.GetGuid(0), Ct, w.Anna.Id);
                if (runs.Count == 0) continue;
                var run = runs[r.Next(runs.Count)];
                var batch = 1 + r.Next(3);
                var stop = r.Next(3) == 0;
                trace.Add($"take back run {runs.IndexOf(run)} batch {batch}{(stop ? " stop after one" : "")}");
                UndoImportProgress done;
                do done = Ok(await w.Anna.Run(w.Svc<UndoImport>(), new UndoImportInput(run, batch)));
                while (!stop && done.Remaining > 0);
                if (!stop)
                {
                    var once = await Rows(w);
                    Ok(await w.Anna.Run(w.Svc<UndoImport>(), new UndoImportInput(run, batch)));
                    Check(Same(once, await Rows(w)), "taking back twice is not the same as once");
                }
            }
            await Invariants();
        }

        static bool Same(List<Row> a, List<Row> b) => a.Count == b.Count && a.Zip(b).All(p => p.First.Id == p.Second.Id && p.First.Title == p.Second.Title && p.First.Alive == p.Second.Alive && p.First.Exdates.SequenceEqual(p.Second.Exdates));

        void Check(bool ok, string what)
        {
            if (!ok) Assert.Fail($"seed {seed}: {what}\n{string.Join('\n', trace)}");
        }

        async Task Invariants()
        {
            var rows = await Rows(w);
            var alive = rows.Where(x => x.Alive).ToList();
            foreach (var row in alive) Check(row.Uid.Length > 0 || own.Contains(row.Id), "an entry nobody knows by UID: " + row.Title);
            foreach (var g in alive.Where(x => x.Uid.Length > 0).GroupBy(x => (x.Uid, x.Rid))) Check(g.Count() == 1, $"twice: {g.Key.Uid} {g.Key.Rid}");
            if (alive.FirstOrDefault(x => x.Uid == "s" && x.Rid.Length == 0 && x.Recur is not null) is { } series)
            {
                var changed = alive.Where(x => x.Uid == "s" && x.Rid.Length > 0).Select(x => x.Rid).ToHashSet();
                foreach (var date in changed) Check(series.Exdates.Contains(date), "a date shows twice: " + date);
                // a changed date that is in the bin is no hole: the person brings it back from there, or by reading the file again
                var binned = rows.Where(x => !x.Alive && x.Uid == "s" && x.Rid.Length > 0).Select(x => x.Rid).ToHashSet();
                foreach (var date in series.Exdates) Check(changed.Contains(date) || excluded.Contains(date) || removedByPerson.Contains(date) || binned.Contains(date), "a hole in the series: " + date);
            }
            foreach (var (id, title) in mine) Check(rows.FirstOrDefault(x => x.Id == id)?.Title == title, "the person's text is lost: " + title);
        }
    }
}
