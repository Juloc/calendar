-- What Google says that the app shows in other words, kept so a save that does not touch it writes it back as it was (docs/DECISIONS.md "Google read").
-- google_color: the Google colour id (1 lavender, 2 sage, 4 flamingo) of an event; the app shows it as the nearest of its eight colours. remind_default: the event uses the calendar's default reminder.
-- default_remind_minutes: the first popup of the calendar's default reminders, for display.
alter table entry
  add column google_color text check (google_color in ('1', '2', '4')),
  add column remind_default boolean not null default false;
alter table google_calendar
  add column default_remind_minutes smallint check (default_remind_minutes between 0 and 10080);
-- every own calendar is read again so the entries get the new columns
update google_calendar set sync_state = 'needs_full' where is_own;
