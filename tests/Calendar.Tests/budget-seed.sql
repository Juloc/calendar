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
-- the most routines a person may have (50)
insert into routine (id, user_id, title, kind, minutes, per_period, times, days_of_week, window_from, window_to, flexible, priority, active)
select gen_random_uuid(), $1, 'Routine ' || g, 'routine', 30, case when g % 2 = 0 then 'week' else 'day' end, case when g % 2 = 0 then 3 else 1 end, 127, '08:00', '20:00', g % 3 <> 0, 2, g % 5 <> 0
from generate_series(1, 50) g;
-- 100 runs of the planner, each with 30 changes (the Changes page shows the last 30, a run page all the changes of one)
insert into plan_run (id, user_id, by, summary, created_at)
select gen_random_uuid(), $1, (array['person', 'morning', 'event'])[1 + g % 3], '{"created": 10, "moved": 10, "removed": 10}'::jsonb, now() - g * interval '3 hours'
from generate_series(1, 100) g;
insert into plan_change (run_id, user_id, entry_id, action, before_json, after_json, reason)
select r.id, $1, gen_random_uuid(), (array['create', 'move', 'remove'])[1 + c % 3], '{"title": "Block", "start": "2026-12-07T08:00:00Z", "end": "2026-12-07T08:30:00Z", "state": "planned"}'::jsonb, '{"title": "Block", "start": "2026-12-07T09:00:00Z", "end": "2026-12-07T09:30:00Z", "state": "planned"}'::jsonb, 'new'
from plan_run r, generate_series(1, 30) c where r.user_id = $1;
-- the plan's state: every routine did not fit once (the Plan page lists them)
insert into plan_state (user_id, unplaced, planned_at)
select $1, jsonb_agg(jsonb_build_object('routineId', id, 'day', '2026-12-07', 'reason', 'no_free_window', 'week', false)), now() from routine where user_id = $1;
-- 200 calendars of the person (the Settings page lists them all), the first is the own one; made-up names
insert into google_calendar (id, user_id, google_id, summary, access_role, is_own, chosen, ai_visibility, shared_with_family, family_visibility)
select gen_random_uuid(), $1, 'cal-' || g || '@example.com', 'Calendar ' || g || ' & more', (array['owner', 'writer', 'reader', 'freeBusyReader'])[1 + g % 4], g = 1, g % 3 <> 0, (array['none', 'busy', 'all'])[1 + g % 3], g % 2 = 0, (array['busy', 'all'])[1 + g % 2]
from generate_series(1, 200) g;
-- five connected Google accounts (made-up long addresses, one of them to be connected again), the calendars spread over them
insert into outside_accounts (user_id, provider, account_label, scopes, state, is_default)
select $1, 'google', 'a-rather-long-made-up-account-name-' || g || '@example.com', '', case when g = 5 then 'needs_reconnect' else 'connected' end, g = 1 from generate_series(1, 5) g;
update google_calendar c set account_id = (select a.id from outside_accounts a where a.user_id = c.user_id order by a.account_label offset (abs(hashtext(c.google_id)) % 5) limit 1) where c.user_id = $1;
-- the most links a person may have (20; the address is left out, the page shows only a host) and the most birthdays (500)
insert into fixed_source (id, user_id, kind, title, fetched_at, fetch_error)
select gen_random_uuid(), $1, 'ics', 'Link ' || g || ' & more', now() - g * interval '1 hour', case when g % 5 = 0 then 'unreachable' end
from generate_series(1, 20) g;
insert into birthday (id, user_id, name, month, day, year)
select gen_random_uuid(), $1, 'Person ' || g || ' & more', 1 + g % 12, 1 + g % 28, case when g % 2 = 0 then 1950 + g % 60 end
from generate_series(1, 500) g;
