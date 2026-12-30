using Base.Accounts;
using Base.Core;
using Base.Data;
using Base.Service;
using Base.Web;
using Base.Web.Settings;
using Calendar.Ai;
using Calendar.Entries;
using Calendar.Fixed;
using Calendar.Google;
using Calendar.Plans;
using Calendar.Tasks;
using Calendar.Sync;

var builder = WebApplication.CreateSlimBuilder(args);
// Google: the real addresses, unless the stand-in is switched on (tests and local runs; never in the production Compose file, see docs/DECISIONS.md). Two switches, both only in the Development environment and only from the environment:
// the base's (BASE_OUTSIDE_STANDIN: the sign-in, the tokens, the revoke) and this app's (CALENDAR_GOOGLE_STANDIN: the Calendar API answers). The app's alone is refused: its answers need the tokens of the base's.
var outsideStandIn = OutsideStandInGuard.From(builder.Configuration["BASE_OUTSIDE_STANDIN"], builder.Environment);
var standIn = Environment.GetEnvironmentVariable("CALENDAR_GOOGLE_STANDIN") == "1" && builder.Environment.IsDevelopment();
if (standIn && !outsideStandIn.On) throw new InvalidOperationException("CALENDAR_GOOGLE_STANDIN needs BASE_OUTSIDE_STANDIN (the base's stand-in for the sign-in and the tokens).");
var urls = standIn ? GoogleUrls.StandIn(outsideStandIn.Origin!) : GoogleUrls.Real;
// The one place where the app says what it is (read by /api/about, the sign-in pages and the people management).
builder.AddBase(new BaseAppOptions("calendar", "Calendar", typeof(Program).Assembly)
{
    LocalName = new Localized("Calendar", "Kalender"),
    Description = new Localized("The plan of the day: reads the family's calendars and writes realistic blocks into a calendar of its own.",
        "Der Plan des Tages: liest die Kalender der Familie und schreibt realistische Blöcke in einen eigenen Kalender."),
    Icon = "clock",
    AccentHue = 255,                                 // blue; the same value as --accent-hue in Assets/app.css (COLOR-01)
    Start = "/",
    // the places (SHELL-01): the calendar (all its views), the routines and the changes; the settings are the foot place (the ⋮ menu of a phone)
    Places =
    [
        new("/", "nav.calendar", "calendar", "entries.read", Also: ["/entries", "/words", "/date", "/search"]),      // the pages of one entry, of the quick words and of the date belong to the calendar
        new("/plan", "nav.routines", "check-circle", "plans.read", Also: ["/routines"]),      // the routine pages (/routines/new, /routines/{id}) keep "Routines" marked
        new("/changes", "nav.changes", "activity", "plans.read"),
        new("/settings", "nav.settings", "sliders", "plans.read", Foot: true),      // the list of the areas; the base's own settings pages lead back here
        // the app's settings areas (decision 859), before the base's own in the group of the person
        new("/settings/google", "set.google", "calendar", "plans.read", Also: ["/settings/calendars", "/settings/calendar-export", "/settings/calendar-import"], MenuOnly: true, SettingsGroup: "settings.group.person", SubKey: "set.google_sub"),
        new("/settings/fixed", "fixed.title", "bookmark", "fixed.read", MenuOnly: true, SettingsGroup: "settings.group.person", SubKey: "set.fixed_sub"),
        new("/settings/day", "set.day", "clock", "plans.read", MenuOnly: true, SettingsGroup: "settings.group.person", SubKey: "set.day_sub"),
    ],
    Roles =
    [
        new AppRole("admin", new Localized("Administrator", "Administration")),
        new AppRole("member", new Localized("Member", "Mitglied"), ["entries.read", "entries.write", "plans.read", "plans.write", "fixed.read", "fixed.write", "keys.read", "keys.write"]),
    ],
    // attachments of entries (ARCHITECTURE 3.13): base's file store without links, and base's pick with "save in Files"
    Files = new FilesOptions { Share = false },
    FilePick = new FilePickOptions(),
    Widgets = Calendar.Pages.CalendarWidgetList.All,
    AiTab = new AiAppTab(Calendar.Pages.AiCalendarPage.Address, "set.ai_tab", "calendar"),      // the AI area (base) with the app's own tab first
    RawDoors = [new RawDoor("GET", Calendar.Services.ImportProgressDoor.Path, DoorProof.Session)],
    Migrations = [MigrationSet.FromAssembly(typeof(Program).Assembly, "app")],
    Settings = [SettingRule.TextList(OwnAddresses.Key, SettingScope.Instance, 20, 253, OwnAddresses.ItemOk)],
    Doors = [new ApiDoor("/api/v1", ctx => ctx.RequestServices.GetRequiredService<AppKeys>().CheckAsync(ctx), 64 << 10)],
    // the person's Google account is the base's outside account (sign-in, tokens, revoke); the app keeps only its calendar calls and its sync (docs/ARCHITECTURE.md)
    Outside = new OutsideOptions([GoogleProvider.Of(urls)]),
});

builder.Services.AddSingleton<IFileSaveSource, Calendar.Services.EntryFileSaveSource>();
builder.Services.AddSingleton<Calendar.Search.CalendarSearchSource>();          // the calendar in base's search (decision 398) and on /search
builder.Services.AddSingleton<Base.Web.Desk.ISearchSource>(sp => sp.GetRequiredService<Calendar.Search.CalendarSearchSource>());
builder.Services.AddSingleton(urls);
builder.Services.AddSingleton(GoogleHttp.Create());
builder.Services.AddSingleton(sp => new GoogleClient(sp.GetRequiredService<GoogleHttp>().Client, sp.GetRequiredService<GoogleUrls>()));
if (standIn) builder.Services.AddSingleton<GoogleStandIn>();
builder.Services.AddSingleton<OwnAddresses>();
builder.Services.AddSingleton(sp => FeedHttp.Create(standIn, sp.GetRequiredService<OwnAddresses>().IsOwnAsync));
builder.Services.AddSingleton<FeedFetcher>();
builder.Services.AddSingleton<FixedStore>();
builder.Services.AddSingleton<FixedService>();
builder.Services.AddSingleton<FixedWorker>();
builder.Services.AddBinPurge("entry", "routine");          // deleted entries stay 30 days (the Undo of the toast, P4), then base removes them (DATA-03: its rows are the owner's)
builder.Services.AddHostedService(sp => sp.GetRequiredService<FixedWorker>());
builder.Services.AddSingleton<Calendar.Plans.RoutineStore>();
builder.Services.AddSingleton<Calendar.Plans.PlanStore>();
builder.Services.AddSingleton<Calendar.Plans.PlanService>();
builder.Services.AddSingleton<Calendar.Plans.OverviewStore>();
builder.Services.AddSingleton<Calendar.Plans.OverviewService>();
builder.Services.AddSingleton<Calendar.Reminders.ReminderStore>();
builder.Services.AddSingleton<Calendar.Reminders.ReminderWorker>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Calendar.Reminders.ReminderWorker>());
builder.Services.AddSingleton(Calendar.TodoLine.TodoHttp.Create());
builder.Services.AddSingleton<Calendar.TodoLine.TodoClient>();
builder.Services.AddSingleton<Calendar.TodoLine.TodoLink>();
builder.Services.AddSingleton<Calendar.TodoLine.TodoStore>();
builder.Services.AddSingleton<Calendar.TodoLine.TodoSyncWorker>();
builder.Services.AddSingleton<Calendar.TodoLine.TodoTicks>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Calendar.TodoLine.TodoSyncWorker>());
builder.Services.AddSingleton<Calendar.Notices.NoticeStore>();
builder.Services.AddSingleton<Calendar.Notices.DayNotices>();
builder.Services.AddSingleton<Base.Web.IPersonCard, Calendar.Pages.CalendarPersonCard>();          // base's person page (decision 866)
builder.Services.AddSingleton<Calendar.Plans.PlanWorker>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Calendar.Plans.PlanWorker>());
builder.Services.AddSingleton<Calendar.Tasks.AppKeys>();
builder.Services.AddSingleton<Base.Accounts.IAccessEnding, Calendar.Tasks.CalendarAccessEnding>();          // the keys for other apps end with the access (C-32)
builder.Services.AddHttpContextAccessor();
builder.Services.AddSingleton<Calendar.Tasks.AppDoor>();                  // who stands behind the key of a request to /api/v1 (set by the check of the door)
builder.Services.AddSingleton<Calendar.Ai.AiContext>();
// the task of the AI, told to the gateway so that its owner can choose a model for each (AI-01)
builder.Services.AddAiPurposes(
    new AiPurpose("calendar.parse", AiPurposeKind.Text, "Schnelleingabe lesen", "Read a quick entry"));
builder.Services.AddSingleton<GoogleStore>();
builder.Services.AddSingleton<Calendar.Services.ImportRunner>();          // "Einlesen" and its take back run on their own, not on a request
builder.Services.AddSingleton<Calendar.Services.ImportDrafts>();          // a calendar file read and waiting for "Einlesen": the parsed entries in memory, never the file
builder.Services.AddSingleton<Throttle>();
builder.Services.AddSingleton<GoogleAccess>();
builder.Services.AddSingleton<GoogleService>();
builder.Services.AddSingleton<GoogleWriter>();
builder.Services.AddSingleton<GoogleSync>();
builder.Services.AddSingleton<EntryStore>();
builder.Services.AddSingleton<PlanSettingsStore>();
// A person's AI day is their own local day (AI-01): the zone of their plan settings, as every other day in this app.
builder.Services.AddSingleton<PersonZone>(sp => { var plan = sp.GetRequiredService<PlanSettingsStore>(); return async (id, ct) => GoogleWriter.Zone((await plan.GetAsync(id, ct)).Zone); });
builder.Services.AddSingleton<GoogleSyncWorker>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<GoogleSyncWorker>());

var app = builder.Build();
await app.StartBaseAsync();
// the stand-in must never run with a real client stored: its secret would be sent to the stand-in's address (the base's stand-in stops the start for this, OutsideStandInCheck; the base also refuses to take another client while it is on)
app.UseBase();
app.MapBase();
Calendar.Services.ImportProgressDoor.Map(app);
// an import or a take back that was running when the app stopped is not running any more
await app.Services.GetRequiredService<JobRuns>().MarkInterruptedAsync();
// A committed change of an entry by the person wakes the Google worker (the queue row is in the database by then, as in 0.x)
var worker = app.Services.GetRequiredService<GoogleSyncWorker>();
var todoSync = app.Services.GetRequiredService<Calendar.TodoLine.TodoSyncWorker>();
app.Services.GetRequiredService<WriteNotifier>().Subscribe(done =>
{
    if (done.Service == typeof(Calendar.Services.AddEntry) || done.Service == typeof(Calendar.Services.MoveEntry) || done.Service == typeof(Calendar.Services.DeleteEntry)
        || done.Service == typeof(Calendar.Services.UndoChange) || done.Service == typeof(Calendar.Services.UndoDelete) || done.Service == typeof(Calendar.Services.UndoAddEntry) || done.Service == typeof(Calendar.Services.DeleteAsked)
        || done.Service == typeof(Calendar.Services.ImportStep) || done.Service == typeof(Calendar.Services.UndoImport)) worker.Nudge();
    // a block that was moved or deleted: To-Do is told
    if (done.Service == typeof(Calendar.Services.MoveEntry) || done.Service == typeof(Calendar.Services.DeleteEntry) || done.Service == typeof(Calendar.Services.UndoChange) || done.Service == typeof(Calendar.Services.UndoDelete)) todoSync.Nudge();
});
if (standIn) { app.Services.GetRequiredService<GoogleStandIn>().Map(app); StandInFeeds.Map(app); }
app.Run();
return 0;

public partial class Program;
