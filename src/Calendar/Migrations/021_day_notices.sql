-- What the morning, "does not fit today" and "Google is disconnected" notices have already told, so each is sent once, also after a restart (docs/ARCHITECTURE.md 8.3). The key is the local day, or "lost" for the connection;
-- the row of the connection is removed when the connection is back. Every statement names the owner or all of one kind (DATA-03).
create table day_notice (
  user_id uuid not null references users (id) on delete cascade,
  kind    text not null check (kind in ('day', 'unfit', 'google')),
  key     text not null check (char_length(key) <= 20),
  sent_at timestamptz not null default now(),
  primary key (user_id, kind, key)
);
