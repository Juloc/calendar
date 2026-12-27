# Calendar: start here

Plans the person's day: dates, walk, breaks and tasks, written as a realistic plan into a calendar of its own in their Google account.

Built on the shared framework. base version: **2.0.1-dev.135** (the copy in `base/`, never edited here).

**Read first:** [base/START.md](base/START.md) (how an app is built; until this copy has it, [base/RULES-INDEX.md](base/RULES-INDEX.md)), then [docs/STATE.md](docs/STATE.md) (what runs, what is open).

## Special here

- It writes the person's real Google calendars: look before writing (`outbox.sent`), keep every change undoable, never write calendars of others.
- A write that waits follows the rules of the latest actor (`docs/ARCHITECTURE.md` 2.2).
- The AI sees and changes only calendars switched on for it (default off).
- Tasks belong to To-Do: Calendar shows them as blocks and ticks back (`docs/DATES-WITH-TODO.md`).
- Develop against stand-ins (`BASE_OUTSIDE_STANDIN=1`, `CALENDAR_GOOGLE_STANDIN=1`), not the real Google.
- Google values and the AI key are typed into the app and stored encrypted, never into files.

## Where things are

| Path | What |
|---|---|
| `src/Calendar/Logic/Plans` | the planner |
| `src/Calendar/Logic/Google`, `src/Calendar/Integrations/Google` | Google sync and writing |
| `src/Calendar/Logic/Ai` | what the AI reads and answers |
| `src/Calendar/Integrations/Todo` | To-Do's door |
| `src/Calendar/Workers` | sync, plan, reminders |

## Look up when needed

- [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md): design; read by section
- [docs/DECISIONS.md](docs/DECISIONS.md): why things are as they are
- [docs/DEPLOY.md](docs/DEPLOY.md), [docs/FIRST-RUN.md](docs/FIRST-RUN.md): deploy and first set-up
- [docs/DATES-WITH-TODO.md](docs/DATES-WITH-TODO.md): contract with To-Do
- [docs/MILESTONE-4.md](docs/MILESTONE-4.md), [docs/MILESTONE-5.md](docs/MILESTONE-5.md), [docs/migration-1.0.md](docs/migration-1.0.md), [docs/BASE-MOVE.md](docs/BASE-MOVE.md): older plans the code points to
- [docs/LESSONS.md](docs/LESSONS.md): mishaps
