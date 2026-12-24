-- To-Do's plannable items become time blocks (docs/ARCHITECTURE.md, "To-Do blocks"). The copy holds every open item (also one without a due day) with what the planner needs; what calendar ticked and what it told To-Do about a slot is kept beside it.
-- The tables of the own tasks, areas and the Google Tasks read-in (006, 008) stay with their rows; nothing uses them any more.
alter table todo_item alter column due_on drop not null;
alter table todo_item
  add column minutes    int check (minutes between 1 and 600),
  add column min_part   int check (min_part between 1 and 600),
  add column splittable boolean not null default false,
  add column not_before date,
  add column priority   smallint not null default 2 check (priority between 1 and 3);
-- the copy lacks the new fields: the next read is a full one (an empty cursor)
update todo_cursor set cursor = '';

-- An item the person ticked off here: its chip stays, filled, and can be taken back. The row is a copy of the item as it was.
create table todo_tick (
  user_id    uuid not null references users (id) on delete cascade,
  item_id    uuid not null,
  occurrence text not null check (char_length(occurrence) <= 20),
  title      text not null check (char_length(title) between 1 and 200),
  due_on     date,
  due_time   time,
  version    integer not null,
  minutes    int,
  min_part   int,
  splittable boolean not null,
  not_before date,
  priority   smallint not null,
  done_at    timestamptz not null default now(),
  primary key (user_id, item_id, occurrence)
);

-- The slot To-Do was last told ("planned" with a start and an end): the same one is not told again.
create table todo_slot (
  user_id    uuid not null references users (id) on delete cascade,
  item_id    uuid not null,
  occurrence text not null check (char_length(occurrence) <= 20),
  start_at   timestamptz not null,
  end_at     timestamptz not null,
  primary key (user_id, item_id, occurrence)
);

-- A block of a To-Do item keeps the item and its occurrence (task_id stays for the blocks of the former own tasks).
alter table entry add column todo_item_id uuid, add column todo_occurrence text;
create index entry_todo on entry (user_id, todo_item_id) where todo_item_id is not null;
