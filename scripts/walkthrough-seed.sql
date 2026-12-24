-- Made-up rows for the walkthrough and the README pictures (base/tools/walkthrough.sh): a normal week around today, in Europe/Berlin.
-- Nothing here is real; the person is the walkthrough's throwaway account.
with p as (select id from users limit 1),
d as (select (date_trunc('day', now() at time zone 'Europe/Berlin'))::timestamp as today),
rows(day_off, h, m, minutes, title, kind, all_day) as (values
  (0,  7, 30,  30, 'Run in the park', 'event', false),
  (0,  9,  0,  60, 'Team call', 'appointment', false),
  (0, 12, 30,  45, 'Lunch with Sam', 'event', false),
  (0, 15,  0,  90, 'Dentist', 'appointment', false),
  (0, 19,  0, 120, 'Choir rehearsal', 'event', false),
  (1,  8,  0,  60, 'School run', 'other', false),
  (1, 10,  0,  30, 'Call the plumber', 'appointment', false),
  (1, 18, 30,  90, 'Football training', 'event', false),
  (2,  0,  0, 1440, 'Day off', 'event', true),
  (2, 11,  0,  60, 'Haircut', 'appointment', false),
  (3,  9, 30,  60, 'Parents evening', 'appointment', false),
  (3, 20,  0,  60, 'Book club', 'event', false),
  (4, 16,  0, 120, 'Birthday party Paul', 'event', false),
  (-1, 10, 0,  60, 'Car service', 'appointment', false),
  (-2, 14, 0,  60, 'Bank appointment', 'appointment', false),
  (6, 13,  0, 180, 'Family lunch', 'event', false),
  (9, 10,  0,  60, 'Doctor check-up', 'appointment', false),
  (12, 0,  0, 1440, 'Holiday starts', 'event', true)
)
insert into entry (id, user_id, origin, kind, title, starts_at, ends_at, all_day, zone)
select gen_random_uuid(), p.id, 'hand', r.kind, r.title,
       ((d.today + make_interval(days => r.day_off, hours => r.h, mins => r.m)) at time zone 'Europe/Berlin'),
       ((d.today + make_interval(days => r.day_off, hours => r.h, mins => r.m + r.minutes)) at time zone 'Europe/Berlin'),
       r.all_day, 'Europe/Berlin'
from rows r, p, d;

-- The states of the views: overlapping entries, a birthday (all day), routines with a done, a skipped and a planned block.
with p as (select id from users limit 1),
d as (select (date_trunc('day', now() at time zone 'Europe/Berlin'))::timestamp as today),
rows(day_off, h, m, minutes, origin, title, kind, all_day, state) as (values
  (0,  9, 30,  60, 'hand',  'Interview with Alex', 'appointment', false, 'planned'),
  (0,  0,  0, 1440, 'fixed', 'Birthday Alex',      'birthday',    true,  'planned'),
  (0,  0,  0, 1440, 'hand', 'Bins out',            'event',       true,  'planned')
)
insert into entry (id, user_id, origin, kind, title, starts_at, ends_at, all_day, zone, state)
select gen_random_uuid(), p.id, r.origin, r.kind, r.title,
       ((d.today + make_interval(days => r.day_off, hours => r.h, mins => r.m)) at time zone 'Europe/Berlin'),
       ((d.today + make_interval(days => r.day_off, hours => r.h, mins => r.m + r.minutes)) at time zone 'Europe/Berlin'),
       r.all_day, 'Europe/Berlin', r.state
from rows r, p, d;

with p as (select id from users limit 1),
rows(title, minutes, per_period, times, window_from, window_to, active) as (values
  ('Walk',        30, 'day',  1, time '12:00', time '18:00', true),
  ('Stretching',  15, 'day',  1, time '07:00', time '09:00', true),
  ('Training',    60, 'week', 3, time '17:00', time '21:00', true),
  ('Read a book', 30, 'day',  1, time '20:00', time '22:00', false)
)
insert into routine (id, user_id, title, minutes, per_period, times, window_from, window_to, active)
select gen_random_uuid(), p.id, r.title, r.minutes, r.per_period, r.times, r.window_from, r.window_to, r.active from rows r, p;

with d as (select (date_trunc('day', now() at time zone 'Europe/Berlin'))::timestamp as today),
rows(title, day_off, h, m, state) as (values
  ('Stretching', 0,  7,  0, 'done'),
  ('Walk',       0, 14,  0, 'skipped'),
  ('Training',   0, 15, 30, 'planned'),
  ('Stretching', -1, 7,  0, 'done'),
  ('Walk',       -1, 13, 0, 'done'),
  ('Walk',       1, 12, 30, 'planned'),
  ('Training',   2, 17,  0, 'planned')
)
-- the block of today's afternoon is pinned by hand over the dentist, so the day has a hint
insert into entry (id, user_id, origin, kind, title, starts_at, ends_at, zone, state, pinned, routine_id, plan_key)
select gen_random_uuid(), t.user_id, 'routine', 'routine', t.title,
       ((d.today + make_interval(days => r.day_off, hours => r.h, mins => r.m)) at time zone 'Europe/Berlin'),
       ((d.today + make_interval(days => r.day_off, hours => r.h, mins => r.m + t.minutes)) at time zone 'Europe/Berlin'),
       'Europe/Berlin', r.state, r.title = 'Training' and r.day_off = 0, t.id, t.id::text || '|' || (d.today + make_interval(days => r.day_off))::date::text || '|1'
from rows r join routine t on t.title = r.title, d;

-- A birthday (for the search) and an appointment with a place and a note.
with p as (select id from users limit 1)
insert into birthday (id, user_id, name, month, day)
select gen_random_uuid(), p.id, 'Paul Example', 3, 4 from p;

with p as (select id from users limit 1),
d as (select (date_trunc('day', now() at time zone 'Europe/Berlin'))::timestamp as today)
insert into entry (id, user_id, origin, kind, title, starts_at, ends_at, zone, location, notes)
select gen_random_uuid(), p.id, 'hand', 'appointment', 'Dentist check for Alex and Sam with a long title that has to be cut somewhere',
       ((d.today + make_interval(days => 5, hours => 11)) at time zone 'Europe/Berlin'),
       ((d.today + make_interval(days => 5, hours => 12)) at time zone 'Europe/Berlin'),
       'Europe/Berlin', 'Example Street 1', 'Bring the card'
from p, d;

-- A Google connection with a calendar that Google has refused since yesterday (the notice on the calendar and the badge in the settings). The account and the calendar are made up; no token is stored, so nothing is asked anywhere.
insert into outside_accounts (user_id, provider, account_label, scopes, state) select id, 'google', 'anna@example.com', 'https://www.googleapis.com/auth/calendar.events.owned', 'connected' from users limit 1;
-- the calendar list counts as just read and the calendar is not due, so no token is asked for (without one the connection would count as lost)
insert into google_account (user_id, label, account_id, calendars_synced_at) select user_id, lower(account_label), id, now() from outside_accounts;
insert into google_calendar (id, user_id, google_id, summary, access_role, chosen, sync_state, synced_at, next_sync_at)
select gen_random_uuid(), id, 'family@example.com', 'Familie', 'reader', true, 'error', now() - interval '1 day', now() + interval '1 day' from users limit 1;

-- The Changes page: a deleted entry, changes of the person and the AI, and a run of the planner (made up like the rest).
insert into entry (id, user_id, origin, kind, title, starts_at, ends_at, zone, deleted_at)
select gen_random_uuid(), id, 'hand', 'event', 'Cinema (example)', now() + interval '2 days', now() + interval '2 days 2 hours', 'Europe/Berlin', now() - interval '1 day' from users limit 1;

with p as (select id from users limit 1),
c(ago, who, client, action, title, shift, place, undone) as (values
  (interval '1 day',     'person', null,     'delete', 'Cinema (example)', interval '0',       null, false),
  (interval '3 hours',   'ai',     'Claude', 'create', 'Dentist',          interval '0',       null, false),
  (interval '1 hour',    'person', null,     'change', 'Run in the park',  interval '1 hour',  'City park', false),
  (interval '2 hours',   'ai',     'Claude', 'change', 'Car service',      interval '2 hours', null, true),
  (interval '20 minutes','ai',     'Claude', 'change', 'Team call',        interval '30 minutes', null, false)
)
insert into entry_change (user_id, at, who, client, action, entry_id, before_json, after_json, undone_at)
select p.id, now() - c.ago, c.who, c.client, c.action, e.id,
  case when c.action = 'create' then null else v.s || jsonb_build_object('start', e.starts_at - c.shift, 'end', e.ends_at - c.shift, 'location', null, 'deleted', false) end,
  v.s || jsonb_build_object('location', c.place, 'deleted', c.action = 'delete'),
  case when c.undone then now() - interval '10 minutes' end
from c, p, lateral (select * from entry where user_id = p.id and title = c.title limit 1) e,
  lateral (select jsonb_build_object('title', e.title, 'start', e.starts_at, 'end', e.ends_at, 'allDay', e.all_day, 'zone', e.zone, 'busy', e.busy, 'kind', e.kind, 'state', e.state) as s) v;

insert into plan_run (id, user_id, by, summary, created_at)
select '0198c000-0000-7000-8000-000000000001', id, 'morning', '{"created":1,"moved":2,"removed":0}', date_trunc('day', now()) + interval '5 hours' from users limit 1;

insert into plan_change (run_id, user_id, entry_id, action, before_json, after_json, reason, undone)
select '0198c000-0000-7000-8000-000000000001', e.user_id, e.id, x.action,
  case when x.action = 'move' then jsonb_build_object('title', e.title, 'start', e.starts_at - interval '1 hour', 'end', e.ends_at - interval '1 hour') end,
  jsonb_build_object('title', e.title, 'start', e.starts_at, 'end', e.ends_at), x.reason, x.undone
from (values ('Lunch with Sam', 'move', 'pushed_by_date', false), ('Choir rehearsal', 'create', 'new', false), ('Book club', 'move', 'rearranged', true)) x(title, action, reason, undone)
join entry e on e.title = x.title and e.user_id = (select id from users limit 1);

-- Calendars of the person's own in different colours (the own one, one made besides it, a read one that is hidden from view) and an entry with three reminders (all made up).
insert into google_calendar (id, user_id, google_id, summary, access_role, is_own, is_extra, chosen, google_color_hex, color_choice, shown, sync_state, synced_at, next_sync_at)
select gen_random_uuid(), u.id, c.gid, c.name, c.role, c.own, c.extra, true, c.hex, c.pick, c.shown, 'idle', now(), now() + interval '1 day'
from (select id from users limit 1) u,
  (values ('own@example.com', 'Plan', 'owner', true, false, '#4986e7', null::smallint, true),
          ('sport@example.com', 'Sport', 'owner', true, true, '#16a765', 5::smallint, true),
          ('school@example.com', 'Schule', 'reader', false, false, '#d50000', null::smallint, false)) c(gid, name, role, own, extra, hex, pick, shown);

with p as (select id from users limit 1),
d as (select (date_trunc('day', now() at time zone 'Europe/Berlin'))::timestamp as today),
rows(gid, day_off, h, title, readonly) as (values
  ('own@example.com', 0, 17, 'Pick up the parcel', false),
  ('sport@example.com', 0, 18, 'Swimming', false),
  ('sport@example.com', 1, 16, 'Climbing', false),
  ('school@example.com', 0, 10, 'Hidden school lesson', true)
)
insert into entry (id, user_id, calendar_id, google_event_id, origin, title, starts_at, ends_at, zone, readonly, reminders)
select gen_random_uuid(), p.id, g.id, 'walk-' || r.title, case when r.readonly then 'google' else 'hand' end, r.title,
       ((d.today + make_interval(days => r.day_off, hours => r.h)) at time zone 'Europe/Berlin'),
       ((d.today + make_interval(days => r.day_off, hours => r.h + 1)) at time zone 'Europe/Berlin'),
       'Europe/Berlin', r.readonly, case when r.title = 'Swimming' then '{10,60,1440}'::smallint[] else '{}'::smallint[] end
from rows r join p on true join google_calendar g on g.user_id = p.id and g.google_id = r.gid, d;

-- A Google calendar of the person's own that can be edited, with a weekly entry that has three guests (only their number is kept), and a weekly entry of the app's own calendar (the sheet offers all three choices for it).
insert into google_calendar (id, user_id, google_id, summary, access_role, owned, chosen, ai_visibility, ai_edit, google_color_hex, sync_state, synced_at, next_sync_at)
select gen_random_uuid(), id, 'club@example.com', 'Verein', 'owner', true, true, 'all', false, '#fa573c', 'idle', now(), now() + interval '1 day' from users limit 1;

with d as (select (date_trunc('day', now() at time zone 'Europe/Berlin'))::timestamp as today)
insert into entry (id, user_id, calendar_id, google_event_id, google_etag, origin, title, starts_at, ends_at, zone, readonly, location, g_series, g_original, g_guests)
select gen_random_uuid(), g.user_id, g.id, 'walk-board_' || w, '"1"', 'google', 'Vorstandsrunde',
       ((d.today + make_interval(days => 7 * w, hours => 19)) at time zone 'Europe/Berlin'),
       ((d.today + make_interval(days => 7 * w, hours => 20)) at time zone 'Europe/Berlin'),
       'Europe/Berlin', true, 'Clubhaus', 'walk-board', ((d.today + make_interval(days => 7 * w, hours => 19)) at time zone 'Europe/Berlin'), 3
from google_calendar g, d, generate_series(0, 2) w where g.google_id = 'club@example.com';

with d as (select (date_trunc('day', now() at time zone 'Europe/Berlin'))::timestamp as today)
insert into entry (id, user_id, calendar_id, google_event_id, origin, title, starts_at, ends_at, zone, recur)
select gen_random_uuid(), g.user_id, g.id, 'walk-yoga', 'hand', 'Yoga',
       ((d.today + make_interval(hours => 7)) at time zone 'Europe/Berlin'), ((d.today + make_interval(hours => 8)) at time zone 'Europe/Berlin'), 'Europe/Berlin', 'FREQ=WEEKLY'
from google_calendar g, d where g.google_id = 'sport@example.com';


-- The entry window (draft A): a place and a note on the entry with three reminders, a weekly entry of the app with guests (both questions in one), a read-only entry with a place (the rows that cannot be folded).
update entry set location = 'Hallenbad am Stadtpark, Beispielweg 1', notes = 'Badetasche mitnehmen' where title = 'Swimming';
with d as (select (date_trunc('day', now() at time zone 'Europe/Berlin'))::timestamp as today)
insert into entry (id, user_id, calendar_id, google_event_id, origin, title, starts_at, ends_at, zone, recur, g_guests)
select gen_random_uuid(), g.user_id, g.id, 'walk-choir', 'hand', 'Chorprobe mit Gästen',
       ((d.today + make_interval(days => 1, hours => 20)) at time zone 'Europe/Berlin'), ((d.today + make_interval(days => 1, hours => 21)) at time zone 'Europe/Berlin'), 'Europe/Berlin', 'FREQ=WEEKLY', 2
from google_calendar g, d where g.google_id = 'sport@example.com';
update entry set location = 'Schule, Beispielstraße 2', notes = 'Raum 12', reminders = '{30}' where title = 'Hidden school lesson';
-- The calendar list of the side menu: the account's group gets a calendar more, one hidden and one no longer read; the app's group a feed and the birthdays.
insert into google_calendar (id, user_id, google_id, summary, access_role, chosen, google_color_hex, shown, sync_state, synced_at, next_sync_at)
select gen_random_uuid(), u.id, c.gid, c.name, 'reader', true, c.hex, c.shown, c.state, c.synced, now() + interval '1 day'
from (select id from users limit 1) u,
  (values ('holidays@example.com', 'Feiertage', '#9a6cf0', false, 'idle', now()),
          ('plan-old@example.com', 'Spielplan', '#f6bf26', true, 'error', now() - interval '3 days')) c(gid, name, hex, shown, state, synced);

insert into fixed_source (id, user_id, kind, title, fetched_at, next_fetch_at)
select gen_random_uuid(), id, k.kind, k.title, now(), now() + interval '1 day' from (select id from users limit 1) u, (values ('ics', 'Müllabfuhr'), ('birthdays', '')) k(kind, title)
where not exists (select 1 from fixed_source s where s.user_id = u.id and s.kind = k.kind);
-- A calendar file read in (its one line on the Changes page); the entries themselves are not needed for the line.
insert into import_run (id, user_id, calendar_id, calendar_name, file_hash, done)
select gen_random_uuid(), user_id, id, summary, repeat('a', 64), true from google_calendar where google_id = 'sport@example.com';
insert into import_change (run_id, user_id, entry_id, after)
select r.id, r.user_id, gen_random_uuid(), '{}' from import_run r, generate_series(1, 240);

-- Two Google accounts: the club's calendars come from a second one (made up as well, no token). Every calendar names its account.
insert into outside_accounts (user_id, provider, account_label, scopes, state, is_default) select user_id, 'google', 'verein@example.com', scopes, 'connected', false from outside_accounts where account_label = 'anna@example.com';
insert into google_account (user_id, label, account_id, calendars_synced_at) select user_id, lower(account_label), id, now() from outside_accounts where account_label = 'verein@example.com';
update google_calendar g set account_id = a.id from outside_accounts a
where a.user_id = g.user_id and a.account_label = case when g.google_id in ('club@example.com', 'plan-old@example.com') then 'verein@example.com' else 'anna@example.com' end;
