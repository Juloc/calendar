# Ideas (not agreed, not built)

- Travel times from a map service instead of fixed buffers.
- The weather decides when the walk is planned.
- Energy over the day: demanding tasks in the morning, light ones after lunch.
- A review of the week: what was planned, what was done, what was always skipped.
- Push channels (`events.watch`) instead of polling Google, if a minute proves too slow; needs a public HTTPS address and still needs polling as a safety net.
- **Tasks move to `todo`** (agreed with todo's chief session 2026-11-27, see todo/docs/SCOPE-QUESTIONS.md): todo owns the inbox, areas, the Google Tasks read-in (then read continuously, for the whole family), sorting and the door `/api/v1/tasks`; calendar keeps the blocks, `minutes_done`, `skip_count` and `/api/v1/dates`, reads open tasks of its people from todo (`plannable`) and reports progress back. `tasks.readonly` then leaves calendar's Google scopes. todo drafts the interface in its ARCHITECTURE.md for calendar to correct before anything is built.
