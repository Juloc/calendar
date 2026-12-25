-- Pause, delete and change of a routine can be taken back (ARCHITECTURE 4.9). A deleted routine is set aside (deleted_at; the housekeeping removes it after 30 days); removed_run is the plan run that took its blocks ahead
-- (pause or delete), changed_from the values before the last change.
alter table routine add column deleted_at timestamptz;
alter table routine add column removed_run uuid;
alter table routine add column changed_from jsonb;
create index routine_bin on routine (deleted_at) where deleted_at is not null;
