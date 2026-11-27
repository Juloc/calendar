-- Changes from the security review of milestone 1.

-- The sign-in flow is finished by a POST under the session (the person who started it), with PKCE: the verifier, the starting session (as a hash)
-- and the code that came back are kept in the flow row.
alter table google_oauth_flow add column verifier_enc text;
alter table google_oauth_flow add column session_hash text;
alter table google_oauth_flow add column code_enc text;

-- The id of the own calendar the person kept at a disconnect, so a reconnect to the same account finds exactly that calendar again
-- (a calendar is never adopted by a marker in its description, which anybody it is shared with can read).
alter table google_connection add column kept_own_calendar_id text;
-- One Google account belongs to one person.
create unique index google_connection_account on google_connection (lower(account_label)) where account_label is not null;

-- Tokens of a person who is deleted (the rows are deleted by cascade) wait here to be revoked at Google.
-- No foreign key on purpose: the owner id is only the key the value is encrypted for.
create table google_revoke_queue (
  id         bigserial primary key,
  user_id    uuid not null,
  token_enc  text not null,
  created_at timestamptz not null default now()
);
create function google_connection_before_delete() returns trigger language plpgsql as $$
begin
  if old.refresh_token_enc is not null then
    insert into google_revoke_queue (user_id, token_enc) values (old.user_id, old.refresh_token_enc);
  end if;
  return old;
end $$;
create trigger google_connection_revoke before delete on google_connection for each row execute function google_connection_before_delete();
