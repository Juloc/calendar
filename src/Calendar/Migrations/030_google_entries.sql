-- What is needed to write an entry of the person's own Google calendar (docs/ARCHITECTURE.md 2.2). Only facts, never a name or an address of anybody:
-- g_series/g_original: the series at Google this date belongs to and the start it had there; g_fixed: why Google's event is not the person's to change; g_guests: how many guests it has (never who).
alter table entry
  add column g_series text,
  add column g_original timestamptz,
  add column g_fixed text check (g_fixed in ('invited', 'type', 'locked')),
  add column g_guests int not null default 0 check (g_guests >= 0);
create index entry_series on entry (user_id, calendar_id, g_series) where g_series is not null;

-- the write into Google that is queued (what changed, whether the guests are told, a series step), and what taking a change back needs
alter table outbox add column google jsonb;
alter table entry_change add column google jsonb;

-- the calendars the app writes into are read again, so the number of guests of their events comes in
update google_calendar set sync_state = 'needs_full', sync_token = null where is_own;

-- more things a person is told: a change Google did not take, one not sent because the entry has guests now, a deleted entry that had to be made new
alter table sync_notice drop constraint sync_notice_kind_check;
alter table sync_notice add constraint sync_notice_kind_check check (kind in ('google_won', 'deleted_in_google', 'not_sent', 'refused', 'guests', 'remade'));
