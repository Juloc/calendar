# Moving calendar onto base 1.x: the plan

Status: **plan only, waiting for the owner's yes** (written 2026-12-04). Nothing here is built yet.

## Where we stand

- **Live:** calendar 0.2.0 on base 0.3.4 (JS pages, JSON endpoints).
- **On `dev`, not released:** the sync to base 0.5.0 (the AI through the base's `HubAi`, the minimal Compose file, `pwa()`). See [STATE.md](STATE.md).
- **Base now** (looked up live on 2026-12-04): tag `v1.4.0`. todo and ai run on 1.3.1. 1.4.0 breaks nothing compared with 1.3.1. It adds the kit parts calendar needs: `DayRail`, `WeekGrid`, `WeekStrip`, `YearGrid`, the Month, Time and Date pickers, `TintDot`, `TriState`, `WeekdayChips`, and `Toast` with one-tap Undo. **Target: base 1.4.0.**
- **What 1.0 means:**
  - Pages are drawn on the server in C# (`[Page]`, `Load`, `Define`, `Post`).
  - Services come in three layers (SVC-01), and the texts live in `Texts/*.txt`.
  - The 0.x JS kit is gone. So every calendar page is rebuilt, and none is carried over.
  - **The model is caddy** (`caddy/docs/migration-1.0.md`):
    - run `base/scripts/migrate-1.0.sh` on a branch;
    - turn the endpoints into services, with the SQL unchanged;
    - then build the pages one by one;
    - then try it on a copy of the live database;
    - then release it with a guard that rolls back by itself.
  - todo and ai were started fresh on 1.x, so they are models for the look and the tools, not for a move.

## 1. What maps to what

| calendar today | on base 1.4.0 |
|---|---|
| Local accounts, sign-in, second factor | The base's accounts, unchanged. The rows stay; migrations accounts 005–012 run at start. |
| Sign-in through JulOS | A runtime setting (`/settings/connect`, "Signing in with the centre"), not code. **Catch:** a hub person is a *new* user row, found by `sub`. The base does not link it to an existing local account, so calendar data would not follow. See question 3. |
| JS pages (`wwwroot/*.js`), `shell()`, `openDialog()` | C# pages with the kit (`tokens.css`, `kit.css`, `Kit/`). One page class per page and one `p/<Page>.css` if needed. |
| `wwwroot/i18n/de.js`, `en.js` | `Texts/de.txt`, `Texts/en.txt`. `migrate-1.0.sh` converts them. |
| 82 JSON endpoints (`Map*` in `Program.cs` and `*Api.cs`) | Services (Data / Logic / Service, SVC-01), each with `[Tool]`, `[Tool(Main = true)]` or `[NoTool("why")]` (TOOL-01..05). Deletes and rights get `Danger.Dangerous`. |
| Settings page (one long page) | The base's settings places (`/settings/appearance`, `/installation`, `/connections`, `/connect`, `/ai-tools`, `/access-tokens`) plus calendar's own places in the person menu: Google, calendars, plan times, fixed dates, app keys. |
| AI: `HubAi`, `AiContext`, `AiParse` (words become an entry) | Unchanged in the logic. The preview sheet becomes a page or sheet on the server. The AI and Connections cards are the base's. |
| Tools for the ai app (MCP) | New. Every app gets `POST /api/mcp/v1`. Calendar adds `[Tool]` on its services, `Texts/tools.en.txt`, and `aitool.<tool>.title/.text` in de and en for every write tool. The ai app connects with the scope `tools` (`ConnectOptions { Scopes = [ConnectScope.Tools] }`). Proposed tools are in section 6. |
| Google connection (own OAuth, PKCE, tokens in `google_connection`, sync, outbox) | **Stays calendar's own for the move**, marked as a stopgap (C-14, CODE-07). The base will build "connect an outside account" from todo's Google stopgap (JulOS decision 2026-12-04), but it does not exist in 1.4.0. Calendar switches when it does: a later step, not this move. |
| `/api/v1` door for other apps (app keys, tasks, dates) | Kept as an `ApiDoor` service endpoint. The tasks half moves to todo at todo's milestone 4 (SCOPE.md decision 1), not in this move. |
| PWA (`pwa()`, `ShellPaths`) | The base's 1.x worker. Pages work without script (PAGE-01). |
| `scripts/test.sh` | `base/tools/check.sh` (TEST-03): build, file rules, tests with page budgets at 10 000 rows (PERF), and a walkthrough at 375, 820 and 1440 px. `walkthrough-seed.sql` and `walkthrough-pages.txt` are new. |

## 2. Pages

The ui-designer holds eight calendar pages (`ui-designer/designer/src/apps/calendar.json`, live mocks in `designer/src/live/calendar/`). They are the layouts to keep; only the look changes to the kit.

**Note:** these mocks were made with the old shared `mock.css`, not captured from the kit like todo's, ai's and caddy's. So they show the layout, not the 1.x look. **Before a page is built, its mock is redrawn in the kit look in ui-designer and the owner sees it** (base lesson: a look built "by eye" after a mockup was rejected; the approved mockup is the spec).

| Page | Mock | Change in the move | Kit parts |
|---|---|---|---|
| Day (timeline, overview card, hints, words field) | day.html | Redraw in kit look. **Fix:** blocks of 30 min or less show their title. | `DayRail`, `HeroCard`, `HintAction`, `TintDot`, `Toast`+Undo |
| Week | week.html | Redraw in kit look | `WeekGrid` / `WeekStrip`, `TintDot` |
| Plan: routines (and what did not fit) | plan.html | Redraw. **Fix:** a routine "3× per week" is not planned before its start date. | `RowList`, `WeekdayChips`, Time picker |
| Plan: tasks (inbox, areas) | tasks.html | Redraw, or leave out if tasks go to todo first (question 2). **Fix:** the date field follows the language. | `RowList`, Date picker, `FilterChips` |
| Plan: Google Tasks import | import.html | Leave out or keep (question 2). | `RowList`, `ApplySteps` |
| Changes (runs, undo) | changes.html | Redraw | `RowList`, `Toast`+Undo |
| A run in detail | run.html | Redraw | `RowList`, `StateChip` |
| Settings | settings.html | **Changed:** split into the base's places and calendar's own places (section 1) | base settings parts, `TriState` (calendar visibility) |
| Words become an entry (preview sheet) | none | **New mock needed** | sheet, `ResultBox` |
| Google connect (client, consent, calendars) | part of settings.html | **New mock needed** (todo's approved Google set-up page is the model) | `FileRow` (client file), `TintDot` |
| Fixed dates and birthdays | part of settings.html | **New mock needed** as its own place | `RowList`, Date picker |
| AI tools, access tokens, connections | none (base pages) | None: the base's pages | — |

## 3. Data

- **The base move itself changes no calendar table.** The SQL stays as it is.
- At start, the base runs its own migrations:
  - accounts 005 to 012 (form token, connect, access tokens, freed tools, statements);
  - web 001 to 004 (settings, hub, `ai_calls`, and the move of a stored `ai.hub_url`/`ai.hub_key` to `hub.api_url`/`hub.app_key`).
- Calendar's own `011_drop_ai_usage.sql` (from the 0.5.0 work) drops the old counter.
- **The live stack changes shape:** from the old Compose (init container, password file, one volume with sub-paths) to the base's minimal two-volume file (`data` with `secret.key`, `db`). `secret.key` must move unchanged, because every Google token and secret is encrypted with it.
- **Trial on a copy first, as caddy did:**
  1. Take a dump of the live database and a copy of the live `data` folder.
  2. Start them in a throwaway postgres with no network, with the new image.
  3. Check:
     - all migrations applied;
     - health is 200;
     - the row counts of every calendar table are equal before and after;
     - one Google token still decrypts (status "connected", no "needs reconnect");
     - Day and Week show the same blocks.
  4. Remove the probe containers and volumes afterwards (C-21).
- **Release:** take a fresh dump right before. Start a guard container that rolls back to 0.2.0 and the dump if health is not green within about 7 minutes.
- **The old version can still start** on the unchanged tables, so going back is the 0.2.0 image plus the dump.

## 4. Steps

**By day** (the machine is shared): only fast unit tests of the part touched, through `devq nice -n 10`, with no containers and no browser. These are the pure classes: planner, parsers, the AI reader, rules.
**At night:** the full check, `base/tools/check.sh`: build, rules, every test with page budgets, and the walkthrough at three widths. Then the stand-in stack, with screenshots light and dark at 375 px and wide.

Each step goes on a branch off `dev` and is merged into `dev` when its check is green.

1. **Start the move.**
   - What: branch `base-1` from `dev`, `migrate-1.0.sh`, then `sync-base.sh --major` to 1.4.0.
   - Done when: it builds with stubs, and `docs/migration-1.0.md` lists every endpoint and page.
   - Day: build only.
   - Night: none.
2. **Endpoints become services.**
   - What: 82 endpoints become services with the SQL unchanged. Each one gets `[Tool]` or `[NoTool]`. The tests are pointed at the services.
   - Done when: every old test is ported and passes, `check-app.sh` is clean, and the weekday test is fixed.
   - Day: pure tests.
   - Night: full test run.
3. **Mocks in the kit look.**
   - What: in ui-designer, redraw the 8 pages and draw the 3 new ones (section 2).
   - Done when: **the owner says yes to each page.**
   - Day: nothing to run.
   - Night: none.
4. **Pages, one at a time** (Day, Week, Plan, Changes and Run, then Settings and the new ones).
   - What: build each page to its approved mock. It must work without script, and the three bugs are fixed on their pages.
   - Done when: each page is seen at 375 px and wide, light and dark, the walkthrough is green, and the page budget holds at 10 000 rows.
   - Day: pure tests of the page's logic.
   - Night: full check and screenshots.
5. **Tools for the ai app.**
   - What: `tools.en.txt`, the `aitool.*` texts, `Danger` set, and the Main tools chosen.
   - Done when: the start passes the base's tool checks, and a stand-in client lists the tools and is refused a write until the tool is freed.
   - Day: tool unit tests.
   - Night: full check.
6. **Trial on a copy of the live data** (section 3).
   - Done when: all checks of section 3 are green and written in `docs/migration-1.0.md`.
   - Day: none.
   - Night: the trial run itself.
7. **Release 1.0.0.** Only with **the owner's yes** (C-04).
   - What: `dev` into `main`, the tag, the GitHub Release, then deploy with the guard.
   - Done when: live health is 200, the version is 1.0.0, and the owner signs in and sees his day.
8. **Later, not part of this move:**
   - switch Google to the base's outside-account part when it ships;
   - hand the tasks to todo (todo milestone 4);
   - link hub sign-in to existing accounts once the base offers it.

A rough size, from caddy: steps 1 and 2 take one to two days of build work. Step 4 is the largest, about one page per build session. Only one builder runs at a time (C-08, C-20).

## 5. Open questions for the owner

1. **Which base version?**
   - **(Recommended) 1.4.0:** it has the day and week parts calendar needs and breaks nothing compared with 1.3.1.
   - 1.3.1, like todo and ai; calendar would then build stopgaps for the day rail and week grid.
2. **Tasks pages in the move?**
   - **(Recommended) Leave tasks as they are in the data, but build no new tasks pages.** The tasks keep being planned, and todo takes them over at its milestone 4. Saves two pages that would be thrown away.
   - Rebuild the tasks and import pages too, so nothing is missing until todo is ready.
3. **Sign-in through JulOS:** a hub sign-in makes a new user without your calendar data.
   - **(Recommended) Keep the local sign-in for calendar until the base can link a hub person to an existing account.** Ask the base for that part.
   - A one-off script in calendar moves your data from the local user to your hub user, tried on the copy first.
   - Start fresh with the hub user (Google connect again, routines again).
4. **Release the 0.5.0 work on `dev` first?**
   - **(Recommended) No: go straight to 1.0.** The 0.5.0 pages would be replaced in days, and the AI key move does not matter while no key is set.
   - Yes: release 0.5.0 first, as a smaller step that proves the new Compose shape live.
5. **Google during the move:**
   - **(Recommended) Calendar keeps its own Google connection as a marked stopgap,** so the tokens stay and nobody connects again.
   - Wait for the base's outside-account part before the move (this blocks the move for an unknown time).

## 6. Proposed tools for the ai app

Read tools are `[Tool]`. Writes are freed by the person on `/settings/ai-tools`. Deletes are `Dangerous`.

- **Main:**
  - `read_day` (blocks and dates of a day);
  - `read_week`;
  - `free_time` (free stretches between two times);
  - `next_block`;
  - `add_entry`;
  - `move_entry`;
  - `mark_block_done`;
  - `skip_block`;
  - `plan_now` (run the planner for a day);
  - `undo_run`.
- **Other:**
  - `read_hints`;
  - `read_overview`;
  - `list_routines`;
  - `add_routine`;
  - `delete_entry` (Dangerous).
- **`[NoTool]`:**
  - the Google client and connect (secrets, outside sign-in);
  - app keys (rights);
  - calendar visibility and sharing (privacy of the family);
  - plan settings.
