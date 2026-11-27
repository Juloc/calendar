-- Milestone 5a: the short overview of a day (ARCHITECTURE.md 6.4). The plain text is made by code from the day's entries; 'ai' comes with a later slice.
-- For 'plain' the text holds the neutral lines as JSON (the page words them in the language of the person); for 'ai' it holds the text itself.
create table day_overview (
  user_id    uuid not null references users (id) on delete cascade,
  day        date not null,
  text       text not null,
  made_by    text not null check (made_by in ('plain', 'ai')),
  created_at timestamptz not null default now(),
  primary key (user_id, day)
);
