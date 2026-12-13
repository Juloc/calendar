# State: where calendar stands (hand-over page)

Every session updates this page at the end of its work. Short on purpose (about 5 KB); older notes, the security review points and the full log are in [history](history/).

## Hand-over 13 Dec 18:00 (work moves to the dev VM)

Branches on GitHub, none merged into `dev` beyond what `dev` already holds:
- `build/base-201-3`: base v2.0.1-dev.3 synced, the "More options" stopgap removed. Not checked (its check was withdrawn from the queue).
- `build/bundle-1213` (**WIP, never compiled, never tested**): `build/base-201-3` plus the seven builder branches of the review of 13 Dec (`build/google-sync`, `build/quick-entry`, `build/sheet-end-date`, `build/ai-context`, `build/fixed-feeds`, `build/planner-fixes`, `build/keys-changes`, migration 018), the chief's follow-ups and `docs/reviews/2026-12-13-*.md`. Its own `docs/STATE.md` has the details.
- Next step: run `base/tools/check.sh` once on `build/bundle-1213`, fix what is red (likely: the timing tests F2/F3 in the Google tests, the viewer test in PlanPageTests), look at the entry sheet's new end-date field (phone and wide, light and dark; a picture to the coordinator), run real clicks, then merge into `dev`. After that the entry-storage slice ("Still open" in `docs/reviews/2026-12-13-FIXES.md` on the bundle).
- Only on the old PC, not on GitHub: the click tool (a copy of base's walkthrough with own click steps, in a scratch folder; rebuild it from `base/tools/walkthrough.cs` if needed), the walkthrough pictures, and the local branch `private-history` (kept local on purpose, never pushed). No keys or access were set up for calendar.
- Open owner questions: fixed dates F6 (two update services only tests use: delete them or build edit pages); the date field in the app's language waits on base's mockup.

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

## Paused 13 Dec 17:10 (coordinator: stop until midnight)

Branch `build/bundle-1213` (worktree `../calendar-wt-bundle`) holds base v2.0.1-dev.3 (More options stopgap removed) plus seven builder branches from the review of 13 Dec (Google sync, quick entry, end date on the sheet, AI context, fixed feeds, planner, keys and Changes page; migration 018) and the chief's follow-ups. **Never compiled, never tested**: the bundled full check was withdrawn from devq before it started. Next: run `base/tools/check.sh` once on the bundle, fix what is red (watch the timing tests F2/F3 in Google and the viewer test in PlanPageTests), then the click run, then merge into dev. After that the entry-storage slice (docs/reviews/2026-12-13-FIXES.md, "Still open"). Builder worktrees `../calendar-wt-*` can be removed once the bundle is in dev.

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
