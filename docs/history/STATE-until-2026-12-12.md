# State until 2026-12-12 (moved from STATE.md; the security review points and the older notes stay here)

Every session updates this page at the end of its work. Short on purpose; the full log up to 2026-12-07 is in the history file at the end.

## Where it stands

- **Live: 1.0.0-dev.1** (2026-12-11, base 2.0.0-dev.68), a fresh database on the two-volume stack (port 8107, also on the proxy network); healthy, `/api/health` 200 through the proxy. The 0.2.0 volume stays beside it as the way back. **The owner still has to:** make the first account (setup code in `docker compose logs app`) or install through the hub, connect the hub, then Google. See [DEPLOY.md](DEPLOY.md), [FIRST-RUN.md](FIRST-RUN.md).
- **Being built (2026-12-11):** the owner's daily-use choices (DECISIONS "Daily use", mockup `docs/mockups/2026-12-11-daily-use.html`): branch `build/views` (schedule, month, day, week, left menu, + button) and `build/entry` (repeat, place, note, colour, reminder, quick entry without AI).
- **In `dev` (not released): the 1.0 move.** Base 2.0.0-dev.3 (`base/COMMIT`). All pages are server pages: Day, Week, Plan, Routines, Changes, Run, Settings, Calendar detail, Fixed dates, Words sheet. Google runs on the base's outside account part (`012_google_outside.sql`). 0.x leftovers are gone; Fixed and Planner sit in the layers. At the handover of 2026-12-05 the full suite was 324 of 324 and the walkthrough had 0 faults.
- **Fix round 1 (2026-12-06) is merged:** the outbox has a version (`013_outbox_version.sql`), an acknowledgement deletes only the sent version, an unreadable Google event is not taken for deleted, a write dropped after seven days becomes a `not_sent` notice. Details in DECISIONS.md "Fix round 1".
- **Milestone 5:** slices 5a (plain overview and hints), 5b (AI context and gateway client) and 5c (words become an entry: `ParseWords`, preview only) are built. Slice 5d ("may enter" without a preview) is not built.
- **Views (branch `build/views`, 2026-12-11, not merged):** the pages follow the owner's mockup of the daily use: places Schedule (`/`), Day (`/day`), Week (`/week`, three days on a phone), Month (`/month`), Plan, Changes, Settings; a hamburger menu and one "+" at the bottom right instead of the bottom bar. Stopgaps for the base chief: `MenuDrawer`, `AddFab`, `AppPlaces`, `FamilyToggle`, `ScheduleList`, `MonthChips`, the phone week in `WeekPage.css`. Entry sheet, repeat and quick entry are the other branch's (`build/entry`).
- Scope: [SCOPE.md](SCOPE.md); design: [ARCHITECTURE.md](ARCHITECTURE.md); deviations: [DECISIONS.md](DECISIONS.md); the move: [BASE-MOVE.md](BASE-MOVE.md), [HANDOVER.md](HANDOVER.md), [migration-1.0.md](migration-1.0.md).

## Entry sheet (branch build/entry, 2026-12-11, not merged)

An entry has place, note, colour, repeat and reminder (migrations 014 and 015); a repeat is a rule expanded into occurrences in every read; "this one" and "all" for change and delete; Google carries all of it (own calendar read as series); the sheet has a quick entry line without AI; a reminder worker sends bell and push once per occurrence. Links to an occurrence need `?on=date` (`DayKit.Href` should add it: the views builder's file). Not built: "as a task to To-Do".

## Next step

1. Branch `build/ai-changes` (89b819e, pushed, not merged): the AI's write tools tell the base's AI changes part (TOOL-06; AddEntry and AddRoutine with undo, MoveEntry and SetBlockState recorded without undo, DeleteEntry to a restorable archive, `/changes` links to `/settings/ai-activity`). Run the full suite and the walkthrough on it, merge into dev with `--no-ff`, fast-forward `migrate-1.0`.
2. Tell the base chief about two gaps: (a) `PlanNow` and `UndoRun` are Execute services with their own connections, so the base records nothing for them; (b) the base's undo gets only an id, so an update cannot be undone.
3. Then sync base dev (edeceaa or later): it brings the admin page `/settings/outside` for the Google client id and secret.

## How to start, test, publish

- Run locally with the stand-ins for Google and the hub's AI: `docker compose -f docker-compose.yml -f docker-compose.standin.yml up -d --build`, page at `http://127.0.0.1:18028` (stand-in client id and secret on `/standin/google/`; feeds `http://127.0.0.1:8080/standin/feeds/{waste,holidays,forever,bad-item,...}.ics`). Needs Compose 2.24 or newer.
- Tests: `scripts/test.sh` (throwaway PostgreSQL); before a merge also `base/tools/check.sh` and the walkthrough. Drift: `scripts/check-app.sh .`.
- Release (dev to main, tag, GitHub Release) only with the owner's yes; no push without it.
- Windows notes (the move to the Debian machine): builds and tests went through the heavy-job wrapper (at most two heavy jobs); Docker Desktop needs its `resources/bin` on PATH; git ignores case, so the ignore rule is `/data/`; `.gitattributes` keeps LF and base is synced only from an LF clone (`core.autocrlf=false`); tests turn InvariantGlobalization off on Windows (IANA zones).

## Waiting on others

- Todo's plannable door (branch `calendar-door` in todo): then calendar reads todo's items and reports progress, and its own task code goes.
- The base Calendar kit slice: then the six stopgaps in `Components/Stopgaps.cs` are swapped for the kit's parts. Marked stopgaps (the base chief chat is to be told): short rail blocks, no all-day row in `WeekGrid`/`DayRail`, `WeekGrid` hides titles below 600 px (so `WeekAgenda`), the base date field follows the browser language (`DateText`), `MiniIconLink`.
- The release image on an empty database (needs Docker Hub).
- Small flaws: a stray mark in the phone dock; a sentence doubled on the Settings Google card and the calendar card; the time fields are the browser's.

## Known deviations and not verified

- **Deviations:** `check-app.sh` leaves CODE-05 (the two stand-ins) with its reason written down; the live stack in `deploy/stack/` still has the old Compose shape (random password file, one volume with sub-paths): switching to the base's two-volume file is a data move for the owner to decide. The page budgets of Day and Week are declared (`Calls = 5/4`, `Trips = 14/12`) because planner and Google store use connections of their own. A very busy week (about 24 entries a day) goes over 100 kB on Week.
- **Not checked, still open:** anything with the real Google (consent screen, scopes' sensitivity, PKCE, redirect rules, `If-Match`, the own calendar on a phone, real Tasks answers); the real hub and a real model (schema discipline, German local times); the real hub's sign-in with the base's client; the move of a stored `ai.hub_url`/`ai.hub_key` by the base's migration on live data; the morning run at a real five o'clock; a summer-time day; all-day entries spanning several days (shown as one day); blocks edited in Google's app; the English texts on screen; the proposal view of the Words sheet in a browser; the Day page with a `not_sent` notice; the real feed from the Internet and `RDATE` rules. Fix round 1: build and full suite were not run in the cloud session that made it (merged since; run `scripts/test.sh` to confirm).
- Not built: slice 5d, Google Tasks read-in on the new base (`TaskImportGoogleTests` excluded), a page for the Google client in the app (comes with the base's `/settings/outside`), the backup text.

## For the security review

1. Tokens and client secret: encrypted with `SecretBox`, owner id bound; never in a response, never logged (only fixed codes), deleted on disconnect. Now held by the base's outside account part; calendar keeps `google_state`.
2. The one write path: `GoogleWriter` takes the calendar from the person's own-calendar row and refuses other calendars; client write methods are `internal`; a test scans the sources. Not proven against real Google.
3. The return from Google is a public route outside `/api`: single-use state for ten minutes, equal to a `Lax` cookie, person from the stored flow; the redirect address depends on the base's trusted-proxy setting behind a proxy.
4. Scope check: a grant with an extra scope is revoked at once.
5. Who sees what: every statement names `user_id`; the one cross-person query is `EntryStore.ListFamilyAsync` (busy entries only, only shared and chosen calendars).
6. Admin only: the Google client settings.
7. The stand-in exists only with `CALENDAR_GOOGLE_STANDIN=1`: no production Compose file may set it.
8. Read-calendar events (titles of ticked calendars) are cached in the database; deleted on un-ticking and on disconnect; backups contain them.
9. The sync worker logs only exception type names and fixed codes.
10. Input goes through `Validator`; CSP allows no inline style or script.
Milestone 4 review points: `Tasks/AppKeys.cs`, `Tasks/AppApi.cs` (the `/api/v1` door), `Tasks/Sorting.cs` (what the AI is given, the one POST to the hub), `Tasks/TaskImport.cs`, `Planner/DayPlanner.cs`, `Fixed/FixedStore.cs`. AI: `AiContext` is the only way data reaches a prompt; `ParseWords` writes nothing but the AI count. Full detail in the history file.

## For the base (tell the orchestrator)

- A `calendar` glyph is missing from the icon set (the app uses `clock`).
- `docker-compose.yml` cannot run next to other apps because every app binds `127.0.0.1:8080`; the stand-in file re-maps the port with `!override`.
- The two gaps and the stopgaps listed above.

## Open questions for the owner

- None new. First account, Google project and client, second person and trusted proxy of the live stack are the owner's to do ([FIRST-RUN.md](FIRST-RUN.md)); a release only with his yes.

Older history: [docs/history/STATE-until-2026-12-07.md](history/STATE-until-2026-12-07.md)
