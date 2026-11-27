-- The Google connection (ARCHITECTURE.md 1.1): the installation's one client, one connection per person, the calendars of that account.
-- Tokens and the client secret are stored encrypted (SecretBox, key outside the database) and never leave the server.

create table google_client (
  id                smallint primary key check (id = 1),
  client_id         text not null,
  client_secret_enc text not null,
  updated_at        timestamptz not null default now()
);

create table google_connection (
  user_id             uuid primary key references users (id) on delete cascade,
  account_label       text,                      -- shown to its own person only
  refresh_token_enc   text,                      -- null = not connected
  access_token_enc    text,
  access_expires_at   timestamptz,
  scopes              text not null default '',  -- what Google really granted
  status              text not null default 'new' check (status in ('new', 'connected', 'needs_reconnect', 'revoked')),
  status_reason       text,                      -- a fixed code, never Google's text
  connected_at        timestamptz,
  last_ok_at          timestamptz,
  calendars_synced_at timestamptz,
  active_until        timestamptz,               -- the person had the app open until then (sync interval)
  created_at          timestamptz not null default now()
);

-- Short-lived start records of the sign-in at Google; the state is stored as a hash only.
create table google_oauth_flow (
  state_hash text primary key,
  user_id    uuid not null references users (id) on delete cascade,
  created_at timestamptz not null default now()
);

create table google_calendar (
  id                 uuid primary key,
  user_id            uuid not null references users (id) on delete cascade,
  google_id          text not null,
  summary            text not null,
  access_role        text not null,
  is_own             boolean not null default false,          -- the one calendar this app created
  chosen             boolean not null default false,          -- read it at all
  ai_visibility      text not null default 'none' check (ai_visibility in ('all', 'busy', 'none')),
  shared_with_family boolean not null default false,
  family_visibility  text not null default 'busy' check (family_visibility in ('all', 'busy', 'none')),
  sync_token         text,
  synced_at          timestamptz,
  next_sync_at       timestamptz not null default now(),
  idle_streak        int not null default 0,
  sync_state         text not null default 'needs_full' check (sync_state in ('idle', 'needs_full', 'error')),
  hidden_at          timestamptz,
  constraint own_is_chosen check (not is_own or chosen),
  unique (user_id, google_id)
);
create unique index google_calendar_one_own on google_calendar (user_id) where is_own;
