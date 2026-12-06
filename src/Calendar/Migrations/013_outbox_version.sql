-- The outbox row gets a version (DATA-02, docs/ARCHITECTURE.md 3.2): every change merged into a row takes a new number from one
-- sequence, and the worker's acknowledgement deletes only the version it sent. Before, a change made while the write was on its way
-- was merged into the same row and then deleted with it, so Google never got it.
create sequence outbox_version;
alter table outbox add column version bigint not null default nextval('outbox_version');
alter sequence outbox_version owned by outbox.version;

-- A write that does not get through for seven days is dropped with a notice to its person (2.5), never silently.
alter table sync_notice drop constraint sync_notice_kind_check;
alter table sync_notice add constraint sync_notice_kind_check check (kind in ('google_won', 'deleted_in_google', 'not_sent'));
