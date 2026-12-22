-- Birthdays added, changed and deleted by the person or the AI stand in the journal too and can be taken back (docs/ARCHITECTURE.md 3.8). "entry_id" is then the birthday's id.
alter table entry_change add column kind text not null default 'entry' check (kind in ('entry', 'birthday'));
