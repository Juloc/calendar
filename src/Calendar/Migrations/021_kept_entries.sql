-- A disconnect that keeps the calendar remembers, per entry, which of the app's calendars held it, so a reconnect to the same account takes it back once (docs/ARCHITECTURE.md 2.5).
-- kept_at: when; null there with a kept_calendar means a change was still waiting to be sent.
alter table entry add column kept_calendar text check (kept_calendar in ('own', 'ai'));
alter table entry add column kept_at timestamptz;
