-- A calendar of the AI's own, made by the app like the own one (docs/ARCHITECTURE.md 3.7). It is also is_own (the app made it and may write into it); "the person's own calendar" is is_own and not is_ai.
alter table google_calendar add column is_ai boolean not null default false;
alter table google_calendar add constraint ai_is_own check (not is_ai or is_own);
drop index google_calendar_one_own;
create unique index google_calendar_one_own on google_calendar (user_id) where is_own and not is_ai;
create unique index google_calendar_one_ai on google_calendar (user_id) where is_ai;

-- "<account>\n<id>" of the AI calendar kept at a disconnect, like kept_own_calendar_id
alter table google_state add column kept_ai_calendar_id text;

-- origin 'ai': made by the AI (add_plan_entry)
alter table entry drop constraint entry_origin_check;
alter table entry add constraint entry_origin_check check (origin in ('hand', 'google', 'fixed', 'routine', 'task', 'ai'));
-- what move_plan_entry replaced, newest last: what undo_move_plan_entry puts back
alter table entry add column ai_undo jsonb;
