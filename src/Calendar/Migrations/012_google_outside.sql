-- Google on the base's outside accounts (DATA-02, docs/ARCHITECTURE.md): the sign-in, the tokens, the client and the revoke queue
-- are the base's tables (outside_accounts, outside_clients, outside_flows, outside_revoke_queue). What this app keeps for a person is
-- only what its own sync needs: when the calendar list was read last, whether the app was open, and the own calendar kept at a disconnect.
-- Release 1.0 starts on an empty database, so nothing is moved: the old tables are dropped.

create table google_state (
  user_id              uuid primary key references users (id) on delete cascade,
  calendars_synced_at  timestamptz,
  active_until         timestamptz,              -- the person had the app open until then (sync interval)
  kept_own_calendar_id text                      -- "<account>\n<id>" of the own calendar kept at a disconnect, found again by a reconnect to the same account
);

-- the trigger goes with its table; the function and the old queue, flow and client tables are not used any more
drop table google_connection;
drop function google_connection_before_delete();
drop table google_revoke_queue;
drop table google_oauth_flow;
drop table google_client;
