# Switch to the family patterns

The owner said yes to base's family pattern sheet on 12 Dec 2026 (base `docs/PATTERNS.md`). Base builds the parts in rounds and tags each: 1 phone shell, 2 dialogs, Undo and confirm, 3 desk. Calendar switches part by part, each after base's tag, never before.

## Now (base 2.0.0-dev.69) - done (night 12 Dec, on dev.70)

- Sync the base copy to 2.0.0-dev.69 (calm phone bar, page title on a phone). Check every view at 375, 768 and 1440 after the sync.

## After base round 1 (phone shell) - done except the person menu (night 12 Dec, on dev.70; the person button on a PC is the base's own)

- The pill on a phone: Terminübersicht, Tag, Woche, Monat, and "Mehr" (Plan, Änderungen, Einstellungen). The round "+" above it. On a PC "+ Neu" in the page head.
- Remove the stopgaps `MenuDrawer` and `AddFab` (Components/Stopgaps.cs, app.css) and tell the base chief they are gone.
- The person button on a PC opens base's small menu (Konto, Darstellung, Abmelden).

## After base round 2 (dialogs, Undo, confirm) - done (night 12 Dec, on dev.71)

- A new entry: a small dialog over the view it came from with title, date, from/to, and "Weitere Optionen", which opens the entry's own page with all fields (repeat, place, reminder, colour, note, kind). Editing an entry: its own page (it has more than six fields).
- Delete of one entry or one occurrence: at once, with the Undo toast and base's 30-day bin; no question. "This one or all" of a series stays a small choice dialog over the entry page.
- Done and Skip of a routine block: at once with Undo.
- Remove Calendar's own from-view and undo code where base's parts do the same. Left: `FromView` (the return to the view for the full page and for a page without script) and the own undo services (Google outbox and planner state); the toast, the purge and the confirm are base's. No row menus: a row opens its own page.

## Settings (with base's settings page) - done (night 12 Dec, on dev.71); the connections page and the groups Personal/Administration are base's

- One settings page in the normal menu with sections: personal first (Google, calendars, time and day, fixed dates and birthdays), then "Administration" for admins, and base's one Connections page (centre, other apps, outside accounts with the Google client).
- "Zeit und Tag" moves back from the Plan page into this page's personal section; the Plan page keeps the routines and "Jetzt planen".

## Not touched

- The views themselves (schedule, day, week, month) stay as they are; the line of To-Do tasks stays.
