-- An entry gets place, note, colour, repeat and a reminder (docs/DECISIONS.md "Daily use"). Same bounds as Logic/Entries/EntryRules.cs; the database is the second line (DATA-02).
alter table entry
  add column location       text     check (char_length(location) <= 200),
  add column notes          text     check (char_length(notes) <= 2000),
  add column color          text     check (color in ('tomato', 'tangerine', 'banana', 'basil', 'peacock', 'blueberry', 'grape', 'graphite')),
  add column recur          text     check (char_length(recur) <= 200),           -- an RRULE (FREQ, INTERVAL, BYDAY, UNTIL or COUNT; Google's own may add BYMONTHDAY and BYMONTH)
  add column exdates        date[]   not null default '{}' check (cardinality(exdates) <= 500),   -- local dates of the occurrences taken out of the series
  add column remind_minutes smallint check (remind_minutes between 0 and 10080);

-- The own calendar is read as series now (not as single instances), so the next read is a full one: the sync token of a read of instances does not fit.
update google_calendar set sync_state = 'needs_full' where is_own;
