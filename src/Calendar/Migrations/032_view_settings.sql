-- How the person likes the calendar views (docs/ARCHITECTURE.md 8): weekend drawn in the week, days of the days view, done and skipped blocks drawn. No row: the defaults.
create table view_settings (
  user_id uuid primary key references users (id) on delete cascade,
  weekend boolean not null default true,
  days    int     not null default 3 check (days between 2 and 7),
  done    boolean not null default true
);
