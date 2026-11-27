-- Milestone 4c: the keys of other apps (the small interface /api/v1) and the dates they deliver.

create table app_key (
  id           uuid primary key,
  user_id      uuid not null references users (id) on delete cascade,
  app          text not null,
  key_hash     text not null,                 -- SHA-256 of the secret part (256 random bits); the key itself is shown once
  can          text[] not null default '{task,date}',
  area_id      uuid references area (id) on delete set null,
  enabled      boolean not null default true,
  last_used_at timestamptz,
  calls        int not null default 0,        -- calls today (a count per app and day, no content)
  calls_day    date,
  created_at   timestamptz not null default now(),
  unique (user_id, app)
);

alter table fixed_source drop constraint fixed_source_kind_check;
alter table fixed_source add constraint fixed_source_kind_check check (kind in ('ics', 'birthdays', 'app'));
alter table entry add column source_ref text;
create unique index entry_app_date on entry (fixed_source_id, source_ref) where source_ref is not null;
