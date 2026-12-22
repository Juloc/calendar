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
  (4, 16,  0, 120, 'Birthday party Mia', 'event', false),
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

-- The Changes page: a deleted entry, changes of the person and the AI, and a run of the planner (made up like the rest).
insert into entry (id, user_id, origin, kind, title, starts_at, ends_at, zone, deleted_at)
select gen_random_uuid(), id, 'hand', 'event', 'Cinema (example)', now() + interval '2 days', now() + interval '2 days 2 hours', 'Europe/Berlin', now() - interval '1 day' from users limit 1;

with p as (select id from users limit 1),
c(ago, who, client, action, title, shift, place) as (values
  (interval '1 day',     'person', null,     'delete', 'Cinema (example)', interval '0',       null),
  (interval '3 hours',   'ai',     'Claude', 'create', 'Dentist',          interval '0',       null),
  (interval '1 hour',    'person', null,     'change', 'Run in the park',  interval '1 hour',  'City park'),
  (interval '20 minutes','ai',     'Claude', 'change', 'Team call',        interval '30 minutes', null)
)
insert into entry_change (user_id, at, who, client, action, entry_id, before_json, after_json)
select p.id, now() - c.ago, c.who, c.client, c.action, e.id,
  case when c.action = 'create' then null else v.s || jsonb_build_object('start', e.starts_at - c.shift, 'end', e.ends_at - c.shift, 'location', null, 'deleted', false) end,
  v.s || jsonb_build_object('location', c.place, 'deleted', c.action = 'delete')
from c, p, lateral (select * from entry where user_id = p.id and title = c.title limit 1) e,
  lateral (select jsonb_build_object('title', e.title, 'start', e.starts_at, 'end', e.ends_at, 'allDay', e.all_day, 'zone', e.zone, 'busy', e.busy, 'kind', e.kind, 'state', e.state) as s) v;

insert into plan_run (id, user_id, by, summary, created_at)
select '0198c000-0000-7000-8000-000000000001', id, 'morning', '{"created":1,"moved":1,"removed":0}', date_trunc('day', now()) + interval '5 hours' from users limit 1;

insert into plan_change (run_id, user_id, entry_id, action, before_json, after_json, reason)
select '0198c000-0000-7000-8000-000000000001', e.user_id, e.id, x.action,
  case when x.action = 'move' then jsonb_build_object('title', e.title, 'start', e.starts_at - interval '1 hour', 'end', e.ends_at - interval '1 hour') end,
  jsonb_build_object('title', e.title, 'start', e.starts_at, 'end', e.ends_at), x.reason
from (values ('Lunch with Sam', 'move', 'pushed_by_date'), ('Choir rehearsal', 'create', 'new')) x(title, action, reason)
join entry e on e.title = x.title and e.user_id = (select id from users limit 1);
