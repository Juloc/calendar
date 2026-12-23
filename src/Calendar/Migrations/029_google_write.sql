-- The person's own Google calendars can be written (docs/ARCHITECTURE.md 2.2). owned: the person's role is "owner" and they are the data owner (set from the calendar list). app_edit: the person's switch "edit in the app".
-- ai_edit: the person's switch "the AI may change entries here"; only while the AI may see everything of the calendar.
alter table google_calendar
  add column owned boolean not null default false,
  add column app_edit boolean not null default true,
  add column ai_edit boolean not null default false;
alter table google_calendar add constraint ai_edit_needs_all check (not ai_edit or ai_visibility = 'all');

-- which calendars are the person's own is told by the calendar list: read it again at the next round
update google_state set calendars_synced_at = null;
