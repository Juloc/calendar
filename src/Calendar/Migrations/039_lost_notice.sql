-- A lost edit is also told by the bell, once for each notice (sync_notice): the key is the notice's id.
alter table day_notice drop constraint day_notice_kind_check;
alter table day_notice add constraint day_notice_kind_check check (kind in ('day', 'unfit', 'google', 'lost'));
