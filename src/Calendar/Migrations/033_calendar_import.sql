-- Reading a calendar file into a calendar of the app (docs/ARCHITECTURE.md 3.12). import_run is the one line of the journal for an import; import_entry says which entry came from which file entry (UID, and the date of a changed
-- date of a series), what the file said and what the entry was after the import wrote it; import_change is what each run wrote, so the whole run can be taken back. The file itself is never stored.
create table import_run (
  id            uuid primary key,
  user_id       uuid not null references users (id) on delete cascade,
  at            timestamptz not null default now(),
  calendar_id   uuid not null,
  calendar_name text not null check (char_length(calendar_name) <= 500),
  file_hash     text not null check (char_length(file_hash) = 64),
  done          boolean not null default false,
  total         int not null default 0,      -- entries of the file, and how many of them were gone through: a run that is not done says so
  processed     int not null default 0,
  undo_started  timestamptz,                 -- from here on no batch of an import writes into this run
  undone_at     timestamptz,
  kept          int not null default 0
);
create index import_run_user on import_run (user_id, at desc, id desc);

create table import_entry (
  entry_id  uuid primary key references entry (id) on delete cascade,
  user_id   uuid not null references users (id) on delete cascade,
  uid       text not null check (char_length(uid) <= 500),
  rid       text not null default '' check (char_length(rid) <= 8),     -- yyyyMMdd of the date of the series this entry is the changed form of; '' else
  rid_at    timestamptz,                                               -- the moment that date had in the series
  sequence  int not null default 0,
  modified  timestamptz,
  file      jsonb not null,
  after     jsonb not null
);
create index import_entry_uid on import_entry (user_id, uid);

create table import_change (
  id       bigint generated always as identity primary key,
  run_id   uuid not null references import_run (id) on delete cascade,
  user_id  uuid not null references users (id) on delete cascade,
  entry_id uuid not null,          -- no foreign key: the bin removes an entry after 30 days
  uid      text not null default '',
  rid      text not null default '',     -- as in import_entry: take back keeps a series and its changed dates together
  before   jsonb,                  -- null: the run made the entry
  after    jsonb not null,
  handled  boolean not null default false
);
create index import_change_run on import_change (run_id, id);

-- a write to Google of an import waits behind every other write of the person (the worker sends 25 a round)
alter table outbox add column bulk boolean not null default false;
