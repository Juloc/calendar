-- A calendar can be hidden from view (docs/ARCHITECTURE.md 3.9). Apart from "chosen" (read at all): a hidden calendar is still read and still counts as busy.
alter table google_calendar add column shown boolean not null default true;
