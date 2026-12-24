-- Files attached to an entry (docs/ARCHITECTURE.md 3.13): the bytes and their row are base's (table files, FILE-01); this says which entry shows them. 036 belongs to another branch.
-- series: Google's id of the series of the date the file was put on; every date of that series shows it (those dates are rows of their own). Null: this entry only.
create table entry_file (
  user_id  uuid not null references users (id) on delete cascade,
  entry_id uuid not null references entry (id) on delete cascade,
  file_id  uuid not null references files (id) on delete cascade,
  series   text,
  name     text not null check (char_length(name) between 1 and 300),
  size     bigint not null check (size > 0),
  position int not null,
  added_at timestamptz not null default now()
);
create unique index entry_file_once on entry_file (entry_id, file_id, coalesce(series, ''));
create index entry_file_file on entry_file (file_id);
create index entry_file_series on entry_file (user_id, series) where series is not null;

-- A file no entry shows any more goes into base's bin (deleted_at). Every way a row goes passes here. Taken off by the person, it stays there base's 30 days; gone with its entry (purged after its 30 days, a disconnect, a calendar no longer
-- listed) it has had them: it is dated back, and base's next hourly round removes row and bytes.
create function entry_file_gone() returns trigger language plpgsql as $$
begin
  if not exists (select 1 from entry_file where file_id = old.file_id) then
    update files set deleted_at = coalesce(deleted_at, case when exists (select 1 from entry where id = old.entry_id) then now() else now() - interval '30 days' end) where id = old.file_id and user_id = old.user_id;
  end if;
  return null;
end $$;
create trigger entry_file_gone after delete on entry_file for each row execute function entry_file_gone();

-- The date that holds a series' file goes while other dates of the series stay: the file moves to one of them.
create function entry_file_hand_on() returns trigger language plpgsql as $$
begin
  update entry_file f set entry_id = (
      select e.id from entry e where e.user_id = old.user_id and e.calendar_id = old.calendar_id and e.g_series = f.series and e.id <> old.id
      order by (e.deleted_at is null) desc, e.starts_at desc limit 1)
  where f.entry_id = old.id and f.series is not null
    and exists (select 1 from entry e where e.user_id = old.user_id and e.calendar_id = old.calendar_id and e.g_series = f.series and e.id <> old.id);
  return old;
end $$;
create trigger entry_file_hand_on before delete on entry for each row execute function entry_file_hand_on();
