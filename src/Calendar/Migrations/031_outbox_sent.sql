-- What was already tried at Google for a waiting write (docs/ARCHITECTURE.md 3.2). Null: never begun, and only such a row may be dropped. Else {"cal": the calendar's row, "id": the event id, "states": every state the event may be in
-- because of the try}. It is set and committed before the first call to Google. Rows that wait already may have been sent: they count as begun.
alter table outbox add column sent jsonb;
update outbox set sent = '{}'::jsonb;

-- two more things a person is told: a change that was dropped because its calendar went (the list or a disconnect), and a series step that may be only half at Google
alter table sync_notice drop constraint sync_notice_kind_check;
alter table sync_notice add constraint sync_notice_kind_check check (kind in ('google_won', 'deleted_in_google', 'not_sent', 'refused', 'guests', 'remade', 'dropped', 'half'));

-- the ids the app's calendars had before a disconnect, by their Google id: they get them back at a reconnect, so what waits for them (author, moves, tries) still holds
alter table google_state add column kept_ids jsonb;
