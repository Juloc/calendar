-- Entries (what the day and week views show), the queue of writes to Google, notices of lost edits, the person's planning settings.

create table plan_settings (
  user_id   uuid primary key references users (id) on delete cascade,
  zone      text not null default 'Europe/Berlin',
  day_start time not null default '07:00',
  day_end   time not null default '21:00'
);

create table entry (
  id              uuid primary key,
  user_id         uuid not null references users (id) on delete cascade,
  calendar_id     uuid references google_calendar (id) on delete cascade,
  google_event_id text,
  google_etag     text,
  google_updated  timestamptz,
  origin          text not null check (origin in ('hand', 'google')),
  kind            text not null default 'event' check (kind in ('event', 'appointment', 'other')),
  title           text not null,
  starts_at       timestamptz not null,
  ends_at         timestamptz not null check (ends_at > starts_at),
  all_day         boolean not null default false,
  zone            text not null,
  busy            boolean not null default true,
  pinned          boolean not null default false,
  readonly        boolean not null default false,
  state           text not null default 'planned' check (state in ('planned', 'done', 'skipped', 'cancelled')),
  deleted_at      timestamptz,
  created_at      timestamptz not null default now(),
  updated_at      timestamptz not null default now()
);
create index entry_user_time on entry (user_id, starts_at) where deleted_at is null;
create unique index entry_google on entry (calendar_id, google_event_id) where google_event_id is not null;

-- One row per entry that must be written to the own calendar; merged, so there is never more than one (ARCHITECTURE.md 3.2).
create table outbox (
  entry_id    uuid primary key references entry (id) on delete cascade,
  user_id     uuid not null references users (id) on delete cascade,
  op          text not null check (op in ('insert', 'update', 'delete')),
  attempts    int not null default 0,
  next_try_at timestamptz not null default now(),
  last_error  text,
  created_at  timestamptz not null default now()
);
create index outbox_due on outbox (next_try_at);

-- A change of the person that Google's version replaced (3.3): shown once, kept as history.
create table sync_notice (
  id         uuid primary key,
  user_id    uuid not null references users (id) on delete cascade,
  entry_id   uuid not null,
  kind       text not null check (kind in ('google_won', 'deleted_in_google')),
  lost       jsonb not null,
  created_at timestamptz not null default now(),
  seen_at    timestamptz
);
create index sync_notice_unseen on sync_notice (user_id) where seen_at is null;
