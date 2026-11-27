-- Milestone 4a: areas and tasks (docs/MILESTONE-4.md section 2). Tasks are private to their person.

create table area (
  id      uuid primary key,
  user_id uuid not null references users (id) on delete cascade,
  name    text not null,
  hue     int  not null default 200 check (hue between 0 and 359)
);
create unique index area_name on area (user_id, lower(name));

create table task (
  id               uuid primary key,
  user_id          uuid not null references users (id) on delete cascade,
  area_id          uuid references area (id) on delete set null,
  title            text not null,
  note             text not null default '',
  minutes          int  not null default 30 check (minutes between 5 and 600),
  min_part_minutes int  not null default 30 check (min_part_minutes between 5 and 240),
  splittable       boolean not null default false,
  due_on           date,
  not_before       date,
  priority         int  not null default 2 check (priority between 1 and 3),
  state            text not null default 'open' check (state in ('open', 'done', 'dropped')),
  source           text not null default 'hand' check (source in ('hand', 'google_tasks', 'app')),
  source_app       text,
  source_ref       text,
  minutes_done     int  not null default 0,
  skip_count       int  not null default 0,
  done_at          timestamptz,
  created_at       timestamptz not null default now(),
  updated_at       timestamptz not null default now(),
  constraint task_part_fits check (min_part_minutes <= minutes)
);
create unique index task_source on task (user_id, source_app, source_ref) where source_app is not null;
create index task_open on task (user_id, due_on) where state = 'open';
create index task_user on task (user_id, id desc);

alter table entry drop constraint entry_origin_check;
alter table entry add constraint entry_origin_check check (origin in ('hand', 'google', 'fixed', 'routine', 'task'));
alter table entry drop constraint entry_kind_check;
alter table entry add constraint entry_kind_check check (kind in ('event', 'appointment', 'other', 'holiday', 'birthday', 'routine', 'break', 'task'));
alter table entry add column task_id uuid references task (id) on delete set null;
