# Working rules (full text)

This is the full text of the rules; `CLAUDE.md` is the short version.

# calendar: working rules

An app of the owner's family: the plan of the day. It reads the family's calendars, turns what the owner wants to do and the tasks of every area of his life into realistic blocks, and writes them into a calendar of its own. Built on the shared base of the app family (not started from it yet).

1. **Scope first.** Read [docs/SCOPE.md](docs/SCOPE.md) and [docs/STATE.md](docs/STATE.md) before starting. One milestone is open at a time; a new idea goes into `docs/IDEAS.md`, not into code. Update `docs/STATE.md` at the end of your work.
2. **Design before code:** `docs/ARCHITECTURE.md` (plain SQL, the Google connection, how a plan is made and undone) is written and read by the orchestrator before any feature code.
3. **Calendars of other people are never written** (the owner's decision of 22 Dec). The app writes into the calendars it made itself and into the Google calendars the person **owns** (role "owner" and data owner), there only the entries the person organises, only the fields that changed, and only while the person's switch "In der App bearbeiten" is on; a wrong write is worse than a missing feature, so an unclear case is refused with a plain message. The AI writes into its own calendar and THE own one as before, and elsewhere only where the person allowed it per calendar; never an entry with guests. The planner writes only into "Plan". Every write goes through `EntryWrites`, the journal and `GoogleWriter` (ARCHITECTURE 2.2).
4. **Every app of the family works alone.** The hub adds one sign-in and the access to the AI; without them the app still shows and plans.
5. **Nothing private in the repository:** no real name, address, domain, account, calendar name or event text, also not in tests, pictures and sample data. Examples are made up.
6. **Never type a real password and never sign in to a real Google account.** The owner connects Google himself; tests run against a stand-in.
7. **Small and readable**, plain SQL, no build step in the browser, no new packages beyond what the base allows.
8. **Say what was not checked.** Report to the owner in German, short; files in English.
9. **Releases, the GitHub repository and the deployment are the orchestrator's** and need the owner's yes. No push.

## Rules of the base

Built on the shared base of the app family. base version: **2.0.1-dev.72** (the copy in `base/`, synced with `sync-base.sh --pre` from the tag v2.0.1-dev.72; `base/COMMIT` names the commit; base releases 2.0.0 at the end). The copy is never edited here (CODE-07); the rulebook is [base/RULES.md](base/RULES.md). Our rules above come first and win where they differ.

10. **The rulebook is [base/RULES.md](base/RULES.md).** Every rule there applies here; cite the numbers (`AUTH-03`) in comments and reviews. A SHOULD rule that this app does not follow is written down with its reason in `docs/DECISIONS.md`.
11. **`base/` is a copy and is never edited here** (CODE-07). A change to it goes into the base repository and comes back with its `scripts/sync-base.sh`; `scripts/check-app.sh` shows drift. After a sync, the version above changes with it.
12. **Before building a part of the interface, look at the catalogue** (`/base/catalog.html`, KIT-02) and use what is there: `shell()`, `field()`, `openDialog()`, `toast()`, `emptyState()`, icons through `icon()`. Something missing that a second app would need too belongs into the base, not here.
13. **The colour of this app is one variable** (COLOR-01): `--accent-hue: 255` in `src/Calendar/wwwroot/app.css`. No colour values anywhere else.
14. **Every text goes through `t()`** in German and English (I18N-01); the server answers failures with a code that has a text (I18N-02).
15. **The server:** endpoints under `/api` are behind the guard (SEC-03, SEC-04); take the person from `ctx.Person()`, check input with a `Validator` (FORM-02), name the owner in every SQL statement (DATA-03), return `Result` or `Error` (CODE-04). Schema changes are a new numbered script in `Migrations/` (DATA-02). A new setting gets a `SettingRule` (OPS-03). An endpoint that needs a role is mapped with `.RequireRole("admin")` (SEC-03). What the app is (name, description, icon, roles, `AccentHue` equal to `--accent-hue`) stands once in the `BaseAppOptions` of `Program.cs`; `/api/about` is made from it (CONTRACT-02).
16. **No new packages, no build step in the browser, no variables in the Compose file** (CODE-02, CODE-06, OPS-02).
17. **Verify by running** (TEST-02): `docker compose up -d --build`, then look at the change at 375 px and wide, light and dark. Say what was not checked.
18. **Docs change with behaviour.** Commits are small with a clear subject.

## Map

| Where | What |
|---|---|
| `src/Calendar/Program.cs` | Start: `AddBase`, `StartBaseAsync`, `UseBase`, `MapBase`, then the app's own services and endpoints. |
| `src/Calendar/Items/` | The example feature (store and endpoints). Replace it by what the app is for; keep the pattern. |
| `src/Calendar/Migrations/` | The app's numbered SQL scripts (`NNN_name.sql`). |
| `src/Calendar/wwwroot/` | `index.html`, `app.css` (the accent), `app.js` (pages), `i18n/` (texts), the PWA files. |
| `base/` | The copy of the base: C# modules (`src/Base.*`), the look (`ui/`), `RULES.md`, `VERSION`, `MANIFEST`. |
| `Dockerfile`, `docker-compose.yml` | One container plus PostgreSQL, one volume (OPS-01). |
