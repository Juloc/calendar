-- Rows for the page budget test (PageBudgetTests): run once, before the pages are asked, with the id of the test person as $1.
-- Made-up data only (SEC-06). Every list of the app should have 10 000 rows here, so a page that asks in a loop or draws everything is red.
-- One statement after the other; each ends with a semicolon at the end of a line.
-- 10 000 entries of the person, three hours apart, around today: about 8 a day, so the Day and the Week page have a full week to draw
insert into entry (id, user_id, origin, kind, title, starts_at, ends_at, zone, busy, pinned)
select gen_random_uuid(), $1, 'hand', 'event', 'Entry ' || g || ' & more', date_trunc('day', now()) - interval '625 days' + g * interval '3 hours', date_trunc('day', now()) - interval '625 days' + g * interval '3 hours' + interval '45 minutes', 'Europe/Berlin', true, true
from generate_series(1, 10000) g;
-- a dense week: 12 short entries on each of the seven days of this week (a busy person, many overlaps)
insert into entry (id, user_id, origin, kind, title, starts_at, ends_at, zone, busy, pinned)
select gen_random_uuid(), $1, 'hand', 'appointment', 'Dense ' || d || '-' || g, date_trunc('week', now()) + d * interval '1 day' + interval '6 hours' + g * interval '20 minutes', date_trunc('week', now()) + d * interval '1 day' + interval '6 hours' + g * interval '20 minutes' + interval '30 minutes', 'Europe/Berlin', true, false
from generate_series(0, 6) d, generate_series(1, 12) g;
-- 50 notices of edits that Google replaced
insert into sync_notice (id, user_id, entry_id, kind, lost)
select gen_random_uuid(), $1, gen_random_uuid(), 'google_won', jsonb_build_object('title', 'Lost ' || g)
from generate_series(1, 50) g;
