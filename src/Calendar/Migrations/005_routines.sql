-- Milestone 3: routines laid as blocks by the planner, the runs that made them and every change a run made (so a run can be taken back).

alter table plan_settings add column max_planned_minutes int not null default 240 check (max_planned_minutes between 30 and 960);
alter table plan_settings add column buffer_event_before int not null default 10 check (buffer_event_before between 0 and 240);
alter table plan_settings add column buffer_event_after int not null default 10 check (buffer_event_after between 0 and 240);
alter table plan_settings add column buffer_appointment_before int not null default 30 check (buffer_appointment_before between 0 and 240);
alter table plan_settings add column buffer_appointment_after int not null default 15 check (buffer_appointment_after between 0 and 240);
alter table plan_settings add column horizon_days int not null default 14 check (horizon_days between 1 and 42);

create table routine (
  id                 uuid primary key,
  user_id            uuid not null references users (id) on delete cascade,
  title              text not null,
  kind               text not null default 'routine' check (kind in ('routine', 'break')),
  minutes            int not null check (minutes between 5 and 480),
  per_period         text not null default 'day' check (per_period in ('day', 'week')),
  times              int not null default 1 check (times between 1 and 14),
  days_of_week       smallint not null default 127 check (days_of_week between 1 and 127),    -- bit mask, Monday = 1 ... Sunday = 64
  window_from        time not null,
  window_to          time not null,                                                            -- the block must END by then
  flexible           boolean not null default true,                                            -- false: exactly at window_from
  min_gap_minutes    int not null default 0 check (min_gap_minutes between 0 and 240),
  after_work_minutes int check (after_work_minutes between 15 and 480),                        -- a break after this long a stretch of dates
  priority           int not null default 2 check (priority between 1 and 3),
  active             boolean not null default true,
  starts_on          date,
  ends_on            date,
  created_at         timestamptz not null default now(),
  constraint routine_window check (window_to > window_from)
);
create index routine_user on routine (user_id);

alter table entry drop constraint entry_origin_check;
alter table entry add constraint entry_origin_check check (origin in ('hand', 'google', 'fixed', 'routine'));
alter table entry drop constraint entry_kind_check;
alter table entry add constraint entry_kind_check check (kind in ('event', 'appointment', 'other', 'holiday', 'birthday', 'routine', 'break'));
alter table entry add column routine_id uuid references routine (id) on delete set null;
alter table entry add column plan_key text;           -- routine id | local date | number: the stable name of a block
alter table entry add column plan_run_id uuid;
create unique index entry_plan_key on entry (user_id, plan_key) where plan_key is not null and deleted_at is null;

create table plan_run (
  id         uuid primary key,
  user_id    uuid not null references users (id) on delete cascade,
  by         text not null check (by in ('person', 'morning', 'event')),
  summary    jsonb not null default '{}',
  created_at timestamptz not null default now(),
  undone_at  timestamptz
);
create index plan_run_user on plan_run (user_id, created_at desc);

-- One row per entry a run changed: enough to put it back exactly.
create table plan_change (
  id       bigserial primary key,
  run_id   uuid not null references plan_run (id) on delete cascade,
  user_id  uuid not null references users (id) on delete cascade,
  entry_id uuid not null,
  action   text not null check (action in ('create', 'move', 'remove')),
  before_json jsonb,
  after_json  jsonb,
  reason   text not null,
  undone   boolean not null default false
);
create index plan_change_run on plan_change (run_id);

-- What did not fit in the last plan, when something is waiting to be planned, and the morning run of the day.
create table plan_state (
  user_id         uuid primary key references users (id) on delete cascade,
  unplaced        jsonb not null default '[]',
  planned_at      timestamptz,
  dirty_at        timestamptz,
  last_morning_on date
);
