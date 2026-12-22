-- The journal of what a person or a tool changed in entries (docs/ARCHITECTURE.md 3.8): enough to show it and to take it back. The planner keeps plan_run and plan_change.
-- No foreign key to entry: the bin removes an entry after 30 days, the journal stays 90 like the runs.
create table entry_change (
  id          bigint generated always as identity primary key,
  user_id     uuid not null references users (id) on delete cascade,
  at          timestamptz not null default now(),
  who         text not null check (who in ('person', 'ai')),
  client      text,
  action      text not null check (action in ('create', 'change', 'delete', 'restore')),
  entry_id    uuid not null,
  before_json jsonb,
  after_json  jsonb,
  undoes      bigint,
  undone_at   timestamptz
);
create index entry_change_user on entry_change (user_id, at desc, id desc);
create index entry_change_entry on entry_change (user_id, entry_id, id desc);

-- the journal replaces the moves kept on the entry
alter table entry drop column ai_undo;

-- a plan the AI asked for is the AI's
alter table plan_run drop constraint plan_run_by_check;
alter table plan_run add constraint plan_run_by_check check (by in ('person', 'morning', 'event', 'ai'));
