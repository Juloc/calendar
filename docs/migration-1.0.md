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
