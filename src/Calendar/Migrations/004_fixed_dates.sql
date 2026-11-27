-- Milestone 2: fixed dates of everyday life (subscription links and birthdays). They are entries without a Google calendar and are never written to Google.

alter table entry drop constraint entry_origin_check;
alter table entry add constraint entry_origin_check check (origin in ('hand', 'google', 'fixed'));
alter table entry drop constraint entry_kind_check;
alter table entry add constraint entry_kind_check check (kind in ('event', 'appointment', 'other', 'holiday', 'birthday'));

create table fixed_source (
  id            uuid primary key,
  user_id       uuid not null references users (id) on delete cascade,
  kind          text not null check (kind in ('ics', 'birthdays')),
  title         text not null,
  url_enc       text,                         -- the link is a secret of its person: encrypted, never returned in full
  fetched_at    timestamptz,
  fetch_error   text,                         -- a fixed code, never the text of the feed
  fail_streak   int not null default 0,
  next_fetch_at timestamptz not null default now(),
  created_at    timestamptz not null default now()
);
create unique index fixed_source_one_birthdays on fixed_source (user_id) where kind = 'birthdays';

create table birthday (
  id      uuid primary key,
  user_id uuid not null references users (id) on delete cascade,
  name    text not null,
  month   smallint not null check (month between 1 and 12),
  day     smallint not null check (day between 1 and 31),
  year    smallint check (year between 1900 and 2100)
);
create index birthday_user on birthday (user_id);

alter table entry add column fixed_source_id uuid references fixed_source (id) on delete cascade;
create index entry_fixed on entry (fixed_source_id) where fixed_source_id is not null;
