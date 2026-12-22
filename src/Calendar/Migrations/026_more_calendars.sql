-- More calendars of the person's own (docs/ARCHITECTURE.md 3.9): made by the app, so the app may write there ("is_own"); "is_extra" keeps them apart from THE own calendar (planner, add_entry).
alter table google_calendar add column is_extra boolean not null default false check (not is_extra or (is_own and not is_ai));

-- a disconnect that keeps them remembers them (json: account and calendars) and which entries were in which
alter table google_state add column kept_extra_calendars text;
alter table entry add column kept_google_calendar text;
alter table entry drop constraint entry_kept_calendar_check;
alter table entry add constraint entry_kept_calendar_check check (kept_calendar in ('own', 'ai', 'extra'));

-- an entry that moved to another calendar: the events still to be removed from the old ones ([{"c": calendar row, "e": event id}]), sent in the same step as the insert
alter table outbox add column removals jsonb;

-- "one own calendar per person" is about THE own one: not the AI's and not the others the person made
drop index google_calendar_one_own;
create unique index google_calendar_one_own on google_calendar (user_id) where is_own and not is_ai and not is_extra;

-- what the AI may see is the person's choice on every calendar now, also on the own one; it was always open to the AI, so it starts at "everything" (a calendar made later starts at "nothing")
update google_calendar set ai_visibility = 'all' where is_own and not is_ai;
