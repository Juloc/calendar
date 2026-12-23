using Base.Ui;

namespace Base.Web.Catalogue;

/// <summary>The parts of an updates page (the owner's design of 22 December 2026): the head with the count, the head of one update, the list of updates with its rows, and the step timeline. All data is made up.</summary>
internal static partial class CatalogueExamples
{
    [Example("Updates", "Update hero", "The head of an updates page: one picture with the count as a badge, the state in words, one line of why and, only while something runs, the meter of the whole run (UpdateHero). The four states are Ready, Running, Done (all current, a green check instead of the count) and Failed (some were put back). The head keeps its size in every state. The picture is the family's image of the app (ImageHref, a path of this server); without it a symbol tile is drawn.", typeof(UpdateHero), typeof(UpdateHeroState))]
    private static IComponent UpdateHeroes()
    {
        // show
        return new El(Tag.Div,
            new UpdateHero(UpdateHeroState.Ready, 8) { Why = "3 with a security fix · 1 restart needed · last looked today 01:30" },
            new UpdateHero(UpdateHeroState.Running, 3) { Percent = 42, Now = "Finance: Download · 30 of 72 MB", Why = "Your windows stay open." },
            new UpdateHero(UpdateHeroState.Done, 0) { Why = "All apps and machines are up to date." },
            new UpdateHero(UpdateHeroState.Failed, 1) { Why = "The old version runs again. It is tried again tonight." }).Class("stack");
        // an app: new UpdateHero(state, count) { Why = ..., Percent = ..., Now = ..., ImageHref = "/img/rechner.svg" }; the app writes it again while an update runs (inside a LiveRegion, or the page refreshes with NoScriptRefresh)
        // end
    }

    [Example("Updates", "Update head", "The head of the page of one update (UpdateHead): picture or symbol tile, the name large, \"from to\" and the machine, the tags (security, restart) and a ring with the percent and one small line. Not started shows a dash; running, done (ok) and failed (danger) have the same size. The name is no heading: the page's h1 stands elsewhere.", typeof(UpdateHead))]
    private static IComponent UpdateHeads()
    {
        // show
        static UpdateHead Head(int? percent, string ringText, string ringState = "") => new("Finance", "2.3.0") { From = "2.2.0", Where = "Home server", Security = true, Restart = true, Percent = percent, RingText = ringText, RingState = ringState };
        return new El(Tag.Div,
            Head(null, "ready"),
            Head(7, "step 2/5"),
            Head(100, "done", "ok"),
            Head(64, "failed", "danger")).Class("stack");
        // an app: new UpdateHead(app.Name, next) { From = now, Where = machine.Name, ImageHref = "/img/finance.svg", Percent = ..., RingText = ... }, written again while the update runs
        // end
    }

    [Example("Updates", "Update list", "The updates of one place (a machine or the apps) as rows (UpdateList with UpdateRow): picture, name as a link to the detail page, \"from to\" and size, tags (security, restart), and at the end the state, the white raised key \"Update\" (the owner's exception for this list only; on a phone the same action is the first line of the ⋮ menu) and the menu. A row that runs shows five step marks (set in, raised when done) with the words of the step now and its percent instead of the version line; every row is 64 px high in every state, so nothing moves when one starts. Done shows a green badge, Failed the step that failed and a badge that says it was put back. A place with nothing to do is the head alone with the tag \"up to date\" (Current).", typeof(UpdateList), typeof(UpdateRow), typeof(UpdateRowState))]
    private static IComponent UpdateLists()
    {
        // show
        (string Name, string Value)[] Go(string id) => [("update", id)];
        return new El(Tag.Div,
            new UpdateList([
                new UpdateRow("Finance", "/base/catalog") { Id = "finance", From = "2.2.0", To = "2.3.0", SizeBytes = 72_000_000, ActionAddress = "/base/catalog", ActionFields = Go("finance") },
                new UpdateRow("Jularr", "/base/catalog") { Id = "jularr", From = "1.8.0", To = "1.9.0", SizeBytes = 95_000_000, Security = true, ActionAddress = "/base/catalog", ActionFields = Go("jularr") },
                new UpdateRow("Docker app", "/base/catalog") { Id = "docker", From = "1.6.0", To = "1.6.1", SizeBytes = 61_000_000, Restart = true, State = UpdateRowState.Running, Step = 1, StepPercent = 40, Percent = 28, Now = "Download · 24 of 61 MB" },
                new UpdateRow("Notes", "/base/catalog") { Id = "notes", From = "3.0.1", To = "3.0.2", SizeBytes = 12_000_000, State = UpdateRowState.Failed, Step = 4, Now = "Check not green · the old version runs again" },
                new UpdateRow("Calendar", "/base/catalog") { Id = "calendar", From = "1.4.0", To = "1.5.0", State = UpdateRowState.Done },
            ]) { Title = "Home server", Subtitle = "Debian 13 · Docker" },
            new UpdateList([]) { Title = "Laptop", Subtitle = "Windows 11", Current = true }).Class("stack");
        // an app: new UpdateList(rows) { Title = machine.Name, Subtitle = ... }; a row is made from what the Rechner server knows (its agents and the Docker app): ActionAddress is its own post address with the id in ActionFields
        // end
    }

    [Example("Updates", "Update history", "The card \"Recently\" under the lists of an updates page (UpdateHistory with UpdatePast rows): picture or symbol tile, name and version, when, and a tag \"updated\" (green) or \"put back\" (amber). Without rows nothing is written.", typeof(UpdateHistory), typeof(UpdatePast))]
    private static IComponent UpdateHistories()
    {
        // show
        return new UpdateHistory([
            new UpdatePast("Calendar", "1.4.0", "yesterday · 03:12", false),
            new UpdatePast("Mail", "1.2.1", "20 Dec · 03:05", true),
            new UpdatePast("Home server", null, "19 Dec · 03:00", false) { Symbol = "monitor" },
        ]);
        // an app: new UpdatePast(name, version, when, putBack) { ImageHref = AppPictures.Href("calendar") }, with BaseAppOptions.AppPictures and the sets named in <BaseAppIcon>
        // end
    }

    [Example("Updates", "Update note", "The quiet line under the lists of an updates page (UpdateNote): a shield and one sentence of the app about what happens before and after an update.", typeof(UpdateNote))]
    private static IComponent UpdateNotes()
    {
        // show
        return new UpdateNote("Before every update what is needed is saved. If something goes wrong, the old version runs again.");
        // end
    }

    [Example("Updates", "Step timeline", "The five fixed steps of an update (backup, download, install, restart, check) as a vertical timeline (StepTimeline with a StepTimelineView): every step is its own set-in well with ALL its lines from the start (wait, done or failed per line), an optional meter with done, total and unit, a time per step and one result line with room for two lines, so no size changes between states. The step that runs is a raised white key with an accent edge, done marks are green and the track between them fills, a failed step is red. Written by the server from the view; with script the element asks the page's own server for the same view as JSON every 2 seconds and changes classes and text only; without script the page refreshes every 3 seconds while it runs. The three states below are made up (Live = false) and do not ask.", typeof(StepTimeline), typeof(StepTimelineView), typeof(TimelineStep), typeof(TimelineLine), typeof(TimelineMeter))]
    private static IComponent StepTimelines()
    {
        // show
        static TimelineStep Step(string key, string state, string what, int seconds = 0, TimelineMeter? meter = null, params TimelineLine[] lines) => new(key, state, what, lines, seconds, meter);
        var ready = new StepTimelineView("ready", [
            Step("backup", "wait", "The database and version 2.2.0 are saved", 0, null, new("Database copied · 120 MB"), new("Version 2.2.0 stays for 7 days")),
            Step("download", "wait", "The new image 2.3.0", 0, new(0, 72, "MB")),
            Step("install", "wait", "Finance 2.3.0 is set up", 0, null, new("Database brought up to date (3 steps)"), new("Container made new")),
            Step("restart", "wait", "Finance is out of reach for about 10 seconds", 0, null, new("Stopped"), new("Started")),
            Step("check", "wait", "Does the new version run right?", 0, null, new("Health check green"), new("Sign-in through JulOS works"), new("Version 2.3.0 reports in"))],
            "Ready · about 2 minutes, the old version stays as the way back");
        var running = new StepTimelineView("running", [
            Step("backup", "done", "The database and version 2.2.0 are saved", 14, null, new("Database copied · 120 MB", "done"), new("Version 2.2.0 stays for 7 days", "done")),
            Step("download", "running", "The new image 2.3.0", 22, new(30, 72, "MB")),
            Step("install", "wait", "Finance 2.3.0 is set up", 0, null, new("Database brought up to date (3 steps)"), new("Container made new")),
            Step("restart", "wait", "Finance is out of reach for about 10 seconds", 0, null, new("Stopped"), new("Started")),
            Step("check", "wait", "Does the new version run right?", 0, null, new("Health check green"), new("Sign-in through JulOS works"), new("Version 2.3.0 reports in"))],
            "Running · step 2 of 5 · Download");
        var failed = new StepTimelineView("failed", [
            Step("backup", "done", "The database and version 2.2.0 are saved", 14, null, new("Database copied · 120 MB", "done"), new("Version 2.2.0 stays for 7 days", "done")),
            Step("download", "done", "The new image 2.3.0", 40, new(72, 72, "MB")),
            Step("install", "done", "Finance 2.3.0 is set up", 31, null, new("Database brought up to date (3 steps)", "done"), new("Container made new", "done")),
            Step("restart", "done", "Finance is out of reach for about 10 seconds", 12, null, new("Stopped", "done"), new("Started", "done")),
            Step("check", "failed", "Does the new version run right?", 9, null, new("Health check not green", "failed"), new("Sign-in through JulOS works"), new("Version 2.3.0 reports in"))],
            "Put back · 2.2.0 runs again. A new try tonight.");
        return new El(Tag.Div,
            new Card("steptimeline.steps", new StepTimeline(ready, "/base/catalog") { Live = false }),
            new Card("steptimeline.steps", new StepTimeline(running, "/base/catalog") { Live = false }),
            new Card("steptimeline.steps", new StepTimeline(failed, "/base/catalog") { Live = false })).Class("stack");
        // in an app: the page writes new StepTimeline(view, "/updates/finance/state") and the app's own address answers  Results.Text(view.ToJson(), "application/json")  after it checked that the person may see this update; the view is made from what the agent or the Docker app reported
        // end
    }
}
