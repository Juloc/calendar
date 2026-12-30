# Calendar: rules of this repository

Plans the person's day: dates, walk, breaks and tasks, written as a realistic plan into a calendar of its own in their Google account. Built on the shared framework.

`base/` is a copy and is never edited here; a fault or a missing part is mended in the base repository. How an app is built: [base/START.md](base/START.md). What runs and what is open: [docs/STATE.md](docs/STATE.md).

## Special here

- It works on the person's real Google calendars: look before writing (`outbox.sent`) and keep every change undoable.
- It writes its own calendar and the calendars the person owns (`docs/DECISIONS.md`); all others are only read. Never delete an entry the person made by hand on your own.
- A write that waits follows the rules of the latest actor (`docs/ARCHITECTURE.md` 2.2).
- Each person connects their own Google account and sees only their own; disconnecting deletes the token.
- The AI sees and changes only calendars switched on for it (default off).
- Tasks belong to To-Do: Calendar shows them as blocks and ticks back (`docs/DATES-WITH-TODO.md`).
- Develop against stand-ins (`BASE_OUTSIDE_STANDIN`, `CALENDAR_GOOGLE_STANDIN`), never the real Google.
- Google values and the AI key are typed into the app and stored encrypted, never into files.
- Nothing private in the repository: no real calendar name, event, address or account.

## Where things are

| Path | What |
|---|---|
| `src/Calendar/Logic/Plans` | the planner |
| `src/Calendar/Logic/Google`, `src/Calendar/Integrations/Google` | Google sync and writing |
| `src/Calendar/Logic/Ai` | what the AI reads and answers |
| `src/Calendar/Integrations/Todo` | To-Do's door |
| `src/Calendar/Workers` | sync, plan, reminders |

[ARCHITECTURE](docs/ARCHITECTURE.md) (design, read by section), [DECISIONS](docs/DECISIONS.md), [DEVELOPMENT](docs/DEVELOPMENT.md), [DEPLOY](docs/DEPLOY.md), [FIRST-RUN](docs/FIRST-RUN.md), [LESSONS](docs/LESSONS.md). Code comments also point to [MILESTONE-4](docs/MILESTONE-4.md), [MILESTONE-5](docs/MILESTONE-5.md) and [migration-1.0](docs/migration-1.0.md) (built, kept as reference).

## Run and check

- Run with stand-ins: `docker compose -f docker-compose.yml -f docker-compose.standin.yml up -d --build`.
- Test what you changed: `devq nice -n 10 dotnet test --project tests/Calendar.Tests/Calendar.Tests.csproj -- --filter-class "*<Name>*"` with `BASE_TEST_DB` set. All checks run on GitHub on every push to `dev`.
- Quick to the dev server, tests run beside it on GitHub; only what touches data, database, sign-in or rights, and a release, waits for green.
