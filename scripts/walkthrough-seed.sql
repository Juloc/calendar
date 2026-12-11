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
