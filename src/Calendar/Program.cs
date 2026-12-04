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
// The one place where the app says what it is (read by /api/about, the sign-in pages and the people management).
builder.AddBase(new BaseAppOptions("calendar", "Calendar", typeof(Program).Assembly)
{
    Description = new Localized("The plan of the day: reads the family's calendars and writes realistic blocks into a calendar of its own.",
        "Der Plan des Tages: liest die Kalender der Familie und schreibt realistische Blöcke in einen eigenen Kalender."),
    Icon = "clock",
    AccentHue = 28,                                  // the same number as --accent-hue in wwwroot/app.css
    Start = "/",
    // the menu: the day (the start page) and the week; the other places come with their pages (docs/migration-1.0.md)
    Places =
    [
        new("/", "nav.day", "calendar", "entries.read"),
        new("/week", "nav.week", "grid", "entries.read"),
        new("/plan", "nav.plan", "check-circle", "plans.read"),
        new("/changes", "nav.changes", "activity", "plans.read"),
        new("/settings", "nav.settings", "sliders", "plans.read", Foot: true),      // the pages under it (/settings/calendars, /settings/fixed) keep it marked; the base's own settings pages lead back here
    ],
    Roles =
    [
        new AppRole("admin", new Localized("Administrator", "Administration")),
        new AppRole("member", new Localized("Member", "Mitglied"), ["entries.read", "entries.write", "plans.read", "plans.write", "fixed.read", "fixed.write", "tasks.read", "tasks.write", "keys.read", "keys.write"]),
    ],
    Migrations = [MigrationSet.FromAssembly(typeof(Program).Assembly, "app")],
    Settings = [SettingRule.TextList(OwnAddresses.Key, SettingScope.Instance, 20, 253, OwnAddresses.ItemOk)],
    Doors = [new ApiDoor("/api/v1", ctx => ctx.RequestServices.GetRequiredService<AppKeys>().CheckAsync(ctx), 64 << 10)],
});

// Google: the real addresses, unless the stand-in is switched on (tests and local runs; never in the production Compose file, see docs/DECISIONS.md).
// Only the environment variable switches it on (not a command-line argument or a settings file), and only in the Development environment.
var standIn = Environment.GetEnvironmentVariable("CALENDAR_GOOGLE_STANDIN") == "1" && builder.Environment.IsDevelopment();
var urls = standIn ? GoogleUrls.StandIn("http://127.0.0.1:8080") : GoogleUrls.Real;
builder.Services.AddSingleton(urls);
builder.Services.AddSingleton(new GoogleHttp(new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(20) }));
builder.Services.AddSingleton(sp => new GoogleClient(sp.GetRequiredService<GoogleHttp>().Client, sp.GetRequiredService<GoogleUrls>()));
if (standIn) builder.Services.AddSingleton<GoogleStandIn>();
builder.Services.AddSingleton<OwnAddresses>();
builder.Services.AddSingleton(sp => FeedHttp.Create(standIn, sp.GetRequiredService<OwnAddresses>().IsOwnAsync));
builder.Services.AddSingleton<FeedFetcher>();
builder.Services.AddSingleton<FixedStore>();
builder.Services.AddSingleton<FixedService>();
builder.Services.AddSingleton<FixedWorker>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<FixedWorker>());
builder.Services.AddSingleton<Calendar.Plans.RoutineStore>();
builder.Services.AddSingleton<Calendar.Plans.PlanStore>();
builder.Services.AddSingleton<Calendar.Plans.PlanService>();
builder.Services.AddSingleton<Calendar.Plans.OverviewStore>();
builder.Services.AddSingleton<Calendar.Plans.OverviewService>();
builder.Services.AddSingleton<Calendar.Plans.PlanWorker>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Calendar.Plans.PlanWorker>());
builder.Services.AddSingleton<Calendar.Tasks.TaskStore>();
builder.Services.AddSingleton<Calendar.Tasks.AppKeys>();
builder.Services.AddHttpContextAccessor();
builder.Services.AddSingleton<Calendar.Tasks.AppDoor>();                  // who stands behind the key of a request to /api/v1 (set by the check of the door)
builder.Services.AddSingleton<Calendar.Tasks.TaskImportStore>();
builder.Services.AddSingleton<Calendar.Ai.AiContext>();
builder.Services.AddSingleton<Calendar.Tasks.TaskImportService>();        // the read-in of Google Tasks: no service calls it until package 7
builder.Services.AddSingleton<GoogleStore>();
builder.Services.AddSingleton<Throttle>();
builder.Services.AddSingleton<GoogleTokens>();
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
// the stand-in must never run with a real client stored: its secret would be sent to the stand-in's address
if (standIn && await app.Services.GetRequiredService<GoogleStore>().GetClientIdAsync() is { } storedClient && storedClient != GoogleStandIn.ClientId)
    throw new InvalidOperationException("The stand-in for Google is on, but a client that is not the stand-in's is stored. Refusing to start.");
app.UseBase();
app.MapBase();
// A committed change of an entry by the person wakes the Google worker (the queue row is in the database by then, as in 0.x)
var worker = app.Services.GetRequiredService<GoogleSyncWorker>();
app.Services.GetRequiredService<WriteNotifier>().Subscribe(done =>
{
    if (done.Service == typeof(Calendar.Services.AddEntry) || done.Service == typeof(Calendar.Services.MoveEntry) || done.Service == typeof(Calendar.Services.DeleteEntry)) worker.Nudge();
});
// TODO(migrate-1.0): the other 0.x endpoints (Old/) are services now, one work package at a time (docs/migration-1.0.md)
if (standIn) { app.Services.GetRequiredService<GoogleStandIn>().Map(app); StandInFeeds.Map(app); }
app.Run();
return 0;

public partial class Program;

/// <summary>The HTTP client the Google calls go through (replaced in tests by the in-memory stand-in).</summary>
public sealed record GoogleHttp(HttpClient Client);
