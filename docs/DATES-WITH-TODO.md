# How Calendar and To-Do share dates

Calendar and To-Do are one focus pair. This page is calendar's view; To-Do's chat writes its own view in its repository.

**The owner decided on 2026-12-11:** tasks with a due day show in Calendar as a small line on their day, planned blocks in the timeline, and ticking goes back to To-Do (points 1 and 2 below). Points 1 and 2 are built (ARCHITECTURE 7.1). Point 3 and the open questions 2 and 3 are still to be agreed with To-Do's chat.

## What each app owns

- **To-Do owns the tasks:** what is to be done, its due day (derived from its rule), its size in minutes, who does it, done or not.
- **Calendar owns time:** appointments with a start and an end, the family's Google calendars (read only), fixed dates, routines, and the blocks it plans.
- A thing lives in **one** app only. Calendar never keeps a copy of a task as its own entry; To-Do never keeps a copy of an appointment.

## What crosses over

1. **Tasks with a due day show in Calendar** (read through To-Do's door `GET /api/v1/plannable`, already drafted in To-Do's ARCHITECTURE section "Milestone 4, calendar"):
   - a task with a due day and no time: a line in the all-day row of that day ("To do: …"), tapping it opens the task in To-Do;
   - a task with a time of day (`due_time`): a short mark at that time;
   - a task that Calendar planned into a block: the block, with a link back to the task.
2. **Progress goes back to To-Do** (`PUT …/progress`): a block marked done ticks the task in To-Do (`source = 'calendar'`), a skipped block counts a skip. Ticking in To-Do removes the planned block in Calendar at the next read.
3. **Appointments show in To-Do's Today** (proposal, needs To-Do's door the other way): Calendar offers `GET /api/v1/dates?day=` (exists for other apps), To-Do shows today's appointments as a thin read-only strip above its list, so the day is one picture in either app.

## Rules

- **Who wins:** the owning app. A date changed in Calendar's view of a task is sent to To-Do as a change of the task, never stored in Calendar.
- **Without the other app** each one still works alone (rule 4 of the working rules): Calendar shows what it read last, marked as "as of …".
- **People** are matched by the hub's subject, never by name.
- **No new sign-in prompt:** both apps reach each other with the base's connect (CONTRACT-03), set up once by the administrator.

## Open for the owner

1. Should a task with a due day show in Calendar at all, or only the blocks Calendar planned? (Calendar's recommendation: show both, the due-day line is small.)
2. Should To-Do show today's appointments? (Calendar's recommendation: yes, one thin strip, read only.)
3. Quick add in Calendar: an entry with no time ("buy a present by Friday") becomes a task in To-Do, not an all-day entry. (Calendar's recommendation: yes, the quick-add sheet offers "as a task" when no time is given.)
