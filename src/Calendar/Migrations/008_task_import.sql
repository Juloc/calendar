-- Milestone 4d/4e: the one-time read-in of Google Tasks (read only) and the proposals that sort what was read.

alter table google_oauth_flow add column purpose text not null default 'connect' check (purpose in ('connect', 'tasks'));

create table task_import (
  id          uuid primary key,
  user_id     uuid not null references users (id) on delete cascade,
  google_list text not null,
  google_task text not null,
  list_title  text not null,
  title       text not null,
  note        text not null default '',
  due_on      date,
  completed   boolean not null default false,
  state       text not null default 'new' check (state in ('new', 'proposed', 'accepted', 'skipped')),
  task_id     uuid references task (id) on delete set null,
  imported_at timestamptz not null default now(),
  unique (user_id, google_list, google_task)
);
create index task_import_user on task_import (user_id, state, id);

create table task_proposal (
  import_id  uuid primary key references task_import (id) on delete cascade,
  user_id    uuid not null references users (id) on delete cascade,
  area_name  text,
  minutes    int check (minutes between 5 and 600),
  due_on     date,
  priority   int check (priority between 1 and 3),
  made_by    text not null check (made_by in ('ai', 'rules')),
  reason     text not null default '',
  created_at timestamptz not null default now()
);

-- What the AI was asked, counted per person and day (the daily limit; milestone 5 builds on it).
create table ai_usage (
  user_id uuid not null references users (id) on delete cascade,
  day     date not null,
  calls   int not null default 0,
  primary key (user_id, day)
);
