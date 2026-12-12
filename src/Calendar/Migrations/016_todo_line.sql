-- The open items of To-Do with a due day, read through To-Do's door (docs/ARCHITECTURE.md, "To-Do line"). Calendar never owns them: a row is a read-only copy of what To-Do said last, shown as a small line on its day.
-- A row belongs to one person (DATA-03: every statement names user_id) and goes with them. Same bounds as Logic/Tasks/TodoRules.cs; the database is the second line (DATA-02).
create table todo_item (
  user_id    uuid not null references users (id) on delete cascade,
  item_id    uuid not null,
  occurrence text not null check (char_length(occurrence) <= 20),      -- the due day of a chore's open occurrence, or '-'
  title      text not null check (char_length(title) between 1 and 200),
  due_on     date not null,
  due_time   time,
  version    integer not null,
  synced_at  timestamptz not null default now(),
  primary key (user_id, item_id, occurrence)
);
create index todo_item_day on todo_item (user_id, due_on);

-- One row for the whole app: where the last read stopped (To-Do's cursor) and whose door it was (the origin of the connection; links to the items are built on it). A read from another origin starts with a full read.
create table todo_cursor (
  only_row  boolean primary key default true check (only_row),
  origin    text not null,
  cursor    text not null check (char_length(cursor) <= 200),
  synced_at timestamptz not null default now()
);
