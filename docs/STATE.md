# State: where calendar stands (hand-over page)

Every session updates this page at the end of its work. Short on purpose (about 5 KB); older notes, the security review points and the full log are in [history](history/).

## Now (24 Dec)

- Branch `build/routines-week` (from dev): stage 1 of "routines as a week": services and migrations 040 to 042 (ARCHITECTURE 4.9), base 2.0.1-dev.101. Stage 2 (base `DayMarks`, trial copy of feat/day-marks) and stage 3 (the page and window) are built. Open: the window loads the page under it again after save, pause and delete (base `DialogHost`); no panel at the right from 2000 px; the four weeks stand as numbers, not signs (all need base parts). Proof: `Routine*Tests`, checks on GitHub. Not looked at in a browser, not tried against the real Google.
- Branch `build/feedback-1` (from dev, with the trial `base/` of decision 1026: take the tag's before the merge): the owner's eight points on the calendar view, ARCHITECTURE 8. A click in the overview's list loads the page (no part swap on a link in base); the list keeps its place (`Pager.Keep`).
- Branch `build/todo-blocks` (from dev): To-Do's open items as blocks, tick back, slot told; own tasks, areas, Google Tasks read-in and the door's task paths removed (tables stay; migration 038, 037 is another branch's). ARCHITECTURE 7.1, tests `TodoBlockTests` (stand-in of the door). Checks on GitHub only. **Not looked at in a browser, not tried against a real To-Do.**
- Branch `fix/compare-dev4` (from dev with the To-Do blocks): the points A1 to A22 of the comparison of 1.1.0-dev.4 (without A16). Looked at in headless Chromium at 375 and 1440 with made-up data; not on a real phone, not against the real Google or To-Do. Open for base: the guard of a form cannot be told by the server that it holds unsaved text (small window, "More", "Cancel" still drops it); a quiet danger icon key is grey (the app uses the danger kind); base's Agenda draws a card and a month name for every loaded piece (the overview therefore loads whole months).
- Attachments of entries (branch `build/attachments`, ARCHITECTURE 3.13, migration 037; 036 is another branch's): row "Anhang" and page `/entries/{id}/files`. Proof: `EntryFileTests`, on GitHub only. **Not looked at in a browser**, not checked against the real Files app.
- Branch `build/ai-calendars` (from dev 1.1.0-dev.3): the AI's tools are sorted (ARCHITECTURE 2.2, 6.6; migration 036): one switch per calendar, default off, "Plan" too; writes outside refuse; deletes ask. Proof: `AiFreedTests`, check on GitHub. Not looked at in a browser, not tried with the KI app or the real Google. Routines and birthdays count as "Plan", so without Google the AI cannot write them.
- Branch `build/accounts` (cut from `build/side`): up to five Google accounts per person (ARCHITECTURE 13, migration 035). Proof: `AccountsTests`, `GoogleModelTests` with two accounts, checks on GitHub only. **Not looked at in a browser** (no walk on the overloaded machine), not checked against the real Google. After a first connect the AI sees nothing of "Plan" until the person frees it (owner, 23 Dec).
- Entry window (branch `build/sheet`, ARCHITECTURE 8): the owner's draft with rows to fold open, small window for a tapped time, questions at saving, Route; day, from and to are base's `WhenRow` (decision 958, base branch `feat/when-row`; the copy in `base/` is a trial copy of it until the base is merged and released). Clicked in headless Chromium at 320 to 2560; not on a real phone, not against the real Google.
- Branch `build/side`: side menu (small month, calendar list by account with ticks for every source, migration 034), the phone's bar in one line, tap on an empty time, drag with the mouse with the question for series and guests and Undo (ARCHITECTURE 8). `base/` there is a trial copy: take the tag's before the merge.
- Calendars as files (build/ics-files, ARCHITECTURE 3.12, migration 033): out and in as .ics on "Google and calendars". Not checked against files of the real Google, Apple or Outlook (made-up files in their style).
- View menu: weekend, done blocks, 2 to 7 days (migration 032). Changes, Search, Routines, the settings areas "Time and day" and "Fixed dates" use a wide screen. Not checked against the real Google.
- The person's **own Google calendars are written** (add, change, move, delete, repeats as at Google: this one, this and all following, all; guests asked; each change taken back); calendars of others never; the AI only where allowed per calendar (ARCHITECTURE 2.1, 2.2; migrations 029, 030). **Not checked against the real Google** (stand-in only); no browser pictures yet (lines in scripts/walkthrough-pages.txt). A connected person must connect again for the new scope, and the console needs the scope added (FIRST-RUN).
- A write that waits is never taken for one that was never sent (migration 031; ARCHITECTURE 3.2): `outbox.sent`, every step looks first, given-up writes are notices, the disconnect page says what has not arrived. A given-up move between the app's calendars goes back where it was, a disconnect keeps what waits (with its author) for the calendars it keeps, a choice to tell guests stays with its act. Proof: `GoogleModelTests` (random sequences with moves, extra calendars, reconnect and the AI's rights; a failing seed is added to its fixed list). Not clicked in a browser: the new notices, the badge "wird zurückgenommen", the disconnect page's count, the AI choices on a calendar's page.
  The latest actor decides whose rules a waiting write follows (ARCHITECTURE 2.2). What the AI may see and change of a calendar is a form of its own that says what it showed; "edit in the app" off takes the AI's right with it. Wide model runs: 2000 sequences per mode, seeds 1000, 10000, 20000 and 30000 onwards, all failures fixed.

## Before (23 Dec, branch `build/lift-72`, merged into `dev`)

- On base 2.0.1-dev.72: feeds are read by base's `Base.Core.Ics` (ARCHITECTURE 1.6), the settings are areas that save at once (ARCHITECTURE 8), the two AI tasks are told to the gateway. Pictures not taken yet.

## Before (22 Dec, branch `build/calendars-2`, merged into `dev`)

- Every calendar has its colour, can be hidden, more calendars of the person's own (make, rename, delete, choose in the sheet, move), up to five reminders, "Duplicate", birthdays on the Changes page (ARCHITECTURE 3.8 to 3.10, migrations 024 to 028). Not checked against the real Google; pictures not taken yet (lines in scripts/walkthrough-pages.txt).

## Before (22 Dec, `build/julos`)

- JulOS: the calendar has a search (`/search`), three widgets (Today, Next appointment, Day plan), day notices (morning, does not fit, Google disconnected; migration 021) and a card on the person page (ARCHITECTURE 8.1 to 8.3). Base gaps: no search panel without a desk and no cross-app search, no per-kind notice switch, no search icon in the phone's top bar without a list search on the page. Not looked at yet: search and widgets in the walkthrough (375, wide, light and dark, tile sizes); the lines are in scripts/walkthrough-pages.txt.

## Before (22 Dec, branch `build/views`, not merged)

- On `build/sync-visible` (not merged): a sync that stopped reading or writing is said on the calendar (one notice with "Try again" or "Connect again") and in the settings (ARCHITECTURE 3.8); a failed read no longer counts as "last read". Not checked against the real Google.

- The calendar is one page like Google Calendar (approved mockup of 22 Dec): `/?view=day|3day|week|month|year|agenda&date=...`, bar with Today, back/forward, date and view menu; places Calendar, Routines, Changes; routines as list and tiles. All views are base parts; `Components/Stopgaps.cs`, `ViewKit.cs`, the page CSS files and the block-height rule are gone. See ARCHITECTURE section 8.
- The bar is base's `CalendarBar` (one line on a phone, long and short date chosen by the width); the unseen heading is base's `PageBody.HeadUnseen` (decision 893). On a PC every other page shows its name as a heading again (the owner, 22 Dec afternoon).
- Seen in the walkthrough (375, 820, 1440, light and dark): every view and both routine views.
- Base gaps: no single-date picker that goes there on choosing (a small dialog with a "Show" button); no legend part under the grid; no row of week dots for routine tiles (a `Meter` stands instead); no "Ask AI" in the actions (base offers it only with an AI page, which this app has not).
- Not done: ticking To-Do items in the all-day row, search, stored last view.

## Earlier (22 Dec, `build/lift-67`)

- AI calendar (build/ai-calendar, ARCHITECTURE 3.7): a person can give the AI a calendar of its own, three tools with undos; migration 020. Changes: journal of every write of the person and the AI, `read_changes`, `undo_change`, the Changes page (3.8; migrations 022, 023; branch `build/changes`).
- On base 2.0.1-dev.67. Four stopgaps are gone because base has the part: `AnchoredCard` -> `Card.Id`, `MiniIconLink` -> `LinkButton.Mini`, `FamilyToggle` -> `ToggleChip`, `DateText` -> base's date field (`ControlKind.Date`, ISO value, the page's language with script). Kept until base has the part: `AllDayChips`, `ScheduleList`, `MonthChips`, `Cats`, `WeekPage.css`, the block-height rule. The app's colour is blue (`--accent-hue: 255` and `AccentHue = 255`; graphite and `AccentColor` removed).
- The red test (`The_entry_links_and_the_plus_of_every_view_carry_the_view_as_from`) asserted `pill-add`; base now writes the page's main action as `top-act top-main` in the page head, so the assertion names that.
- Not looked at in a browser yet: the date field with script at 375 and wide; the fixed dates page.

## Earlier (13 Dec, 22:30)

- `build/bundle-1213` is merged into `dev` (b6071e3): base v2.0.1-dev.3, the seven review slices of 13 Dec (Google sync, quick entry, end date on the sheet, AI context, fixed feeds, planner fixes, keys and Changes page), migrations 018 and 019. Tests green on GitHub (518 tests, run 49165070148).
- Fixed on the way: migration 019 lets the planner write the `rename` action of `plan_change` (the CHECK allowed only create/move/remove); a missing using in PlanTests; two test expectations (Berlin weekday window; the German sheet's date and error text).
- CI: the `build` workflow now runs base's quick check (build, budgets, all tests) and can be started by hand; `base/tools/check-gh.sh` is the full test run before a merge into `dev`.
- Looked at (23:00, probe of dev): the sheet's new "End date (optional)" field at 375 light and 1440 dark, in place under Date. Not clicked yet: the other review slices with Google connected.
- MCP (build/mcp): every person action is a base tool with its danger, undo or restore (`docs/ARCHITECTURE.md` 6.6), plus `search_entries` and `find_free_time`; page file changes for `UpdateCalendar` are none, the tool is `choose_calendar`.
- MCP: the tool door keeps "What the AI may see" (ARCHITECTURE 6.6, `AiSightTests`); a new reading tool must be added to the reviewed list there.
- Next: click the review slices; then the entry-storage slice (`docs/reviews/2026-12-13-FIXES.md`, "Still open"). Builder worktrees `../calendar-wt-*` exist only on the old PC.

## Where it stands

- **Released 1.0.0 (2026-12-13, in the store, the owner installs).** Daily use (2026-12-12): the owner's choices after Google Calendar (DECISIONS "Daily use", mockup `docs/mockups/2026-12-11-daily-use.html`).
  - Views: Schedule (`/`, start page), Day (`/day`, now line), Week (`/week`, three days on a phone, seven wide), Month (`/month`, titled chips), Plan, Changes, Settings. The base's pill (phone) and side menu (wide); the round "+" is the page's ActionBar.
  - Entries: place, note, colour, repeat (rule plus occurrences, "this one" or "all"), a reminder (bell and phone push, once per occurrence), and a quick entry line without AI ("Dentist Fri 3 pm"). Google carries all of it; the own calendar is read as series.
  - Checked: the full check is green (build, file rules, budgets, all tests, walkthrough). The signed-in pages were looked at by hand at 375 and 1440, light and dark: schedule, day with now line, week, month, menu, entry sheet, "this one only", quick entry.
- **Live:** nothing runs on the server now. The owner chose the store (2026-12-11): the hand stack and its volumes were taken down, the docker app keeps a copy of the 0.2.0 volume. **The owner installs Calendar from the store** (version 1.0.0 is published), makes the first account or signs in through the hub, then connects Google ([FIRST-RUN.md](FIRST-RUN.md)). The store still lists Calendar as installed until the docker app can forget an old stack.
- Scope: [SCOPE.md](SCOPE.md); design: [ARCHITECTURE.md](ARCHITECTURE.md); decisions: [DECISIONS.md](DECISIONS.md); lessons: [LESSONS.md](LESSONS.md); with To-Do: [DATES-WITH-TODO.md](DATES-WITH-TODO.md).

- **On base 2.0.0-dev.71 (night 12 Dec, build/base-71):** "+ New" is base's `InHeadWide`, a new entry opens a small dialog (`/entries/quick`), a single entry is deleted at once with Undo and the 30-day bin (`AddBinPurge("entry")`), Done and Skip have Undo, "Time and day" is on the Settings page. Not looked at in a browser yet (no browser in this build): 375 and 1440, light and dark.

- **On base 2.0.0 (13 Dec, version 1.0.1, on `dev`, not released):** both dev.72 workarounds are gone (Settings "Time and day" uses the page bar with `ShowOnChangeOf`; "Weitere Optionen" sits in the dialog foot). Stopgaps kept because base 2.0.0 still lacks the exact part: AllDayChips, AnchoredCard (Card has no id), MiniIconLink (LinkButton has no Mini), MonthChips (MonthGrid cuts chips on a phone), ScheduleList, DateText (date field is the browser's), FamilyToggle (base `Chips` is a swipe row without `aria-pressed`). Checked on Debian: full check green with base 2.0.0 (walkthrough pictures at 375, 820 and 1440, light and dark, looked at). Base's 2.0.0 carries the dialog mark on the phone "+", hides an empty pill and leaves room under the page (read in base's code and the pictures). Not checked: those clicks in a real browser (no click driver on this machine yet).

- **Clicked for real (13 Dec, headless Chromium over CDP, a copy of base's walkthrough with own steps, at 375, 820 and 1440, light and dark):** the "+" opens the dialog everywhere; delete with Undo works; the "More" menu lists Plan, Changes, People; nothing is covered at the page end; Save in Settings stores the value. Found: "More options" closed the dialog (base fault, stopgap `Dialog = true`; base fixed it on dev, decision 568: drop the stopgap after the next sync); the pill with Save hides while a field has focus, also on a PC (base decision 569, fixed on dev). Adding an entry without Google is refused with a clear message (by design: entries live in the own Google calendar). Not clicked: adding with Google connected (needs the stand-in connect).

## Ready for release?

- **No.** 1.0.1 is built on `dev` (base 2.0.0, real clicks, full check green), but no release while any stopgap is in the app (owner, 13 Dec). On base 2.0.1-dev.3 now (dialog foot link fixed, the More-options stopgap is gone). Waiting on base: dev.4/dev.5 (all-day row, ScheduleList, MonthGrid chips on a phone, three-day phone week, Card id, LinkButton Mini, toggle chip, rail block height, and), and the date field in the app's language (needs the owner's mockup yes via base). Then: sync, remove every STOPGAP, full check, real clicks, one bundled release round through the coordinator.

## Next step

1. Due tasks of To-Do as a small line on the day: built on `build/todo-line` (2026-12-12, `TodoSyncWorker`, migration 016, ARCHITECTURE 7.1); needs the administrator's connect with the scope `plan` and To-Do's door live. "As a task to To-Do" on the new-entry sheet is built on `build/todo-send` (`SendAsTask`, `TodoClient.SendTaskAsync`, shared `TodoLink`; needs To-Do's `POST /api/v1/items` live and the person's switch on). Still open: progress back.
2. (done for 1.0.0) The README pictures are current, with made-up data; take them again when something visible changes (C-12).
3. (done) `build/ai-changes` is merged: the AI's write tools tell the base's AI changes part (TOOL-06).
4. Small open points of the entry work:
   - Dates taken out are a union with Google's version of the series.
   - The custom repeat fields ("every 2 weeks") show even when the repeat is a plain one (no script).
   - "recognised: …" after "Read the line" starts in lower case.

## How to start, test, publish

- Locally: PostgreSQL on a free port, then `dotnet src/Calendar/bin/Debug/net10.0/Calendar.dll` with `BASE_DB`, `BASE_DATA`, `BASE_SETUP_CODE`, `BASE_OUTSIDE_STANDIN=1`, `CALENDAR_GOOGLE_STANDIN=1`, `ASPNETCORE_ENVIRONMENT=Development`, `ASPNETCORE_URLS`. Or Compose with the stand-in file ([DEVELOPMENT.md](DEVELOPMENT.md)).
- Check: `BASE_REPO=<base checkout> devq nice -n 10 base/tools/check.sh` (refuses above 85 % disk). The walkthrough's pictures cover the sign-in pages only: look at the signed-in pages by hand (LESSONS).
- A dev tag `vX.Y.Z-dev.N` equal to `<Version>` in `Directory.Build.props` builds the public image `ghcr.io/juloc/calendar:<version>`. A release to `main` only with the owner's yes.

## Waiting on others

- To-Do's plannable door live, and the administrator's connect with `plan` (see Next step 1).
- The base: the stopgaps in `Components/Stopgaps.cs`, `app.css` and `WeekPage.css` (`FamilyToggle`, `ScheduleList`, `MonthChips`, the phone week, `Cats.Class`, `DateText`); told to the JulOS chief for the base chief.
- The store catalog entry: the docker-app chat adds Calendar after its "exists" guard is live.

## Known deviations and not verified

- Page budgets of Day and Week are declared higher (planner and Google store use own connections). A very busy week goes over 100 kB.
- Not checked: the To-Do line against the real To-Do door (only a stand-in handler); anything with the real Google (consent, scopes, a series edited in Google's app, EXDATE round trip); the real hub and model; a reminder push on a real phone; "all of the series" with a moved date in the browser (tested in code only); the English and German texts on every page; a summer-time day on screen.

## Open questions for the owner

- None new. A release only with his yes.
