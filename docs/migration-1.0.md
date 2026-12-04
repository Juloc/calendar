# Moving Calendar to base 1.0

Written by `scripts/migrate-1.0.sh` (base 0.5.0 to 1.4.0). The database does not change: the migrations stand as they are, so the old version can be started again from the old branch. A work note: it goes away when the move is done.

## What the script did

- base/ renewed: 0.5.0 -> 1.4.0 (release v1.4.0)
- Directory.Packages.props merged: the base's versions for the base's packages
- Dockerfile: the line that copies base/ui is gone (the 1.0 modules carry their own look)
- src/Calendar/Calendar.csproj: references Base.Ui, Base.Accounts and Base.Web
- Calendar.slnx: the modules of base/ listed again
- folders in src/Calendar: Data, Logic, Service, Pages, Components, Texts, Assets (the layers; put a topic folder inside a layer that holds more than a few files: Service/Items/, Pages/Items/; Integrations/ and Workers/ only when the app has such code, decision 330 D)
- Migrations/ stays where it is (the set name and the numbers are not touched: the database stays as it is, DATA-02, DATA-04)
- src/Calendar/Calendar.csproj: embeds Texts, Assets/app.css and the files beside the pages
- Assets/app.css: the app's colour (--accent-hue: 28;); the other rules of wwwroot/app.css are hand work (page styles)
- Texts/de.txt and Texts/en.txt written (404 and 404 texts)
- note: 10 text key(s) of the app are also keys of the base: see Texts below (the start stops on them until they are renamed)

## What is left, in this order

1. **The definition and the four calls.** Replace `Program.cs` by the app's definition (id, name, description, icon, roles with their permissions, migrations, settings) and the four calls of the base: `AddBase`, `StartBaseAsync`, `UseBase`, `MapBase`. The start app is the example: `samples/StartApp/StartAppHost.cs` in the base repository. Keep the migration set's name (see its `MigrationSet.FromAssembly` call today): the checksums of the applied scripts belong to it.
2. **Every endpoint becomes a service** (stubs below): the SQL moves as it is, into `Logic/` when it is a rule of more than one statement, else into the service; the input check becomes the service's `Validate`. Put each service, record and page in the topic folder of its subject (`Service/Items/`, `Data/Items/`, `Pages/Items/`) once a layer holds more than a few files; code that calls another system goes to `Integrations/`, a background or timed job to `Workers/` (the layout, decision 330 D; `check-app.sh` warns, from base 1.2 it fails). A JSON door stays only for a caller that is not a page.
3. **Every JavaScript page becomes a C# page** from the components (stubs below; look at `/base/catalog` of the running app). This is the real work. A page loads its data with one service call, then renders; it never writes SQL.
4. **`wwwroot/app.css` becomes page styles**: `Pages/<Name>/<Name>Page.css`, with the base's tokens and classes. Then remove `wwwroot/app.js`, the page scripts, `index.html` and `i18n/`.
5. **The texts**: look at the keys that changed (below), write the texts the new pages need into both files.
6. **The tests** are pointed at services and pages; add the rows of every list to `tests/Calendar.Tests/budget-seed.sql` and keep `PageBudgetTests` (from `new-app.sh`: copy `AppKit.cs`, `PageBudgetTests.cs` and `budget-seed.sql` from a fresh app).
7. **The walkthrough**: `scripts/walkthrough-seed.sql` and `scripts/walkthrough-pages.txt` for the new pages; `dev/screenshots.sh` `PAGES` with their addresses.
8. `base/tools/check.sh` until it says `check: green`; the CI workflow and the Dockerfile as `new-app.sh` writes them today (a database service for the tests).

## Roles today

Roles of the app (each gets its permissions in the new definition; `admin` holds all):

- `admin`
- `member`

## Endpoints to services

```csharp
// POST /api/ai/parse   (role today: any signed-in person)   src/Calendar/Ai/AiParse.cs:177
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class WriteAiParse : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Write, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// GET /api/entries   (role today: any signed-in person)   src/Calendar/Entries/EntryApi.cs:20
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class ReadEntries : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Read, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// POST /api/entries   (role today: any signed-in person)   src/Calendar/Entries/EntryApi.cs:34
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class WriteEntries : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Write, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// PUT /api/entries/{id:guid}   (role today: any signed-in person)   src/Calendar/Entries/EntryApi.cs:47
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class UpdateEntry : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Write, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// DELETE /api/entries/{id:guid}   (role today: any signed-in person)   src/Calendar/Entries/EntryApi.cs:61
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class DeleteEntry : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Write, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// GET /api/notices   (role today: any signed-in person)   src/Calendar/Entries/EntryApi.cs:73
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class ReadNotices : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Read, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// POST /api/notices/{id:guid}/seen   (role today: any signed-in person)   src/Calendar/Entries/EntryApi.cs:74
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class WriteNoticesSeen : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Write, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// GET /api/fixed/sources   (role today: any signed-in person)   src/Calendar/Fixed/FixedApi.cs:21
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class ReadFixedSources : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Read, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// POST /api/fixed/sources   (role today: any signed-in person)   src/Calendar/Fixed/FixedApi.cs:24
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class WriteFixedSources : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Write, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// PUT /api/fixed/sources/{id:guid}   (role today: any signed-in person)   src/Calendar/Fixed/FixedApi.cs:43
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class UpdateFixedSource : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Write, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// DELETE /api/fixed/sources/{id:guid}   (role today: any signed-in person)   src/Calendar/Fixed/FixedApi.cs:68
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class DeleteFixedSource : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Write, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// POST /api/fixed/sources/{id:guid}/refresh   (role today: any signed-in person)   src/Calendar/Fixed/FixedApi.cs:71
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class WriteFixedSourcesRefresh : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Write, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// GET /api/fixed/birthdays   (role today: any signed-in person)   src/Calendar/Fixed/FixedApi.cs:81
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class ReadFixedBirthdays : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Read, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// POST /api/fixed/birthdays   (role today: any signed-in person)   src/Calendar/Fixed/FixedApi.cs:83
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class WriteFixedBirthdays : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Write, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// PUT /api/fixed/birthdays/{id:guid}   (role today: any signed-in person)   src/Calendar/Fixed/FixedApi.cs:95
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class UpdateFixedBirthday : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Write, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// DELETE /api/fixed/birthdays/{id:guid}   (role today: any signed-in person)   src/Calendar/Fixed/FixedApi.cs:106
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class DeleteFixedBirthday : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Write, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// GET /standin/feeds/{name}.ics   (role today: unknown (the group g has a filter or policy: src/Calendar/Fixed/StandInFeeds.cs:16))   src/Calendar/Fixed/StandInFeeds.cs:17
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class ReadStandinFeed : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Read, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// GET /api/google/client   (role today: admin)   src/Calendar/Google/GoogleApi.cs:34
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class ReadGoogleClient : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Read, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// PUT /api/google/client   (role today: admin)   src/Calendar/Google/GoogleApi.cs:37
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class UpdateGoogleClient : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Write, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// GET /api/google/status   (role today: any signed-in person)   src/Calendar/Google/GoogleApi.cs:50
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class ReadGoogleStatus : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Read, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// POST /api/google/connect   (role today: any signed-in person)   src/Calendar/Google/GoogleApi.cs:64
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class WriteGoogleConnect : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Write, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// POST /api/google/finish   (role today: any signed-in person)   src/Calendar/Google/GoogleApi.cs:74
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class WriteGoogleFinish : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Write, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// POST /api/google/disconnect   (role today: any signed-in person)   src/Calendar/Google/GoogleApi.cs:81
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class WriteGoogleDisconnect : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Write, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// GET /api/calendars   (role today: any signed-in person)   src/Calendar/Google/GoogleApi.cs:88
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class ReadCalendars : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Read, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// PUT /api/calendars/{id:guid}   (role today: any signed-in person)   src/Calendar/Google/GoogleApi.cs:91
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class UpdateCalendar : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Write, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// POST /api/calendars/refresh   (role today: any signed-in person)   src/Calendar/Google/GoogleApi.cs:106
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class WriteCalendarsRefresh : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Write, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// POST /api/sync   (role today: any signed-in person)   src/Calendar/Google/GoogleApi.cs:113
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class WriteSync : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Write, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// GET /api/settings/plan   (role today: any signed-in person)   src/Calendar/Google/GoogleApi.cs:122
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class ReadSettingsPlan : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Read, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// PUT /api/settings/plan   (role today: any signed-in person)   src/Calendar/Google/GoogleApi.cs:124
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class UpdateSettingsPlan : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Write, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// GET /google/callback   (role today: any signed-in person)   src/Calendar/Google/GoogleApi.cs:159
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class ReadGoogleCallback : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Read, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// GET /standin/google/   (role today: unknown (the group g has a filter or policy: src/Calendar/Google/GoogleStandIn.cs:145))   src/Calendar/Google/GoogleStandIn.cs:146
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class ReadStandinGoogle : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Read, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// GET /standin/google/auth   (role today: unknown (the group g has a filter or policy: src/Calendar/Google/GoogleStandIn.cs:145))   src/Calendar/Google/GoogleStandIn.cs:147
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class Auth : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Read, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// POST /standin/google/auth/approve   (role today: unknown (the group g has a filter or policy: src/Calendar/Google/GoogleStandIn.cs:145))   src/Calendar/Google/GoogleStandIn.cs:148
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class Approve : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Write, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// POST /standin/google/token   (role today: unknown (the group g has a filter or policy: src/Calendar/Google/GoogleStandIn.cs:145))   src/Calendar/Google/GoogleStandIn.cs:149
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class Token : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Write, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// POST /standin/google/revoke   (role today: unknown (the group g has a filter or policy: src/Calendar/Google/GoogleStandIn.cs:145))   src/Calendar/Google/GoogleStandIn.cs:150
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class Revoke : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Write, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// GET /standin/google/tasks/v1/users/@me/lists   (role today: any signed-in person)   src/Calendar/Google/GoogleStandIn.cs:153
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class ReadStandinGoogleTasksUsersMeLists : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Read, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// GET /standin/google/tasks/v1/lists/{id}/tasks   (role today: any signed-in person)   src/Calendar/Google/GoogleStandIn.cs:154
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class ReadStandinGoogleTasksListsTasks : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Read, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// GET /standin/google/calendar/v3/users/me/calendarList   (role today: any signed-in person)   src/Calendar/Google/GoogleStandIn.cs:160
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class ReadStandinGoogleCalendarV3UsersMeCalendarList : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Read, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// POST /standin/google/calendar/v3/calendars   (role today: any signed-in person)   src/Calendar/Google/GoogleStandIn.cs:161
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class WriteStandinGoogleCalendarV3Calendars : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Write, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// DELETE /standin/google/calendar/v3/calendars/{id}   (role today: any signed-in person)   src/Calendar/Google/GoogleStandIn.cs:162
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class DeleteStandinGoogleCalendarV3Calendar : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Write, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// GET /standin/google/calendar/v3/calendars/{id}/events   (role today: any signed-in person)   src/Calendar/Google/GoogleStandIn.cs:163
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class ReadStandinGoogleCalendarV3CalendarsEvents : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Read, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// POST /standin/google/calendar/v3/calendars/{id}/events   (role today: any signed-in person)   src/Calendar/Google/GoogleStandIn.cs:164
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class WriteStandinGoogleCalendarV3CalendarsEvents : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Write, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// PUT /standin/google/calendar/v3/calendars/{id}/events/{eid}   (role today: any signed-in person)   src/Calendar/Google/GoogleStandIn.cs:165
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class UpdateStandinGoogleCalendarV3CalendarsEvent : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Write, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// DELETE /standin/google/calendar/v3/calendars/{id}/events/{eid}   (role today: any signed-in person)   src/Calendar/Google/GoogleStandIn.cs:166
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class DeleteStandinGoogleCalendarV3CalendarsEvent : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Write, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// GET /api/routines   (role today: any signed-in person)   src/Calendar/Plans/PlanApi.cs:21
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class ReadRoutines : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Read, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// POST /api/routines   (role today: any signed-in person)   src/Calendar/Plans/PlanApi.cs:28
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class WriteRoutines : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Write, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// PUT /api/routines/{id:guid}   (role today: any signed-in person)   src/Calendar/Plans/PlanApi.cs:38
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class UpdateRoutine : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Write, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// DELETE /api/routines/{id:guid}   (role today: any signed-in person)   src/Calendar/Plans/PlanApi.cs:48
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class DeleteRoutine : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Write, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// POST /api/plan/run   (role today: any signed-in person)   src/Calendar/Plans/PlanApi.cs:59
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class WritePlanRun : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Write, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// GET /api/plan/state   (role today: any signed-in person)   src/Calendar/Plans/PlanApi.cs:66
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class ReadPlanState : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Read, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// GET /api/hints   (role today: any signed-in person)   src/Calendar/Plans/PlanApi.cs:83
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class ReadHints : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Read, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// GET /api/overview   (role today: any signed-in person)   src/Calendar/Plans/PlanApi.cs:93
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class ReadOverview : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Read, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// GET /api/plan/runs   (role today: any signed-in person)   src/Calendar/Plans/PlanApi.cs:102
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class ReadPlanRuns : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Read, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// GET /api/plan/runs/{id:guid}   (role today: any signed-in person)   src/Calendar/Plans/PlanApi.cs:104
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class ReadPlanRun : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Read, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// POST /api/plan/runs/{id:guid}/undo   (role today: any signed-in person)   src/Calendar/Plans/PlanApi.cs:111
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class WritePlanRunsUndo : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Write, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// POST /api/entries/{id:guid}/state   (role today: any signed-in person)   src/Calendar/Plans/PlanApi.cs:121
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class WriteEntriesState : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Write, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// GET /api/app-keys   (role today: any signed-in person)   src/Calendar/Tasks/AppApi.cs:31
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class ReadAppKeys : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Read, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// POST /api/app-keys   (role today: any signed-in person)   src/Calendar/Tasks/AppApi.cs:34
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class WriteAppKeys : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Write, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// DELETE /api/app-keys/{id:guid}   (role today: any signed-in person)   src/Calendar/Tasks/AppApi.cs:47
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class DeleteAppKey : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Write, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// PUT /api/v1/tasks/{reference}   (role today: unknown (the group v1 has a filter or policy: src/Calendar/Tasks/AppApi.cs:60))   src/Calendar/Tasks/AppApi.cs:66
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class UpdateTask : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Write, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// DELETE /api/v1/tasks/{reference}   (role today: unknown (the group v1 has a filter or policy: src/Calendar/Tasks/AppApi.cs:60))   src/Calendar/Tasks/AppApi.cs:88
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class DeleteTask : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Write, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// GET /api/v1/tasks/{reference}   (role today: unknown (the group v1 has a filter or policy: src/Calendar/Tasks/AppApi.cs:60))   src/Calendar/Tasks/AppApi.cs:99
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class ReadTask : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Read, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// PUT /api/v1/dates/{reference}   (role today: unknown (the group v1 has a filter or policy: src/Calendar/Tasks/AppApi.cs:60))   src/Calendar/Tasks/AppApi.cs:108
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class UpdateDate : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Write, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// DELETE /api/v1/dates/{reference}   (role today: unknown (the group v1 has a filter or policy: src/Calendar/Tasks/AppApi.cs:60))   src/Calendar/Tasks/AppApi.cs:126
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class DeleteDate : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Write, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// POST /api/tasks/import/propose   (role today: any signed-in person)   src/Calendar/Tasks/Sorting.cs:89
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class WriteTasksImportPropose : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Write, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// GET /api/areas   (role today: any signed-in person)   src/Calendar/Tasks/TaskApi.cs:20
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class ReadAreas : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Read, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// POST /api/areas   (role today: any signed-in person)   src/Calendar/Tasks/TaskApi.cs:22
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class WriteAreas : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Write, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// PUT /api/areas/{id:guid}   (role today: any signed-in person)   src/Calendar/Tasks/TaskApi.cs:33
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class UpdateArea : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Write, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// DELETE /api/areas/{id:guid}   (role today: any signed-in person)   src/Calendar/Tasks/TaskApi.cs:43
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class DeleteArea : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Write, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// GET /api/tasks   (role today: any signed-in person)   src/Calendar/Tasks/TaskApi.cs:46
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class ReadTasks : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Read, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// GET /api/tasks/{id:guid}   (role today: any signed-in person)   src/Calendar/Tasks/TaskApi.cs:59
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class ReadTask2 : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Read, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// POST /api/tasks   (role today: any signed-in person)   src/Calendar/Tasks/TaskApi.cs:62
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class WriteTasks : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Write, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// PUT /api/tasks/{id:guid}   (role today: any signed-in person)   src/Calendar/Tasks/TaskApi.cs:73
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class UpdateTask2 : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Write, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// DELETE /api/tasks/{id:guid}   (role today: any signed-in person)   src/Calendar/Tasks/TaskApi.cs:83
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class DeleteTask2 : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Write, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// POST /api/tasks/{id:guid}/state   (role today: any signed-in person)   src/Calendar/Tasks/TaskApi.cs:93
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class WriteTasksState : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Write, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// GET /api/tasks/import/state   (role today: any signed-in person)   src/Calendar/Tasks/TaskImport.cs:110
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class ReadTasksImportState : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Read, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// POST /api/tasks/import/start   (role today: any signed-in person)   src/Calendar/Tasks/TaskImport.cs:117
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class WriteTasksImportStart : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Write, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// POST /api/tasks/import/run   (role today: any signed-in person)   src/Calendar/Tasks/TaskImport.cs:125
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class WriteTasksImportRun : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Write, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// GET /api/tasks/import   (role today: any signed-in person)   src/Calendar/Tasks/TaskImport.cs:133
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class ReadTasksImport : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Read, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// POST /api/tasks/import/{id:guid}/skip   (role today: any signed-in person)   src/Calendar/Tasks/TaskImport.cs:141
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class WriteTasksImportSkip : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Write, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// POST /api/tasks/import/{id:guid}/accept   (role today: any signed-in person)   src/Calendar/Tasks/TaskImport.cs:144
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class WriteTasksImportAccept : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Write, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

```csharp
// POST /api/tasks/import/accept-all   (role today: any signed-in person)   src/Calendar/Tasks/TaskImport.cs:155
// a JSON door for a caller that is not a page: only when one exists (design 2); a page calls the service directly
public sealed class WriteTasksImportAcceptAll : Service<TODO, TODO>
{
    public override ServiceInfo Info => new(Op.Write, "TODO.permission");     // the permission the role above maps to
    protected override async ValueTask<Result<TODO>> Run(Call<TODO> c) { /* the endpoint's body: the SQL moves as it is */ }
}
```

## Pages to page classes

```csharp
// 0.x: '/'   src/Calendar/wwwroot/app.js:42
[Page("/", "TODO.permission")]
public sealed class HomePage : Page
{
    public override async ValueTask Load(PageContext c) { /* ONE service call; put the result into fields (a page never writes SQL) */ }
    public override void Define(PageBody page) { /* page.Title("TODO.title"); compose the page from components; nothing is awaited here */ }
}
```

```csharp
// 0.x: '/day/:ymd'   src/Calendar/wwwroot/app.js:43
[Page("/day/{ymd}", "TODO.permission")]
public sealed class DayYmdPage : Page
{
    public override async ValueTask Load(PageContext c) { /* ONE service call; put the result into fields (a page never writes SQL) */ }
    public override void Define(PageBody page) { /* page.Title("TODO.title"); compose the page from components; nothing is awaited here */ }
}
```

```csharp
// 0.x: '/week'   src/Calendar/wwwroot/app.js:44
[Page("/week", "TODO.permission")]
public sealed class WeekPage : Page
{
    public override async ValueTask Load(PageContext c) { /* ONE service call; put the result into fields (a page never writes SQL) */ }
    public override void Define(PageBody page) { /* page.Title("TODO.title"); compose the page from components; nothing is awaited here */ }
}
```

```csharp
// 0.x: '/week/:ymd'   src/Calendar/wwwroot/app.js:45
[Page("/week/{ymd}", "TODO.permission")]
public sealed class WeekYmdPage : Page
{
    public override async ValueTask Load(PageContext c) { /* ONE service call; put the result into fields (a page never writes SQL) */ }
    public override void Define(PageBody page) { /* page.Title("TODO.title"); compose the page from components; nothing is awaited here */ }
}
```

```csharp
// 0.x: '/plan'   src/Calendar/wwwroot/app.js:46
[Page("/plan", "TODO.permission")]
public sealed class PlanPage : Page
{
    public override async ValueTask Load(PageContext c) { /* ONE service call; put the result into fields (a page never writes SQL) */ }
    public override void Define(PageBody page) { /* page.Title("TODO.title"); compose the page from components; nothing is awaited here */ }
}
```

```csharp
// 0.x: '/plan/import'   src/Calendar/wwwroot/app.js:47
[Page("/plan/import", "TODO.permission")]
public sealed class PlanImportPage : Page
{
    public override async ValueTask Load(PageContext c) { /* ONE service call; put the result into fields (a page never writes SQL) */ }
    public override void Define(PageBody page) { /* page.Title("TODO.title"); compose the page from components; nothing is awaited here */ }
}
```

```csharp
// 0.x: '/plan/tasks'   src/Calendar/wwwroot/app.js:48
[Page("/plan/tasks", "TODO.permission")]
public sealed class PlanTasksPage : Page
{
    public override async ValueTask Load(PageContext c) { /* ONE service call; put the result into fields (a page never writes SQL) */ }
    public override void Define(PageBody page) { /* page.Title("TODO.title"); compose the page from components; nothing is awaited here */ }
}
```

```csharp
// 0.x: '/plan/tasks/:filter'   src/Calendar/wwwroot/app.js:49
[Page("/plan/tasks/{filter}", "TODO.permission")]
public sealed class PlanTasksFilterPage : Page
{
    public override async ValueTask Load(PageContext c) { /* ONE service call; put the result into fields (a page never writes SQL) */ }
    public override void Define(PageBody page) { /* page.Title("TODO.title"); compose the page from components; nothing is awaited here */ }
}
```

```csharp
// 0.x: '/changes'   src/Calendar/wwwroot/app.js:50
[Page("/changes", "TODO.permission")]
public sealed class ChangesPage : Page
{
    public override async ValueTask Load(PageContext c) { /* ONE service call; put the result into fields (a page never writes SQL) */ }
    public override void Define(PageBody page) { /* page.Title("TODO.title"); compose the page from components; nothing is awaited here */ }
}
```

```csharp
// 0.x: '/changes/:id'   src/Calendar/wwwroot/app.js:51
[Page("/changes/{id}", "TODO.permission")]
public sealed class ChangesIdPage : Page
{
    public override async ValueTask Load(PageContext c) { /* ONE service call; put the result into fields (a page never writes SQL) */ }
    public override void Define(PageBody page) { /* page.Title("TODO.title"); compose the page from components; nothing is awaited here */ }
}
```

```csharp
// 0.x: '/settings'   src/Calendar/wwwroot/app.js:52
[Page("/settings", "TODO.permission")]
public sealed class SettingsPage : Page
{
    public override async ValueTask Load(PageContext c) { /* ONE service call; put the result into fields (a page never writes SQL) */ }
    public override void Define(PageBody page) { /* page.Title("TODO.title"); compose the page from components; nothing is awaited here */ }
}
```

The base has pages of its own for the door, the account, devices, people, settings and connections: the cards of the 0.x settings page (`appearanceCard`, `securityCard`, `devicesCard`, `peopleCard`, `hubCard`) are not rewritten.

## Work plan (hand work)

Added after the mechanical move. The old endpoint files are not in the build: they lie in `src/Calendar/Old/` (same sub-folders: `Ai/`, `Entries/`, `Fixed/`, `Google/`, `Plans/`, `Tasks/`), excluded by `<Compile Remove="Old\**" />` in `Calendar.csproj`, and the stub paths above (`src/Calendar/Ai/AiParse.cs:177` and so on) are in `Old/` now. `Program.cs` has the old `Map*` calls and the health command removed (`ShellPaths`, `RunCommandAsync` and the `/api/health` check do not exist in 1.x; the Dockerfile health check asks `/api/health` itself) and the stores and services are still registered; `TaskImportStore` and `TaskImportService` live in `Old/Tasks/TaskImport.cs` and are not registered until they are converted. `OverviewService` has its own `MaxRows` (was `EntryApi.MaxRows`). Nothing was deleted, no SQL or migration changed.

Corrections to the stubs above: 15 of the 82 are the test stand-ins, not services (group 8); the script named `/api/v1/tasks` and `/api/tasks` both `UpdateTask`/`DeleteTask`/`ReadTask` (the second set got a `2`): the names below are the planned ones (`...V1` for the door); `GET /google/callback` is not a service. So 67 services to write.

Tool proposals follow BASE-MOVE.md section 6 (writes are freed by the person; deletes `Danger.Dangerous`); every `[NoTool]` needs its reason in the real code. Layer: `Service/` holds the service, `Data/` the stores (SQL unchanged), `Logic/` the rules of more than one statement (planner, sorting, AI reader), `Integrations/` code that calls another system, `Workers/` the background jobs (`FixedWorker`, `PlanWorker`, `GoogleSyncWorker`). Topic folders: `Service/Entries/`, `Service/Plans/`, `Service/Fixed/`, `Service/Tasks/` and so on. Tool texts: `Texts/tools.en.txt` and `aitool.<tool>.title/.text` in de and en for every write tool (step 5).

Order (the packages; about ten services each, one builder at a time; pure tests by day through devq): 1 Entries, 2 Plans/Planner, 3 Fixed, 4 Tasks+Import, 5 AI, 6 Settings/keys, then 7 Google only after base 1.5 (BASE-MOVE step 6); group 8 changes with it. Old tests: `tests/Calendar.Tests` compiles (with `TaskImportGoogleTests.cs` out until package 7); after each package, point its tests at the services.

### Package 1 Entries (7): DONE (2026-12-04)

Built as `Service/Entries/EntryServices.cs` (the table below is the plan; the names that are tools follow the tool names: `AddEntry`, `MoveEntry`, `SetBlockState` instead of `WriteEntry`, `UpdateEntry`, `WriteEntryState`), `Logic/Entries/` (`EntryRules`, `EntryWrites`), `Data/Entries/` (`EntryStore`, `PlanSettingsStore`); permissions `entries.read`, `entries.write` (member). Tests: `EntryTests` (9) pass. Left for later: `ReadEntries` still marks the Google connection active through `GoogleStore` (package 7); `SetBlockState` is an Execute service over `TaskStore.SetBlockStateAsync` (package 4 moves it into Logic); tests of other packages that still ask `/api/entries` (Plan, Fixed, TaskPlan, Overview, AppDoor, AiParse, Sorting) change with their packages; `SortingTests` and `TaskImportTests` are out of the build until package 4.


| Endpoint today | Service | Layer | Tool proposal |
|---|---|---|---|
| `GET /api/entries` | `ReadEntries` | Service (+Data/EntryStore) | [Tool] (read_day / read_week / free_time / next_block are views over it) |
| `POST /api/entries` | `WriteEntry` | Service | [Tool(Main = true)] add_entry |
| `PUT /api/entries/{id}` | `UpdateEntry` | Service | [Tool(Main = true)] move_entry |
| `DELETE /api/entries/{id}` | `DeleteEntry` | Service | [Tool] delete_entry, Danger.Dangerous |
| `GET /api/notices` | `ReadNotices` | Service | [NoTool("a screen notice for the person, no use for the AI")] |
| `POST /api/notices/{id}/seen` | `WriteNoticeSeen` | Service | [NoTool("clears a screen notice")] |
| `POST /api/entries/{id}/state` | `WriteEntryState` | Service | [Tool(Main = true)] mark_block_done / skip_block (one tool each over the same service, or one with a state field: decide when writing) |

### Package 2 Plans / Planner (11): DONE (2026-12-04)

Built as `Service/Plans/PlanServices.cs` (names that are tools follow the tool names: `AddRoutine` instead of `WriteRoutine`, `PlanNow` instead of `WritePlanRun`, `UndoRun` instead of `WritePlanRunUndo`), `Logic/Plans/` (`RoutineRules`, `PlanService`, `OverviewService`), `Data/Plans/` (`RoutineStore`, `PlanStore`, `OverviewStore`), `Workers/PlanWorker.cs`; permissions `plans.read`, `plans.write` (member). Marks: `[Tool]` read_routines, add_routine, read_hints, read_overview; `[Tool(Main = true)]` plan_now, undo_run; the other five `[NoTool]`; `DeleteRoutine` is `Danger.Dangerous`. `PlanNow`, `UndoRun` and `DeleteRoutine` are Execute services (the planner and the undo write in transactions of their own, stopgap until the Tasks and Google packages hand a transaction in); `ReadHints` and `ReadOverview` read through the stores' own connections. Tests: `PlanTests` (19), `OverviewTests` (9), `PlannerTests` (34, two new for the start date). Left for later: the plan tests that need the Google sign-in (package 7) ; `TaskPlanTests` changes with package 4; `Old/Ai/AiParse.cs` uses `PlanApi.Check` and `RoutineRequest`, which are `RoutineRules.Check` and `RoutineRequest` (namespace `Calendar.Plans`) now (package 5).

| Endpoint today | Service | Layer | Tool proposal |
|---|---|---|---|
| `GET /api/routines` | `ReadRoutines` | Service | [Tool] list_routines |
| `POST /api/routines` | `WriteRoutine` | Service | [Tool] add_routine |
| `PUT /api/routines/{id}` | `UpdateRoutine` | Service | [NoTool("editing a routine is done on the page; the AI adds, never changes")] |
| `DELETE /api/routines/{id}` | `DeleteRoutine` | Service | [NoTool("delete: left to the person")] (or [Tool] + Dangerous if the owner wants it) |
| `POST /api/plan/run` | `WritePlanRun` | Service over Logic (Plans/PlanService, Planner/) | [Tool(Main = true)] plan_now |
| `GET /api/plan/state` | `ReadPlanState` | Service | [NoTool("progress for the page")] |
| `GET /api/hints` | `ReadHints` | Service over Logic (Planner/PlanHints) | [Tool] read_hints |
| `GET /api/overview` | `ReadOverview` | Service over Logic (Plans/OverviewService) | [Tool] read_overview |
| `GET /api/plan/runs` | `ReadPlanRuns` | Service | [NoTool("history list for the Changes page")] |
| `GET /api/plan/runs/{id}` | `ReadPlanRun` | Service | [NoTool("detail for the run page")] |
| `POST /api/plan/runs/{id}/undo` | `WritePlanRunUndo` | Service | [Tool(Main = true)] undo_run |

### Package 3 Fixed (9): DONE (2026-12-04)

Built as `Service/Fixed/FixedServices.cs` (verb names: `AddFixedSource`, `UpdateFixedSource`, `DeleteFixedSource`, `RefreshFixedSource`, `AddFixedBirthday`, `UpdateFixedBirthday`, `DeleteFixedBirthday`, `ReadFixedSources`, `ReadFixedBirthdays`), `Logic/Fixed/` (`FixedRules`, `FixedService`, `IcsParser`), `Data/Fixed/FixedStore.cs`, `Integrations/Fixed/` (`FeedFetcher`, `FeedHttp`, `FeedUrl`, `IpRules`, `OwnAddresses`: every outgoing check unchanged), `Workers/FixedWorker.cs`; permissions `fixed.read`, `fixed.write` (member). Marks: `[Tool]` read_fixed_birthdays only; the other eight `[NoTool]`; both deletes are `Danger.Dangerous`. The add, change and refresh of a link, and the three birthday writes, are Execute services (they call an outside address or rebuild entries in a transaction of the store); `DeleteFixedSource` is a plain write. SQL unchanged except the owner added to `SaveResultAsync` and to two statements of `AppDates`. Tests: `FixedTests` (21), `FixedPureTests` (68); the weekday-dependent series test now reads the whole window the feed is read for. Left for later: the check that a Google disconnect keeps the dates (package 7).


| Endpoint today | Service | Layer | Tool proposal |
|---|---|---|---|
| `GET /api/fixed/sources` | `ReadFixedSources` | Service (Data/FixedStore) | [NoTool("feed addresses are private")] |
| `POST /api/fixed/sources` | `WriteFixedSource` | Service; the fetch stays in Integrations/ (FeedFetcher) | [NoTool("a feed address makes the server call out: SSRF, owner only")] |
| `PUT /api/fixed/sources/{id}` | `UpdateFixedSource` | Service | [NoTool(same)] |
| `DELETE /api/fixed/sources/{id}` | `DeleteFixedSource` | Service | [NoTool("delete; feeds are the person's setting")] |
| `POST /api/fixed/sources/{id}/refresh` | `WriteFixedSourceRefresh` | Service (calls the Workers/ FixedWorker's logic) | [NoTool("calls an outside address")] |
| `GET /api/fixed/birthdays` | `ReadFixedBirthdays` | Service | [Tool] |
| `POST /api/fixed/birthdays` | `WriteFixedBirthday` | Service | [NoTool("personal dates of others: the person enters them")] |
| `PUT /api/fixed/birthdays/{id}` | `UpdateFixedBirthday` | Service | [NoTool(same)] |
| `DELETE /api/fixed/birthdays/{id}` | `DeleteFixedBirthday` | Service | [NoTool("delete")] |

### Package 4 Tasks + Import (18): DONE as far as Google is not needed (2026-12-04)

Built as `Service/Tasks/TaskServices.cs` (`ReadAreas`, `AddArea`, `UpdateArea`, `DeleteArea`, `ReadTasks`, `ReadTask`, `AddTask`, `UpdateTask`, `SetTaskState`, `DeleteTask`), `Service/Tasks/ImportServices.cs` (`ReadTaskImportState`, `ReadTaskImport`, `SkipTaskImport`, `AcceptTaskImport`, `AcceptAllTaskImport`, `ProposeTaskImport`), `Logic/Tasks/` (`TaskRules`, `TaskBlocks`, `TaskImports`, `Sorting` with `RuleSorter` and `AiSorting`, `AppKeys`), `Data/Tasks/` (`TaskStore`, `TaskImportStore`), `Integrations/Tasks/TaskImportService.cs` (the read of Google Tasks, unchanged); permissions `tasks.read`, `tasks.write` (member). Marks: `[Tool]` read_areas, read_tasks, read_task only (todo owns tasks later, so every task write is `[NoTool]`, as the table says; no `aitool.*` texts are needed because no write is a tool); both deletes (`DeleteArea`, `DeleteTask`) are `Danger.Dangerous`. `SetBlockState` (package 1) is a plain write now: its lock moved into `TaskBlocks.SetStateAsync` over the service's transaction. `DeleteTask` and `ProposeTaskImport` are Execute services (the removal of the blocks is a run of the planner in a transaction of its own; the proposal calls the AI through `HubAi`, PERF-01); accepting a row (one or all) is one transaction with the claim of the row, so a double click makes one task. SQL unchanged. The door for other apps: `/api/v1` stays an `ApiDoor` of `Program.cs` (the check is `AppKeys.CheckAsync`, unchanged: keys `ck_<32 hex>.<secret>`, only the SHA-256 of the secret stored and compared in constant time, also for an id that does not exist; 120 calls a minute per key, 10 wrong keys a minute per address, 200 changes an hour per key, 64 KiB; the same paths, bodies and codes), with five services of the area Door behind it in `Service/Tasks/AppDoorServices.cs`: `ReadTaskV1` (`GET /api/v1/tasks/{reference}`), `UpdateTaskV1` and `DeleteTaskV1` (`PUT`, `DELETE`), `UpdateDateV1` and `DeleteDateV1` (`/api/v1/dates/{reference}`). All `[NoTool]` ("a door for other apps, not a tool"); both deletes `Danger.Dangerous`. A Door service gets no caller of the framework, so the key's person and app come from the check through `AppDoor` (`IHttpContextAccessor`, `HttpContext.Items`); a key over its calls is told 429 before its body is read (`Validate`). The rest is plain writes over the service's transaction (`AppTaskWrites.UpsertAsync` and `AppDates`, with the locks of 0.x). The three key services of package 6 are built here because the door tests need them: `ReadAppKeys`, `AddAppKey` (`Secret = true`: the key is shown once), `DeleteAppKey` (with data: Execute, the blocks go as a run of the planner); permissions `keys.read`, `keys.write` (member), all `[NoTool("keys are rights")]`; the page for them stays package 6.

Tests: `TaskTests` (4), `TaskPlanTests` (8), `AppDoorTests` (12), `SortingTests` (10), `TaskImportTests` (4) pass, as do `EntryTests`, `PlanTests`, `OverviewTests` and `FixedTests` after the change (96 together); every assertion keeps its meaning (a key without a dot, an empty secret, a key after its delete, a key of another person, two people, the limits). The rows the read-in makes are put into `task_import` by `ImportKit` (the read needs the Google token); `TestApp.ConnectHubAsync` sets the hub and the switch through the base's stores (1.x has no endpoints for it). What waits for package 7: `TaskImportGoogleTests.cs` (the second consent, the read once, giving the permission up; excluded in `Calendar.Tests.csproj`, written against the 0.x endpoints) and the Google halves of `TaskPlanTests` and `AppDoorTests` (marked `TODO(package 7)`: the stand-in delivering the blocks, nothing of a date sent, a delete reaching Google); the checks of the hub address and key (admin only, write-only, https) belong to the base's pages now.

Left for package 7: `POST /api/tasks/import/start` and `/run` (they need the Google token and the sign-in flow; the code stays in `Old/Tasks/TaskImport.cs`).


| Endpoint today | Service | Layer | Tool proposal |
|---|---|---|---|
| `GET /api/areas` | `ReadAreas` | Service (Data/TaskStore) | [Tool] |
| `POST /api/areas` | `WriteArea` | Service | [NoTool("areas are set up on the page")] |
| `PUT /api/areas/{id}` | `UpdateArea` | Service | [NoTool(same)] |
| `DELETE /api/areas/{id}` | `DeleteArea` | Service | [NoTool("delete")] |
| `GET /api/tasks` | `ReadTasks` | Service | [Tool] (todo owns tasks later, SCOPE decision 1) |
| `GET /api/tasks/{id}` | `ReadTask` | Service | [Tool] |
| `POST /api/tasks` | `WriteTask` | Service | [NoTool("tasks move to todo; the AI uses todo's tools")] |
| `PUT /api/tasks/{id}` | `UpdateTask` | Service | [NoTool(same)] |
| `DELETE /api/tasks/{id}` | `DeleteTask` | Service | [NoTool(same)] |
| `POST /api/tasks/{id}/state` | `WriteTaskState` | Service | [NoTool(same)] |
| `GET /api/tasks/import/state` | `ReadTaskImportState` | Service | [NoTool("page state")] |
| `POST /api/tasks/import/start` | `WriteTaskImportStart` | Service | [NoTool("reads the person's Google Tasks: outside sign-in")] |
| `POST /api/tasks/import/run` | `WriteTaskImportRun` | Service (Integrations/ for the Google read; moves to base 1.5's connection) | [NoTool(same)] |
| `GET /api/tasks/import` | `ReadTaskImport` | Service | [NoTool("page list")] |
| `POST /api/tasks/import/{id}/skip` | `WriteTaskImportSkip` | Service | [NoTool("page action")] |
| `POST /api/tasks/import/{id}/accept` | `WriteTaskImportAccept` | Service | [NoTool("page action")] |
| `POST /api/tasks/import/accept-all` | `WriteTaskImportAcceptAll` | Service | [NoTool("page action")] |
| `POST /api/tasks/import/propose` | `WriteTaskImportPropose` | Service over Logic (Sorting: RuleSorter, AiSorting) | [NoTool("page action; uses the AI itself")] |

### Later (low, also in 0.x)

Two low findings of the review of package 4. Neither is new: the 0.x code has them too, and neither opens a way to another person's data. They are left until the app keys and the door are touched next.

- **`AddAppKey` is not atomic:** the count of the person's keys and the insert are two steps, so two calls at the same moment can pass the cap of 10 (`AppKeys.MaxKeysPerPerson`). The cap is soft. A fix: count and insert in one statement or under the person's lock, as `AddRoutine` does for its limit.
- **`DeleteAppKey` with data removes the blocks before the tasks are deleted, in a separate transaction:** a task the app sends between the two steps can leave a block behind that no task owns. A fix: delete the key first (so no further call passes the check), then the tasks and their blocks.

### Package 5 AI (1): DONE (2026-12-04)

Built as `Service/Ai/AiServices.cs` (`ParseWords`, namespace `Calendar.Services`; input `ParseInput(Text, Day, Lang)`, answer `ParsePreview`), with the logic moved to `Logic/Ai/` (`AiParse`, `AiContext`, `AiAnswer`: `AiJson`, `AiRefs`, `AiText`, `AiRefused`; code unchanged except that `AiParse` calls `EntryRules.Check` and `RoutineRules.Check` and builds `EntryInput`, `TaskRequest` and `RoutineRequest`, the inputs of `AddEntry`, `AddTask` and `AddRoutine`). `ParseWords` is an Execute service (it calls the hub through `HubAi`, PERF-01), permission `entries.write`, `[NoTool]` (the `ai` app calls `add_entry` and the other tools itself). Checks kept as in 0.x: input (text 1 to 500, day, lang de or en) before anything; `ai_off` before any call or count; the prompt only from the sentence (one line, none of the data block's characters) and `AiContext`; the strict reading (exactly one object, only the keys of the intent, no key twice, nesting limited); every value checked as from a stranger (time in the future and inside the horizon, minutes bounds, due date, only a known area, the same bounds as the editors through `EntryRules` and `RoutineRules`); a label resolves only to the person's own entry (`AiRefs`, the person's own row found by `FindAsync`); nothing is written except the base's count. Tests: `AiParseTests` (37) and `AiTests` (20) pass; the settings endpoints of the AI card (limit bounds, cap) and the hub address are the base's pages now and are tested there; the "task sorter counts in the same limit" test runs `ProposeTaskImport` over `ImportKit` rows.

| Endpoint today | Service | Layer | Tool proposal |
|---|---|---|---|
| `POST /api/ai/parse` | `WriteAiParse` | Service over Logic (AiParse, AiContext, AiAnswer) with the hub AI | [NoTool("it is the AI's own use; the ai app calls add_entry instead")]; the preview sheet is a page (words.html) |

### Package 6 Settings / keys (10): DONE (2026-12-04)

Built as `Service/Settings/SettingsServices.cs`: `ReadPlanSettings` (Read, `plans.read`) and `UpdatePlanSettings` (Write, `plans.write`; the bounds are `Logic/Plans/PlanSettingsRules.cs` with a `Validator`: zone a known IANA name of at most 64 characters, `HH:mm` times with the day ending after it starts, 30 to 960 minutes a day, buffers 0 to 240, horizon 1 to 42 days; what is not sent stays; the plan is marked out of date in the same transaction), and, because they need no Google token (only `GoogleStore`), `ReadCalendars` and `UpdateCalendar` (the choices read / what the AI may see / shared with the family; `UpdateCalendar` is an Execute service over the store's own connections, stopgap for package 7), all four `[NoTool]` (privacy and rights; the AI never changes what it may see). `PlanSettingsStore` moved to `Data/Plans/` with its SQL as constants for the transaction (namespace and statements unchanged). The three key services were built with package 4 (`ReadAppKeys`, `AddAppKey`, `DeleteAppKey`, all `[NoTool("keys are rights")]`, `keys.read` / `keys.write`) and the five door services (`ReadTaskV1` and the rest) too, so nothing of the table is open except the page. Tests: `SettingsTests` (7: the checks of "The planning settings are checked" including the validation part package 2 left out, every bound at its edge and one over, what is not sent stays, the plan marked out of date and a refused change writing nothing, one person never reading or changing the other's calendar, visibility values, unticking forgetting the read entries, the marks); the two 0.x tests moved out of `IntegrationTests`. `Old/Google/GoogleApi.cs` lost the plan settings, the calendar list and the calendar choice (what stays there is package 7: the client, the connection, the refresh of the calendar list, the sync and the callback). Left for package 7: `POST /api/calendars/refresh` (it calls Google).

| Endpoint today | Service | Layer | Tool proposal |
|---|---|---|---|
| `GET /api/settings/plan` | `ReadPlanSettings` | Service (Data/PlanSettingsStore) | [NoTool("plan settings", BASE-MOVE 6)] |
| `PUT /api/settings/plan` | `UpdatePlanSettings` | Service | [NoTool(same)] |
| `GET /api/app-keys` | `ReadAppKeys` | Service (Data/AppKeys) | [NoTool("keys are rights")] |
| `POST /api/app-keys` | `WriteAppKey` | Service | [NoTool(same)] |
| `DELETE /api/app-keys/{id}` | `DeleteAppKey` | Service | [NoTool(same)] |
| `GET /api/v1/tasks/{ref}` | `ReadTaskV1` | ApiDoor service (/api/v1, AppKeys check) | [NoTool("a door for other apps, not a tool")] |
| `PUT /api/v1/tasks/{ref}` | `UpdateTaskV1` | ApiDoor | [NoTool(same)] |
| `DELETE /api/v1/tasks/{ref}` | `DeleteTaskV1` | ApiDoor | [NoTool(same)] |
| `PUT /api/v1/dates/{ref}` | `UpdateDateV1` | ApiDoor | [NoTool(same)] |
| `DELETE /api/v1/dates/{ref}` | `DeleteDateV1` | ApiDoor | [NoTool(same)] |

### Package 7 Google, later (11; replaced by base 1.5, only carried along now)

| Endpoint today | Service | Layer | Tool proposal |
|---|---|---|---|
| `GET /api/google/client` | `ReadGoogleClient` | Service, role admin | [NoTool("secrets")] |
| `PUT /api/google/client` | `UpdateGoogleClient` | Service, role admin | [NoTool("secrets")] |
| `GET /api/google/status` | `ReadGoogleStatus` | Service | [NoTool("connection")] |
| `POST /api/google/connect` | `WriteGoogleConnect` | Service | [NoTool("outside sign-in")] |
| `POST /api/google/finish` | `WriteGoogleFinish` | Service | [NoTool(same)] |
| `POST /api/google/disconnect` | `WriteGoogleDisconnect` | Service | [NoTool(same)] |
| `GET /google/callback` | `(plain endpoint)` | Not a service: a redirect target; goes with the base's outside-account door in 1.5 | none |
| `GET /api/calendars` | `ReadCalendars` | Service | [NoTool("visibility is the family's privacy")] |
| `PUT /api/calendars/{id}` | `UpdateCalendar` | Service | [NoTool(same)] |
| `POST /api/calendars/refresh` | `WriteCalendarsRefresh` | Service | [NoTool("calls Google")] |
| `POST /api/sync` | `WriteSync` | Service (Integrations/ GoogleSync, Workers/ GoogleSyncWorker) | [NoTool("calls Google")] |

### Package 8 Stand-in, tests only (15; not services)

| Endpoint today | Service | Layer | Tool proposal |
|---|---|---|---|
| `GET /standin/feeds/{name}.ics` | `(plain dev endpoint)` | Stays outside Service/, mapped only in Development with CALENDAR_GOOGLE_STANDIN=1 (StandInFeeds.cs) | none |
| `14 routes /standin/google/* (auth, approve, token, revoke, tasks lists and tasks, calendarList, calendars, events: GoogleStandIn.cs)` | `(plain dev endpoints)` | Same; they die or change with step 6 (base 1.5) | none |

### Pages and their mocks

Mocks are in `~/projects/ui-designer-wt/calendar-kit/designer/src/live/calendar/` (kit look of base 1.4.0). Approval by the owner is still open for all of them (BASE-MOVE step 1); no page is built before its yes. Page order (BASE-MOVE step 4): Day, Week, Plan, Tasks, Import, Changes and Run, then Settings and the new places.

| Page class (route) | Mock | Note |
|---|---|---|
| `HomePage` (`/`), `DayYmdPage` (`/day/{ymd}`) | `day.html` | Day: timeline, overview card, hints, words field; fix: blocks of 30 min or less show their title |
| `WeekPage` (`/week`), `WeekYmdPage` (`/week/{ymd}`) | `week.html` | |
| `PlanPage` (`/plan`) | `plan.html` | routines and what did not fit; fix: "3x per week" not before its start date |
| `PlanTasksPage`, `PlanTasksFilterPage` (`/plan/tasks`, with filter) | `tasks.html` | fix: the date field follows the language |
| `PlanImportPage` (`/plan/import`) | `import.html` | works once base 1.5 is in |
| `ChangesPage` (`/changes`) | `changes.html` | |
| `ChangesIdPage` (`/changes/{id}`) | `run.html` | |
| `SettingsPage` (`/settings`) | `settings.html` | split: the base's places and calendar's own places |
| new: words become an entry (sheet or page) | `words.html` | preview of `WriteAiParse` |
| new: fixed dates and birthdays | `fixed.html` | own place; services of package 3 |
| new: calendar list (which to read, what the AI sees, sharing) | in `settings.html` (calendars as a row list with a detail page) | package 7 |
| base pages (AI tools, access tokens, connections, appearance) | none | the base's |

## Texts

Keys that changed (a key of a Texts file is lower case; search the new pages and the old scripts for the old names):

- `ai.parse.addEntry` -> `ai.parse.add_entry`
- `ai.parse.addRoutine` -> `ai.parse.add_routine`
- `ai.parse.addTask` -> `ai.parse.add_task`
- `ai.parse.moveEntry` -> `ai.parse.move_entry`
- `ai.parse.notBefore` -> `ai.parse.not_before`
- `ai.parse.perDay` -> `ai.parse.per_day`
- `ai.parse.perWeek` -> `ai.parse.per_week`
- `bd.yearHint` -> `bd.year_hint`
- `change.emptyText` -> `change.empty_text`
- `change.emptyTitle` -> `change.empty_title`
- `change.undoText` -> `change.undo_text`
- `change.undoTitle` -> `change.undo_title`
- `change.undoneAll` -> `change.undone_all`
- `change.undoneSome` -> `change.undone_some`
- `change.wasUndone` -> `change.was_undone`
- `day.allDay` -> `day.all_day`
- `day.nothingTitle` -> `day.nothing_title`
- `entry.allDay` -> `entry.all_day`
- `entry.deleteText` -> `entry.delete_text`
- `entry.deleteTitle` -> `entry.delete_title`
- `entry.readOnly` -> `entry.read_only`
- `fixed.addButton` -> `fixed.add_button`
- `fixed.field.urlHint` -> `fixed.field.url_hint`
- `fixed.removeText` -> `fixed.remove_text`
- `fixed.removeTitle` -> `fixed.remove_title`
- `google.connectedOk` -> `google.connected_ok`
- `google.deleteOwn` -> `google.delete_own`
- `google.deleteOwnHint` -> `google.delete_own_hint`
- `google.disconnectText` -> `google.disconnect_text`
- `google.disconnectTitle` -> `google.disconnect_title`
- `google.notSet` -> `google.not_set`
- `import.acceptAll` -> `import.accept_all`
- `import.acceptTitle` -> `import.accept_title`
- `import.acceptedAll` -> `import.accepted_all`
- `import.acceptedOne` -> `import.accepted_one`
- `import.aiNot.limit` -> `import.ai_not.limit`
- `import.aiNot.not_configured` -> `import.ai_not.not_configured`
- `import.aiNot.not_enabled` -> `import.ai_not.not_enabled`
- `import.aiNot.unavailable` -> `import.ai_not.unavailable`
- `import.aiOff` -> `import.ai_off`
- `import.areaHint` -> `import.area_hint`
- `import.byAi` -> `import.by_ai`
- `import.byRules` -> `import.by_rules`
- `import.emptyText` -> `import.empty_text`
- `import.emptyTitle` -> `import.empty_title`
- `import.gaveUp` -> `import.gave_up`
- `import.giveUp` -> `import.give_up`
- `import.giveUpText` -> `import.give_up_text`
- `import.giveUpTitle` -> `import.give_up_title`
- `import.needGoogle` -> `import.need_google`
- `import.notesHint` -> `import.notes_hint`
- `import.sortHint` -> `import.sort_hint`
- `import.useAi` -> `import.use_ai`
- `import.useAiHint` -> `import.use_ai_hint`
- `keys.appHint` -> `keys.app_hint`
- `keys.lastUsed` -> `keys.last_used`
- `keys.removeText` -> `keys.remove_text`
- `keys.removeTitle` -> `keys.remove_title`
- `keys.shownHint` -> `keys.shown_hint`
- `keys.withData` -> `keys.with_data`
- `keys.withDataHint` -> `keys.with_data_hint`
- `plan.bufApptAfter` -> `plan.buf_appt_after`
- `plan.bufApptBefore` -> `plan.buf_appt_before`
- `plan.bufEventAfter` -> `plan.buf_event_after`
- `plan.bufEventBefore` -> `plan.buf_event_before`
- `plan.dayEnd` -> `plan.day_end`
- `plan.dayStart` -> `plan.day_start`
- `plan.notPlaced` -> `plan.not_placed`
- `plan.nothingNew` -> `plan.nothing_new`
- `plan.unplacedHint` -> `plan.unplaced_hint`
- `plan.weekOf` -> `plan.week_of`
- `plan.zoneHint` -> `plan.zone_hint`
- `routine.afterWork` -> `routine.after_work`
- `routine.deleteText` -> `routine.delete_text`
- `routine.deleteTitle` -> `routine.delete_title`
- `routine.emptyText` -> `routine.empty_text`
- `routine.emptyTitle` -> `routine.empty_title`
- `routine.everyDay` -> `routine.every_day`
- `routine.field.afterWork` -> `routine.field.after_work`
- `routine.field.afterWorkHint` -> `routine.field.after_work_hint`
- `routine.field.flexibleHint` -> `routine.field.flexible_hint`
- `routine.field.toHint` -> `routine.field.to_hint`
- `routine.noStats` -> `routine.no_stats`
- `routine.oftenSkipped` -> `routine.often_skipped`
- `routine.perDay` -> `routine.per_day`
- `routine.perWeek` -> `routine.per_week`
- `sync.toSettings` -> `sync.to_settings`
- `tasks.dueOn` -> `tasks.due_on`
- `tasks.emptyText` -> `tasks.empty_text`
- `tasks.emptyTitle` -> `tasks.empty_title`
- `tasks.field.noteHint` -> `tasks.field.note_hint`
- `tasks.field.splitHint` -> `tasks.field.split_hint`
- `tasks.fromApp` -> `tasks.from_app`
- `tasks.markDone` -> `tasks.mark_done`
- `tasks.noArea` -> `tasks.no_area`

**Keys the base has too** (the start stops with the key and both files named; rename the key in both Texts files and in every use, or write `#! override` on the line above the key in both files to replace the base's text on purpose). Proposed new name in the second column:

- `day.today` -> `app.day.today`   (the base's: `base/src/Base.Ui/Texts/de.txt`)
- `day.today` -> `app.day.today`   (the base's: `base/src/Base.Ui/Texts/en.txt`)
- `err.too_many` -> `app.err.too_many`   (the base's: `base/src/Base.Ui/Texts/de.txt`)
- `err.too_many` -> `app.err.too_many`   (the base's: `base/src/Base.Ui/Texts/en.txt`)
- `own.intro` -> `app.own.intro`   (the base's: `base/src/Base.Web/Texts/de.txt`)
- `own.intro` -> `app.own.intro`   (the base's: `base/src/Base.Web/Texts/en.txt`)
- `own.title` -> `app.own.title`   (the base's: `base/src/Base.Web/Texts/de.txt`)
- `own.title` -> `app.own.title`   (the base's: `base/src/Base.Web/Texts/en.txt`)
- `settings.title` -> `app.settings.title`   (the base's: `base/src/Base.Ui/Texts/de.txt`)
- `settings.title` -> `app.settings.title`   (the base's: `base/src/Base.Ui/Texts/en.txt`)

## Own colours, inline sizes and script tricks

A page of 1.0 takes its colours from the tokens, its sizes from classes, and has no inline style (SEC-02). Each hit needs a decision: a token, a class, or gone.

### Own colours (hex, rgb, hsl)

None.

### Inline sizes and styles (in scripts and pages; the sizes in app.css become page styles, step 4)

5 hit(s):

- `src/Calendar/wwwroot/day.js:42:  grid.style.setProperty('--rows', String((endMin - startMin) / 60));`
- `src/Calendar/wwwroot/day.js:43:  grid.style.setProperty('--row-h', ROW + 'px');`
- `src/Calendar/wwwroot/day.js:46:    lab.style.setProperty('--top', ((m - startMin) / 60) * ROW + 'px');`
- `src/Calendar/wwwroot/day.js:54:    el.style.setProperty('--top', top + 'px'); el.style.setProperty('--h', height + 'px');`
- `src/Calendar/wwwroot/day.js:55:    el.style.setProperty('--lane', String(it.lane)); el.style.setProperty('--lanes', String(it.lanes));`

### Script tricks (markup from text, timers, storage, eval)

5 hit(s):

- `src/Calendar/wwwroot/entries.js:87:    ? [{ label: t('common.delete'), kind: 'ghost', run: () => remove(), keepOpen: false }, { label: t('common.edit'), kind: 'primary', `
- `src/Calendar/wwwroot/entries.js:99:    setTimeout(async () => {`
- `src/Calendar/wwwroot/plan.js:105:    setTimeout(async () => {`
- `src/Calendar/wwwroot/settings.js:51:    try { await api('POST', '/api/sync'); toast(t('sync.synced'), { kind: 'ok' }); setTimeout(pages.refresh, 1500); } catch (e) { toas`
- `src/Calendar/wwwroot/tasks.js:121:    setTimeout(() => showKey(pages, r), 0);`

## Tests

Tests that ask a 0.x address (they ask the new services and pages instead):

- `tests/Calendar.Tests/FixedTests.cs:33:    private static async Task<List<System.Text.Json.JsonElement>> Mine(Person p) => (await p.Get("/api/entries?"`
- `tests/Calendar.Tests/FixedTests.cs:34:    private static Task<(HttpStatusCode Status, System.Text.Json.JsonElement Body)> AddNow(Person p, string titl`
- `tests/Calendar.Tests/FixedTests.cs:39:        var r = await p.Post("/api/fixed/birthdays", body);`
- `tests/Calendar.Tests/FixedTests.cs:42:        return await p.Post("/api/fixed/birthdays", body);`
- `tests/Calendar.Tests/FixedTests.cs:65:        Assert.Equal(HttpStatusCode.NotFound, (await w.Ben.Delete("/api/fixed/sources/" + added.Body.GetProperty`
- `tests/Calendar.Tests/FixedTests.cs:66:        Assert.Equal(HttpStatusCode.NotFound, (await w.Ben.Post($"/api/fixed/sources/{added.Body.GetProperty("id`
- `tests/Calendar.Tests/FixedTests.cs:67:        Assert.Equal("[]", (await w.Ben.Get("/api/fixed/sources")).Body.GetRawText());`
- `tests/Calendar.Tests/FixedTests.cs:69:        Assert.Equal(HttpStatusCode.Conflict, (await w.Anna.Delete("/api/entries/" + entryId)).Status);         `
- `tests/Calendar.Tests/FixedTests.cs:77:        var raw = added.Body.GetRawText() + (await w.Anna.Get("/api/fixed/sources")).Body.GetRawText();`
- `tests/Calendar.Tests/FixedTests.cs:126:            var r = await w.Anna.Post("/api/fixed/sources", new { title = "X", url });`
- `tests/Calendar.Tests/FixedTests.cs:139:        Assert.All((await w.Anna.Get("/api/fixed/sources")).Body.EnumerateArray(), x => Assert.Equal(System.Tex`
- `tests/Calendar.Tests/FixedTests.cs:146:        var list = (await w.Anna.Get("/api/fixed/sources")).Body.EnumerateArray().ToDictionary(s => s.GetProper`
- `tests/Calendar.Tests/FixedTests.cs:147:        Assert.True(JsonKind.Of(list[good!], "error") == System.Text.Json.JsonValueKind.Undefined, (await w.Ann`
- `tests/Calendar.Tests/FixedTests.cs:171:        await w.Anna.Put("/api/google/client", new { clientId = GoogleStandIn.ClientId, clientSecret = GoogleSt`
- `tests/Calendar.Tests/FixedTests.cs:181:        await w.Anna.Post("/api/google/disconnect", new { deleteOwnCalendar = true });`
- `tests/Calendar.Tests/FixedTests.cs:195:        Assert.Equal("[]", (await w.Ben.Get("/api/fixed/birthdays")).Body.GetRawText());`
- `tests/Calendar.Tests/FixedTests.cs:198:        Assert.Equal(HttpStatusCode.NotFound, (await w.Ben.Delete("/api/fixed/birthdays/" + id)).Status);`
- `tests/Calendar.Tests/FixedTests.cs:200:        Assert.Equal(HttpStatusCode.NotFound, (await w.Ben.Put("/api/fixed/birthdays/" + id, new { name = "X", `
- `tests/Calendar.Tests/FixedTests.cs:209:        Assert.Equal(HttpStatusCode.NoContent, (await w.Anna.Delete("/api/fixed/birthdays/" + id)).Status);`
- `tests/Calendar.Tests/FixedTests.cs:223:        Assert.Equal(HttpStatusCode.NoContent, (await w.Anna.Delete("/api/fixed/sources/" + id)).Status);`
- `tests/Calendar.Tests/FixedTests.cs:264:        var bad = await w.Anna.Put("/api/fixed/sources/" + id, new { title = "Waste", url = Feeds + "broken.ics`
- `tests/Calendar.Tests/FixedTests.cs:267:        Assert.Equal("unreachable", (await w.Anna.Get("/api/fixed/sources")).Body[0].GetProperty("error").GetSt`
- `tests/Calendar.Tests/FixedTests.cs:269:        var ok = await w.Anna.Put("/api/fixed/sources/" + id, new { title = "Waste 2", url = Feeds + "holidays.`
- `tests/Calendar.Tests/FixedTests.cs:274:        Assert.Equal(HttpStatusCode.TooManyRequests, (await w.Anna.Put("/api/fixed/sources/" + id, new { title `
- `tests/Calendar.Tests/FixedTests.cs:275:        Assert.Equal(HttpStatusCode.OK, (await w.Anna.Put("/api/fixed/sources/" + id, new { title = "Only the t`
- `tests/Calendar.Tests/FixedTests.cs:295:        Assert.Equal(HttpStatusCode.NoContent, (await w.Anna.Put("/api/instance-settings/fixed.ownAddresses", n`
- `tests/Calendar.Tests/FixedTests.cs:296:        Assert.Equal(HttpStatusCode.BadRequest, (await w.Anna.Put("/api/instance-settings/fixed.ownAddresses", `
- `tests/Calendar.Tests/FixedTests.cs:297:        Assert.Equal(HttpStatusCode.Forbidden, (await w.Ben.Put("/api/instance-settings/fixed.ownAddresses", ne`
- `tests/Calendar.Tests/FixedTests.cs:310:        await w.Anna.Put("/api/google/client", new { clientId = GoogleStandIn.ClientId, clientSecret = GoogleSt`
- `tests/Calendar.Tests/FixedTests.cs:313:        var r = await w.Anna.Post("/api/entries", new { title = "Offset (example)", start = day + "T10:00:00+01`

## What check-app.sh says now

Findings are what is left of the old layout; the file rules of 1.0 apply (the new rules are hints until the owner decides them).

```
Rules
  CODE-06  there is a package.json: the browser side has no build step
  I18N-01  the text 'day.today' is in src/Calendar/Texts/de.txt and also in base/src/Base.Ui/Texts/de.txt: give the app's text a new name (for example app.day.today), or put '#! override' on the line above it to replace the base's text on purpose
  I18N-01  the text 'settings.title' is in src/Calendar/Texts/de.txt and also in base/src/Base.Ui/Texts/de.txt: give the app's text a new name (for example app.settings.title), or put '#! override' on the line above it to replace the base's text on purpose
  I18N-01  the text 'err.too_many' is in src/Calendar/Texts/de.txt and also in base/src/Base.Ui/Texts/de.txt: give the app's text a new name (for example app.err.too_many), or put '#! override' on the line above it to replace the base's text on purpose
  I18N-01  the text 'own.title' is in src/Calendar/Texts/de.txt and also in base/src/Base.Web/Texts/de.txt: give the app's text a new name (for example app.own.title), or put '#! override' on the line above it to replace the base's text on purpose
  I18N-01  the text 'own.intro' is in src/Calendar/Texts/de.txt and also in base/src/Base.Web/Texts/de.txt: give the app's text a new name (for example app.own.intro), or put '#! override' on the line above it to replace the base's text on purpose
  I18N-01  the text 'day.today' is in src/Calendar/Texts/en.txt and also in base/src/Base.Ui/Texts/en.txt: give the app's text a new name (for example app.day.today), or put '#! override' on the line above it to replace the base's text on purpose
  I18N-01  the text 'settings.title' is in src/Calendar/Texts/en.txt and also in base/src/Base.Ui/Texts/en.txt: give the app's text a new name (for example app.settings.title), or put '#! override' on the line above it to replace the base's text on purpose
  I18N-01  the text 'err.too_many' is in src/Calendar/Texts/en.txt and also in base/src/Base.Ui/Texts/en.txt: give the app's text a new name (for example app.err.too_many), or put '#! override' on the line above it to replace the base's text on purpose
  I18N-01  the text 'own.title' is in src/Calendar/Texts/en.txt and also in base/src/Base.Web/Texts/en.txt: give the app's text a new name (for example app.own.title), or put '#! override' on the line above it to replace the base's text on purpose
  I18N-01  the text 'own.intro' is in src/Calendar/Texts/en.txt and also in base/src/Base.Web/Texts/en.txt: give the app's text a new name (for example app.own.intro), or put '#! override' on the line above it to replace the base's text on purpose
  CODE-07  src/Calendar/wwwroot/app.js is a leftover of 0.x (pages are C# now; remove it when the move is done)
  CODE-07  src/Calendar/wwwroot/i18n is a leftover of 0.x (pages are C# now; remove it when the move is done)
  CODE-07  src/Calendar/wwwroot/index.html is a leftover of 0.x (pages are C# now; remove it when the move is done)
  WARN SVC-01 src/Calendar/Ai/ is not a layer folder (the layers are Data, Logic, Service, Pages, Components, Texts, Migrations, Assets, and wwwroot for static files; Integrations and Workers when needed)
  WARN SVC-01 src/Calendar/Entries/ is not a layer folder (the layers are Data, Logic, Service, Pages, Components, Texts, Migrations, Assets, and wwwroot for static files; Integrations and Workers when needed)
  WARN SVC-01 src/Calendar/Fixed/ is not a layer folder (the layers are Data, Logic, Service, Pages, Components, Texts, Migrations, Assets, and wwwroot for static files; Integrations and Workers when needed)
  WARN SVC-01 src/Calendar/Google/ is not a layer folder (the layers are Data, Logic, Service, Pages, Components, Texts, Migrations, Assets, and wwwroot for static files; Integrations and Workers when needed)
  WARN SVC-01 src/Calendar/Planner/ is not a layer folder (the layers are Data, Logic, Service, Pages, Components, Texts, Migrations, Assets, and wwwroot for static files; Integrations and Workers when needed)
  WARN SVC-01 src/Calendar/Plans/ is not a layer folder (the layers are Data, Logic, Service, Pages, Components, Texts, Migrations, Assets, and wwwroot for static files; Integrations and Workers when needed)
  WARN SVC-01 src/Calendar/Sync/ is not a layer folder (the layers are Data, Logic, Service, Pages, Components, Texts, Migrations, Assets, and wwwroot for static files; Integrations and Workers when needed)
  WARN SVC-01 src/Calendar/Tasks/ is not a layer folder (the layers are Data, Logic, Service, Pages, Components, Texts, Migrations, Assets, and wwwroot for static files; Integrations and Workers when needed)
  WARN SVC-01 src/Calendar/Program.cs uses an HTTP client: code that talks to another system lives in Integrations/
  WARN SVC-01 src/Calendar/Fixed/FeedFetcher.cs uses an HTTP client: code that talks to another system lives in Integrations/
  WARN SVC-01 src/Calendar/Google/GoogleClient.cs uses an HTTP client: code that talks to another system lives in Integrations/
  WARN SVC-01 src/Calendar/Fixed/FixedService.cs is a background job: work without a request lives in Workers/
  WARN SVC-01 src/Calendar/Sync/GoogleSyncWorker.cs is a background job: work without a request lives in Workers/
  WARN SVC-01 src/Calendar/Plans/PlanService.cs is a background job: work without a request lives in Workers/
  CODE-05  src/Calendar/Fixed/StandInFeeds.cs:42,50,74 reads the system clock (DateTime.Now/UtcNow, DateTimeOffset.Now/UtcNow); take it from the TimeProvider
  CODE-05  src/Calendar/Google/GoogleStandIn.cs:59,61,68,137,247 reads the system clock (DateTime.Now/UtcNow, DateTimeOffset.Now/UtcNow); take it from the TimeProvider

14 layout warning(s): they do not fail now; with base 1.2 they are findings (docs/GUIDE.md, the layout of an app).
16 finding(s).
```
