-- The person's switches of what the views draw besides Google's calendars (docs/ARCHITECTURE.md 8): routine blocks, task blocks and the family's shared times, and each feed, app source and the birthdays. Drawn or not only; hidden time stays busy.
alter table view_settings
  add column routines boolean not null default true,
  add column tasks    boolean not null default true,
  add column family   boolean not null default false;
alter table fixed_source add column shown boolean not null default true;
