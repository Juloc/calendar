-- Several Google accounts of one person (docs/ARCHITECTURE.md 13). Runs on a filled 1.0.0 database and on dev's: rows that exist belong to the person's one account.

-- Which account a calendar is read and written through. Null only for a row whose connection the base ended without the app being told (before this script); the next connect that lists it takes it over.
-- twin: this account sees a calendar that is already read through another account of the person; such a row is never read, never shown and holds nothing. picked: the person chose this account for the calendar.
alter table google_calendar
  add column account_id uuid,
  add column twin boolean not null default false,
  add column picked boolean not null default false;

update google_calendar g set account_id = a.id from outside_accounts a where a.user_id = g.user_id and a.provider = 'google' and a.is_default;

-- one row per person, account and Google calendar; a row without an account stays one per person and calendar
alter table google_calendar drop constraint google_calendar_user_id_google_id_key;
create unique index google_calendar_account_google on google_calendar (user_id, account_id, google_id) nulls not distinct;
create index google_calendar_google on google_calendar (user_id, google_id);

-- What the app keeps about ONE account of a person: when its calendar list was read, and what a disconnect kept, so a reconnect of the same account finds it again.
-- label is the account's address in lower case (personal: never in a log or an address); account_id is the base's number of the connection, null while it is disconnected.
create table google_account (
  user_id              uuid not null references users (id) on delete cascade,
  label                text not null,
  account_id           uuid,
  calendars_synced_at  timestamptz,
  kept_own_calendar_id text,
  kept_ai_calendar_id  text,
  kept_extra_calendars jsonb,          -- [{"Id","Name","Colour","Shown"}]
  kept_ids             jsonb,          -- {Google id: the row id it had}
  primary key (user_id, label)
);

-- the accounts that are connected now
insert into google_account (user_id, label, account_id, calendars_synced_at)
select a.user_id, lower(a.account_label), a.id, s.calendars_synced_at
from outside_accounts a left join google_state s on s.user_id = a.user_id
where a.provider = 'google' and a.is_default;

-- what an earlier disconnect kept: the account stood in front of the id ("<account>\n<id>"), or in the list of the extra calendars
insert into google_account (user_id, label)
select user_id, lower(split_part(kept_own_calendar_id, E'\n', 1)) from google_state where kept_own_calendar_id like E'%\n%'
union
select user_id, lower(split_part(kept_ai_calendar_id, E'\n', 1)) from google_state where kept_ai_calendar_id like E'%\n%'
union
select user_id, lower(kept_extra_calendars::jsonb ->> 'Account') from google_state where kept_extra_calendars is not null and kept_extra_calendars::jsonb ->> 'Account' is not null
on conflict do nothing;

update google_account x set kept_own_calendar_id = split_part(s.kept_own_calendar_id, E'\n', 2)
from google_state s where s.user_id = x.user_id and s.kept_own_calendar_id like E'%\n%' and lower(split_part(s.kept_own_calendar_id, E'\n', 1)) = x.label;
update google_account x set kept_ai_calendar_id = split_part(s.kept_ai_calendar_id, E'\n', 2)
from google_state s where s.user_id = x.user_id and s.kept_ai_calendar_id like E'%\n%' and lower(split_part(s.kept_ai_calendar_id, E'\n', 1)) = x.label;
update google_account x set kept_extra_calendars = s.kept_extra_calendars::jsonb -> 'Calendars'
from google_state s where s.user_id = x.user_id and s.kept_extra_calendars is not null and lower(s.kept_extra_calendars::jsonb ->> 'Account') = x.label;
-- the kept row ids go with the account whose calendars were kept (there was one)
update google_account x set kept_ids = s.kept_ids
from google_state s where s.user_id = x.user_id and s.kept_ids is not null
  and x.label = (select min(y.label) from google_account y where y.user_id = x.user_id and (y.kept_own_calendar_id is not null or y.kept_ai_calendar_id is not null or y.kept_extra_calendars is not null or y.account_id is not null));

-- an entry kept at a disconnect names the Google calendar it was in, so only the account that has that calendar takes it back
update entry e set kept_google_calendar = split_part(s.kept_own_calendar_id, E'\n', 2)
from google_state s where s.user_id = e.user_id and e.kept_calendar = 'own' and e.kept_google_calendar is null and s.kept_own_calendar_id like E'%\n%';
update entry e set kept_google_calendar = split_part(s.kept_ai_calendar_id, E'\n', 2)
from google_state s where s.user_id = e.user_id and e.kept_calendar = 'ai' and e.kept_google_calendar is null and s.kept_ai_calendar_id like E'%\n%';

-- google_state is about the person now: whether the app was open. own_left: the account the own calendar was in when it was disconnected while others stayed (the app then asks before it makes one elsewhere).
alter table google_state
  drop column calendars_synced_at,
  drop column kept_own_calendar_id,
  drop column kept_ai_calendar_id,
  drop column kept_extra_calendars,
  drop column kept_ids,
  add column own_left text;

-- Events of the app's calendars that still have to be removed, in the account their calendar is in: an entry moved to a calendar of another account is made there first, then removed here.
-- No reference to the calendar: the row waits over a disconnect (the calendar gets its row id back at the reconnect).
create table google_removal (
  user_id     uuid not null references users (id) on delete cascade,
  calendar_id uuid not null,
  event_id    text not null,
  notify      text check (notify in ('all', 'none')),          -- what the person chose for its guests; null: nobody is told
  attempts    int not null default 0,
  next_try_at timestamptz not null default now(),
  created_at  timestamptz not null default now(),
  primary key (user_id, calendar_id, event_id)
);

-- While the new calendar of a moved entry cannot take it, its event in the old one is kept current: the version of the entry (updated_at) last written there.
alter table outbox add column followed timestamptz;

-- "Google is disconnected" is told once for each account now: the key is the account's number
alter table day_notice drop constraint day_notice_key_check;
alter table day_notice add constraint day_notice_key_check check (char_length(key) <= 40);
update day_notice n set key = a.id::text from outside_accounts a where n.kind = 'google' and a.user_id = n.user_id and a.provider = 'google' and a.is_default;
