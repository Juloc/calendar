-- What the reminder worker has sent: one row per occurrence, so a reminder comes once, also after a restart (docs/ARCHITECTURE.md, reminders). The row goes with its entry and with its person.
create table entry_reminder (
  entry_id         uuid not null references entry (id) on delete cascade,
  occurrence_start timestamptz not null,
  user_id          uuid not null references users (id) on delete cascade,
  sent_at          timestamptz not null default now(),
  primary key (entry_id, occurrence_start)
);
create index entry_reminder_sent on entry_reminder (sent_at);
