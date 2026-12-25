-- A block nobody decided on becomes "skipped" when its day is over (ARCHITECTURE 4.6). The week of the routines tells that apart from one the person left out: lapsed = the app set it, not a person.
alter table entry add column lapsed boolean not null default false;

-- what was skipped before this column: by the app, unless the journal says that somebody set it so (the journal is kept ninety days)
update entry e set lapsed = true
where e.origin = 'routine' and e.state = 'skipped'
  and not exists (select 1 from entry_change c where c.user_id = e.user_id and c.entry_id = e.id and c.after_json->>'state' = 'skipped');
