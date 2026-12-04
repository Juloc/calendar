# Moving calendar onto base 1.x: the plan

Status: **agreed, building** (written 2026-12-04; the owner's answers of the 12:00 round of 2026-12-04, passed on by the JulOS chief, are worked in below and listed in section 5).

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
| Sign-in through JulOS | A runtime setting (`/settings/connect`, "Signing in with the centre"), not code. A hub person is a *new* user row, found by `sub`. **Decided (question 3): start fresh** with the JulOS user; Google and routines are set again, nothing is carried over. The base plans "the first JulOS sign-in becomes admin" for 1.6.0; until then the first account is made locally and connects the hub. |
| JS pages (`wwwroot/*.js`), `shell()`, `openDialog()` | C# pages with the kit (`tokens.css`, `kit.css`, `Kit/`). One page class per page and one `p/<Page>.css` if needed. |
| `wwwroot/i18n/de.js`, `en.js` | `Texts/de.txt`, `Texts/en.txt`. `migrate-1.0.sh` converts them. |
| 82 JSON endpoints (`Map*` in `Program.cs` and `*Api.cs`) | Services (Data / Logic / Service, SVC-01), each with `[Tool]`, `[Tool(Main = true)]` or `[NoTool("why")]` (TOOL-01..05). Deletes and rights get `Danger.Dangerous`. |
| Settings page (one long page) | The base's settings places (`/settings/appearance`, `/installation`, `/connections`, `/connect`, `/ai-tools`, `/access-tokens`) plus calendar's own places in the person menu: Google, calendars, plan times, fixed dates, app keys. |
| AI: `HubAi`, `AiContext`, `AiParse` (words become an entry) | Unchanged in the logic. The preview sheet becomes a page or sheet on the server. The AI and Connections cards are the base's. |
| Tools for the ai app (MCP) | New. Every app gets `POST /api/mcp/v1`. Calendar adds `[Tool]` on its services, `Texts/tools.en.txt`, and `aitool.<tool>.title/.text` in de and en for every write tool. The ai app connects with the scope `tools` (`ConnectOptions { Scopes = [ConnectScope.Tools] }`). Proposed tools are in section 6. |
| Google connection (own OAuth, PKCE, tokens in `google_connection`, sync, outbox) | **Decided (question 5): no stopgap.** The base's part "connect an outside account" is on base `dev` and comes in base 1.5. Calendar builds everything else on 1.4.0, then syncs to 1.5 and puts its Google sync (calendar list, events, the own calendar, the outbox) on the base's connection. Calendar's own OAuth flow, token store and revoke queue go then. Calendar 1.0 is released only after that. |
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
| Plan: tasks (inbox, areas) | tasks.html | Redraw (decided, question 2). **Fix:** the date field follows the language. | `RowList`, Date picker, `FilterChips` |
| Plan: Google Tasks import | import.html | Redraw (decided, question 2); it works once the base's Google part (1.5) is in. | `RowList`, `ApplySteps` |
| Changes (runs, undo) | changes.html | Redraw | `RowList`, `Toast`+Undo |
| A run in detail | run.html | Redraw | `RowList`, `StateChip` |
| Settings | settings.html | **Changed:** split into the base's places and calendar's own places (section 1) | base settings parts, `TriState` (calendar visibility) |
| Words become an entry (preview sheet) | none | **New mock needed** | sheet, `ResultBox` |
| Google connect (client, consent, calendars) | part of settings.html | The connection itself is the base's page (1.5); calendar keeps only its calendar list (which to read, what the AI may see, what is shared). **New mock needed** for that list. | `FileRow` (client file), `TintDot` |
| Fixed dates and birthdays | part of settings.html | **New mock needed** as its own place | `RowList`, Date picker |
| AI tools, access tokens, connections | none (base pages) | None: the base's pages | — |

## 3. Data

**Decided (question 3): start fresh.** Nothing of the live 0.2.0 data is carried over; Google and routines are set again by the owner.

- Calendar 1.0 starts on **a new, empty database and a new `data` volume** in the base's minimal two-volume Compose file.
- The live 0.2.0 volumes stay untouched beside it until the owner says they can go (deleting them for good needs his yes, C-04). Going back is the 0.2.0 image on those volumes.
- The 0.5.0 work on `dev` is not released (question 4); its migration `011_drop_ai_usage.sql` stays in the set, so a fresh database simply never has the old counter.
- Because the database is new, there is no trial on a copy. In its place: before the release, a run of the release image on an empty database in a throwaway stack with the base's walkthrough seed (all migrations apply, health 200, every page opens), then removed (C-21).
- Calendar's own tables that go with the move to base 1.5: `google_client`, `google_connection`, `google_oauth_flow`, `google_revoke_queue` (a new numbered migration drops them once the base's part holds the connection). `google_calendar`, `entry` and `outbox` stay; they get the base's connection id.

## 4. Steps

**By day** (the machine is shared): only fast unit tests of the part touched, through `devq nice -n 10`, with no containers and no browser. These are the pure classes: planner, parsers, the AI reader, rules.
**At night:** the full check, `base/tools/check.sh`: build, rules, every test with page budgets, and the walkthrough at three widths. Then the stand-in stack, with screenshots light and dark at 375 px and wide.

Each step goes on a branch off `dev` and is merged into `dev` when its check is green.

1. **Mocks in the kit look.**
   - What: in the UI Designer, redraw the 8 pages in the 1.4.0 kit (the exact classes the C# parts render, from the base's catalogue) and draw the new ones (section 2).
   - Done when: **the owner says yes to each page.**
   - Day: nothing to run. Night: none.
2. **Start the move** (runs while the owner looks at the mocks; it needs no page).
   - What: branch `base-1` from `dev`, `migrate-1.0.sh`, then `sync-base.sh --major` to 1.4.0.
   - Done when: it builds with stubs, and `docs/migration-1.0.md` lists every endpoint and page.
   - Day: build only. Night: none.
3. **Endpoints become services.**
   - What: 82 endpoints become services with the SQL unchanged. Each one gets `[Tool]` or `[NoTool]`. The tests are pointed at the services. Google stays as it is for now (it is replaced in step 6).
   - Done when: every old test is ported and passes, `check-app.sh` is clean, and the weekday test is fixed.
   - Day: pure tests. Night: full test run.
4. **Pages, one at a time** (Day, Week, Plan, Tasks, Import, Changes and Run, then Settings and the new ones).
   - What: build each page to its approved mock. It must work without script, and the three bugs are fixed on their pages.
   - Done when: each page is seen at 375 px and wide, light and dark, the walkthrough is green, and the page budget holds at 10 000 rows.
   - Day: pure tests of the page's logic. Night: full check and screenshots.
5. **Tools for the ai app.**
   - What: `tools.en.txt`, the `aitool.*` texts, `Danger` set, and the Main tools chosen.
   - Done when: the start passes the base's tool checks, and a stand-in client lists the tools and is refused a write until the tool is freed.
   - Day: tool unit tests. Night: full check.
6. **Google on the base's part** (when base 1.5 is released).
   - What: `sync-base.sh` to 1.5; calendar's sync uses the base's connection; its own OAuth flow, token store and revoke queue go (a migration drops their tables).
   - Done when: against the Google stand-in: connect, the own calendar made once, a two-way sync, a disconnect; the Tasks import reads through the same connection.
   - Day: sync unit tests. Night: full check against the stand-in.
7. **The release image on an empty database** (section 3).
   - Done when: all migrations apply, health is 200, every page opens; written in `docs/migration-1.0.md`.
   - Night: that run itself.
8. **Release 1.0.0.** Only with **the owner's yes** (C-04).
   - What: `dev` into `main`, the tag, the GitHub Release, then deploy as a new stack beside the old volumes.
   - Done when: live health is 200, the version is 1.0.0, and the owner signs in through JulOS and sets Google and his routines.
9. **Later, not part of this move:** hand the tasks to todo (todo milestone 4); remove the old 0.2.0 volumes (owner's yes).

A rough size, from caddy: steps 1 and 2 take one to two days of build work. Step 4 is the largest, about one page per build session. Only one builder runs at a time (C-08, C-20).

## 5. The owner's answers (12:00 round, 2026-12-04, passed on by the JulOS chief)

1. **Base 1.4.0**, then 1.5 for the Google part.
2. **Rebuild the tasks and import pages** in the move.
3. **Start fresh** with the JulOS user; Google and routines are set again.
4. **Straight to 1.0**, no 0.5.0 release.
5. **Wait for the base's outside-account part** (base 1.5) for Google; no stopgap.

The 17:00 round (same day):

6. **The words sheet** shows his own sentence and the AI's suggestion side by side.
7. **`undo_run`** is a write tool, not `Dangerous`: the AI may take a run back once he has freed that tool.
8. **No task tools** in calendar, not even reading: tasks belong to todo, and the AI uses todo's tools.
9. The 13 mock pages: he answers after looking at them in the UI Designer.

Process: mocks first for new or changed pages, fast tests by day, the full check at night, one heavy job at a time and only at a load under 8.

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
  - plan settings;
  - areas and tasks (they belong to todo; the owner, 2026-12-04).
